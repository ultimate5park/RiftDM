using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

public sealed class ManagedDownload
{
    public DownloadRecord Record { get; }
    public FastEngine? Engine { get; set; }
    public FtpDownloadEngine? FtpEngine { get; set; }
    public YtDlpRunner? YtDlp { get; set; }
    public CancellationTokenSource? ProbeCts { get; set; }
    private readonly object _sampleLock = new();
    private double _speedBytesPerSec;
    private double _ytDlpPercent;
    private double _ytDlpEtaSeconds = -1;

    public double SpeedBytesPerSec
    {
        get => Volatile.Read(ref _speedBytesPerSec);
        set => Volatile.Write(ref _speedBytesPerSec, value);
    }

    public double YtDlpPercent
    {
        get => Volatile.Read(ref _ytDlpPercent);
        set => Volatile.Write(ref _ytDlpPercent, value);
    }

    public double YtDlpEtaSeconds
    {
        get => Volatile.Read(ref _ytDlpEtaSeconds);
        set => Volatile.Write(ref _ytDlpEtaSeconds, value);
    }

    public string? LiveStatusOverride { get; set; }
    public double ActiveSeconds { get; set; }
    public DateTime ResumeUtc { get; set; }
    public bool IsTiming { get; set; }
    public long LastCheckpointedBytes { get; set; }
    public Queue<(DateTime Time, long Bytes)> Samples { get; } = new();

    public void ResetSpeedSamples(DateTime utcNow, long currentBytes)
    {
        lock (_sampleLock)
        {
            Samples.Clear();
            Samples.Enqueue((utcNow, currentBytes));
        }
        SpeedBytesPerSec = 0;
    }

    public void RecordSpeedSample(DateTime utcNow, long currentBytes)
    {
        double computed;
        lock (_sampleLock)
        {
            Samples.Enqueue((utcNow, currentBytes));
            while (Samples.Count > 1 && (utcNow - Samples.Peek().Time).TotalSeconds > 5.0)
                Samples.Dequeue();

            var oldest = Samples.Peek();
            double dt = (utcNow - oldest.Time).TotalSeconds;
            computed = dt > 0 ? Math.Max(0, (currentBytes - oldest.Bytes) / dt) : 0;
        }
        SpeedBytesPerSec = computed;
    }

    public ManagedDownload(DownloadRecord record)
    {
        Record = record;
    }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Record.FinalPath))
                return Path.GetFileName(Record.FinalPath);
            if (!string.IsNullOrWhiteSpace(Record.ResolvedFileName))
                return Record.ResolvedFileName;
            if (!string.IsNullOrWhiteSpace(Record.CustomFileName))
                return Record.CustomFileName;
            return FastEngine.GetCleanFallbackDisplayName(Record.Url, Record.Status == DownloadStatus.Probing);
        }
    }

    public double EffectiveProgressPercent
    {
        get
        {
            if (Record.Status == DownloadStatus.Completed) return 100.0;
            if (Record.TotalBytes > 0)
                return Math.Clamp((double)Record.DownloadedBytes / Record.TotalBytes * 100.0, 0.0, 100.0);
            if (Record.UseYtDlp && YtDlpPercent > 0)
                return Math.Clamp(YtDlpPercent, 0.0, 100.0);
            return 0.0;
        }
    }

    public double EffectiveEtaSeconds
    {
        get
        {
            if (Record.Status != DownloadStatus.Downloading) return double.MaxValue;
            if (Record.UseYtDlp && YtDlpEtaSeconds >= 0) return YtDlpEtaSeconds;
            if (Record.TotalBytes > 0 && SpeedBytesPerSec > 0)
                return Math.Max(0, (Record.TotalBytes - Record.DownloadedBytes) / SpeedBytesPerSec);
            return double.MaxValue;
        }
    }
}

public readonly record struct DuplicateCheckResult(ManagedDownload? ExistingDownload, string? ExistingFilePath)
{
    public bool IsDuplicate => ExistingDownload != null || !string.IsNullOrWhiteSpace(ExistingFilePath);
}

public sealed class DownloadManager
{
    public static DownloadManager Instance { get; } = new();

    private static string StorePath => Path.Combine(AppSettings.AppDataRoot, "downloads.json");
    private static string QueuesPath => Path.Combine(AppSettings.AppDataRoot, "queues.json");
    private static string LegacyQueuePath => Path.Combine(AppSettings.AppDataRoot, "queue.json");

    private readonly object _lk = new();
    private readonly object _saveLock = new();
    private readonly object _queueSaveLock = new();
    private readonly List<ManagedDownload> _items = new();
    private readonly Dictionary<string, ManagedDownload> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DownloadQueue> _queues = new();
    private readonly Dictionary<string, string> _handoffByDownloadId = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _scheduleTimer;
    private Timer? _metricsTimer;
    private DateTime _lastCheckpointUtc = DateTime.UtcNow;
    private int _checkpointInFlight;
    private int _metricsTickInFlight;
    private volatile bool _metricsTimerRunning;
    private volatile bool _loadFailedDueToIoLock;
    private volatile bool _queuesLoadFailedDueToIoLock;
    internal bool IsSaveBlockedByLoadLock => _loadFailedDueToIoLock;
    internal bool IsQueuesSaveBlockedByLoadLock => _queuesLoadFailedDueToIoLock;

    public AppSettingsData Settings { get; private set; } = new();

    public event Action? ListChanged;
    public event Action? QueuesChanged;
    public event Action<ManagedDownload>? DownloadCompleted;

    private DownloadManager() { }

    public void Initialize()
    {
        Settings = AppSettings.Load();
        ProxyConfig.Apply(Settings);
        AppSettings.EnsureCategoryFolders(Settings.DefaultSaveDir);
        SpeedLimiter.Global.SetLimitKBps(Settings.SpeedLimitEnabled ? Settings.SpeedLimitKBps : 0);
        LoadQueuesFromDisk();
        LoadFromDisk();
        MigrateLegacyQueue();

        _scheduleTimer?.Dispose();
        _scheduleTimer = new Timer(_ => CheckSchedules(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));

        _metricsTimer?.Dispose();
        _metricsTimerRunning = false;
        _metricsTickInFlight = 0;
        _metricsTimer = new Timer(_ => OnMetricsTimerTick(), null, Timeout.Infinite, Timeout.Infinite);
        EnsureMetricsTimerRunning();

        YtDlpDetector.TryAutoUpdateYtDlpInBackground();
    }

    internal void ResetForTests()
    {
        _scheduleTimer?.Dispose();
        _scheduleTimer = null;
        _metricsTimer?.Dispose();
        _metricsTimer = null;
        _metricsTimerRunning = false;
        _metricsTimer?.Dispose();
        _metricsTimer = null;
        _metricsTimerRunning = false;
        _metricsTickInFlight = 0;
        lock (_lk)
        {
            _items.Clear();
            _byId.Clear();
            _queues.Clear();
        }
        Initialize();
    }

    // ---------- Queue & Scheduler Management ----------

    internal void TrackHandoff(string downloadId, string handoffId)
    {
        if (string.IsNullOrWhiteSpace(downloadId) || !BrowserHandoffTracker.IsValidId(handoffId))
            return;
        lock (_lk)
        {
            _handoffByDownloadId[downloadId] = handoffId.Trim();
        }
    }

    internal void ResolveHandoff(string downloadId, string status)
    {
        string? handoffId;
        lock (_lk)
        {
            if (!_handoffByDownloadId.Remove(downloadId, out handoffId))
                return;
        }
        BrowserHandoffTracker.SetStatus(handoffId, status);
    }

    public List<DownloadQueue> GetQueues()
    {
        lock (_lk) return _queues.Select(q => q.Clone()).ToList();
    }

    public DownloadQueue? GetQueueById(string? queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return null;
        lock (_lk)
        {
            return _queues.FirstOrDefault(q => string.Equals(q.Id, queueId, StringComparison.OrdinalIgnoreCase))?.Clone();
        }
    }

    public string GetQueueName(string? queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return "—";
        lock (_lk)
        {
            var q = _queues.FirstOrDefault(x => string.Equals(x.Id, queueId, StringComparison.OrdinalIgnoreCase));
            return q?.Name ?? "—";
        }
    }

    public DownloadQueue CreateQueue(string name, int maxConcurrent = 2)
    {
        string trimmed = string.IsNullOrWhiteSpace(name) ? "New Queue" : name.Trim();
        var q = new DownloadQueue
        {
            Id = "q_" + Guid.NewGuid().ToString("N")[..8],
            Name = trimmed,
            MaxConcurrent = Math.Clamp(maxConcurrent, 1, 10),
            ScheduleEnabled = false,
            StartHour = 2,
            StartMinute = 0,
            StopEnabled = false,
            StopHour = 6,
            StopMinute = 0,
            DaysMask = 127
        };

        lock (_lk) { _queues.Add(q); }

        SaveQueuesToDisk();
        QueuesChanged?.Invoke();
        return q.Clone();
    }

    public void SyncMainQueueConcurrency(int maxConcurrent)
    {
        int clamped = Math.Clamp(maxConcurrent, 1, 10);
        bool changed = false;
        lock (_lk)
        {
            var main = _queues.FirstOrDefault(q => string.Equals(q.Id, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase));
            if (main != null && main.MaxConcurrent != clamped)
            {
                main.MaxConcurrent = clamped;
                changed = true;
            }
        }
        if (changed)
        {
            SaveQueuesToDisk();
            QueuesChanged?.Invoke();
        }
    }

