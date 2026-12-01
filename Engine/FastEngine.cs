using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDM.Engine;

public enum EngineState
{
    Idle = 0,
    Downloading = 1,
    Pausing = 2,
    Paused = 3,
    Merging = 4,
    Completed = 5,
    Cancelled = 6,
    Failed = 7
}

public readonly record struct FileProbeInfo(long Total, bool Ranges, string Name);

internal sealed class Segment
{
    public int Id;
    public long Start;
    public long Pos;
    public long End;
    public string ChunkFile = string.Empty;
    public double Rate;
    public int SlowStrikes;
    public bool InUse;
}

internal sealed class RestartSegmentException : Exception { }

public sealed class FastEngine
{
    private const int MinSplit = 2 * 1024 * 1024;      // 2 MB minimum split half
    private const int NetBufSize = 256 * 1024;         // 256 KB network read buffer
    private const int DiskBufSize = 512 * 1024;        // 512 KB FileStream buffer
    private const int MergeBufSize = 4 * 1024 * 1024;  // 4 MB sequential merge buffer
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";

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
            MaxAutomaticRedirections = 10
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    public static string BaseTempRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDM", "Temp");

    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "download.bin";
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        name = name.Trim(' ', '.');
        return string.IsNullOrWhiteSpace(name) ? "download.bin" : name;
    }

    /// <summary>
    /// Applies a manually entered filename while strictly preserving the original server file extension.
    /// If customName is empty, returns the sanitized server filename unchanged.
    /// </summary>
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

        return safeCustom.TrimEnd('.') + origExt;
    }

    public static async Task<FileProbeInfo> ProbeAsync(string url, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, url);
        rangeReq.Headers.Range = new RangeHeaderValue(0, 0);

        HttpResponseMessage resp = await SharedClient.SendAsync(
            rangeReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
        {
            resp.Dispose();
            using var plainReq = new HttpRequestMessage(HttpMethod.Get, url);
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
    private readonly string _tempDir;
    private readonly long _total;
    private readonly bool _ranges;
    private int _maxConn;
    private int _nextSegId;

    private readonly List<Segment> _segs = new();
    private readonly object _lk = new();
    private CancellationTokenSource? _runCts;

    private long _done;
    private long _mergedBytes;
    private int _active;
    private int _restarts;
    private volatile int _state = (int)EngineState.Idle;

    public volatile bool Cancel;
    public volatile bool Paused;
    public volatile string? Error;

    public EngineState State
    {
        get => (EngineState)_state;
        private set => _state = (int)value;
    }

    public string? FinalPath { get; private set; }
    public string TempDir => _tempDir;
    public long Done => Interlocked.Read(ref _done);
    public long MergedBytes => Interlocked.Read(ref _mergedBytes);
    public long Total => _total;
    public int Active => Volatile.Read(ref _active);
    public int Restarts => Volatile.Read(ref _restarts);
    public bool RangesSupported => _ranges;
    public int ChunkCount { get { lock (_lk) return _segs.Count; } }

    public FastEngine(string url, string destPath, long total, bool ranges, int conn)
    {
        _url = url;
        _destPath = destPath;
        _total = total;
        _ranges = ranges && total > 0;
        _maxConn = _ranges ? Math.Max(1, conn) : 1;
        _runId = Guid.NewGuid().ToString("N")[..12];
        _tempDir = Path.Combine(BaseTempRoot, _runId);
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

    private string MakeChunkPath(int id) => Path.Combine(_tempDir, $"seg_{id:D4}.part");

    public void Start()
    {
        Directory.CreateDirectory(_tempDir);
        lock (_lk)
        {
            _segs.Clear();
            _nextSegId = 0;
            if (!_ranges)
            {
                int id = _nextSegId++;
                _segs.Add(new Segment
                {
                    Id = id,
                    Start = 0,
                    Pos = 0,
                    End = _total > 0 ? _total : long.MaxValue,
                    ChunkFile = MakeChunkPath(id)
                });
            }
            else
            {
                long chunk = (_total + _maxConn - 1) / _maxConn;
                for (int i = 0; i < _maxConn; i++)
                {
                    long st = i * chunk;
                    long en = Math.Min(st + chunk, _total);
                    if (st >= en) break;
                    int id = _nextSegId++;
                    _segs.Add(new Segment
                    {
                        Id = id,
                        Start = st,
                        Pos = st,
                        End = en,
                        ChunkFile = MakeChunkPath(id)
                    });
                }
            }
        }
        LaunchWorkers(_maxConn);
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
        _maxConn = Math.Max(1, newConn);

        long verifiedDone = 0;
        lock (_lk)
        {
            foreach (var s in _segs)
            {
                long actual = 0;
                if (File.Exists(s.ChunkFile))
                {
                    actual = new FileInfo(s.ChunkFile).Length;
                    long maxLen = s.End - s.Start;
                    if (actual > maxLen) actual = maxLen;
                }
                s.Pos = s.Start + actual;
                s.InUse = false;
                s.Rate = 0;
                s.SlowStrikes = 0;
                verifiedDone += actual;
            }
        }
        Interlocked.Exchange(ref _done, verifiedDone);
        LaunchWorkers(_maxConn);
    }

    public void Stop()
    {
        Cancel = true;
        Paused = false;
        CancelActiveToken();
        if (Volatile.Read(ref _active) == 0 && State == EngineState.Paused)
        {
            CleanupTemp();
            State = EngineState.Cancelled;
        }
    }

    private void CancelActiveToken()
    {
        CancellationTokenSource? cts;
        lock (_lk) { cts = _runCts; }
        try { cts?.Cancel(); } catch { }
    }

    private void LaunchWorkers(int workerCount)
    {
        if (!_ranges) workerCount = 1;

        int unfinished = 0;
        lock (_lk)
        {
            foreach (var s in _segs)
            {
                if (s.Pos < s.End) unfinished++;
            }
        }
        if (unfinished == 0)
        {
            _ = Task.Run(OnWorkersStopped);
            return;
        }

        CancellationToken token;
        lock (_lk)
        {
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
        }

        State = EngineState.Downloading;
        Interlocked.Exchange(ref _active, workerCount);

        for (int i = 0; i < workerCount; i++)
        {
            _ = Task.Run(() => RunWorkerAsync(token));
        }
    }

    private bool IsSlow(Segment me)
    {
        lock (_lk)
        {
            double sum = 0;
            int cnt = 0;
            foreach (var s in _segs)
            {
                if (s == me || !s.InUse || s.End - s.Pos <= 0 || s.Rate <= 0) continue;
                sum += s.Rate;
                cnt++;
            }
            if (cnt == 0) return false;
            double avg = sum / cnt;
            return avg > 150 * 1024 && me.Rate < avg * 0.2;
        }
    }

    private Segment? PickWork()
    {
        lock (_lk)
        {
            Segment? pick = null;
            long bestRem = 0;
            foreach (var s in _segs)
            {
                if (s.InUse) continue;
                long rem = s.End - s.Pos;
                if (rem > bestRem)
                {
                    bestRem = rem;
                    pick = s;
                }
            }
            if (pick != null)
            {
                pick.InUse = true;
                return pick;
            }

            if (!_ranges) return null;

            Segment? victim = null;
            long best = 0;
            foreach (var s in _segs)
            {
                long rem = s.End - s.Pos;
                if (rem > best)
                {
                    best = rem;
                    victim = s;
                }
            }
            if (victim == null || best < 2 * MinSplit) return null;

            long mid = victim.Pos + best / 2;
            int id = _nextSegId++;
            var ns = new Segment
            {
                Id = id,
                Start = mid,
                Pos = mid,
                End = victim.End,
                ChunkFile = MakeChunkPath(id),
                InUse = true
            };
            victim.End = mid;
            _segs.Add(ns);
            return ns;
        }
    }

    private async Task RunWorkerAsync(CancellationToken token)
    {
        try
        {
            while (!Cancel && !Paused && !token.IsCancellationRequested)
            {
                var seg = PickWork();
                if (seg == null) break;
                try
                {
                    await DownloadSegmentAsync(seg, token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lk)
                    {
                        seg.InUse = false;
                        seg.Rate = 0;
                        seg.SlowStrikes = 0;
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

    private async Task DownloadSegmentAsync(Segment seg, CancellationToken token)
    {
        int attempt = 0;
        byte[] buf = new byte[NetBufSize];

        while (!Cancel && !Paused && !token.IsCancellationRequested)
        {
            long diskLen = File.Exists(seg.ChunkFile) ? new FileInfo(seg.ChunkFile).Length : 0;
            long pos, end;
            lock (_lk)
            {
                long maxLen = seg.End - seg.Start;
                if (diskLen > maxLen) diskLen = maxLen;
                long expected = seg.Pos - seg.Start;
                if (diskLen < expected)
                {
                    Interlocked.Add(ref _done, diskLen - expected);
                    seg.Pos = seg.Start + diskLen;
                }
                pos = seg.Pos;
                end = seg.End;
            }
            if (pos >= end) return;

            long reqEnd = end;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _url);
                if (_ranges)
                {
                    req.Headers.Range = new RangeHeaderValue(pos, reqEnd - 1);
                }

                using var resp = await SharedClient.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if (_ranges && resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException("Server ignored the range request.");

                resp.EnsureSuccessStatusCode();

                await using var st = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var fs = new FileStream(
                    seg.ChunkFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read,
                    DiskBufSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

                long localPos = pos - seg.Start;
                fs.Seek(localPos, SeekOrigin.Begin);
                if (fs.Length > localPos) fs.SetLength(localPos);

                lock (_lk)
                {
                    seg.Rate = 0;
                    seg.SlowStrikes = 0;
                }

                var sw = Stopwatch.StartNew();
                long winStartMs = 0;
                long winBytes = 0;

                while (!Cancel && !Paused && !token.IsCancellationRequested)
                {
                    int want;
                    lock (_lk)
                    {
                        long rem = seg.End - seg.Pos;
                        if (rem <= 0) break;
                        want = (int)Math.Min(buf.Length, rem);
                    }

                    int n = await st.ReadAsync(buf.AsMemory(0, want), token)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(20), token)
                        .ConfigureAwait(false);

                    if (n <= 0) break;

                    long eff;
                    lock (_lk)
                    {
                        eff = Math.Min(n, seg.End - seg.Pos);
                        if (eff > 0) seg.Pos += eff;
                    }
                    if (eff <= 0) break;

                    await fs.WriteAsync(buf.AsMemory(0, (int)eff), token).ConfigureAwait(false);
                    Interlocked.Add(ref _done, eff);
                    winBytes += eff;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - winStartMs >= 2000)
                    {
                        double rate = winBytes * 1000.0 / (nowMs - winStartMs);
                        lock (_lk) { seg.Rate = rate; }
                        winBytes = 0;
                        winStartMs = nowMs;

                        long remBytes;
                        lock (_lk) { remBytes = seg.End - seg.Pos; }

                        if (_ranges && nowMs > 6000 && remBytes > MinSplit)
                        {
                            if (IsSlow(seg))
                            {
                                seg.SlowStrikes++;
                                if (seg.SlowStrikes >= 2)
                                {
                                    seg.SlowStrikes = 0;
                                    throw new RestartSegmentException();
                                }
                            }
                            else
                            {
                                seg.SlowStrikes = 0;
                            }
                        }
                    }
                }

                await fs.FlushAsync(CancellationToken.None).ConfigureAwait(false);

                if (Cancel || Paused || token.IsCancellationRequested) return;
                lock (_lk)
                {
                    if (seg.Pos >= seg.End) return;
                }
                if (!_ranges) return;
                throw new IOException("Connection closed early.");
            }
            catch (OperationCanceledException) when (Cancel || Paused || token.IsCancellationRequested)
            {
                return;
            }
            catch (RestartSegmentException)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return;
                Interlocked.Increment(ref _restarts);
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

    private bool AllSegmentsComplete()
    {
        lock (_lk)
        {
            if (_segs.Count == 0) return false;
            if (!_ranges) return !Cancel && !Paused && Error == null;
            foreach (var s in _segs)
            {
                if (s.Pos < s.End) return false;
            }
            return true;
        }
    }

    private void OnWorkersStopped()
    {
        if (Cancel && Error == null)
        {
            CleanupTemp();
            State = EngineState.Cancelled;
            return;
        }
        if (Error != null)
        {
            CleanupTemp();
            State = EngineState.Failed;
            return;
        }
        if (Paused && !AllSegmentsComplete())
        {
            State = EngineState.Paused;
            return;
        }
        MergeFiles();
    }

    private void MergeFiles()
    {
        State = EngineState.Merging;
        Interlocked.Exchange(ref _mergedBytes, 0);
        string partPath = $"{_destPath}.{_runId}.fdpart";

        try
        {
            List<Segment> ordered;
            lock (_lk) { ordered = new List<Segment>(_segs); }
            ordered.Sort((a, b) => a.Start.CompareTo(b.Start));

            if (_ranges && _total > 0)
            {
                long cursor = 0;
                foreach (var s in ordered)
                {
                    if (s.Start != cursor || s.Pos < s.End)
                        throw new IOException("Segment integrity check failed.");
                    cursor = s.End;
                }
                if (cursor != _total)
                    throw new IOException("Total size mismatch after download.");
            }

            if (ordered.Count == 1)
            {
                string? srcRoot = Path.GetPathRoot(ordered[0].ChunkFile);
                string? dstRoot = Path.GetPathRoot(_destPath);
                if (string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                {
                    string target = GetUniquePath(_destPath);
                    if (File.Exists(ordered[0].ChunkFile))
                        File.Move(ordered[0].ChunkFile, target);
                    else
                        File.Create(target).Close();
                    FinalPath = target;
                    Interlocked.Exchange(ref _mergedBytes, Done);
                    CleanupTemp();
                    State = EngineState.Completed;
                    return;
                }
            }

            byte[] buf = new byte[MergeBufSize];
            using (var outFs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                if (_total > 0) outFs.SetLength(_total);
                foreach (var s in ordered)
                {
                    if (Cancel) break;
                    long expected = _ranges ? (s.End - s.Start) : long.MaxValue;
                    if (expected <= 0) continue;

                    using var inFs = new FileStream(s.ChunkFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
                    long remaining = expected;
                    while (remaining > 0 && !Cancel)
                    {
                        int toRead = (int)Math.Min(buf.Length, remaining);
                        int n = inFs.Read(buf, 0, toRead);
                        if (n <= 0) break;
                        outFs.Write(buf, 0, n);
                        Interlocked.Add(ref _mergedBytes, n);
                        if (_ranges) remaining -= n;
                    }
                    if (!Cancel && _ranges && remaining > 0)
                        throw new IOException("Chunk file truncated during merge.");
                }
                outFs.Flush();
            }

            if (Cancel)
            {
                if (File.Exists(partPath)) File.Delete(partPath);
                CleanupTemp();
                State = EngineState.Cancelled;
                return;
            }

            string finalTarget = GetUniquePath(_destPath);
            File.Move(partPath, finalTarget);
            FinalPath = finalTarget;
            CleanupTemp();
            State = EngineState.Completed;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            CleanupTemp();
            Error = "Merge failed: " + ex.Message;
            State = EngineState.Failed;
        }
    }

    public void CleanupTemp()
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}
