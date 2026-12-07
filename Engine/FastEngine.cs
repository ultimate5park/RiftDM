using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FluxDM.Engine;

public enum EngineState
{
    Idle = 0,
    Downloading = 1,
    Pausing = 2,
    Paused = 3,
    Finalizing = 4,
    Completed = 5,
    Cancelled = 6,
    Failed = 7
}

public readonly record struct FileProbeInfo(long Total, bool Ranges, string Name);

internal sealed class WorkBlock
{
    public int Index;
    public long Start;
    public long Pos;
    public long End;
    public bool InUse;
}

internal sealed class RestartBlockException : Exception { }

internal sealed class ServerRateLimitException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public ServerRateLimitException(HttpStatusCode code) : base($"Server returned {(int)code}")
    {
        StatusCode = code;
    }
}

/// <summary>
/// Step 2 High-Throughput Engine:
/// - Writes directly at offsets into a single NTFS sparse .fdpart file (zero merge step, zero NTFS zero-fill stall)
/// - Fixed 8 MB block pool handed out over reused keep-alive HTTP/1.1 & HTTP/2 connections
/// - Adaptive connection scaling (ramps up to 32 while throughput improves, backs off on 429/403/503)
/// </summary>
public sealed class FastEngine
{
    public const int BlockSize = 8 * 1024 * 1024;          // 8 MB fixed block size
    private const int NetBufSize = 256 * 1024;             // 256 KB network read buffer
    private const int MaxAdaptiveConnections = 32;
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HttpClient SharedClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseCookies = false
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "download.bin";

        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        name = name.Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) return "download.bin";

        string stem = name;
        int dotIdx = name.IndexOf('.');
        if (dotIdx > 0) stem = name[..dotIdx];
        if (ReservedWindowsNames.Contains(stem))
        {
            name = "_" + name;
        }

        if (name.Length > 200)
        {
            string ext = Path.GetExtension(name);
            string baseName = Path.GetFileNameWithoutExtension(name);
            int maxBase = Math.Max(1, 200 - ext.Length);
            name = baseName[..Math.Min(baseName.Length, maxBase)] + ext;
        }

        return name;
    }

    public static string ApplyCustomFileName(string? customName, string serverFileName)
    {
        string safeServer = SanitizeFileName(serverFileName);
        if (string.IsNullOrWhiteSpace(customName))
            return safeServer;

        string safeCustom = SanitizeFileName(customName);
        string origExt = Path.GetExtension(safeServer);

        if (string.IsNullOrEmpty(origExt))
            return safeCustom;

        if (safeCustom.EndsWith(origExt, StringComparison.OrdinalIgnoreCase))
            return safeCustom;

        return SanitizeFileName(safeCustom.TrimEnd('.') + origExt);
    }

    public static string DetectCategory(string? fileName)
    {
        string ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".m4v" or ".ts" => "Video",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".zst" or ".iso" => "Compressed",
            ".exe" or ".msi" or ".msix" or ".appx" or ".bat" or ".cmd" or ".apk" or ".dmg" or ".deb" => "Programs",
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".csv" or ".epub" => "Documents",
            ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a" or ".opus" or ".wma" => "Music",
            _ => "Other"
        };
    }

    public static void EnsureSufficientDiskSpace(string folderPath, long requiredBytes, string label)
    {
        if (requiredBytes <= 0) return;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folderPath));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            long needed = requiredBytes + 32L * 1024 * 1024;
            if (drive.AvailableFreeSpace < needed)
            {
                throw new IOException(
                    $"Insufficient free space on {drive.Name} ({label}): need {FormatBytes(needed)}, available {FormatBytes(drive.AvailableFreeSpace)}.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch { }
    }

    private static string FormatBytes(long b)
    {
        if (b >= 1024L * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024L * 1024) return $"{b / (1024d * 1024):N1} MB";
        if (b >= 1024L) return $"{b / 1024d:N1} KB";
        return $"{b} B";
    }

    private static void ApplyHeaders(HttpRequestMessage req, DownloadHeaders? headers)
    {
        string ua = !string.IsNullOrWhiteSpace(headers?.UserAgent)
            ? headers.UserAgent!
            : DefaultUserAgent;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);

        if (!string.IsNullOrWhiteSpace(headers?.Referer))
            req.Headers.TryAddWithoutValidation("Referer", headers.Referer.Trim());

        if (!string.IsNullOrWhiteSpace(headers?.Cookie))
            req.Headers.TryAddWithoutValidation("Cookie", headers.Cookie.Trim());

        if (headers?.CustomHeaders != null)
        {
            foreach (var kv in headers.CustomHeaders)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                if (string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                req.Headers.TryAddWithoutValidation(kv.Key.Trim(), kv.Value ?? string.Empty);
            }
        }
    }

    public static async Task<FileProbeInfo> ProbeAsync(string url, DownloadHeaders? headers = null, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(rangeReq, headers);
        rangeReq.Headers.Range = new RangeHeaderValue(0, 0);

        HttpResponseMessage resp = await SharedClient.SendAsync(
            rangeReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
        {
            resp.Dispose();
            using var plainReq = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(plainReq, headers);
            resp = await SharedClient.SendAsync(
                plainReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
        }

        using (resp)
        {
            long total = -1;
            bool ranges = false;

            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                ranges = true;
                total = resp.Content.Headers.ContentRange?.Length ?? -1;
            }
            else
            {
                total = resp.Content.Headers.ContentLength ?? -1;
                if (resp.Headers.AcceptRanges.Contains("bytes") && total > 0)
                {
                    ranges = true;
                }
            }

            string? name = null;
            var cd = resp.Content.Headers.ContentDisposition;
            if (cd != null)
            {
                name = cd.FileNameStar ?? cd.FileName;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    name = name.Trim('"', ' ');
                    try { name = Uri.UnescapeDataString(name); } catch { }
                    name = Path.GetFileName(name);
                }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
                string raw = Path.GetFileName(finalUri.AbsolutePath);
                try { raw = Uri.UnescapeDataString(raw); } catch { }
                name = raw;
            }

            return new FileProbeInfo(total, ranges && total > 0, SanitizeFileName(name));
        }
    }

    private readonly string _url;
    private readonly string _destPath;
    private readonly string _runId;
    private readonly string _partPath;
    private readonly long _total;
    private readonly bool _ranges;
    private readonly bool _adaptive;
    private readonly DownloadHeaders _headers;

    private int _targetConn;
    private int _nextWorkerId;
    private readonly List<WorkBlock> _blocks = new();
    private readonly Dictionary<int, double> _workerRates = new();
    private readonly object _lk = new();

    private SafeFileHandle? _writeHandle;
    private CancellationTokenSource? _runCts;

    private long _done;
    private int _active;
    private int _restarts;
    private int _rateLimitHits;
    private bool _isSparse;
    private volatile int _state = (int)EngineState.Idle;

    public volatile bool Cancel;
    public volatile bool Paused;
    public volatile string? Error;

    public event Action<EngineState>? StateChanged;

    public EngineState State
    {
        get => (EngineState)_state;
        private set
        {
            int prev = Interlocked.Exchange(ref _state, (int)value);
            if (prev != (int)value)
            {
                StateChanged?.Invoke(value);
            }
        }
    }

    public string? FinalPath { get; private set; }
    public string PartFilePath => _partPath;
    public long Done => Interlocked.Read(ref _done);
    public long Total => _total;
    public int Active => Volatile.Read(ref _active);
    public int TargetConnections => Volatile.Read(ref _targetConn);
    public int Restarts => Volatile.Read(ref _restarts);
    public bool RangesSupported => _ranges;
    public bool IsSparseDirectWrite => _isSparse;
    public int BlockCount { get { lock (_lk) return _blocks.Count; } }

    public FastEngine(
        string url,
        string destPath,
        long total,
        bool ranges,
        int conn,
        bool adaptive = true,
        DownloadHeaders? headers = null,
        string? existingRunId = null,
        string? existingPartPath = null)
    {
        _url = url;
        _destPath = destPath;
        _total = total;
        _ranges = ranges && total > 0;
        _adaptive = _ranges && adaptive;
        _targetConn = _ranges ? Math.Clamp(conn, 1, MaxAdaptiveConnections) : 1;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _runId = string.IsNullOrWhiteSpace(existingRunId)
            ? Guid.NewGuid().ToString("N")[..12]
            : existingRunId;
        _partPath = string.IsNullOrWhiteSpace(existingPartPath)
            ? $"{_destPath}.{_runId}.fdpart"
            : existingPartPath;
    }

    public List<BlockState> ExportBlocks()
    {
        lock (_lk)
        {
            var list = new List<BlockState>(_blocks.Count);
            foreach (var b in _blocks)
            {
                list.Add(new BlockState
                {
                    Index = b.Index,
                    Start = b.Start,
                    Pos = b.Pos,
                    End = b.End
                });
            }
            return list;
        }
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 2;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{name}_{n}{ext}");
            n++;
        } while (File.Exists(candidate));
        return candidate;
    }

    private void OpenSparsePartFile(bool isResume)
    {
        CloseWriteHandle();

        string? dir = Path.GetDirectoryName(_partPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        FileMode mode = (isResume && File.Exists(_partPath)) ? FileMode.Open : FileMode.Create;
        using (var fs = new FileStream(_partPath, mode, FileAccess.ReadWrite, FileShare.ReadWrite, 4096))
        {
            _isSparse = SparseFileHelper.TrySetSparse(fs);
            if (_total > 0 && fs.Length != _total)
            {
                fs.SetLength(_total);
            }
        }

        _writeHandle = File.OpenHandle(
            _partPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    private void CloseWriteHandle()
    {
        SafeFileHandle? h;
        lock (_lk)
        {
            h = _writeHandle;
            _writeHandle = null;
        }
        if (h != null)
        {
            try
            {
                RandomAccess.FlushToDisk(h);
            }
            catch { }
            try
            {
                h.Dispose();
            }
            catch { }
        }
    }

    public void StartFresh()
    {
        string? destDir = Path.GetDirectoryName(_destPath);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
            EnsureSufficientDiskSpace(destDir, _total, "destination");
        }

        OpenSparsePartFile(isResume: false);

        lock (_lk)
        {
            _blocks.Clear();
            if (!_ranges)
            {
                _blocks.Add(new WorkBlock
                {
                    Index = 0,
                    Start = 0,
                    Pos = 0,
                    End = _total > 0 ? _total : long.MaxValue
                });
            }
            else
            {
                int count = (int)((_total + BlockSize - 1) / BlockSize);
                for (int i = 0; i < count; i++)
                {
                    long st = (long)i * BlockSize;
                    long en = Math.Min(st + BlockSize, _total);
                    _blocks.Add(new WorkBlock
                    {
                        Index = i,
                        Start = st,
                        Pos = st,
                        End = en
                    });
                }
            }
        }

        Interlocked.Exchange(ref _done, 0);
        LaunchWorkers(_targetConn);
    }

    public void StartFromPersisted(List<BlockState> persistedBlocks, int connections)
    {
        if (!_ranges || persistedBlocks == null || persistedBlocks.Count == 0 || !File.Exists(_partPath))
        {
            StartFresh();
            return;
        }

        _targetConn = Math.Clamp(connections, 1, MaxAdaptiveConnections);
        long verifiedDone = 0;

        lock (_lk)
        {
            _blocks.Clear();
            foreach (var pb in persistedBlocks)
            {
                long pos = Math.Clamp(pb.Pos, pb.Start, pb.End);
                _blocks.Add(new WorkBlock
                {
                    Index = pb.Index,
                    Start = pb.Start,
                    Pos = pos,
                    End = pb.End,
                    InUse = false
                });
                verifiedDone += (pos - pb.Start);
            }
        }

        long remaining = Math.Max(0, _total - verifiedDone);
        string? destDir = Path.GetDirectoryName(_destPath);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
            EnsureSufficientDiskSpace(destDir, remaining, "destination");
        }

        OpenSparsePartFile(isResume: true);
        Interlocked.Exchange(ref _done, verifiedDone);
        LaunchWorkers(_targetConn);
    }

    public void Pause()
    {
        if (!_ranges || State != EngineState.Downloading) return;
        Paused = true;
        State = EngineState.Pausing;
        CancelActiveToken();
    }

    public void Resume(int newConn)
    {
        if (!_ranges || State != EngineState.Paused) return;
        Paused = false;
        Error = null;
        _rateLimitHits = 0;
        _targetConn = Math.Clamp(newConn, 1, MaxAdaptiveConnections);

        long verifiedDone = 0;
        lock (_lk)
        {
            foreach (var b in _blocks)
            {
                b.Pos = Math.Clamp(b.Pos, b.Start, b.End);
                b.InUse = false;
                verifiedDone += (b.Pos - b.Start);
            }
        }

        if (_writeHandle == null || _writeHandle.IsClosed)
        {
            OpenSparsePartFile(isResume: true);
        }

        Interlocked.Exchange(ref _done, verifiedDone);
        LaunchWorkers(_targetConn);
    }

    public void Stop()
    {
        Cancel = true;
        Paused = false;
        CancelActiveToken();
        if (Volatile.Read(ref _active) == 0 && (State == EngineState.Paused || State == EngineState.Idle))
        {
            CloseWriteHandle();
            DeletePartFile();
            State = EngineState.Cancelled;
        }
    }

    private void CancelActiveToken()
    {
        CancellationTokenSource? cts;
        lock (_lk) { cts = _runCts; }
        try { cts?.Cancel(); } catch { }
    }

    private void LaunchWorkers(int initialWorkers)
    {
        if (!_ranges) initialWorkers = 1;

        int unfinished = CountUnfinishedBlocks();
        if (unfinished == 0)
        {
            _ = Task.Run(OnWorkersStopped);
            return;
        }

        int spawnCount = Math.Min(initialWorkers, unfinished);

        CancellationToken token;
        lock (_lk)
        {
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
            _workerRates.Clear();
        }

        State = EngineState.Downloading;
        Interlocked.Exchange(ref _active, spawnCount);

        for (int i = 0; i < spawnCount; i++)
        {
            int wid = Interlocked.Increment(ref _nextWorkerId);
            _ = Task.Run(() => RunWorkerAsync(wid, token));
        }

        if (_adaptive && _ranges)
        {
            _ = Task.Run(() => RunAdaptiveScalerAsync(token));
        }
    }

    private int CountUnfinishedBlocks()
    {
        lock (_lk)
        {
            int count = 0;
            foreach (var b in _blocks)
            {
                if (b.Pos < b.End) count++;
            }
            return count;
        }
    }

    private int CountAvailableBlocks()
    {
        lock (_lk)
        {
            int count = 0;
            foreach (var b in _blocks)
            {
                if (!b.InUse && b.Pos < b.End) count++;
            }
            return count;
        }
    }

    /// <summary>
    /// Adaptive connection controller:
    /// Scales up past initial connections (up to 32) every 3 seconds while aggregate throughput improves
    /// by >= 8% and the server isn't rate-limiting (429/403/503). Automatically backs off if throttled.
    /// </summary>
    private async Task RunAdaptiveScalerAsync(CancellationToken token)
    {
        long prevBytes = Done;
        double prevSpeed = 0;
        int plateauSteps = 0;

        while (!Cancel && !Paused && !token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Cancel || Paused || token.IsCancellationRequested) return;

            long nowBytes = Done;
            double speed = Math.Max(0, (nowBytes - prevBytes) / 3.0);
            prevBytes = nowBytes;

            // If server pushed back with 429/403/503, trim target connections and stop scaling up
            if (Volatile.Read(ref _rateLimitHits) > 0)
            {
                int cur = Volatile.Read(ref _targetConn);
                if (cur > 2)
                {
                    Volatile.Write(ref _targetConn, Math.Max(2, cur / 2));
                }
                return;
            }

            int available = CountAvailableBlocks();
            int currentActive = Volatile.Read(ref _active);
            int currentTarget = Volatile.Read(ref _targetConn);

            if (available <= 1 || currentTarget >= MaxAdaptiveConnections)
                return;

            // First sample establishes baseline; subsequent samples compare throughput gain
            if (prevSpeed <= 0)
            {
                prevSpeed = speed;
                if (speed > 64 * 1024 && currentActive >= currentTarget)
                {
                    SpawnExtraWorkers(Math.Min(2, Math.Min(available - 1, MaxAdaptiveConnections - currentTarget)), token);
                }
                continue;
            }

            if (speed >= prevSpeed * 1.08 && speed > 64 * 1024)
            {
                plateauSteps = 0;
                prevSpeed = speed;
                int add = Math.Min(2, Math.Min(available - 1, MaxAdaptiveConnections - currentTarget));
                if (add > 0)
                {
                    SpawnExtraWorkers(add, token);
                }
            }
            else
            {
                plateauSteps++;
                if (plateauSteps >= 2)
                {
                    // Throughput saturated; stop adding connections
                    return;
                }
            }
        }
    }

    private void SpawnExtraWorkers(int count, CancellationToken token)
    {
        if (count <= 0 || Cancel || Paused || token.IsCancellationRequested) return;

        int newTarget = Math.Min(MaxAdaptiveConnections, Volatile.Read(ref _targetConn) + count);
        Volatile.Write(ref _targetConn, newTarget);

        for (int i = 0; i < count; i++)
        {
            if (Cancel || Paused || token.IsCancellationRequested) return;
            Interlocked.Increment(ref _active);
            int wid = Interlocked.Increment(ref _nextWorkerId);
            _ = Task.Run(() => RunWorkerAsync(wid, token));
        }
    }

    private bool IsWorkerSlow(int workerId, double myRate)
    {
        lock (_lk)
        {
            double sum = 0;
            int cnt = 0;
            foreach (var kv in _workerRates)
            {
                if (kv.Key == workerId || kv.Value <= 0) continue;
                sum += kv.Value;
                cnt++;
            }
            if (cnt == 0) return false;
            double avg = sum / cnt;
            return avg > 150 * 1024 && myRate < avg * 0.2;
        }
    }

    /// <summary>
    /// Hands out the next sequential unassigned 8 MB block so workers reuse keep-alive sockets
    /// cleanly without aborting active connections or splitting mid-stream.
    /// </summary>
    private WorkBlock? ClaimNextBlock()
    {
        lock (_lk)
        {
            // Respect adaptive backoff if target connections was lowered after 429/403
            if (_active > _targetConn)
                return null;

            for (int i = 0; i < _blocks.Count; i++)
            {
                var b = _blocks[i];
                if (!b.InUse && b.Pos < b.End)
                {
                    b.InUse = true;
                    return b;
                }
            }
            return null;
        }
    }

    private async Task RunWorkerAsync(int workerId, CancellationToken token)
    {
        try
        {
            while (!Cancel && !Paused && !token.IsCancellationRequested)
            {
                var block = ClaimNextBlock();
                if (block == null) break;

                try
                {
                    await DownloadBlockAsync(workerId, block, token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lk)
                    {
                        block.InUse = false;
                        _workerRates.Remove(workerId);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!Cancel && !Paused)
            {
                Error = ex.Message;
                Cancel = true;
                CancelActiveToken();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _active) == 0)
            {
                OnWorkersStopped();
            }
        }
    }

    private async Task DownloadBlockAsync(int workerId, WorkBlock block, CancellationToken token)
    {
        int attempt = 0;
        byte[] buf = new byte[NetBufSize];

        while (!Cancel && !Paused && !token.IsCancellationRequested)
        {
            long pos, end;
            lock (_lk)
            {
                pos = block.Pos;
                end = block.End;
            }
            if (pos >= end) return;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _url);
                ApplyHeaders(req, _headers);
                if (_ranges)
                {
                    req.Headers.Range = new RangeHeaderValue(pos, end - 1);
                }

                using var resp = await SharedClient.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable)
                {
                    Interlocked.Increment(ref _rateLimitHits);
                    throw new ServerRateLimitException(resp.StatusCode);
                }

                if (_ranges && resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException("Server ignored the range request.");

                resp.EnsureSuccessStatusCode();

                await using var st = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);

                var handle = _writeHandle ?? throw new IOException("Output file handle is closed.");

                var sw = Stopwatch.StartNew();
                long winStartMs = 0;
                long winBytes = 0;
                int slowStrikes = 0;

                while (!Cancel && !Paused && !token.IsCancellationRequested)
                {
                    long rem = end - pos;
                    if (rem <= 0) break;

                    int want = (int)Math.Min(buf.Length, rem);
                    int n = await st.ReadAsync(buf.AsMemory(0, want), token)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(20), token)
                        .ConfigureAwait(false);

                    if (n <= 0) break;

                    int eff = (int)Math.Min(n, end - pos);
                    if (eff <= 0) break;

                    // Direct offset write into the NTFS sparse .fdpart file — zero seek contention, zero merge needed
                    await RandomAccess.WriteAsync(handle, buf.AsMemory(0, eff), pos, token).ConfigureAwait(false);

                    pos += eff;
                    lock (_lk) { block.Pos = pos; }
                    Interlocked.Add(ref _done, eff);
                    winBytes += eff;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - winStartMs >= 2000)
                    {
                        double rate = winBytes * 1000.0 / (nowMs - winStartMs);
                        lock (_lk) { _workerRates[workerId] = rate; }
                        winBytes = 0;
                        winStartMs = nowMs;

                        // Only restart stalled connections if > 2 MB remains on this 8 MB block
                        if (_ranges && nowMs > 6000 && (end - pos) > 2 * 1024 * 1024)
                        {
                            if (IsWorkerSlow(workerId, rate))
                            {
                                slowStrikes++;
                                if (slowStrikes >= 2)
                                {
                                    throw new RestartBlockException();
                                }
                            }
                            else
                            {
                                slowStrikes = 0;
                            }
                        }
                    }
                }

                if (Cancel || Paused || token.IsCancellationRequested) return;
                if (pos >= end) return;
                if (!_ranges) return;
                throw new IOException("Connection closed early.");
            }
            catch (OperationCanceledException) when (Cancel || Paused || token.IsCancellationRequested)
            {
                return;
            }
            catch (RestartBlockException)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return;
                Interlocked.Increment(ref _restarts);
            }
            catch (ServerRateLimitException)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return;
                // Back off gracefully so surviving workers finish the remaining blocks without failing
                int activeNow = Volatile.Read(ref _active);
                if (activeNow > 1)
                {
                    return;
                }
                attempt++;
                if (attempt >= 5) throw;
                try { await Task.Delay(2000 * attempt, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            catch (Exception)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return;
                attempt++;
                if (!_ranges || attempt >= 5) throw;
                try
                {
                    await Task.Delay(1000 * attempt, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private bool AllBlocksComplete()
    {
        lock (_lk)
        {
            if (_blocks.Count == 0) return false;
            if (!_ranges) return !Cancel && !Paused && Error == null;
            foreach (var b in _blocks)
            {
                if (b.Pos < b.End) return false;
            }
            return true;
        }
    }

    private void OnWorkersStopped()
    {
        if (Cancel && Error == null)
        {
            CloseWriteHandle();
            DeletePartFile();
            State = EngineState.Cancelled;
            return;
        }
        if (Error != null)
        {
            CloseWriteHandle();
            if (!_ranges) DeletePartFile();
            State = EngineState.Failed;
            return;
        }
        if (Paused && !AllBlocksComplete())
        {
            CloseWriteHandle();
            State = EngineState.Paused;
            return;
        }

        FinalizeDirectWriteFile();
    }

    /// <summary>
    /// Instant completion: flushes the sparse .fdpart file and atomically renames it to the final filename.
    /// Zero multi-GB copy/merge overhead!
    /// </summary>
    private void FinalizeDirectWriteFile()
    {
        State = EngineState.Finalizing;
        try
        {
            if (_ranges && _total > 0)
            {
                lock (_lk)
                {
                    long cursor = 0;
                    foreach (var b in _blocks)
                    {
                        if (b.Start != cursor || b.Pos < b.End)
                            throw new IOException("Block integrity verification failed.");
                        cursor = b.End;
                    }
                    if (cursor != _total)
                        throw new IOException("Total size mismatch after download.");
                }
            }

            CloseWriteHandle();

            if (!File.Exists(_partPath))
            {
                if (_total == 0)
                    File.Create(_partPath).Close();
                else
                    throw new IOException("Temporary download file is missing.");
            }

            string finalTarget = GetUniquePath(_destPath);
            File.Move(_partPath, finalTarget);
            FinalPath = finalTarget;
            State = EngineState.Completed;
        }
        catch (Exception ex)
        {
            CloseWriteHandle();
            Error = "Finalization failed: " + ex.Message;
            State = EngineState.Failed;
        }
    }

    public void DeletePartFile()
    {
        CloseWriteHandle();
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (File.Exists(_partPath))
                    File.Delete(_partPath);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}