    /// <summary>
    /// Propagates updated Default connections and Adaptive connection scaling settings to all
    /// non-active, unfinished downloads (Paused, Queued, Failed, Cancelled) so resuming uses them immediately.
    /// </summary>
    public void SyncPendingConnectionSettings(int defaultConnections, bool adaptiveConnections)
    {
        int clamped = Math.Clamp(defaultConnections, 1, 32);
        bool changed = false;

        lock (_lk)
        {
            Settings.DefaultConnections = clamped;
            Settings.AdaptiveConnections = adaptiveConnections;

            foreach (var item in _items)
            {
                var rec = item.Record;
                if (rec.Status is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Failed or DownloadStatus.Cancelled)
                {
                    if (rec.Connections != clamped || rec.AdaptiveConnections != adaptiveConnections)
                    {
                        rec.Connections = clamped;
                        rec.AdaptiveConnections = adaptiveConnections;
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    public void UpdateQueue(DownloadQueue updated)
    {
        if (updated == null || string.IsNullOrWhiteSpace(updated.Id)) return;
        bool changed = false;

        lock (_lk)
        {
            var existing = _queues.FirstOrDefault(q => string.Equals(q.Id, updated.Id, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(updated.Name))
                    existing.Name = updated.Name.Trim();
                existing.MaxConcurrent = Math.Clamp(updated.MaxConcurrent, 1, 10);
                existing.ScheduleEnabled = updated.ScheduleEnabled;
                existing.StartHour = Math.Clamp(updated.StartHour, 0, 23);
                existing.StartMinute = Math.Clamp(updated.StartMinute, 0, 59);
                existing.StopEnabled = updated.StopEnabled;
                existing.StopHour = Math.Clamp(updated.StopHour, 0, 23);
                existing.StopMinute = Math.Clamp(updated.StopMinute, 0, 59);
                existing.DaysMask = updated.DaysMask == 0 ? 127 : (updated.DaysMask & 127);
                changed = true;
            }
        }

        if (changed)
        {
            SaveQueuesToDisk();
            QueuesChanged?.Invoke();
            ListChanged?.Invoke();
        }
    }

    public int CountInQueue(string queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return 0;
        lock (_lk)
        {
            return _items.Count(i => string.Equals(i.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int CountUnfinishedInQueue(string queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return 0;
        lock (_lk)
        {
            return _items.Count(i =>
                string.Equals(i.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase) &&
                i.Record.Status is not (DownloadStatus.Completed or DownloadStatus.Cancelled));
        }
    }

    public bool DeleteQueue(string queueId, bool permanentlyDeleteDownloads = false)
    {
        if (string.Equals(queueId, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase))
            return false;

        List<ManagedDownload> itemsToDelete = new();
        bool removed = false;

        lock (_lk)
        {
            var q = _queues.FirstOrDefault(x => string.Equals(x.Id, queueId, StringComparison.OrdinalIgnoreCase));
            if (q != null)
            {
                q.IsRunning = false;
                _queues.Remove(q);

                if (permanentlyDeleteDownloads)
                {
                    for (int i = _items.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(_items[i].Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase))
                        {
                            itemsToDelete.Add(_items[i]);
                            _byId.Remove(_items[i].Record.Id);
                            _items.RemoveAt(i);
                        }
                    }
                }
                else
                {
                    foreach (var item in _items)
                    {
                        if (string.Equals(item.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase))
                            item.Record.QueueId = DownloadQueue.MainQueueId;
                    }
                }

                removed = true;
            }
        }

        foreach (var item in itemsToDelete)
        {
            if (item.YtDlp != null)
                item.YtDlp.Cancel();

            try { item.ProbeCts?.Cancel(); } catch { }

            if (item.Engine != null)
            {
                item.Engine.Stop();
                var deadline = DateTime.UtcNow.AddSeconds(1.5);
                while (item.Engine.Active > 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(30);
                item.Engine.DeletePartFile();
            }
            else
            {
                DeleteFileQuietly(item.Record.PartFilePath);
            }

            if (!string.IsNullOrWhiteSpace(item.Record.FinalPath))
                DeleteFileQuietly(item.Record.FinalPath);
        }

        if (removed)
        {
            SaveQueuesToDisk();
            SaveToDisk();
            QueuesChanged?.Invoke();
            ListChanged?.Invoke();
        }
        return removed;
    }

    public void AssignToQueue(string downloadId, string queueId)
    {
        var item = GetById(downloadId);
        if (item == null) return;

        lock (_lk)
        {
            if (string.IsNullOrWhiteSpace(queueId))
                item.Record.QueueId = string.Empty;
            else if (_queues.Any(q => string.Equals(q.Id, queueId, StringComparison.OrdinalIgnoreCase)))
                item.Record.QueueId = queueId;
        }

        SaveToDisk();
        ListChanged?.Invoke();
    }

    public bool IsQueueRunning(string? queueId = null)
    {
        lock (_lk)
        {
            if (!string.IsNullOrWhiteSpace(queueId))
            {
                var q = _queues.FirstOrDefault(x => string.Equals(x.Id, queueId, StringComparison.OrdinalIgnoreCase));
                return q?.IsRunning == true;
            }
            return _queues.Any(q => q.IsRunning);
        }
    }

    public void StartQueue(string? queueId = null)
    {
        List<string> targetQueues = new();
        lock (_lk)
        {
            if (!string.IsNullOrWhiteSpace(queueId))
            {
                var q = _queues.FirstOrDefault(x => string.Equals(x.Id, queueId, StringComparison.OrdinalIgnoreCase));
                if (q != null)
                {
                    q.IsRunning = true;
                    targetQueues.Add(q.Id);
                }
            }
            else
            {
                foreach (var q in _queues)
                {
                    bool hasPending = _items.Any(i =>
                        string.Equals(i.Record.QueueId, q.Id, StringComparison.OrdinalIgnoreCase) &&
                        (i.Record.Status == DownloadStatus.Queued ||
                         (i.Record.Status == DownloadStatus.Paused && !i.Record.UserPaused)));
                    if (hasPending)
                    {
                        q.IsRunning = true;
                        targetQueues.Add(q.Id);
                    }
                }
            }
        }

        foreach (string qid in targetQueues)
            StartNextInQueue(qid);

        if (string.IsNullOrWhiteSpace(queueId))
            StartUnqueuedIfCapacity();

        ListChanged?.Invoke();
    }

    public void StopQueue(string? queueId = null)
    {
        List<string> toPause = new();
        lock (_lk)
        {
            if (!string.IsNullOrWhiteSpace(queueId))
            {
                var q = _queues.FirstOrDefault(x => string.Equals(x.Id, queueId, StringComparison.OrdinalIgnoreCase));
                if (q != null) q.IsRunning = false;

                foreach (var item in _items)
                {
                    if (string.Equals(item.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase) &&
                        item.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
                    {
                        toPause.Add(item.Record.Id);
                    }
                }
            }
            else
            {
                var stoppedQueueIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var q in _queues)
                {
                    if (q.IsRunning)
                    {
                        q.IsRunning = false;
                        stoppedQueueIds.Add(q.Id);
                    }
                }

                foreach (var item in _items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Record.QueueId) &&
                        stoppedQueueIds.Contains(item.Record.QueueId) &&
                        item.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
                    {
                        toPause.Add(item.Record.Id);
                    }
                }
            }
        }

        foreach (string id in toPause)
            PauseInternal(id, userInitiated: false);

        ListChanged?.Invoke();
    }

    private void StartNextInQueue(string queueId)
    {
        List<string> toStart = new();
        lock (_lk)
        {
            var q = _queues.FirstOrDefault(x => string.Equals(x.Id, queueId, StringComparison.OrdinalIgnoreCase));
            if (q == null || !q.IsRunning) return;

            int activeInQueue = _items.Count(i =>
                string.Equals(i.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase) &&
                i.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging);

            int slots = Math.Max(0, q.MaxConcurrent - activeInQueue);
            if (slots <= 0) return;

            var candidates = _items
                .Where(i => string.Equals(i.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase) &&
                            (i.Record.Status == DownloadStatus.Queued ||
                             (i.Record.Status == DownloadStatus.Paused && !i.Record.UserPaused)))
                .Reverse()
                .Take(slots)
                .ToList();

            foreach (var c in candidates)
                toStart.Add(c.Record.Id);

            if (toStart.Count == 0 && activeInQueue == 0 && q.IsRunning)
            {
                q.IsRunning = false;
            }
        }

        foreach (string id in toStart)
            StartOrResume(id);
    }

    private void StartUnqueuedIfCapacity()
    {
        List<string> toStart = new();
        lock (_lk)
        {
            int activeCount = _items.Count(i =>
                i.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging);
            int slots = Math.Max(0, Settings.MaxConcurrentDownloads - activeCount);
            if (slots <= 0) return;

            foreach (var item in _items.Where(i =>
                string.IsNullOrWhiteSpace(i.Record.QueueId) &&
                i.Record.Status == DownloadStatus.Queued).Reverse())
            {
                toStart.Add(item.Record.Id);
                if (toStart.Count >= slots) break;
            }
        }

        foreach (string id in toStart)
            StartOrResume(id);
    }

    private void AdvanceRunningQueues(string? preferredQueueId)
    {
        if (!string.IsNullOrWhiteSpace(preferredQueueId))
            StartNextInQueue(preferredQueueId);

        List<string> runningIds;
        lock (_lk)
        {
            runningIds = _queues.Where(q => q.IsRunning).Select(q => q.Id).ToList();
        }
        foreach (string qid in runningIds)
        {
            if (!string.Equals(qid, preferredQueueId, StringComparison.OrdinalIgnoreCase))
                StartNextInQueue(qid);
        }
    }

    private void CheckSchedules()
    {
        DateTime now = DateTime.Now;
        int dayBit = 1 << (int)now.DayOfWeek;
        string todayKey = now.ToString("yyyy-MM-dd");

        List<string> toStart = new();
        List<string> toStop = new();
        bool dirty = false;

        lock (_lk)
        {
            foreach (var q in _queues)
            {
                if ((q.DaysMask & dayBit) == 0) continue;

                if (q.ScheduleEnabled &&
                    now.Hour == q.StartHour &&
                    now.Minute == q.StartMinute &&
                    !string.Equals(q.LastStartTriggerDate, todayKey, StringComparison.Ordinal))
                {
                    q.LastStartTriggerDate = todayKey;
                    q.IsRunning = true;
                    toStart.Add(q.Id);
                    dirty = true;
                }

                if (q.StopEnabled &&
                    now.Hour == q.StopHour &&
                    now.Minute == q.StopMinute &&
                    !string.Equals(q.LastStopTriggerDate, todayKey, StringComparison.Ordinal))
                {
                    q.LastStopTriggerDate = todayKey;
                    toStop.Add(q.Id);
                    dirty = true;
                }
            }
        }

        if (dirty) SaveQueuesToDisk();

        foreach (string qid in toStart) StartQueue(qid);
        foreach (string qid in toStop) StopQueue(qid);
    }

    // ---------- Download Operations ----------

    public List<ManagedDownload> GetSnapshot()
    {
        lock (_lk) return new List<ManagedDownload>(_items);
    }

    public ManagedDownload? GetById(string id)
    {
        lock (_lk) return _byId.TryGetValue(id, out var m) ? m : null;
    }

    public void SetGlobalSpeedLimit(bool enabled, int kbps)
    {
        Settings.SpeedLimitEnabled = enabled;
        Settings.SpeedLimitKBps = Math.Clamp(kbps, 10, 1_000_000);
        SpeedLimiter.Global.SetLimitKBps(Settings.SpeedLimitEnabled ? Settings.SpeedLimitKBps : 0);
        AppSettings.Save(Settings);
        ListChanged?.Invoke();
    }

    public int GetEffectiveSpeedLimitKBps(DownloadRecord rec)
    {
        int globalCap = Settings.SpeedLimitEnabled ? Settings.SpeedLimitKBps : 0;
        int localCap = rec.SpeedLimitKBps > 0 ? rec.SpeedLimitKBps : 0;
        if (globalCap > 0 && localCap > 0) return Math.Min(globalCap, localCap);
        return globalCap > 0 ? globalCap : localCap;
    }

    public static bool IsSupportedDownloadScheme(string? scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
        FtpDownloadEngine.IsFtpScheme(scheme);

    public static bool IsSupportedDownloadUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
        IsSupportedDownloadScheme(uri.Scheme);

    public void SetDownloadSpeedLimit(string id, int kbps)
    {
        var item = GetById(id);
        if (item == null) return;

        int clamped = kbps <= 0 ? 0 : Math.Clamp(kbps, 10, 1_000_000);
        item.Record.SpeedLimitKBps = clamped;
        item.Engine?.SetSpeedLimitKBps(clamped);
        item.FtpEngine?.SetSpeedLimitKBps(clamped);
        SaveToDisk();
        ListChanged?.Invoke();
    }

    public void UpdateProperties(
        string id,
        string? newUrl,
        string? newReferer,
        string? newCategory,
        string? newQueueId,
        string? newDescription,
        int newSpeedLimitKBps)
    {
        var item = GetById(id);
        if (item == null) return;

        var rec = item.Record;
        bool isActive = rec.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging;

        if (!isActive && !string.IsNullOrWhiteSpace(newUrl) &&
            !string.Equals(rec.Url, newUrl.Trim(), StringComparison.Ordinal))
        {
            if (item.Engine != null)
            {
                var exported = item.Engine.ExportBlocks();
                long doneBytes = item.Engine.Done;
                lock (_lk)
                {
                    rec.Blocks = exported;
                    rec.DownloadedBytes = doneBytes;
                    item.Engine = null;
                }
            }
            rec.Url = newUrl.Trim();
            rec.UseYtDlp = YtDlpDetector.IsStreamingUrl(rec.Url);
        }

        rec.Headers ??= new DownloadHeaders();
        rec.Headers.Referer = string.IsNullOrWhiteSpace(newReferer) ? null : newReferer.Trim();
        if (!string.IsNullOrWhiteSpace(newReferer))
            rec.PageUrl = newReferer.Trim();

        if (!string.IsNullOrWhiteSpace(newCategory))
            rec.Category = newCategory.Trim();

        if (!string.IsNullOrWhiteSpace(newQueueId))
            AssignToQueue(id, newQueueId);

        rec.Description = newDescription?.Trim() ?? string.Empty;

        int clampedSpeed = newSpeedLimitKBps <= 0 ? 0 : Math.Clamp(newSpeedLimitKBps, 10, 1_000_000);
        rec.SpeedLimitKBps = clampedSpeed;
        item.Engine?.SetSpeedLimitKBps(clampedSpeed);

        SaveToDisk();
        ListChanged?.Invoke();
    }

    private static bool AreSizesSimilar(long sizeA, long sizeB)
    {
        if (sizeA <= 0 || sizeB <= 0) return true;
        long diff = Math.Abs(sizeA - sizeB);
        long tolerance = Math.Max(128L * 1024, (long)(Math.Max(sizeA, sizeB) * 0.04));
        return diff <= tolerance;
    }

    /// <summary>
    /// Resolves a unique Windows-style numbered filename (e.g. abc(1).zip, abc(2).zip) against BOTH
    /// files already on disk in <paramref name="saveDir"/> and live/existing entries in RiftDM's list,
    /// so duplicate downloads show the exact numbered filename immediately in the UI and in storage.
    /// </summary>
    public string ResolveUniqueFileName(string saveDir, string fileName, string? excludeId = null)
    {
        string safe = FastEngine.SanitizeFileName(fileName);
        if (string.IsNullOrWhiteSpace(safe)) return safe;

        string dir = string.IsNullOrWhiteSpace(saveDir) ? Settings.DefaultSaveDir : saveDir.Trim();
        var takenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_lk)
        {
            foreach (var item in _items)
            {
                var r = item.Record;
                if (!string.IsNullOrEmpty(excludeId) && string.Equals(r.Id, excludeId, StringComparison.Ordinal))
                    continue;
                if (r.Status == DownloadStatus.Cancelled)
                    continue;
                if (r.Status == DownloadStatus.Completed &&
                    (string.IsNullOrWhiteSpace(r.FinalPath) || !File.Exists(r.FinalPath)))
                {
                    continue;
                }
                if (r.Status == DownloadStatus.Failed &&
                    (r.DownloadedBytes <= 0 || string.IsNullOrWhiteSpace(r.PartFilePath) || !File.Exists(r.PartFilePath)))
                {
                    continue;
                }

                string itemDir = !string.IsNullOrWhiteSpace(r.FinalPath)
                    ? (Path.GetDirectoryName(r.FinalPath) ?? r.SaveDir)
                    : r.SaveDir;
                if (!AppSettings.PathsEqual(itemDir, dir))
                    continue;

                if (!string.IsNullOrWhiteSpace(r.FinalPath))
                {
                    string fn = Path.GetFileName(r.FinalPath);
                    if (!string.IsNullOrWhiteSpace(fn)) takenNames.Add(fn);
                }
                if (!string.IsNullOrWhiteSpace(r.ResolvedFileName))
                {
                    takenNames.Add(r.ResolvedFileName);
                }
            }
        }

        bool IsTaken(string candidate)
        {
            if (takenNames.Contains(candidate)) return true;
            try { return File.Exists(Path.Combine(dir, candidate)); }
            catch { return false; }
        }

        if (!IsTaken(safe))
            return safe;

        string baseName = Path.GetFileNameWithoutExtension(safe);
        string ext = Path.GetExtension(safe);
        int n = 1;
        string numbered;
        do
        {
            numbered = $"{baseName}({n}){ext}";
            n++;
        } while (IsTaken(numbered));

        return numbered;
    }

    public DuplicateCheckResult FindDuplicate(
        string url,
        string saveDir,
        string? fileName,
        long expectedSizeBytes = -1,
        string? quality = null)
    {
        string normUrl = url?.Trim() ?? string.Empty;
        string normDir = string.IsNullOrWhiteSpace(saveDir) ? Settings.DefaultSaveDir : saveDir.Trim();
        string normQual = quality?.Trim() ?? string.Empty;
        string? safeFileName = !string.IsNullOrWhiteSpace(fileName)
            ? FastEngine.SanitizeFileName(fileName)
            : null;

        // Resolve the actual RiftDM category folder when saveDir points at the default root Downloads folder
        // so we never falsely match an unrelated browser file sitting in the root Downloads directory.
        if (!string.IsNullOrWhiteSpace(safeFileName) &&
            AppSettings.PathsEqual(normDir, Settings.DefaultSaveDir))
        {
            string cat = FastEngine.DetectCategory(safeFileName);
            normDir = AppSettings.GetCategoryDirectory(Settings.DefaultSaveDir, cat);
        }

        string? targetPath = !string.IsNullOrWhiteSpace(safeFileName)
            ? Path.Combine(normDir, safeFileName)
            : null;

        ManagedDownload? matched = null;
        lock (_lk)
        {
            foreach (var item in _items)
            {
                var r = item.Record;

                // Never treat Cancelled entries as duplicates
                if (r.Status == DownloadStatus.Cancelled)
                    continue;

                // If a previously Completed file was moved or deleted from disk, it is no longer a duplicate
                if (r.Status == DownloadStatus.Completed &&
                    (string.IsNullOrWhiteSpace(r.FinalPath) || !File.Exists(r.FinalPath)))
                {
                    continue;
                }

                // If a Failed entry has no partial file on disk, it is not a live duplicate
                if (r.Status == DownloadStatus.Failed &&
                    (r.DownloadedBytes <= 0 || string.IsNullOrWhiteSpace(r.PartFilePath) || !File.Exists(r.PartFilePath)))
                {
                    continue;
                }

                bool urlMatch = !string.IsNullOrEmpty(normUrl) &&
                    string.Equals(r.Url, normUrl, StringComparison.OrdinalIgnoreCase);

                bool pathMatch = false;
                if (!string.IsNullOrWhiteSpace(targetPath))
                {
                    string existingPath = !string.IsNullOrWhiteSpace(r.FinalPath)
                        ? r.FinalPath
                        : (!string.IsNullOrWhiteSpace(r.ResolvedFileName) ? Path.Combine(r.SaveDir, r.ResolvedFileName) : string.Empty);

                    pathMatch = !string.IsNullOrWhiteSpace(existingPath) &&
                        string.Equals(existingPath, targetPath, StringComparison.OrdinalIgnoreCase);
                }

                if (!urlMatch && !pathMatch)
                    continue;

                // Different selected video qualities (e.g., 144p vs 360p) of the same video are NOT duplicates
                if (r.UseYtDlp && !string.IsNullOrWhiteSpace(normQual) && !string.IsNullOrWhiteSpace(r.YtDlpQuality) &&
                    !string.Equals(r.YtDlpQuality, normQual, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Compare download sizes when both are known; different sizes with same filename are NOT duplicates
                long existingSize = r.TotalBytes > 0 ? r.TotalBytes : r.DownloadedBytes;
                if (expectedSizeBytes > 0 && existingSize > 0 && !AreSizesSimilar(existingSize, expectedSizeBytes))
                {
                    continue;
                }

                matched = item;
                break;
            }
        }

        string? diskPath = null;
        if (matched != null && !string.IsNullOrWhiteSpace(matched.Record.FinalPath) && File.Exists(matched.Record.FinalPath))
        {
            diskPath = matched.Record.FinalPath;
        }
        else if (matched == null && !string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
        {
            // Only flag an existing non-empty file at the exact destination path (ignore 0-byte browser/temp stubs)
            long diskLen = new FileInfo(targetPath).Length;
            if (diskLen > 0 && (expectedSizeBytes <= 0 || AreSizesSimilar(diskLen, expectedSizeBytes)))
            {
                diskPath = targetPath;
            }
        }

        return new DuplicateCheckResult(matched, diskPath);
    }

    public void Redownload(string id)
    {
        var item = GetById(id);
        if (item == null) return;

        FastEngine? oldEngine;
        FtpDownloadEngine? oldFtp;
        YtDlpRunner? oldYtDlp;
        string oldPartPath;

        lock (_lk)
        {
            oldEngine = item.Engine;
            oldFtp = item.FtpEngine;
            oldYtDlp = item.YtDlp;
            oldPartPath = item.Record.PartFilePath;
            item.Engine = null;
            item.FtpEngine = null;
            item.YtDlp = null;
            item.Record.Status = DownloadStatus.Probing;
            item.Record.Error = null;
            item.Record.UserPaused = false;
            item.LiveStatusOverride = "Restarting...";
        }

        ListChanged?.Invoke();

        _ = Task.Run(async () =>
        {
            oldYtDlp?.Cancel();
            oldFtp?.Stop();
            try { item.ProbeCts?.Cancel(); } catch { }

            if (oldEngine != null)
            {
                oldEngine.Stop();
                var deadline = DateTime.UtcNow.AddSeconds(2.0);
                while (oldEngine.Active > 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(30).ConfigureAwait(false);
                oldEngine.DeletePartFile();
            }
            else
            {
                DeleteFileQuietly(oldPartPath);
            }

            lock (_lk)
            {
                var rec = item.Record;
                rec.DownloadedBytes = 0;
                rec.Blocks.Clear();
                rec.Error = null;
                rec.CompletedUtc = null;
                rec.ETag = null;
                rec.LastModified = null;
                rec.NeedsRefreshVerification = false;
                rec.OverwriteExisting = true;
                rec.Status = DownloadStatus.Queued;
                item.ActiveSeconds = 0;
                item.SpeedBytesPerSec = 0;
                item.YtDlpPercent = 0;
                item.YtDlpEtaSeconds = -1;
                item.LastCheckpointedBytes = 0;
                item.LiveStatusOverride = null;
            }

            SaveToDisk();
            ListChanged?.Invoke();
            StartOrResume(id);
        });
    }

    /// <summary>
    /// Validates and normalizes a save directory path (including IPC-supplied SaveDir values):
    /// requires a fully qualified local filesystem path, rejects relative paths, UNC network shares (\\host\share),
    /// and Win32 device paths (\\?\ or \\.\), and falls back to fallbackDir on any invalid input.
    /// </summary>
    public static string NormalizeSafeLocalDirectory(string? candidateDir, string fallbackDir)
    {
        string safeFallback = string.IsNullOrWhiteSpace(fallbackDir)
            ? AppSettings.DefaultDownloadsFolder
            : fallbackDir.Trim();

        if (string.IsNullOrWhiteSpace(candidateDir))
            return safeFallback;

        string trimmed = candidateDir.Trim();
        if (trimmed.IndexOf('\0') >= 0)
            return safeFallback;

        // Reject UNC shares (\\server\share), Win32 device namespaces (\\?\, \\.\), and forward-slash UNC
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return safeFallback;
        }

        if (!Path.IsPathFullyQualified(trimmed))
            return safeFallback;

        if (OperatingSystem.IsWindows())
        {
            if (trimmed.Length < 3 ||
                !char.IsLetter(trimmed[0]) ||
                trimmed[1] != ':' ||
                (trimmed[2] != '\\' && trimmed[2] != '/'))
            {
                return safeFallback;
            }
        }

        try
        {
            string full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return safeFallback;

            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return full;
        }
        catch
        {
            return safeFallback;
        }
    }

    public ManagedDownload AddDownload(
        string url,
        string saveDir,
        string customFileName,
        int connections,
        DownloadHeaders? headers,
        bool startImmediately,
        bool? adaptiveOverride = null,
        string? queueId = null,
        string? pageUrl = null,
        FileProbeInfo? prefetchedProbe = null,
        string? prefetchedStreamTitle = null,
        bool overwriteExisting = false,
        bool? useYtDlpOverride = null,
        string? ytDlpQuality = null,
        string? handoffId = null)
    {
        string trimmedUrl = url?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var parsedUri) ||
            !IsSupportedDownloadScheme(parsedUri.Scheme))
        {
            throw new ArgumentException("Only valid http://, https://, ftp://, and ftps:// URLs are supported.", nameof(url));
        }

        saveDir = NormalizeSafeLocalDirectory(saveDir, Settings.DefaultSaveDir);

        // Streaming video detection runs automatically in the backend (or explicitly requested by browser extension)
        bool isFtp = FtpDownloadEngine.IsFtpScheme(parsedUri.Scheme);
        bool useYtDlp = !isFtp && (useYtDlpOverride ?? YtDlpDetector.IsStreamingUrl(url));
        string quality = string.IsNullOrWhiteSpace(ytDlpQuality) ? "best" : ytDlpQuality.Trim();
        string resolvedQueue = string.IsNullOrWhiteSpace(queueId) ? DownloadQueue.MainQueueId : queueId.Trim();
        string resolvedPage = !string.IsNullOrWhiteSpace(pageUrl)
            ? pageUrl.Trim()
            : (headers?.Referer?.Trim() ?? string.Empty);

        string resolvedName = string.Empty;
        long totalBytes = -1;
        bool rangesSupported = useYtDlp;

        string? prefetchedEtag = null;
        DateTimeOffset? prefetchedLastMod = null;
        if (!useYtDlp && prefetchedProbe.HasValue)
        {
            resolvedName = FastEngine.ApplyCustomFileName(customFileName, prefetchedProbe.Value.Name);
            totalBytes = prefetchedProbe.Value.Total;
            rangesSupported = prefetchedProbe.Value.Ranges;
            prefetchedEtag = prefetchedProbe.Value.ETag;
            prefetchedLastMod = prefetchedProbe.Value.LastModified;
        }
        else if (useYtDlp)
        {
            if (!string.IsNullOrWhiteSpace(prefetchedStreamTitle))
            {
                resolvedName = FastEngine.ApplyCustomFileName(customFileName, prefetchedStreamTitle);
            }
            else if (!string.IsNullOrWhiteSpace(customFileName))
            {
                string safe = FastEngine.SanitizeFileName(customFileName);
                string defaultExt = string.Equals(quality, "audio", StringComparison.OrdinalIgnoreCase) ? ".m4a" : ".mp4";
                resolvedName = string.IsNullOrEmpty(Path.GetExtension(safe)) ? safe + defaultExt : safe;
            }
        }

        string nameForCategory = !string.IsNullOrWhiteSpace(resolvedName) ? resolvedName : customFileName;
        string category = useYtDlp
            ? (string.Equals(quality, "audio", StringComparison.OrdinalIgnoreCase) ? "Music" : "Video")
            : FastEngine.DetectCategory(nameForCategory);

        string effectiveSaveDir = saveDir.Trim();
        bool hasKnownNameForSort = useYtDlp || !string.IsNullOrWhiteSpace(nameForCategory);
        if (hasKnownNameForSort && AppSettings.PathsEqual(effectiveSaveDir, Settings.DefaultSaveDir))
        {
            effectiveSaveDir = AppSettings.GetCategoryDirectory(Settings.DefaultSaveDir, category);
            try { Directory.CreateDirectory(effectiveSaveDir); } catch { }
        }

        string effectiveCustomName = customFileName?.Trim() ?? string.Empty;
        if (!overwriteExisting)
        {
            if (!string.IsNullOrWhiteSpace(resolvedName))
            {
                string uniqueName = ResolveUniqueFileName(effectiveSaveDir, resolvedName);
                if (!string.Equals(uniqueName, resolvedName, StringComparison.Ordinal))
                {
                    resolvedName = uniqueName;
                    if (useYtDlp)
                        effectiveCustomName = uniqueName;
                }
            }
            else if (!string.IsNullOrWhiteSpace(effectiveCustomName))
            {
                string uniqueCustom = ResolveUniqueFileName(effectiveSaveDir, effectiveCustomName);
                if (!string.Equals(uniqueCustom, effectiveCustomName, StringComparison.Ordinal))
                {
                    effectiveCustomName = uniqueCustom;
                }
            }
        }

        string id = Guid.NewGuid().ToString("N")[..12];
        var record = new DownloadRecord
        {
            Id = id,
            Url = trimmedUrl,
            PageUrl = resolvedPage,
            SaveDir = effectiveSaveDir,
            CustomFileName = effectiveCustomName,
            ResolvedFileName = resolvedName,
            TotalBytes = totalBytes,
            Connections = Math.Clamp(connections, 1, 32),
            AdaptiveConnections = adaptiveOverride ?? Settings.AdaptiveConnections,
            OverwriteExisting = overwriteExisting,
            QueueId = resolvedQueue,
            UseYtDlp = useYtDlp,
            YtDlpQuality = quality,
            RangesSupported = rangesSupported,
            ETag = prefetchedEtag,
            LastModified = prefetchedLastMod,
            Category = category,
            Status = DownloadStatus.Queued,
            AddedUtc = DateTime.UtcNow,
            Headers = headers?.Clone() ?? new DownloadHeaders()
        };

        var managed = new ManagedDownload(record);
        lock (_lk)
        {
            _items.Insert(0, managed);
            _byId[id] = managed;
        }

        if (BrowserHandoffTracker.IsValidId(handoffId))
        {
            TrackHandoff(id, handoffId!);
        }

        SaveToDisk();
        ListChanged?.Invoke();

        if (startImmediately)
        {
            StartOrResume(id);
        }
        else if (string.IsNullOrWhiteSpace(resolvedName))
        {
            // Resolve real filename & size in the background for Download Later items
            _ = Task.Run(() => ProbeQueuedMetadataAsync(managed));
        }

        return managed;
    }

    private async Task ProbeQueuedMetadataAsync(ManagedDownload item)
    {
        var rec = item.Record;
        if (rec.Status != DownloadStatus.Queued) return;

        try
        {
            if (rec.UseYtDlp)
            {
                string? title = await YtDlpDetector.TryProbeTitleAsync(rec.Url, rec.Headers, CancellationToken.None).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(rec.ResolvedFileName))
                {
                    rec.ResolvedFileName = FastEngine.ApplyCustomFileName(rec.CustomFileName, title);
                    rec.Category = FastEngine.DetectCategory(rec.ResolvedFileName);
                    SaveToDisk();
                    ListChanged?.Invoke();
                }
            }
            else
            {
                var info = await FastEngine.ProbeAsync(rec.Url, rec.Headers, CancellationToken.None).ConfigureAwait(false);
                if (rec.Status == DownloadStatus.Queued && string.IsNullOrWhiteSpace(rec.ResolvedFileName))
                {
                    rec.ResolvedFileName = FastEngine.ApplyCustomFileName(rec.CustomFileName, info.Name);
                    rec.TotalBytes = info.Total;
                    rec.RangesSupported = info.Ranges;
                    rec.ETag = info.ETag;
                    rec.LastModified = info.LastModified;
                    rec.Category = FastEngine.DetectCategory(rec.ResolvedFileName);
                    SaveToDisk();
                    ListChanged?.Invoke();
                }
            }
        }
        catch { }
    }

    public bool UpdateDownloadAddress(
        string id,
        string newUrl,
        string? newReferer,
        string? newCookie,
        string? newPageUrl = null,
        string? newUserAgent = null,
        Dictionary<string, string>? newCustomHeaders = null)
    {
        var item = GetById(id);
        if (item == null || string.IsNullOrWhiteSpace(newUrl)) return false;

        if (item.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging)
            return false;

        if (item.Engine != null)
        {
            var exported = item.Engine.ExportBlocks();
            long doneBytes = item.Engine.Done;
            lock (_lk)
            {
                item.Record.Blocks = exported;
                item.Record.DownloadedBytes = doneBytes;
                item.Engine = null;
            }
        }

        string prevUrl = item.Record.Url;
        item.Record.Url = newUrl.Trim();
        item.Record.Error = null;
        if (!item.Record.UseYtDlp &&
            item.Record.Blocks.Count > 0 &&
            item.Record.DownloadedBytes > 0 &&
            !string.Equals(prevUrl, item.Record.Url, StringComparison.Ordinal))
        {
            item.Record.NeedsRefreshVerification = true;
        }
        item.Record.Headers ??= new DownloadHeaders();

        if (!string.IsNullOrWhiteSpace(newReferer))
            item.Record.Headers.Referer = newReferer.Trim();
        if (!string.IsNullOrWhiteSpace(newCookie))
            item.Record.Headers.Cookie = newCookie.Trim();
        if (!string.IsNullOrWhiteSpace(newUserAgent))
            item.Record.Headers.UserAgent = newUserAgent.Trim();
        if (newCustomHeaders != null && newCustomHeaders.Count > 0)
            item.Record.Headers.CustomHeaders = new Dictionary<string, string>(newCustomHeaders, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(newPageUrl))
            item.Record.PageUrl = newPageUrl.Trim();

        if (item.Record.Status == DownloadStatus.Failed)
            item.Record.Status = DownloadStatus.Paused;

        SaveToDisk();
        ListChanged?.Invoke();
        return true;
    }

    public void StartOrResume(string id)
    {
        ManagedDownload? item;
        bool resumePausedEngine = false;
        bool startYtDlp = false;
        bool startFtp = false;

        lock (_lk)
        {
            if (!_byId.TryGetValue(id, out item)) return;

            var st = item.Record.Status;
            if (st is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Pausing or DownloadStatus.Merging or DownloadStatus.Completed)
                return;

            item.Record.Error = null;

            if (FtpDownloadEngine.IsFtpUrl(item.Record.Url))
            {
                item.Record.Status = DownloadStatus.Probing;
                item.LiveStatusOverride = "Connecting to FTP...";
                item.SpeedBytesPerSec = 0;
                startFtp = true;
            }
            else if (item.Record.UseYtDlp)
            {
                item.Record.Status = DownloadStatus.Probing;
                item.LiveStatusOverride = "Preparing stream...";
                item.SpeedBytesPerSec = 0;
                item.YtDlpEtaSeconds = -1;
                startYtDlp = true;
            }
            else if (item.Engine != null && item.Engine.State == EngineState.Paused && !item.Record.NeedsRefreshVerification)
            {
                item.Record.Status = DownloadStatus.Downloading;
                item.ResetSpeedSamples(DateTime.UtcNow, item.Engine.Done);
                item.ResumeUtc = DateTime.UtcNow;
                item.IsTiming = true;
                resumePausedEngine = true;
            }
            else
            {
                item.Record.Status = DownloadStatus.Probing;
                item.LiveStatusOverride = null;
                item.SpeedBytesPerSec = 0;
            }
        }

        if (resumePausedEngine)
        {
            int targetConn;
            bool targetAdaptive;
            lock (_lk)
            {
                targetConn = Math.Clamp(Settings.DefaultConnections, 1, 32);
                targetAdaptive = Settings.AdaptiveConnections;
                item.Record.Connections = targetConn;
                item.Record.AdaptiveConnections = targetAdaptive;
            }

            item.Engine!.Resume(targetConn, targetAdaptive);

            lock (_lk)
            {
                item.Record.Blocks = item.Engine.ExportBlocks();
            }

            MemoryTrimHelper.CancelDeferredIdleTrim();
            EnsureMetricsTimerRunning();
            SaveToDisk();
            ListChanged?.Invoke();
            return;
        }

        MemoryTrimHelper.CancelDeferredIdleTrim();
        EnsureMetricsTimerRunning();
        ListChanged?.Invoke();
        if (startFtp)
            _ = Task.Run(() => StartOrResumeFtpAsync(item));
        else if (startYtDlp)
            _ = Task.Run(() => StartYtDlpAsync(item));
        else
            _ = Task.Run(() => StartOrResumeDirectAsync(item));
    }

    private async Task StartYtDlpAsync(ManagedDownload item)
    {
        var rec = item.Record;
        rec.Error = null;
        rec.Status = DownloadStatus.Probing;
        item.LiveStatusOverride = "Preparing yt-dlp...";
        item.SpeedBytesPerSec = 0;
        item.YtDlpEtaSeconds = -1;
        ListChanged?.Invoke();

        try
        {
            if (AppSettings.PathsEqual(rec.SaveDir, Settings.DefaultSaveDir))
            {
                string streamCat = string.Equals(rec.YtDlpQuality, "audio", StringComparison.OrdinalIgnoreCase) ? "Music" : "Video";
                rec.Category = streamCat;
                rec.SaveDir = AppSettings.GetCategoryDirectory(Settings.DefaultSaveDir, streamCat);
            }
            string preferredYtName = !string.IsNullOrWhiteSpace(rec.ResolvedFileName) ? rec.ResolvedFileName : rec.CustomFileName;
            var runner = new YtDlpRunner(rec.Url, rec.SaveDir, preferredYtName, rec.YtDlpQuality, rec.Headers, GetEffectiveSpeedLimitKBps(rec), rec.OverwriteExisting, rec.Id);
            item.YtDlp = runner;

            runner.OwnershipConfirmed += () =>
            {
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusConfirmed);
            };

            runner.StatusMessage += msg =>
            {
                item.LiveStatusOverride = msg;
                ListChanged?.Invoke();
            };

            runner.TitleResolved += title =>
            {
                string resolvedTitle = !rec.OverwriteExisting
                    ? ResolveUniqueFileName(rec.SaveDir, title, excludeId: rec.Id)
                    : title;
                rec.ResolvedFileName = resolvedTitle;
                rec.Category = FastEngine.DetectCategory(resolvedTitle);
                rec.Status = DownloadStatus.Downloading;
                item.LiveStatusOverride = null;
                SaveToDisk();
                ListChanged?.Invoke();
            };

            item.ResumeUtc = DateTime.UtcNow;
            item.IsTiming = true;

            DownloadStatus finalStatus = await runner.RunAsync().ConfigureAwait(false);

            StopTiming(item);
            item.SpeedBytesPerSec = 0;
            item.YtDlpEtaSeconds = -1;
            item.LiveStatusOverride = null;
            item.YtDlp = null;

            if (runner.DownloadedBytes > 0 || finalStatus == DownloadStatus.Completed)
                rec.DownloadedBytes = runner.DownloadedBytes;
            if (runner.TotalBytes > 0) rec.TotalBytes = runner.TotalBytes;

            if (finalStatus == DownloadStatus.Completed)
            {
                if (!string.IsNullOrWhiteSpace(runner.FinalPath))
                {
                    rec.FinalPath = runner.FinalPath;
                    rec.ResolvedFileName = Path.GetFileName(runner.FinalPath);
                    rec.Category = FastEngine.DetectCategory(rec.ResolvedFileName);
                }
                if (rec.TotalBytes <= 0 && rec.DownloadedBytes > 0)
                    rec.TotalBytes = rec.DownloadedBytes;
                rec.CompletedUtc = DateTime.UtcNow;
                lock (_lk)
                {
                    rec.Headers.ScrubSensitiveHeaders();
                    rec.Status = DownloadStatus.Completed;
                }
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusConfirmed);
                SaveToDisk();
                ListChanged?.Invoke();
                DownloadCompleted?.Invoke(item);
                AdvanceRunningQueues(rec.QueueId);
            }
            else if (finalStatus == DownloadStatus.Paused)
            {
                rec.Status = DownloadStatus.Paused;
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusConfirmed);
                SaveToDisk();
            }
            else if (finalStatus == DownloadStatus.Cancelled)
            {
                lock (_lk)
                {
                    rec.DownloadedBytes = 0;
                    item.YtDlpPercent = 0;
                    rec.Headers.ScrubSensitiveHeaders();
                    rec.Status = DownloadStatus.Cancelled;
                }
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusCancelled);
                SaveToDisk();
                AdvanceRunningQueues(rec.QueueId);
            }
            else
            {
                rec.Error = runner.Error ?? "yt-dlp download failed.";
                rec.Status = DownloadStatus.Failed;
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusFailed);
                SaveToDisk();
                AdvanceRunningQueues(rec.QueueId);
            }
        }
        catch (Exception ex)
        {
            StopTiming(item);
            item.SpeedBytesPerSec = 0;
            item.YtDlpEtaSeconds = -1;
            item.LiveStatusOverride = null;
            item.YtDlp = null;
            rec.Error = ex.Message;
            rec.Status = DownloadStatus.Failed;
            ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusFailed);
            SaveToDisk();
            AdvanceRunningQueues(rec.QueueId);
        }

        ListChanged?.Invoke();
    }

    private async Task StartOrResumeDirectAsync(ManagedDownload item)
    {
        var rec = item.Record;
        rec.Error = null;
        item.LiveStatusOverride = null;

        bool hasPersistedPart =
            rec.RangesSupported &&
            rec.TotalBytes > 0 &&
            !string.IsNullOrWhiteSpace(rec.ResolvedFileName) &&
            !string.IsNullOrWhiteSpace(rec.PartFilePath) &&
            rec.Blocks.Count > 0 &&
            File.Exists(rec.PartFilePath);

        try
        {
            if (hasPersistedPart && rec.NeedsRefreshVerification)
            {
                rec.Status = DownloadStatus.Probing;
                item.LiveStatusOverride = "Verifying refreshed link...";
                ListChanged?.Invoke();

                item.ProbeCts?.Dispose();
                item.ProbeCts = new CancellationTokenSource();

                var check = await FastEngine.VerifyRefreshOverlapAsync(
                    rec.Url,
                    rec.Headers,
                    rec.PartFilePath,
                    rec.TotalBytes,
                    rec.ETag,
                    rec.Blocks,
                    item.ProbeCts.Token).ConfigureAwait(false);

                item.LiveStatusOverride = null;
                if (!check.IsValid)
                {
                    throw new IOException(check.ErrorMessage ?? "Refreshed download address does not match existing partial file.");
                }

                rec.NeedsRefreshVerification = false;
                if (check.ProbeInfo.HasValue)
                {
                    if (!string.IsNullOrWhiteSpace(check.ProbeInfo.Value.ETag))
                        rec.ETag = check.ProbeInfo.Value.ETag;
                    if (check.ProbeInfo.Value.LastModified.HasValue)
                        rec.LastModified = check.ProbeInfo.Value.LastModified;
                }
            }

            if (!hasPersistedPart)
            {
                bool alreadyProbed = !string.IsNullOrWhiteSpace(rec.ResolvedFileName) && rec.TotalBytes > 0;
                if (!alreadyProbed)
                {
                    rec.Status = DownloadStatus.Probing;
                    ListChanged?.Invoke();

                    item.ProbeCts?.Dispose();
                    item.ProbeCts = new CancellationTokenSource();

                    var info = await FastEngine.ProbeAsync(rec.Url, rec.Headers, item.ProbeCts.Token).ConfigureAwait(false);

                    // Automatic fallback for all 1,700+ yt-dlp sites: when a pasted URL resolves to an HTML webpage
                    // (not an explicit .html file), probe with yt-dlp and seamlessly hand off if media formats exist.
                    if (info.IsHtmlPage && !YtDlpDetector.IsExplicitHtmlUrl(rec.Url))
                    {
                        item.LiveStatusOverride = "Checking page for streaming media...";
                        ListChanged?.Invoke();
                        var (probedTitle, probedFormats) = await YtDlpDetector.ProbeVideoFormatsAsync(
                            rec.Url, rec.Headers, item.ProbeCts.Token).ConfigureAwait(false);

                        if (probedFormats.Count > 0)
                        {
                            bool audioOnly = probedFormats.All(f => string.Equals(f.Quality, "audio", StringComparison.OrdinalIgnoreCase));
                            lock (_lk)
                            {
                                rec.UseYtDlp = true;
                                if (audioOnly) rec.YtDlpQuality = "audio";
                                if (!string.IsNullOrWhiteSpace(probedTitle) && string.IsNullOrWhiteSpace(rec.ResolvedFileName))
                                    rec.ResolvedFileName = FastEngine.ApplyCustomFileName(rec.CustomFileName, probedTitle + (audioOnly ? ".m4a" : ".mp4"));
                                rec.Category = audioOnly ? "Music" : "Video";
                                if (AppSettings.PathsEqual(rec.SaveDir, Settings.DefaultSaveDir))
                                    rec.SaveDir = AppSettings.GetCategoryDirectory(Settings.DefaultSaveDir, rec.Category);
                            }
                            SaveToDisk();
                            ListChanged?.Invoke();
                            await StartYtDlpAsync(item).ConfigureAwait(false);
                            return;
                        }
                        item.LiveStatusOverride = null;
                    }

                    string finalName = FastEngine.ApplyCustomFileName(rec.CustomFileName, info.Name);
                    rec.Category = FastEngine.DetectCategory(finalName);
                    if (AppSettings.PathsEqual(rec.SaveDir, Settings.DefaultSaveDir))
                    {
                        rec.SaveDir = AppSettings.GetCategoryDirectory(Settings.DefaultSaveDir, rec.Category);
                    }
                    if (!rec.OverwriteExisting)
                    {
                        finalName = ResolveUniqueFileName(rec.SaveDir, finalName, excludeId: rec.Id);
                    }
                    rec.ResolvedFileName = finalName;
                    rec.TotalBytes = info.Total;
                    rec.RangesSupported = info.Ranges;
                    rec.ETag = info.ETag;
                    rec.LastModified = info.LastModified;
                    if (!string.IsNullOrWhiteSpace(info.ResolvedUrl))
                        rec.Url = info.ResolvedUrl;
                    SaveToDisk();
                    ListChanged?.Invoke();
                }

                lock (_lk)
                {
                    rec.DownloadedBytes = 0;
                    rec.Blocks.Clear();
                    rec.NeedsRefreshVerification = false;
                    rec.PartFilePath = Path.Combine(rec.SaveDir, $"{rec.ResolvedFileName}.{rec.Id}.rdpart");
                }
            }

            Directory.CreateDirectory(rec.SaveDir);
            string destPath = Path.Combine(rec.SaveDir, rec.ResolvedFileName);
            rec.Connections = Math.Clamp(Settings.DefaultConnections, 1, 32);
            rec.AdaptiveConnections = Settings.AdaptiveConnections;
            int conn = (!rec.RangesSupported || rec.TotalBytes <= 0) ? 1 : rec.Connections;

            var engine = new FastEngine(
                rec.Url,
                destPath,
                rec.TotalBytes,
                rec.RangesSupported,
                conn,
                rec.AdaptiveConnections,
                rec.Headers,
                existingRunId: rec.Id,
                existingPartPath: rec.PartFilePath,
                overwriteExisting: rec.OverwriteExisting,
                speedLimitKBps: rec.SpeedLimitKBps,
                expectedETag: rec.ETag,
                expectedLastModified: rec.LastModified);

            engine.StateChanged += newState => OnEngineStateChanged(item, engine, newState);
            engine.StatusMessageChanged += msg =>
            {
                if (ReferenceEquals(item.Engine, engine))
                {
                    item.LiveStatusOverride = msg;
                    ListChanged?.Invoke();
                }
            };

            item.Engine = engine;
            item.ResetSpeedSamples(DateTime.UtcNow, rec.DownloadedBytes);
            item.ResumeUtc = DateTime.UtcNow;
            item.IsTiming = true;

            rec.Status = DownloadStatus.Downloading;
            ResolveHandoff(item.Record.Id, BrowserHandoffTracker.StatusConfirmed);
            EnsureMetricsTimerRunning();
            SaveToDisk();
            ListChanged?.Invoke();

            if (hasPersistedPart)
            {
                engine.StartFromPersisted(rec.Blocks, conn);
                lock (_lk)
                {
                    rec.Blocks = engine.ExportBlocks();
                }
                SaveToDisk();
            }
            else
            {
                engine.StartFresh();
            }
        }
        catch (OperationCanceledException)
        {
            if (rec.Status != DownloadStatus.Paused)
                rec.Status = DownloadStatus.Cancelled;
            ResolveHandoff(item.Record.Id, BrowserHandoffTracker.StatusCancelled);
            rec.Error = null;
            SaveToDisk();
            ListChanged?.Invoke();
        }
        catch (Exception ex)
        {
            rec.Status = DownloadStatus.Failed;
            rec.Error = ex.Message;
            ResolveHandoff(item.Record.Id, BrowserHandoffTracker.StatusFailed);
            item.IsTiming = false;
            item.SpeedBytesPerSec = 0;
            SaveToDisk();
            ListChanged?.Invoke();
            AdvanceRunningQueues(rec.QueueId);
        }
    }

    private void OnEngineStateChanged(ManagedDownload item, FastEngine engine, EngineState newState)
    {
        var rec = item.Record;

        switch (newState)
        {
            case EngineState.Downloading:
                rec.Status = DownloadStatus.Downloading;
                break;

            case EngineState.Pausing:
                rec.Status = DownloadStatus.Pausing;
                break;

            case EngineState.Paused:
            {
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                item.LiveStatusOverride = null;
                var pausedBlocks = engine.FlushAndExportBlocks();
                long doneBytes = engine.Done;
                lock (_lk)
                {
                    rec.Blocks = pausedBlocks;
                    rec.DownloadedBytes = doneBytes;
                    rec.Error = engine.Error;
                    rec.Status = DownloadStatus.Paused;
                }
                SaveToDisk();
                break;
            }

            case EngineState.Finalizing:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                item.LiveStatusOverride = null;
                rec.DownloadedBytes = engine.Done;
                rec.Status = DownloadStatus.Merging;
                break;

            case EngineState.Completed:
            {
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                item.LiveStatusOverride = null;
                long doneBytes = engine.Done;
                string finalPath = engine.FinalPath ?? Path.Combine(rec.SaveDir, rec.ResolvedFileName);
                string resolvedName = Path.GetFileName(finalPath);
                string cat = FastEngine.DetectCategory(resolvedName);
                lock (_lk)
                {
                    rec.DownloadedBytes = doneBytes;
                    if (rec.TotalBytes <= 0) rec.TotalBytes = doneBytes;
                    rec.FinalPath = finalPath;
                    rec.ResolvedFileName = resolvedName;
                    rec.Category = cat;
                    rec.CompletedUtc = DateTime.UtcNow;
                    rec.Headers.ScrubSensitiveHeaders();
                    rec.Blocks.Clear();
                    rec.Status = DownloadStatus.Completed;
                    item.Engine = null;
                }
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusConfirmed);
                SaveToDisk();
                ListChanged?.Invoke();
                DownloadCompleted?.Invoke(item);
                AdvanceRunningQueues(rec.QueueId);
                break;
            }

            case EngineState.Cancelled:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                item.LiveStatusOverride = null;
                lock (_lk)
                {
                    rec.DownloadedBytes = 0;
                    rec.FinalPath = string.Empty;
                    rec.Headers.ScrubSensitiveHeaders();
                    rec.Blocks.Clear();
                    rec.Status = DownloadStatus.Cancelled;
                    item.Engine = null;
                }
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusCancelled);
                SaveToDisk();
                AdvanceRunningQueues(rec.QueueId);
                break;

            case EngineState.Failed:
            {
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                item.LiveStatusOverride = null;
                long doneBytes = engine.Done;
                var failedBlocks = rec.RangesSupported ? engine.ExportBlocks() : null;
                lock (_lk)
                {
                    rec.DownloadedBytes = doneBytes;
                    if (failedBlocks != null)
                        rec.Blocks = failedBlocks;
                    rec.Error = engine.Error ?? "Download failed.";
                    rec.Status = DownloadStatus.Failed;
                    item.Engine = null;
                }
                ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusFailed);
                SaveToDisk();
                AdvanceRunningQueues(rec.QueueId);
                break;
            }
        }

