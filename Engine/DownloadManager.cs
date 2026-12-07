using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDM.Engine;

public sealed class ManagedDownload
{
    public DownloadRecord Record { get; }
    public FastEngine? Engine { get; set; }
    public CancellationTokenSource? ProbeCts { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public long MergedBytes { get; set; }
    public double ActiveSeconds { get; set; }
    public DateTime ResumeUtc { get; set; }
    public bool IsTiming { get; set; }
    public Queue<(DateTime Time, long Bytes)> Samples { get; } = new();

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
            return Record.Url;
        }
    }
}

public sealed class DownloadManager
{
    public static DownloadManager Instance { get; } = new();

    private static string StorePath => Path.Combine(AppSettings.AppDataRoot, "downloads.json");
    private static string LegacyQueuePath => Path.Combine(AppSettings.AppDataRoot, "queue.json");

    private readonly object _lk = new();
    private readonly List<ManagedDownload> _items = new();
    private readonly Dictionary<string, ManagedDownload> _byId = new(StringComparer.OrdinalIgnoreCase);

    public AppSettingsData Settings { get; private set; } = new();

    public event Action? ListChanged;

    private DownloadManager() { }

    public void Initialize()
    {
        Settings = AppSettings.Load();
        LoadFromDisk();
        MigrateLegacyQueue();
    }

    public List<ManagedDownload> GetSnapshot()
    {
        lock (_lk)
        {
            return new List<ManagedDownload>(_items);
        }
    }

    public ManagedDownload? GetById(string id)
    {
        lock (_lk)
        {
            return _byId.TryGetValue(id, out var m) ? m : null;
        }
    }

