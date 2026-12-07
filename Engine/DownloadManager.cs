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
    public YtDlpRunner? YtDlp { get; set; }
    public CancellationTokenSource? ProbeCts { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public double YtDlpPercent { get; set; }
    public double YtDlpEtaSeconds { get; set; } = -1;
    public string? LiveStatusOverride { get; set; }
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
        bool startImmediately,
        bool? adaptiveOverride = null,
        bool? useYtDlpOverride = null,
        string? ytDlpQuality = null)
    {
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = Settings.DefaultSaveDir;

        bool useYtDlp = useYtDlpOverride ?? YtDlpDetector.IsStreamingUrl(url);
        string quality = string.IsNullOrWhiteSpace(ytDlpQuality) ? Settings.DefaultYtDlpQuality : ytDlpQuality;

        string id = Guid.NewGuid().ToString("N")[..12];
        var record = new DownloadRecord
        {
            Id = id,
            Url = url.Trim(),
            SaveDir = saveDir.Trim(),
            CustomFileName = customFileName?.Trim() ?? string.Empty,
            ResolvedFileName = string.Empty,
            Connections = Math.Clamp(connections, 1, 32),
            AdaptiveConnections = adaptiveOverride ?? Settings.AdaptiveConnections,
            UseYtDlp = useYtDlp,
            YtDlpQuality = quality,
            RangesSupported = useYtDlp, // yt-dlp supports --continue pause/resume
            Category = useYtDlp
                ? (string.Equals(quality, "audio", StringComparison.OrdinalIgnoreCase) ? "Music" : "Video")
                : FastEngine.DetectCategory(customFileName),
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

        if (item.Record.UseYtDlp)
        {
            _ = Task.Run(() => StartYtDlpAsync(item));
            return;
        }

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

        var runner = new YtDlpRunner(rec.Url, rec.SaveDir, rec.CustomFileName, rec.YtDlpQuality, rec.Headers);
        item.YtDlp = runner;

        runner.StatusMessage += msg =>
        {
            item.LiveStatusOverride = msg;
            ListChanged?.Invoke();
        };

        runner.TitleResolved += title =>
        {
            rec.ResolvedFileName = title;
            rec.Category = FastEngine.DetectCategory(title);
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
            rec.Status = DownloadStatus.Completed;
            SaveToDisk();
            StartNextQueuedIfCapacity();
        }
        else if (finalStatus == DownloadStatus.Paused)
        {
            rec.Status = DownloadStatus.Paused;
            SaveToDisk();
        }
        else if (finalStatus == DownloadStatus.Cancelled)
        {
            rec.DownloadedBytes = 0;
            item.YtDlpPercent = 0;
            rec.Status = DownloadStatus.Cancelled;
            SaveToDisk();
            StartNextQueuedIfCapacity();
        }
        else
        {
            rec.Error = runner.Error ?? "yt-dlp download failed.";
            rec.Status = DownloadStatus.Failed;
            SaveToDisk();
            StartNextQueuedIfCapacity();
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
            if (!hasPersistedPart)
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
                rec.Blocks.Clear();
                rec.PartFilePath = Path.Combine(rec.SaveDir, $"{finalName}.{rec.Id}.fdpart");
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
                rec.AdaptiveConnections,
                rec.Headers,
                existingRunId: rec.Id,
                existingPartPath: rec.PartFilePath);

            engine.StateChanged += newState => OnEngineStateChanged(item, engine, newState);

            item.Engine = engine;
            item.Samples.Clear();
            item.Samples.Enqueue((DateTime.UtcNow, rec.DownloadedBytes));
            item.ResumeUtc = DateTime.UtcNow;
            item.IsTiming = true;

            rec.Status = DownloadStatus.Downloading;
            SaveToDisk();
            ListChanged?.Invoke();

            if (hasPersistedPart)
                engine.StartFromPersisted(rec.Blocks, conn);
            else
                engine.StartFresh();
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
                rec.Blocks = engine.ExportBlocks();
                rec.Status = DownloadStatus.Paused;
                SaveToDisk();
                break;

            case EngineState.Finalizing:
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
                rec.Blocks.Clear();
                rec.Status = DownloadStatus.Completed;
                item.Engine = null;
                SaveToDisk();
                StartNextQueuedIfCapacity();
                break;

            case EngineState.Cancelled:
                StopTiming(item);
                item.SpeedBytesPerSec = 0;
                rec.DownloadedBytes = 0;
                rec.Blocks.Clear();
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
                    rec.Blocks = engine.ExportBlocks();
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

        if (item.YtDlp != null)
        {
            item.Record.Status = DownloadStatus.Pausing;
            item.YtDlp.Pause();
            ListChanged?.Invoke();
            return;
        }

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

        if (item.YtDlp != null)
        {
            item.YtDlp.Cancel();
            ListChanged?.Invoke();
            return;
        }

        try { item.ProbeCts?.Cancel(); } catch { }

        if (item.Engine != null)
        {
            item.Engine.Stop();
        }
        else
        {
            DeleteFileQuietly(item.Record.PartFilePath);
            item.Record.DownloadedBytes = 0;
            item.Record.Blocks.Clear();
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

        if (item.YtDlp != null)
        {
            item.YtDlp.Cancel();
        }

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

        if (deleteFileFromDisk && !string.IsNullOrWhiteSpace(item.Record.FinalPath))
        {
            DeleteFileQuietly(item.Record.FinalPath);
        }

        lock (_lk)
        {
            _items.Remove(item);
            _byId.Remove(id);
        }

        SaveToDisk();
        ListChanged?.Invoke();
    }

    public int CountCompleted()
    {
        lock (_lk) return _items.Count(i => i.Record.Status == DownloadStatus.Completed);
    }

    public int CountQueued()
    {
        lock (_lk) return _items.Count(i => i.Record.Status == DownloadStatus.Queued);
    }

    public void ClearCompleted(bool alsoDeleteFilesFromDisk)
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
            DeleteFileQuietly(p);

        if (changed)
        {
            SaveToDisk();
            ListChanged?.Invoke();
        }
    }

    public void StartQueue() => StartNextQueuedIfCapacity();

    private void StartNextQueuedIfCapacity()
    {
        List<string> toStart = new();
        lock (_lk)
        {
            int activeCount = _items.Count(i =>
                i.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging);

            int slots = Math.Max(0, Settings.MaxConcurrentDownloads - activeCount);
            if (slots <= 0) return;

            foreach (var item in _items.Where(i => i.Record.Status == DownloadStatus.Queued).Reverse())
            {
                toStart.Add(item.Record.Id);
                if (toStart.Count >= slots) break;
            }
        }

        foreach (string id in toStart)
            StartOrResume(id);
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

            var eng = item.Engine;
            if (eng == null) continue;

            if (eng.State == EngineState.Downloading)
            {
                long done = eng.Done;
                item.Record.DownloadedBytes = done;

                item.Samples.Enqueue((now, done));
                while (item.Samples.Count > 1 && (now - item.Samples.Peek().Time).TotalSeconds > 5)
                    item.Samples.Dequeue();

                var oldest = item.Samples.Peek();
                double dt = (now - oldest.Time).TotalSeconds;
                item.SpeedBytesPerSec = dt > 0 ? Math.Max(0, (done - oldest.Bytes) / dt) : 0;
            }
            else if (eng.State == EngineState.Finalizing)
            {
                item.SpeedBytesPerSec = 0;
            }
        }
    }

    public void PauseAllAndSaveForShutdown()
    {
        List<ManagedDownload> snapshot = GetSnapshot();
        var activeEngines = new List<(ManagedDownload Item, FastEngine Engine)>();

        foreach (var item in snapshot)
        {
            if (item.YtDlp != null)
            {
                item.YtDlp.Pause();
                item.Record.Status = DownloadStatus.Paused;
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

        var deadline = DateTime.UtcNow.AddSeconds(2.5);
        while (activeEngines.Any(x => x.Engine.Active > 0) && DateTime.UtcNow < deadline)
            Thread.Sleep(40);

        foreach (var (item, eng) in activeEngines)
        {
            item.Record.DownloadedBytes = eng.Done;
            if (eng.RangesSupported)
            {
                item.Record.Blocks = eng.ExportBlocks();
                item.Record.Status = DownloadStatus.Paused;
            }
            else
            {
                item.Record.Status = DownloadStatus.Queued;
                item.Record.DownloadedBytes = 0;
                item.Record.Blocks.Clear();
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
                    rec.Headers ??= new DownloadHeaders();
                    rec.Blocks ??= new List<BlockState>();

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