        ListChanged?.Invoke();
        if (!HasActiveTransfers())
            MemoryTrimHelper.RequestTrim(delayMs: 500, trimWorkingSet: false);
    }

    public void Pause(string id) => PauseInternal(id, userInitiated: true);

    private async Task StartOrResumeFtpAsync(ManagedDownload item)
    {
        var rec = item.Record;
        rec.Error = null;
        item.LiveStatusOverride = "Connecting to FTP...";

        try
        {
            bool hasPersistedPart =
                rec.RangesSupported &&
                rec.TotalBytes > 0 &&
                !string.IsNullOrWhiteSpace(rec.ResolvedFileName) &&
                !string.IsNullOrWhiteSpace(rec.PartFilePath) &&
                File.Exists(rec.PartFilePath);

            if (!hasPersistedPart)
            {
                bool alreadyProbed = !string.IsNullOrWhiteSpace(rec.ResolvedFileName) && rec.TotalBytes > 0;
                if (!alreadyProbed)
                {
                    rec.Status = DownloadStatus.Probing;
                    ListChanged?.Invoke();

                    item.ProbeCts?.Dispose();
                    item.ProbeCts = new CancellationTokenSource();

                    var info = await FtpDownloadEngine.ProbeAsync(rec.Url, item.ProbeCts.Token).ConfigureAwait(false);
                    string finalName = FastEngine.ApplyCustomFileName(rec.CustomFileName, info.Name);
                    rec.Category = FastEngine.DetectCategory(finalName);
                    if (AppSettings.PathsEqual(rec.SaveDir, Settings.DefaultSaveDir))
                        rec.SaveDir = AppSettings.GetCategoryDirectory(Settings.DefaultSaveDir, rec.Category);
                    if (!rec.OverwriteExisting)
                        finalName = ResolveUniqueFileName(rec.SaveDir, finalName, excludeId: rec.Id);

                    rec.ResolvedFileName = finalName;
                    rec.TotalBytes = info.Total;
                    rec.RangesSupported = info.Ranges;
                    SaveToDisk();
                    ListChanged?.Invoke();
                }

                lock (_lk)
                {
                    rec.DownloadedBytes = 0;
                    rec.Blocks.Clear();
                    rec.PartFilePath = Path.Combine(rec.SaveDir, $"{rec.ResolvedFileName}.{rec.Id}.rdpart");
                }
            }

            Directory.CreateDirectory(rec.SaveDir);
            string destPath = Path.Combine(rec.SaveDir, rec.ResolvedFileName);
            long resumeOffset = hasPersistedPart ? Math.Max(0, rec.DownloadedBytes) : 0;

            var ftp = new FtpDownloadEngine(
                rec.Url,
                destPath,
                rec.TotalBytes,
                rec.RangesSupported,
                existingRunId: rec.Id,
                existingPartPath: rec.PartFilePath,
                overwriteExisting: rec.OverwriteExisting,
                speedLimitKBps: rec.SpeedLimitKBps);

            ftp.StateChanged += newState => OnFtpStateChanged(item, ftp, newState);

            lock (_lk)
            {
                item.FtpEngine = ftp;
                rec.PartFilePath = ftp.PartFilePath;
                rec.Status = DownloadStatus.Downloading;
                item.LiveStatusOverride = null;
                item.ResetSpeedSamples(DateTime.UtcNow, resumeOffset);
                item.ResumeUtc = DateTime.UtcNow;
                item.IsTiming = true;
            }

            ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusConfirmed);
            SaveToDisk();
            ListChanged?.Invoke();

            if (resumeOffset > 0)
                ftp.StartFromOffset(resumeOffset);
            else
                ftp.StartFresh();
        }
        catch (OperationCanceledException)
        {
            item.LiveStatusOverride = null;
            if (rec.Status != DownloadStatus.Cancelled)
                rec.Status = DownloadStatus.Paused;
            SaveToDisk();
            ListChanged?.Invoke();
        }
        catch (Exception ex)
        {
            item.LiveStatusOverride = null;
            rec.Error = ex.Message;
            rec.Status = DownloadStatus.Failed;
            ResolveHandoff(rec.Id, BrowserHandoffTracker.StatusFailed);
            SaveToDisk();
            ListChanged?.Invoke();
            AdvanceRunningQueues(rec.QueueId);
        }
    }

    private void OnFtpStateChanged(ManagedDownload item, FtpDownloadEngine ftp, EngineState newState)
    {
        var rec = item.Record;
        switch (newState)
        {
            case EngineState.Finalizing:
                StopTiming(item);
                rec.Status = DownloadStatus.Merging;
                item.SpeedBytesPerSec = 0;
                break;

            case EngineState.Completed:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                lock (_lk)
                {
                    rec.DownloadedBytes = ftp.Done;
                    if (ftp.Total > 0) rec.TotalBytes = ftp.Total;
                    if (!string.IsNullOrWhiteSpace(ftp.FinalPath))
                    {
                        rec.FinalPath = ftp.FinalPath;
                        rec.ResolvedFileName = Path.GetFileName(ftp.FinalPath);
                    }
                    rec.CompletedUtc = DateTime.UtcNow;
                    rec.Status = DownloadStatus.Completed;
                    item.FtpEngine = null;
                }
                SaveToDisk();
                ListChanged?.Invoke();
                DownloadCompleted?.Invoke(item);
                AdvanceRunningQueues(rec.QueueId);
                return;

            case EngineState.Paused:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                lock (_lk)
                {
                    rec.DownloadedBytes = ftp.Done;
                    rec.Status = DownloadStatus.Paused;
                    item.FtpEngine = null;
                }
                SaveToDisk();
                break;

            case EngineState.Cancelled:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                lock (_lk)
                {
                    rec.DownloadedBytes = 0;
                    rec.FinalPath = string.Empty;
                    rec.Status = DownloadStatus.Cancelled;
                    rec.Error = null;
                    item.FtpEngine = null;
                }
                SaveToDisk();
                AdvanceRunningQueues(rec.QueueId);
                break;

            case EngineState.Failed:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                lock (_lk)
                {
                    rec.DownloadedBytes = ftp.Done;
                    rec.Error = ftp.Error ?? "FTP download failed.";
                    rec.Status = DownloadStatus.Failed;
                    item.FtpEngine = null;
                }
                SaveToDisk();
                AdvanceRunningQueues(rec.QueueId);
                break;
        }

        ListChanged?.Invoke();
    }

    private void PauseInternal(string id, bool userInitiated)
    {
        var item = GetById(id);
        if (item == null) return;

        lock (_lk)
        {
            item.Record.UserPaused = userInitiated;
        }

        if (item.YtDlp != null)
        {
            item.Record.Status = DownloadStatus.Pausing;
            item.YtDlp.Pause();
            ListChanged?.Invoke();
            return;
        }

        if (item.FtpEngine != null && item.FtpEngine.State is EngineState.Downloading or EngineState.Idle)
        {
            if (!item.FtpEngine.RangesSupported)
            {
                if (userInitiated)
                {
                    lock (_lk) { item.Record.UserPaused = false; }
                }
                ListChanged?.Invoke();
                return;
            }
            StopTiming(item);
            item.Record.Status = DownloadStatus.Pausing;
            item.FtpEngine.Pause();
            ListChanged?.Invoke();
            return;
        }

        if (item.Record.Status == DownloadStatus.Probing)
        {
            item.Record.Status = DownloadStatus.Paused;
            try { item.ProbeCts?.Cancel(); } catch { }
            SaveToDisk();
            ListChanged?.Invoke();
            return;
        }

        if (item.Engine != null && item.Engine.State is EngineState.Downloading or EngineState.Idle)
        {
            if (!item.Engine.RangesSupported)
            {
                // Keep DownloadManager and FastEngine strictly in sync: non-range transfers cannot pause.
                if (userInitiated)
                {
                    lock (_lk)
                    {
                        item.Record.UserPaused = false;
                    }
                    RiftLogger.Info("DownloadManager", $"Ignoring pause request for non-range download '{item.DisplayName}'.");
                }
                ListChanged?.Invoke();
                return;
            }

            StopTiming(item);
            item.Record.Status = DownloadStatus.Pausing;
            item.Engine.Pause();
            ListChanged?.Invoke();
            return;
        }

        // Also allow marking an already-queued or paused item as user-paused cleanly
        if (userInitiated && item.Record.Status == DownloadStatus.Queued)
        {
            item.Record.Status = DownloadStatus.Paused;
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    public void PauseAll()
    {
        List<string> activeIds = new();
        lock (_lk)
        {
            foreach (var q in _queues)
                q.IsRunning = false;

            foreach (var item in _items)
            {
                bool canPauseEngine = ((item.Engine == null || item.Engine.RangesSupported) && (item.FtpEngine == null || item.FtpEngine.RangesSupported)) || item.Record.UseYtDlp;
                if (item.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing && canPauseEngine)
                    activeIds.Add(item.Record.Id);
            }
        }

        foreach (string id in activeIds)
            Pause(id);

        ListChanged?.Invoke();
    }

    public void Cancel(string id)
    {
        var item = GetById(id);
        if (item == null) return;

        ResolveHandoff(id, BrowserHandoffTracker.StatusCancelled);

        if (item.YtDlp != null)
        {
            item.YtDlp.Cancel();
            ListChanged?.Invoke();
            return;
        }

        try { item.ProbeCts?.Cancel(); } catch { }

        if (item.FtpEngine != null)
        {
            item.FtpEngine.Stop();
        }
        else if (item.Engine != null)
        {
            item.Engine.Stop();
        }
        else
        {
            DeleteFileQuietly(item.Record.PartFilePath);
            lock (_lk)
            {
                item.Record.DownloadedBytes = 0;
                item.Record.FinalPath = string.Empty;
                item.Record.Headers.ScrubSensitiveHeaders();
                item.Record.Blocks.Clear();
                item.Record.Status = DownloadStatus.Cancelled;
                item.Record.Error = null;
            }
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    public int ClearCancelled()
    {
        int removed = 0;
        lock (_lk)
        {
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                var rec = _items[i].Record;
                if (rec.Status == DownloadStatus.Cancelled)
                {
                    DeleteFileQuietly(rec.PartFilePath);
                    _byId.Remove(rec.Id);
                    _items.RemoveAt(i);
                    removed++;
                }
            }
        }

        if (removed > 0)
        {
            SaveToDisk();
            ListChanged?.Invoke();
        }
        return removed;
    }

    public bool MoveToFolder(string id, string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(targetFolder))
            return false;

        var item = GetById(id);
        if (item == null) return false;

        var rec = item.Record;
        if (rec.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Pausing)
            return false;

        string safeDir = NormalizeSafeLocalDirectory(targetFolder, Settings.DefaultSaveDir);
        if (string.IsNullOrWhiteSpace(safeDir))
            return false;

        try
        {
            Directory.CreateDirectory(safeDir);
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("DownloadManager", $"Could not create target folder '{safeDir}'.", ex);
            return false;
        }

        if (AppSettings.PathsEqual(rec.SaveDir, safeDir))
            return true;

        static string MoveFileCrossVolumeSafe(string src, string dest)
        {
            string uniqueDest = FastEngine.GetUniquePath(dest);
            try
            {
                File.Move(src, uniqueDest, overwrite: false);
                return uniqueDest;
            }
            catch (IOException)
            {
                File.Copy(src, uniqueDest, overwrite: false);
                try { File.Delete(src); } catch { }
                return uniqueDest;
            }
        }

        try
        {
            if (rec.Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(rec.FinalPath) && File.Exists(rec.FinalPath))
            {
                string fileName = Path.GetFileName(rec.FinalPath);
                string newFinal = MoveFileCrossVolumeSafe(rec.FinalPath, Path.Combine(safeDir, fileName));
                lock (_lk)
                {
                    rec.SaveDir = safeDir;
                    rec.FinalPath = newFinal;
                    rec.ResolvedFileName = Path.GetFileName(newFinal);
                    rec.Category = FastEngine.DetectCategory(rec.ResolvedFileName);
                }
            }
            else
            {
                string? newPart = rec.PartFilePath;
                if (!string.IsNullOrWhiteSpace(rec.PartFilePath) && File.Exists(rec.PartFilePath))
                {
                    string partName = Path.GetFileName(rec.PartFilePath);
                    newPart = MoveFileCrossVolumeSafe(rec.PartFilePath, Path.Combine(safeDir, partName));
                }
                lock (_lk)
                {
                    rec.SaveDir = safeDir;
                    if (!string.IsNullOrWhiteSpace(newPart))
                        rec.PartFilePath = newPart;
                }
            }

            SaveToDisk();
            ListChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("DownloadManager", $"Failed to move download '{item.DisplayName}' to '{safeDir}'.", ex);
            return false;
        }
    }

    public void Delete(string id, bool deleteFileFromDisk, bool permanentDelete = false)
    {
        ManagedDownload? item;
        FastEngine? oldEngine;
        FtpDownloadEngine? oldFtp;
        YtDlpRunner? oldYtDlp;
        string partPath;
        string finalPath;

        lock (_lk)
        {
            if (!_byId.TryGetValue(id, out item)) return;
            oldEngine = item.Engine;
            oldFtp = item.FtpEngine;
            oldYtDlp = item.YtDlp;
            partPath = item.Record.PartFilePath;
            finalPath = item.Record.FinalPath;
            item.Engine = null;
            item.FtpEngine = null;
            item.YtDlp = null;
            _items.Remove(item);
            _byId.Remove(id);
        }

        ResolveHandoff(id, BrowserHandoffTracker.StatusCancelled);
        SaveToDisk();
        ListChanged?.Invoke();

        _ = Task.Run(async () =>
        {
            oldYtDlp?.Cancel();
            try { item.ProbeCts?.Cancel(); } catch { }

            if (oldFtp != null)
            {
                oldFtp.Stop();
                var ftpDeadline = DateTime.UtcNow.AddSeconds(2.0);
                while (oldFtp.Active > 0 && DateTime.UtcNow < ftpDeadline)
                    await Task.Delay(30).ConfigureAwait(false);
                oldFtp.DeletePartFile();
            }
            else if (oldEngine != null)
            {
                oldEngine.Stop();
                var deadline = DateTime.UtcNow.AddSeconds(2.0);
                while (oldEngine.Active > 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(30).ConfigureAwait(false);
                oldEngine.DeletePartFile();
            }
            else
            {
                DeleteFileQuietly(partPath);
            }

            if (deleteFileFromDisk && !string.IsNullOrWhiteSpace(finalPath))
                ShellFileHelper.TryDeleteFile(finalPath, permanent: permanentDelete);
        });
    }

    public int CountActive()
    {
        lock (_lk) return _items.Count(i => i.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing);
    }

    public bool HasActiveTransfers()
    {
        if (IsQueueRunning()) return true;
        lock (_lk)
        {
            return _items.Any(i => i.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Pausing);
        }
    }

    public int CountCompleted()
    {
        lock (_lk) return _items.Count(i => i.Record.Status == DownloadStatus.Completed);
    }

    public int CountQueued(string? queueId = null)
    {
        lock (_lk)
        {
            if (string.IsNullOrWhiteSpace(queueId))
                return _items.Count(i => i.Record.Status is DownloadStatus.Queued or DownloadStatus.Paused);

            return _items.Count(i =>
                string.Equals(i.Record.QueueId, queueId, StringComparison.OrdinalIgnoreCase) &&
                i.Record.Status is DownloadStatus.Queued or DownloadStatus.Paused);
        }
    }

    public void ClearCompleted(bool alsoDeleteFilesFromDisk, bool permanentDelete = false)
    {
        List<string> pathsToDelete = new();
        bool changed = false;

        lock (_lk)
        {
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                var rec = _items[i].Record;
                if (rec.Status == DownloadStatus.Completed)
                {
                    if (alsoDeleteFilesFromDisk && !string.IsNullOrWhiteSpace(rec.FinalPath))
                        pathsToDelete.Add(rec.FinalPath);
                    _byId.Remove(rec.Id);
                    _items.RemoveAt(i);
                    changed = true;
                }
            }
        }

        foreach (string p in pathsToDelete)
            ShellFileHelper.TryDeleteFile(p, permanent: permanentDelete);

        if (changed)
        {
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    internal bool IsMetricsTimerRunning => _metricsTimerRunning;

    public void EnsureMetricsTimerRunning()
    {
        if (!HasAnyActiveTransfer()) return;
        if (_metricsTimerRunning) return;

        var timer = _metricsTimer;
        if (timer == null) return;

        _metricsTimerRunning = true;
        try
        {
            timer.Change(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(400));
        }
        catch
        {
            _metricsTimerRunning = false;
        }
    }

    private bool HasAnyActiveTransfer()
    {
        lock (_lk)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                var it = _items[i];
                if (it.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging ||
                    it.Engine != null ||
                    it.FtpEngine != null ||
                    it.YtDlp != null)
                {
                    return true;
                }
            }
            return false;
        }
    }

    private void OnMetricsTimerTick()
    {
        if (Interlocked.CompareExchange(ref _metricsTickInFlight, 1, 0) != 0)
            return;

        try
        {
            RefreshLiveMetrics();

            if (!HasAnyActiveTransfer())
            {
                _metricsTimerRunning = false;
                try { _metricsTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("MetricsTimer", "Background metrics tick failed.", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _metricsTickInFlight, 0);
        }
    }

    public void RefreshLiveMetrics()
    {
        var now = DateTime.UtcNow;
        List<ManagedDownload> snapshot = GetSnapshot();
        foreach (var item in snapshot)
        {
            if (item.YtDlp != null)
            {
                var yt = item.YtDlp;
                item.Record.DownloadedBytes = yt.DownloadedBytes;
                if (yt.TotalBytes > 0) item.Record.TotalBytes = yt.TotalBytes;
                item.SpeedBytesPerSec = yt.SpeedBytesPerSec;
                item.YtDlpPercent = yt.Percent;
                item.YtDlpEtaSeconds = yt.EtaSeconds;
                if (yt.DownloadedBytes > 0 && item.Record.Status == DownloadStatus.Probing)
                {
                    item.Record.Status = DownloadStatus.Downloading;
                    item.LiveStatusOverride = null;
                }
                continue;
            }

            if (item.FtpEngine != null)
            {
                var ftp = item.FtpEngine;
                if (ftp.State == EngineState.Downloading)
                {
                    long done = ftp.Done;
                    item.Record.DownloadedBytes = done;
                    if (item.Record.TotalBytes <= 0 && ftp.Total > 0)
                        item.Record.TotalBytes = ftp.Total;
                    item.RecordSpeedSample(now, done);
                }
                else if (ftp.State == EngineState.Finalizing)
                {
                    item.SpeedBytesPerSec = 0;
                }
                continue;
            }

            var eng = item.Engine;
            if (eng == null) continue;

            if (eng.State == EngineState.Downloading)
            {
                long done = eng.Done;
                item.Record.DownloadedBytes = done;
                if (item.Record.TotalBytes <= 0 && eng.Total > 0)
                    item.Record.TotalBytes = eng.Total;

                item.RecordSpeedSample(now, done);
            }
            else if (eng.State == EngineState.Finalizing)
            {
                item.SpeedBytesPerSec = 0;
            }
        }

        // Periodically flush and persist active block checkpoints every 8s for crash recovery
        if ((now - _lastCheckpointUtc).TotalSeconds >= 8.0)
        {
            bool needsCheckpoint = snapshot.Any(i =>
                i.Engine != null &&
                i.Engine.State == EngineState.Downloading &&
                i.Engine.RangesSupported &&
                Math.Abs(i.Engine.Done - i.LastCheckpointedBytes) >= 256 * 1024);

            if (needsCheckpoint && Interlocked.CompareExchange(ref _checkpointInFlight, 1, 0) == 0)
            {
                _lastCheckpointUtc = now;
                _ = Task.Run(() => CheckpointActiveDownloads(snapshot));
            }
        }
    }

    private void CheckpointActiveDownloads(List<ManagedDownload> snapshot)
    {
        try
        {
            bool anyUpdated = false;
            foreach (var item in snapshot)
            {
                var eng = item.Engine;
                if (eng == null || eng.State != EngineState.Downloading || !eng.RangesSupported)
                    continue;

                if (!eng.TryFlushAndExportBlocks(out var blocks))
                    continue;

                long done = 0;
                foreach (var b in blocks)
                    done += Math.Max(0, b.Pos - b.Start);
                lock (_lk)
                {
                    if (item.Record.Status == DownloadStatus.Downloading)
                    {
                        item.Record.Blocks = blocks;
                        item.Record.DownloadedBytes = done;
                        item.LastCheckpointedBytes = done;
                        anyUpdated = true;
                    }
                }
            }

            if (anyUpdated)
                SaveToDisk();
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("Checkpoint", "Periodic crash-recovery checkpoint failed.", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _checkpointInFlight, 0);
        }
    }

    public void PauseAllAndSaveForShutdown()
    {
        _scheduleTimer?.Dispose();
        _scheduleTimer = null;

        List<ManagedDownload> snapshot = GetSnapshot();
        var activeEngines = new List<(ManagedDownload Item, FastEngine Engine)>();

        lock (_lk)
        {
            foreach (var q in _queues) q.IsRunning = false;
        }

        foreach (var item in snapshot)
        {
            if (item.YtDlp != null)
            {
                item.YtDlp.Pause();
                item.Record.Status = DownloadStatus.Paused;
                continue;
            }

            if (item.FtpEngine != null)
            {
                StopTiming(item);
                if (item.FtpEngine.RangesSupported)
                {
                    item.FtpEngine.Pause();
                    item.Record.DownloadedBytes = item.FtpEngine.Done;
                    item.Record.Status = DownloadStatus.Paused;
                }
                else
                {
                    item.FtpEngine.Stop();
                    item.Record.Status = DownloadStatus.Paused;
                }
                continue;
            }

            try { item.ProbeCts?.Cancel(); } catch { }

            if (item.Engine != null && item.Engine.State == EngineState.Downloading)
            {
                StopTiming(item);
                if (item.Engine.RangesSupported)
                    item.Engine.Pause();
                else
                    item.Engine.Stop();
                activeEngines.Add((item, item.Engine));
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(4.0);
        while (activeEngines.Any(x => x.Engine.Active > 0) && DateTime.UtcNow < deadline)
            Thread.Sleep(30);

        foreach (var (item, eng) in activeEngines)
        {
            if (eng.RangesSupported)
            {
                var blocks = eng.FlushAndExportBlocks();
                lock (_lk)
                {
                    item.Record.DownloadedBytes = eng.Done;
                    item.Record.Blocks = blocks;
                    item.Record.Status = DownloadStatus.Paused;
                }
            }
            else
            {
                lock (_lk)
                {
                    item.Record.Status = DownloadStatus.Queued;
                    item.Record.DownloadedBytes = 0;
                    item.Record.Blocks.Clear();
                }
            }
        }

        SaveToDisk();
        SaveQueuesToDisk();
    }

    private static void StopTiming(ManagedDownload item)
    {
        if (item.IsTiming)
        {
            item.ActiveSeconds += (DateTime.UtcNow - item.ResumeUtc).TotalSeconds;
            item.IsTiming = false;
        }
    }

    private static void DeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch
            {
                Thread.Sleep(60);
            }
        }
    }

    public void SaveToDisk()
    {
        lock (_saveLock)
        {
            if (_loadFailedDueToIoLock && File.Exists(StorePath))
            {
                RiftLogger.Warn("DownloadManager", "Skipping downloads.json save because initial load was blocked by a transient file lock.");
                return;
            }
            string tmp = StorePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                Directory.CreateDirectory(AppSettings.AppDataRoot);
                List<DownloadRecord> records;
                lock (_lk)
                {
                    records = _items.Select(i => i.Record.CloneForPersistence()).ToList();
                }

                string json = JsonSerializer.Serialize(records, RiftJsonContext.Default.ListDownloadRecord);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(StorePath))
                {
                    try { File.Copy(StorePath, StorePath + ".bak", overwrite: true); } catch { }
                }

                AppSettings.MoveFileWithRetry(tmp, StorePath);
            }
            catch (Exception ex)
            {
                RiftLogger.Error("DownloadManager", "Failed to persist downloads.json.", ex);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private void SaveQueuesToDisk()
    {
        lock (_queueSaveLock)
        {
            if (_queuesLoadFailedDueToIoLock && File.Exists(QueuesPath))
            {
                RiftLogger.Warn("DownloadManager", "Skipping queues.json save because initial load was blocked by a transient file lock.");
                return;
            }
            string tmp = QueuesPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                Directory.CreateDirectory(AppSettings.AppDataRoot);
                List<DownloadQueue> list;
                lock (_lk)
                {
                    list = _queues.Select(q => q.Clone()).ToList();
                }

                string json = JsonSerializer.Serialize(list, RiftJsonContext.Default.ListDownloadQueue);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(QueuesPath))
                {
                    try { File.Copy(QueuesPath, QueuesPath + ".bak", overwrite: true); } catch { }
                }

                AppSettings.MoveFileWithRetry(tmp, QueuesPath);
            }
            catch (Exception ex)
            {
                RiftLogger.Error("DownloadManager", "Failed to persist queues.json.", ex);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static RecordsReadStatus TryReadQueues(string path, out List<DownloadQueue>? queues)
    {
        queues = null;
        if (!File.Exists(path))
            return RecordsReadStatus.Missing;

        string? json = null;
        int[] delaysMs = { 60, 120, 240 };
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                json = File.ReadAllText(path);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= delaysMs.Length)
                {
                    RiftLogger.Error("DownloadManager", $"{Path.GetFileName(path)} remained locked after {attempt + 1} attempts.", ex);
                    return RecordsReadStatus.TransientLockError;
                }
                Thread.Sleep(delaysMs[attempt]);
            }
            catch (Exception ex)
            {
                RiftLogger.Error("DownloadManager", $"Failed to read {Path.GetFileName(path)}.", ex);
                return RecordsReadStatus.Corrupt;
            }
        }

        try
        {
            queues = JsonSerializer.Deserialize(json, RiftJsonContext.Default.ListDownloadQueue);
            return queues != null ? RecordsReadStatus.Ok : RecordsReadStatus.Corrupt;
        }
        catch (JsonException ex)
        {
            RiftLogger.Error("DownloadManager", $"{Path.GetFileName(path)} contains invalid JSON.", ex);
            return RecordsReadStatus.Corrupt;
        }
    }

    private void LoadQueuesFromDisk()
    {
        lock (_lk) { _queues.Clear(); }
        _queuesLoadFailedDueToIoLock = false;

        var primaryStatus = TryReadQueues(QueuesPath, out List<DownloadQueue>? loaded);

        if (primaryStatus == RecordsReadStatus.TransientLockError)
        {
            _queuesLoadFailedDueToIoLock = true;
            if (File.Exists(QueuesPath + ".bak") && TryReadQueues(QueuesPath + ".bak", out var bakQueues) == RecordsReadStatus.Ok)
            {
                loaded = bakQueues;
            }
            else
            {
                loaded = null;
            }
        }
        else if (primaryStatus == RecordsReadStatus.Corrupt)
        {
            QuarantineCorruptStore(QueuesPath);
            if (File.Exists(QueuesPath + ".bak"))
            {
                RiftLogger.Warn("DownloadManager", "Primary queues.json was corrupt (quarantined); recovering from .bak backup.");
                var bakStatus = TryReadQueues(QueuesPath + ".bak", out loaded);
                if (bakStatus == RecordsReadStatus.TransientLockError)
                {
                    _queuesLoadFailedDueToIoLock = true;
                    loaded = null;
                }
            }
        }

        if (loaded != null)
        {
            lock (_lk)
            {
                foreach (var q in loaded)
                {
                    if (string.IsNullOrWhiteSpace(q.Id)) continue;
                    q.MaxConcurrent = Math.Clamp(q.MaxConcurrent, 1, 10);
                    if (q.DaysMask == 0) q.DaysMask = 127;
                    _queues.Add(q);
                }
            }
        }

        bool addedMain = false;
        lock (_lk)
        {
            if (!_queues.Any(q => string.Equals(q.Id, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase)))
            {
                _queues.Insert(0, new DownloadQueue
                {
                    Id = DownloadQueue.MainQueueId,
                    Name = "Main Queue",
                    MaxConcurrent = Math.Clamp(Settings.MaxConcurrentDownloads, 1, 10),
                    DaysMask = 127
                });
                addedMain = true;
            }
        }

        if (addedMain && !_queuesLoadFailedDueToIoLock)
        {
            SaveQueuesToDisk();
        }
    }

    private enum RecordsReadStatus
    {
        Missing,
        Ok,
        TransientLockError,
        Corrupt
    }

    private static RecordsReadStatus TryReadRecords(string path, out List<DownloadRecord>? records)
    {
        records = null;
        if (!File.Exists(path))
            return RecordsReadStatus.Missing;

        string? json = null;
        int[] delaysMs = { 60, 120, 240 };
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                json = File.ReadAllText(path);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= delaysMs.Length)
                {
                    RiftLogger.Error("DownloadManager", $"{Path.GetFileName(path)} remained locked after {attempt + 1} attempts.", ex);
                    return RecordsReadStatus.TransientLockError;
                }
                Thread.Sleep(delaysMs[attempt]);
            }
            catch (Exception ex)
            {
                RiftLogger.Error("DownloadManager", $"Failed to read {Path.GetFileName(path)}.", ex);
                return RecordsReadStatus.Corrupt;
            }
        }

        try
        {
            records = JsonSerializer.Deserialize(json, RiftJsonContext.Default.ListDownloadRecord);
            return records != null ? RecordsReadStatus.Ok : RecordsReadStatus.Corrupt;
        }
        catch (JsonException ex)
        {
            RiftLogger.Error("DownloadManager", $"{Path.GetFileName(path)} contains invalid JSON.", ex);
            return RecordsReadStatus.Corrupt;
        }
    }

    private static void QuarantineCorruptStore(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            string dest = $"{path}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Move(path, dest, overwrite: true);
            RiftLogger.Warn("DownloadManager", $"Quarantined corrupt history file to {Path.GetFileName(dest)}.");
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("DownloadManager", "Could not quarantine corrupt downloads.json.", ex);
        }
    }

    private void LoadFromDisk()
    {
        _loadFailedDueToIoLock = false;
        var primaryStatus = TryReadRecords(StorePath, out List<DownloadRecord>? records);

        if (primaryStatus == RecordsReadStatus.TransientLockError)
        {
            // Never overwrite the user's real history while AV or another process holds a transient lock!
            _loadFailedDueToIoLock = true;
            if (File.Exists(StorePath + ".bak") && TryReadRecords(StorePath + ".bak", out var bakRecords) == RecordsReadStatus.Ok)
            {
                records = bakRecords;
            }
            else
            {
                return;
            }
        }
        else if (primaryStatus == RecordsReadStatus.Corrupt)
        {
            QuarantineCorruptStore(StorePath);
            if (File.Exists(StorePath + ".bak"))
            {
                RiftLogger.Warn("DownloadManager", "Primary downloads.json was corrupt (quarantined); recovering from .bak backup.");
                var bakStatus = TryReadRecords(StorePath + ".bak", out records);
                if (bakStatus == RecordsReadStatus.TransientLockError)
                {
                    _loadFailedDueToIoLock = true;
                    return;
                }
            }
        }

        if (records == null) return;

        try
        {
            lock (_lk)
            {
                _items.Clear();
                _byId.Clear();

                foreach (var rec in records)
                {
                    if (string.IsNullOrWhiteSpace(rec.Id))
                        rec.Id = Guid.NewGuid().ToString("N")[..12];
                    rec.Headers ??= new DownloadHeaders();
                    rec.Headers.UnprotectSensitiveHeaders();
                    rec.Blocks ??= new List<BlockState>();
                    if (rec.QueueId == null) rec.QueueId = DownloadQueue.MainQueueId;

                    if (rec.Status is DownloadStatus.Downloading or DownloadStatus.Pausing or DownloadStatus.Probing or DownloadStatus.Merging)
                    {
                        if (rec.UseYtDlp)
                        {
                            rec.Status = DownloadStatus.Paused;
                        }
                        else if (rec.RangesSupported && rec.Blocks.Count > 0 && !string.IsNullOrWhiteSpace(rec.PartFilePath) && File.Exists(rec.PartFilePath))
                        {
                            long verified = 0;
                            foreach (var b in rec.Blocks)
                            {
                                b.Pos = Math.Clamp(b.Pos, b.Start, b.End);
                                verified += (b.Pos - b.Start);
                            }
                            rec.DownloadedBytes = verified;
                            rec.Status = DownloadStatus.Paused;
                        }
                        else
                        {
                            DeleteFileQuietly(rec.PartFilePath);
                            rec.Status = DownloadStatus.Queued;
                            rec.DownloadedBytes = 0;
                            rec.Blocks.Clear();
                        }
                    }

                    var m = new ManagedDownload(rec);
                    _items.Add(m);
                    _byId[rec.Id] = m;
                }
            }
        }
        catch { }
    }

    private void MigrateLegacyQueue()
    {
        if (!File.Exists(LegacyQueuePath)) return;
        try
        {
            string json = File.ReadAllText(LegacyQueuePath);
            var legacy = JsonSerializer.Deserialize(json, RiftJsonContext.Default.ListLegacyQueuedDownload);
            if (legacy != null && legacy.Count > 0)
            {
                foreach (var q in legacy)
                {
                    if (string.IsNullOrWhiteSpace(q.Url)) continue;
                    AddDownload(q.Url, q.SaveDir, q.FileName, Settings.DefaultConnections, null, startImmediately: false);
                }
            }
            string backup = Path.Combine(AppSettings.AppDataRoot, "queue.migrated.json");
            File.Move(LegacyQueuePath, backup, overwrite: true);
        }
        catch { }
    }
}