    public ManagedDownload AddDownload(
        string url,
        string saveDir,
        string customFileName,
        int connections,
        DownloadHeaders? headers,
        bool startImmediately)
    {
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = Settings.DefaultSaveDir;

        string id = Guid.NewGuid().ToString("N")[..12];
        var record = new DownloadRecord
        {
            Id = id,
            Url = url.Trim(),
            SaveDir = saveDir.Trim(),
            CustomFileName = customFileName?.Trim() ?? string.Empty,
            ResolvedFileName = string.Empty,
            TempDir = Path.Combine(FastEngine.BaseTempRoot, id),
            Connections = Math.Clamp(connections, 1, 32),
            Category = FastEngine.DetectCategory(customFileName),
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

        SaveToDisk();
        ListChanged?.Invoke();

        if (startImmediately)
        {
            StartOrResume(id);
        }

        return managed;
    }

    public void StartOrResume(string id)
    {
        ManagedDownload? item = GetById(id);
        if (item == null) return;

        var st = item.Record.Status;
        if (st is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Completed)
            return;

        // If engine is currently alive and paused in memory, resume directly
        if (item.Engine != null && item.Engine.State == EngineState.Paused)
        {
            item.Record.Status = DownloadStatus.Downloading;
            item.Record.Error = null;
            item.Samples.Clear();
            item.Samples.Enqueue((DateTime.UtcNow, item.Engine.Done));
            item.ResumeUtc = DateTime.UtcNow;
            item.IsTiming = true;
            item.Engine.Resume(item.Record.Connections);
            SaveToDisk();
            ListChanged?.Invoke();
            return;
        }

        // Otherwise start async probe/resume flow
        _ = Task.Run(() => StartOrResumeAsync(item));
    }

    private async Task StartOrResumeAsync(ManagedDownload item)
    {
        var rec = item.Record;
        rec.Error = null;

        // Check if we can resume straight from persisted segments on disk (survives restart/reboot!)
        bool hasPersistedChunks =
            rec.RangesSupported &&
            rec.TotalBytes > 0 &&
            !string.IsNullOrWhiteSpace(rec.ResolvedFileName) &&
            rec.Segments.Count > 0 &&
            Directory.Exists(rec.TempDir);

        try
        {
            if (!hasPersistedChunks)
            {
                rec.Status = DownloadStatus.Probing;
                ListChanged?.Invoke();

                item.ProbeCts?.Dispose();
                item.ProbeCts = new CancellationTokenSource();

                var info = await FastEngine.ProbeAsync(rec.Url, rec.Headers, item.ProbeCts.Token).ConfigureAwait(false);

                string finalName = FastEngine.ApplyCustomFileName(rec.CustomFileName, info.Name);
                rec.ResolvedFileName = finalName;
                rec.TotalBytes = info.Total;
                rec.RangesSupported = info.Ranges;
                rec.Category = FastEngine.DetectCategory(finalName);
                rec.DownloadedBytes = 0;
                rec.Segments.Clear();
            }

            Directory.CreateDirectory(rec.SaveDir);
            string destPath = Path.Combine(rec.SaveDir, rec.ResolvedFileName);
            int conn = (!rec.RangesSupported || rec.TotalBytes <= 0) ? 1 : rec.Connections;

            var engine = new FastEngine(
                rec.Url,
                destPath,
                rec.TotalBytes,
                rec.RangesSupported,
                conn,
                rec.Headers,
                existingRunId: rec.Id,
                existingTempDir: rec.TempDir);

            engine.StateChanged += newState => OnEngineStateChanged(item, engine, newState);

            item.Engine = engine;
            item.MergedBytes = 0;
            item.Samples.Clear();
            item.Samples.Enqueue((DateTime.UtcNow, rec.DownloadedBytes));
            item.ResumeUtc = DateTime.UtcNow;
            item.IsTiming = true;

            rec.Status = DownloadStatus.Downloading;
            SaveToDisk();
            ListChanged?.Invoke();

            if (hasPersistedChunks)
            {
                engine.StartFromPersisted(rec.Segments, conn);
            }
            else
            {
                engine.StartFresh();
            }
        }
        catch (OperationCanceledException)
        {
            rec.Status = DownloadStatus.Cancelled;
            rec.Error = null;
            SaveToDisk();
            ListChanged?.Invoke();
        }
        catch (Exception ex)
        {
            rec.Status = DownloadStatus.Failed;
            rec.Error = ex.Message;
            item.IsTiming = false;
            item.SpeedBytesPerSec = 0;
            SaveToDisk();
            ListChanged?.Invoke();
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
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                rec.DownloadedBytes = engine.Done;
                rec.Segments = engine.ExportSegments();
                rec.Status = DownloadStatus.Paused;
                SaveToDisk();
                break;

            case EngineState.Merging:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                rec.DownloadedBytes = engine.Done;
                rec.Status = DownloadStatus.Merging;
                break;

            case EngineState.Completed:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                rec.DownloadedBytes = engine.Done;
                if (rec.TotalBytes <= 0) rec.TotalBytes = engine.Done;
                rec.FinalPath = engine.FinalPath ?? Path.Combine(rec.SaveDir, rec.ResolvedFileName);
                rec.ResolvedFileName = Path.GetFileName(rec.FinalPath);
                rec.Category = FastEngine.DetectCategory(rec.ResolvedFileName);
                rec.CompletedUtc = DateTime.UtcNow;
                rec.Segments.Clear();
                rec.Status = DownloadStatus.Completed;
                item.Engine = null;
                SaveToDisk();
                StartNextQueuedIfCapacity();
                break;

            case EngineState.Cancelled:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                rec.DownloadedBytes = 0;
                rec.Segments.Clear();
                rec.Status = DownloadStatus.Cancelled;
                item.Engine = null;
                SaveToDisk();
                StartNextQueuedIfCapacity();
                break;

            case EngineState.Failed:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                rec.DownloadedBytes = engine.Done;
                if (rec.RangesSupported)
                    rec.Segments = engine.ExportSegments();
                rec.Error = engine.Error ?? "Download failed.";
                rec.Status = DownloadStatus.Failed;
                item.Engine = null;
                SaveToDisk();
                StartNextQueuedIfCapacity();
                break;
        }

        ListChanged?.Invoke();
    }

    public void Pause(string id)
    {
        var item = GetById(id);
        if (item == null) return;

        if (item.Record.Status == DownloadStatus.Probing)
        {
            try { item.ProbeCts?.Cancel(); } catch { }
            return;
        }

        if (item.Engine != null && item.Engine.State == EngineState.Downloading)
        {
            StopTiming(item);
            item.Record.Status = DownloadStatus.Pausing;
            item.Engine.Pause();
            ListChanged?.Invoke();
        }
    }

    public void Cancel(string id)
    {
        var item = GetById(id);
        if (item == null) return;

        try { item.ProbeCts?.Cancel(); } catch { }

        if (item.Engine != null)
        {
            item.Engine.Stop();
        }
        else
        {
            CleanupDir(item.Record.TempDir);
            item.Record.DownloadedBytes = 0;
            item.Record.Segments.Clear();
            item.Record.Status = DownloadStatus.Cancelled;
            item.Record.Error = null;
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    public void Delete(string id, bool deleteFileFromDisk)
    {
        var item = GetById(id);
        if (item == null) return;

        try { item.ProbeCts?.Cancel(); } catch { }
        if (item.Engine != null)
        {
            item.Engine.Stop();
            var deadline = DateTime.UtcNow.AddSeconds(1.5);
            while (item.Engine.Active > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(30);
            }
            item.Engine.CleanupTemp();
        }
        else
        {
            CleanupDir(item.Record.TempDir);
        }

        if (deleteFileFromDisk && !string.IsNullOrWhiteSpace(item.Record.FinalPath) && File.Exists(item.Record.FinalPath))
        {
            try { File.Delete(item.Record.FinalPath); } catch { }
        }

        lock (_lk)
        {
            _items.Remove(item);
            _byId.Remove(id);
        }

        SaveToDisk();
        ListChanged?.Invoke();
    }

    public void ClearCompleted()
    {
        bool changed = false;
        lock (_lk)
        {
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].Record.Status == DownloadStatus.Completed)
                {
                    _byId.Remove(_items[i].Record.Id);
                    _items.RemoveAt(i);
                    changed = true;
                }
            }
        }
        if (changed)
        {
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    public void StartQueue()
    {
        StartNextQueuedIfCapacity();
    }

    private void StartNextQueuedIfCapacity()
    {
        List<string> toStart = new();
        lock (_lk)
        {
            int activeCount = _items.Count(i =>
                i.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging);

            int slots = Math.Max(0, Settings.MaxConcurrentDownloads - activeCount);
            if (slots <= 0) return;

            // Start oldest queued items first
            foreach (var item in _items.Where(i => i.Record.Status == DownloadStatus.Queued).Reverse())
            {
                toStart.Add(item.Record.Id);
                if (toStart.Count >= slots) break;
            }
        }

        foreach (string id in toStart)
        {
            StartOrResume(id);
        }
    }

    /// <summary>
    /// Updates live speed/byte counters for active downloads; called on the UI timer tick.
    /// </summary>
    public void RefreshLiveMetrics()
    {
        var now = DateTime.UtcNow;
        List<ManagedDownload> snapshot = GetSnapshot();
        foreach (var item in snapshot)
        {
            var eng = item.Engine;
            if (eng == null) continue;

            if (eng.State == EngineState.Downloading)
            {
                long done = eng.Done;
                item.Record.DownloadedBytes = done;

                item.Samples.Enqueue((now, done));
                while (item.Samples.Count > 1 && (now - item.Samples.Peek().Time).TotalSeconds > 5)
                {
                    item.Samples.Dequeue();
                }

                var oldest = item.Samples.Peek();
                double dt = (now - oldest.Time).TotalSeconds;
                item.SpeedBytesPerSec = dt > 0 ? Math.Max(0, (done - oldest.Bytes) / dt) : 0;
            }
            else if (eng.State == EngineState.Merging)
            {
                item.MergedBytes = eng.MergedBytes;
                item.SpeedBytesPerSec = 0;
            }
        }
    }

    /// <summary>
    /// Gracefully pauses all active downloads on app exit and saves exact segment state to disk.
    /// </summary>
    public void PauseAllAndSaveForShutdown()
    {
        List<ManagedDownload> snapshot = GetSnapshot();
        var activeEngines = new List<(ManagedDownload Item, FastEngine Engine)>();

        foreach (var item in snapshot)
        {
            try { item.ProbeCts?.Cancel(); } catch { }

            if (item.Engine != null && item.Engine.State == EngineState.Downloading)
            {
                StopTiming(item);
                if (item.Engine.RangesSupported)
                {
                    item.Engine.Pause();
                }
                else
                {
                    item.Engine.Stop();
                }
                activeEngines.Add((item, item.Engine));
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(2.5);
        while (activeEngines.Any(x => x.Engine.Active > 0) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(40);
        }

        foreach (var (item, eng) in activeEngines)
        {
            item.Record.DownloadedBytes = eng.Done;
            if (eng.RangesSupported)
            {
                item.Record.Segments = eng.ExportSegments();
                item.Record.Status = DownloadStatus.Paused;
            }
            else
            {
                item.Record.Status = DownloadStatus.Queued;
                item.Record.DownloadedBytes = 0;
                item.Record.Segments.Clear();
            }
        }

        SaveToDisk();
    }

    private static void StopTiming(ManagedDownload item)
    {
        if (item.IsTiming)
        {
            item.ActiveSeconds += (DateTime.UtcNow - item.ResumeUtc).TotalSeconds;
            item.IsTiming = false;
        }
    }

    private static void CleanupDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }

    public void SaveToDisk()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.AppDataRoot);
            List<DownloadRecord> records;
            lock (_lk)
            {
                records = _items.Select(i => i.Record).ToList();
            }

            string json = JsonSerializer.Serialize(records, FluxJsonContext.Default.ListDownloadRecord);
            string tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch { }
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(StorePath)) return;
        try
        {
            string json = File.ReadAllText(StorePath);
            var records = JsonSerializer.Deserialize(json, FluxJsonContext.Default.ListDownloadRecord);
            if (records == null) return;

            lock (_lk)
            {
                _items.Clear();
                _byId.Clear();

                foreach (var rec in records)
                {
                    if (string.IsNullOrWhiteSpace(rec.Id))
                        rec.Id = Guid.NewGuid().ToString("N")[..12];
                    if (string.IsNullOrWhiteSpace(rec.TempDir))
                        rec.TempDir = Path.Combine(FastEngine.BaseTempRoot, rec.Id);
                    rec.Headers ??= new DownloadHeaders();
                    rec.Segments ??= new List<SegmentState>();

                    // Recover any download interrupted by crash/power loss
                    if (rec.Status is DownloadStatus.Downloading or DownloadStatus.Pausing or DownloadStatus.Probing or DownloadStatus.Merging)
                    {
                        if (rec.RangesSupported && rec.Segments.Count > 0 && Directory.Exists(rec.TempDir))
                        {
                            // Re-verify chunk sizes on disk
                            long verified = 0;
                            foreach (var s in rec.Segments)
                            {
                                long actual = File.Exists(s.ChunkFile) ? new FileInfo(s.ChunkFile).Length : 0;
                                long maxLen = s.End - s.Start;
                                if (actual > maxLen) actual = maxLen;
                                s.Pos = s.Start + actual;
                                verified += actual;
                            }
                            rec.DownloadedBytes = verified;
                            rec.Status = DownloadStatus.Paused;
                        }
                        else
                        {
                            rec.Status = DownloadStatus.Queued;
                            rec.DownloadedBytes = 0;
                            rec.Segments.Clear();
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
            var legacy = JsonSerializer.Deserialize(json, FluxJsonContext.Default.ListLegacyQueuedDownload);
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
