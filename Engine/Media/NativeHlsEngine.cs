using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine.Media;

/// <summary>
/// Pure C# HLS (.m3u8) downloader and MP4 remuxer (zero yt-dlp and zero FFmpeg required).
/// Supports master playlists, quality selection, separate audio renditions, #EXT-X-MAP fMP4 init segments,
/// #EXT-X-KEY AES-128-CBC decryption, concurrent segment downloads, SpeedLimiter, and pause/resume.
/// </summary>
public sealed partial class NativeHlsEngine
{
    internal const int MaxPlaylistBytes = 4 * 1024 * 1024;
    internal const int MaxKeyBytes = 4 * 1024;
    internal const int MaxSegmentBytes = 64 * 1024 * 1024;

    [GeneratedRegex(@"([A-Z0-9-]+)=(""[^""]*""|[^,]*)")]
    private static partial Regex AttrRegex();

    private static HttpClient _sharedClient = CreateClient();
    private static HttpClient SharedClient => Volatile.Read(ref _sharedClient);

    static NativeHlsEngine()
    {
        ProxyConfig.Changed += () => Volatile.Write(ref _sharedClient, CreateClient());
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 32,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = false,
            UseCookies = false
        };
        ProxyConfig.ApplyToHandler(handler);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    private readonly string _playlistUrl;
    private readonly string _outputMp4Path;
    private readonly string _tempDir;
    private readonly string _quality;
    private readonly DownloadHeaders _headers;
    private readonly SpeedLimiter _localLimiter = new();

    private CancellationTokenSource? _cts;
    private volatile bool _pauseRequested;
    private volatile bool _cancelRequested;

    private long _downloadedBytes;
    private long _estimatedTotalBytes = -1;
    private double _speedBytesPerSec;
    private double _percent;
    private double _etaSeconds = -1;

    public long DownloadedBytes => Interlocked.Read(ref _downloadedBytes);
    public long TotalBytes => Interlocked.Read(ref _estimatedTotalBytes);
    public double SpeedBytesPerSec => Volatile.Read(ref _speedBytesPerSec);
    public double Percent => Volatile.Read(ref _percent);
    public double EtaSeconds => Volatile.Read(ref _etaSeconds);
    public string? FinalPath { get; private set; }
    public string? Error { get; private set; }
    internal int CachedSegmentsReused { get; private set; }
    internal int SegmentsDownloaded { get; private set; }

    public event Action<string>? StatusMessage;
    public event Action? TransferStarted;

    public NativeHlsEngine(
        string playlistUrl,
        string outputMp4Path,
        string tempDir,
        string quality,
        DownloadHeaders? headers,
        int speedLimitKBps = 0)
    {
        _playlistUrl = playlistUrl;
        _outputMp4Path = outputMp4Path;
        _tempDir = tempDir;
        _quality = string.IsNullOrWhiteSpace(quality) ? "best" : quality;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _localLimiter.SetLimitKBps(speedLimitKBps);
    }

    public void SetSpeedLimitKBps(int kbps) => _localLimiter.SetLimitKBps(kbps);

    public void Pause()
    {
        _pauseRequested = true;
        try { _cts?.Cancel(); } catch { }
    }

    public void Cancel()
    {
        _cancelRequested = true;
        try { _cts?.Cancel(); } catch { }
    }

    public async Task<DownloadStatus> RunAsync()
    {
        _pauseRequested = false;
        _cancelRequested = false;
        Error = null;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            Directory.CreateDirectory(_tempDir);
            StatusMessage?.Invoke("Fetching HLS playlist...");

            string rootText = await FetchStringAsync(_playlistUrl, ct).ConfigureAwait(false);
            string videoPlaylistUrl = _playlistUrl;
            string? audioPlaylistUrl = null;

            if (rootText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                (videoPlaylistUrl, audioPlaylistUrl) = SelectMasterVariant(rootText, _playlistUrl, _quality);
                rootText = await FetchStringAsync(videoPlaylistUrl, ct).ConfigureAwait(false);
            }

            var videoPlan = ParseMediaPlaylist(rootText, videoPlaylistUrl);
            if (videoPlan.Segments.Count == 0)
                throw new InvalidDataException("HLS playlist contains no media segments.");

            MediaPlaylistPlan? audioPlan = null;
            if (!string.IsNullOrWhiteSpace(audioPlaylistUrl))
            {
                string audioText = await FetchStringAsync(audioPlaylistUrl, ct).ConfigureAwait(false);
                var parsedAudio = ParseMediaPlaylist(audioText, audioPlaylistUrl);
                if (parsedAudio.Segments.Count > 0)
                    audioPlan = parsedAudio;
            }

            int totalSegments = videoPlan.Segments.Count + (audioPlan?.Segments.Count ?? 0);
            int completedSegments = 0;

            var sw = Stopwatch.StartNew();
            long speedWindowBytes = 0;
            long speedWindowMs = 0;

            void OnBytesProgress(int bytes)
            {
                long done = Interlocked.Add(ref _downloadedBytes, bytes);
                long winB = Interlocked.Add(ref speedWindowBytes, bytes);
                long nowMs = sw.ElapsedMilliseconds;
                long prevMs = Interlocked.Read(ref speedWindowMs);
                if (nowMs - prevMs >= 600)
                {
                    if (Interlocked.CompareExchange(ref speedWindowMs, nowMs, prevMs) == prevMs)
                    {
                        double spd = winB * 1000.0 / Math.Max(1, nowMs - prevMs);
                        Volatile.Write(ref _speedBytesPerSec, spd);
                        Interlocked.Exchange(ref speedWindowBytes, 0);

                        int doneSegs = Volatile.Read(ref completedSegments);
                        if (doneSegs > 0 && totalSegments > 0)
                        {
                            long estTotal = done * totalSegments / doneSegs;
                            Interlocked.Exchange(ref _estimatedTotalBytes, estTotal);
                            double pct = Math.Clamp(doneSegs * 100.0 / totalSegments, 0, 99.5);
                            Volatile.Write(ref _percent, pct);
                            if (spd > 0 && estTotal > done)
                                Volatile.Write(ref _etaSeconds, (estTotal - done) / spd);
                        }
                    }
                }
            }

            TransferStarted?.Invoke();
            StatusMessage?.Invoke("Downloading HLS stream...");

            var videoFiles = await DownloadPlaylistSegmentsAsync(
                videoPlan,
                Path.Combine(_tempDir, "video"),
                OnBytesProgress,
                () =>
                {
                    int c = Interlocked.Increment(ref completedSegments);
                    Volatile.Write(ref _percent, Math.Clamp(c * 100.0 / totalSegments, 0, 99.5));
                },
                ct).ConfigureAwait(false);

            List<string>? audioFiles = null;
            if (audioPlan != null)
            {
                audioFiles = await DownloadPlaylistSegmentsAsync(
                    audioPlan,
                    Path.Combine(_tempDir, "audio"),
                    OnBytesProgress,
                    () =>
                    {
                        int c = Interlocked.Increment(ref completedSegments);
                        Volatile.Write(ref _percent, Math.Clamp(c * 100.0 / totalSegments, 0, 99.5));
                    },
                    ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            // Remux natively into MP4 (zero FFmpeg)
            StatusMessage?.Invoke("Muxing MP4 (native)...");
            Volatile.Write(ref _speedBytesPerSec, 0);
            Volatile.Write(ref _etaSeconds, 0);

            string? destDir = Path.GetDirectoryName(_outputMp4Path);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            string finalTarget = _outputMp4Path;
            bool isFmp4 = !string.IsNullOrWhiteSpace(videoPlan.InitSegmentUrl) ||
                          (videoFiles.Count > 0 && NativeMp4Muxer.IsIsoBmffFile(videoFiles[0]));

            if (isFmp4)
            {
                string vConcat = Path.Combine(_tempDir, "video_fmp4.mp4");
                ConcatenateFiles(videoFiles, vConcat, ct);

                if (audioFiles != null && audioFiles.Count > 0)
                {
                    string aConcat = Path.Combine(_tempDir, "audio_fmp4.m4a");
                    ConcatenateFiles(audioFiles, aConcat, ct);
                    NativeMp4Muxer.MuxVideoAndAudio(vConcat, aConcat, finalTarget, null, ct);
                }
                else
                {
                    NativeMp4Muxer.RemuxSingleFile(vConcat, finalTarget, null, ct);
                }
            }
            else if (videoFiles.Count > 0 && NativeTsToMp4Remuxer.IsMpegTsFile(videoFiles[0]))
            {
                NativeTsToMp4Remuxer.RemuxFilesToMp4(videoFiles, finalTarget, Path.Combine(_tempDir, "ts_mux"), null, ct);
            }
            else
            {
                // Fallback direct concatenation if unknown container
                ConcatenateFiles(videoFiles, finalTarget, ct);
            }

            MarkOfTheWebHelper.TryApply(finalTarget, _playlistUrl, _headers.Referer);
            FinalPath = finalTarget;
            if (File.Exists(finalTarget))
            {
                long len = new FileInfo(finalTarget).Length;
                Interlocked.Exchange(ref _downloadedBytes, len);
                Interlocked.Exchange(ref _estimatedTotalBytes, len);
            }
            Volatile.Write(ref _percent, 100.0);
            CleanupTemp();
            return DownloadStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            if (_cancelRequested)
            {
                CleanupTemp();
                return DownloadStatus.Cancelled;
            }
            if (_pauseRequested)
            {
                return DownloadStatus.Paused;
            }
            return DownloadStatus.Cancelled;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return DownloadStatus.Failed;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    private sealed class HlsSegment
    {
        public int Sequence;
        public string Url = string.Empty;
        public string? KeyUrl;
        public byte[]? ExplicitIv;
    }

    private sealed class MediaPlaylistPlan
    {
        public string? InitSegmentUrl;
        public List<HlsSegment> Segments { get; } = new();
    }

    private static (string VideoUrl, string? AudioUrl) SelectMasterVariant(string text, string masterUrl, string quality)
    {
        int maxHeight = (quality ?? "best").Trim().ToLowerInvariant() switch
        {
            "2160p" or "4k" => 2160,
            "1440p" or "2k" => 1440,
            "1080p" => 1080,
            "720p" => 720,
            "480p" => 480,
            "360p" => 360,
            _ => 0
        };

        var audioGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var variants = new List<(string Url, int Height, int Bandwidth, string? AudioGroup)>();

        string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line["#EXT-X-MEDIA:".Length..]);
                if (attrs.TryGetValue("TYPE", out var typ) && typ.Equals("AUDIO", StringComparison.OrdinalIgnoreCase) &&
                    attrs.TryGetValue("GROUP-ID", out var gid) &&
                    attrs.TryGetValue("URI", out var uri) && !string.IsNullOrWhiteSpace(uri))
                {
                    bool isDef = attrs.TryGetValue("DEFAULT", out var d) && d.Equals("YES", StringComparison.OrdinalIgnoreCase);
                    if (!audioGroups.ContainsKey(gid) || isDef)
                        audioGroups[gid] = ResolveUrl(masterUrl, uri);
                }
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
                int h = 0;
                if (attrs.TryGetValue("RESOLUTION", out var res))
                {
                    int x = res.IndexOf('x', StringComparison.OrdinalIgnoreCase);
                    if (x > 0) int.TryParse(res[(x + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
                }
                int bw = 0;
                if (attrs.TryGetValue("BANDWIDTH", out var bwStr))
                    int.TryParse(bwStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out bw);

                attrs.TryGetValue("AUDIO", out var audioGroup);

                for (int j = i + 1; j < lines.Length; j++)
                {
                    string next = lines[j].Trim();
                    if (!string.IsNullOrEmpty(next) && !next.StartsWith('#'))
                    {
                        variants.Add((ResolveUrl(masterUrl, next), h, bw, audioGroup));
                        i = j;
                        break;
                    }
                }
            }
        }

        if (variants.Count == 0)
            return (masterUrl, null);

        variants.Sort((a, b) =>
        {
            int c = b.Height.CompareTo(a.Height);
            return c != 0 ? c : b.Bandwidth.CompareTo(a.Bandwidth);
        });

        var chosen = variants[0];
        if (maxHeight > 0)
        {
            foreach (var v in variants)
            {
                if (v.Height > 0 && v.Height <= maxHeight)
                {
                    chosen = v;
                    break;
                }
            }
        }

        string? audioUrl = null;
        if (!string.IsNullOrWhiteSpace(chosen.AudioGroup) && audioGroups.TryGetValue(chosen.AudioGroup, out var aUrl))
            audioUrl = aUrl;

        return (chosen.Url, audioUrl);
    }

    private static MediaPlaylistPlan ParseMediaPlaylist(string text, string playlistUrl)
    {
        var plan = new MediaPlaylistPlan();
        int mediaSeq = 0;
        string? curKeyUrl = null;
        byte[]? curIv = null;

        string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSeq);
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line["#EXT-X-MAP:".Length..]);
                if (attrs.TryGetValue("URI", out var mapUri) && !string.IsNullOrWhiteSpace(mapUri))
                    plan.InitSegmentUrl = ResolveUrl(playlistUrl, mapUri);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line["#EXT-X-KEY:".Length..]);
                if (attrs.TryGetValue("METHOD", out var method))
                {
                    if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                    {
                        curKeyUrl = null;
                        curIv = null;
                    }
                    else if (method.Equals("AES-128", StringComparison.OrdinalIgnoreCase))
                    {
                        curKeyUrl = attrs.TryGetValue("URI", out var ku) ? ResolveUrl(playlistUrl, ku) : null;
                        curIv = attrs.TryGetValue("IV", out var ivHex) ? ParseHexIv(ivHex) : null;
                    }
                    else
                    {
                        throw new NotSupportedException($"Unsupported HLS encryption method: {method}");
                    }
                }
            }
            else if (!line.StartsWith('#'))
            {
                plan.Segments.Add(new HlsSegment
                {
                    Sequence = mediaSeq + plan.Segments.Count,
                    Url = ResolveUrl(playlistUrl, line),
                    KeyUrl = curKeyUrl,
                    ExplicitIv = curIv
                });
            }
        }

        return plan;
    }

    private const string CacheManifestFileName = "cache_manifest.json";

    private static string ComputePlaylistIdentity(MediaPlaylistPlan plan, string playlistUrl)
    {
        var sb = new StringBuilder();
        sb.Append(playlistUrl).Append('|');
        sb.Append(plan.InitSegmentUrl ?? string.Empty).Append('|');
        sb.Append(plan.Segments.Count);
        foreach (var s in plan.Segments)
        {
            sb.Append('|').Append(s.Sequence)
              .Append(':').Append(s.Url)
              .Append(':').Append(s.KeyUrl ?? string.Empty)
              .Append(':').Append(s.ExplicitIv != null ? Convert.ToHexString(s.ExplicitIv) : string.Empty);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static HlsCacheManifest LoadCacheManifest(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath))
                return new HlsCacheManifest();
            string json = File.ReadAllText(manifestPath);
            return JsonSerializer.Deserialize(json, RiftJsonContext.Default.HlsCacheManifest) ?? new HlsCacheManifest();
        }
        catch
        {
            return new HlsCacheManifest();
        }
    }

    private static void SaveCacheManifest(string manifestPath, HlsCacheManifest manifest)
    {
        string tmp = manifestPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(manifest, RiftJsonContext.Default.HlsCacheManifest);
            File.WriteAllText(tmp, json);
            AppSettings.MoveFileWithRetry(tmp, manifestPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private async Task<List<string>> DownloadPlaylistSegmentsAsync(
        MediaPlaylistPlan plan,
        string dir,
        Action<int> onBytes,
        Action onSegmentDone,
        CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var orderedPaths = new List<string>();
        var keyCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var keyLock = new SemaphoreSlim(1, 1);

        string manifestPath = Path.Combine(dir, CacheManifestFileName);
        string playlistIdentity = ComputePlaylistIdentity(plan, _playlistUrl);
        var manifest = LoadCacheManifest(manifestPath);
        var entryByIndex = new Dictionary<int, HlsCacheSegmentEntry>();
        foreach (var e in manifest.Segments)
            entryByIndex[e.Index] = e;
        var manifestLock = new object();
        var manifestWriteLock = new object();

        // Always keep manifest header updated to current playlist identity without blindly discarding matching entries.
        if (!string.Equals(manifest.PlaylistIdentity, playlistIdentity, StringComparison.Ordinal))
        {
            manifest.PlaylistIdentity = playlistIdentity;
        }

        HlsCacheManifest BuildManifestSnapshotLocked() => new HlsCacheManifest
        {
            PlaylistIdentity = manifest.PlaylistIdentity,
            InitUri = manifest.InitUri,
            InitSizeBytes = manifest.InitSizeBytes,
            Segments = new List<HlsCacheSegmentEntry>(entryByIndex.Values)
        };

        void FlushManifestOutsideLock(HlsCacheManifest snapshot)
        {
            lock (manifestWriteLock)
            {
                SaveCacheManifest(manifestPath, snapshot);
            }
        }

        if (!string.IsNullOrWhiteSpace(plan.InitSegmentUrl))
        {
            string initPath = Path.Combine(dir, "init.mp4");
            bool initValid = false;
            if (File.Exists(initPath))
            {
                long initLen = new FileInfo(initPath).Length;
                initValid = initLen > 0 &&
                            manifest.InitSizeBytes == initLen &&
                            string.Equals(manifest.InitUri, plan.InitSegmentUrl, StringComparison.Ordinal);
            }

            if (initValid)
            {
                long initLen = new FileInfo(initPath).Length;
                Interlocked.Add(ref _downloadedBytes, initLen);
                CachedSegmentsReused++;
            }
            else
            {
                string initTmp = initPath + ".tmp";
                long initWritten = await FetchSegmentToFileWithRetryAsync(
                    plan.InitSegmentUrl, initTmp, aesKey: null, aesIv: null, onBytes, ct).ConfigureAwait(false);
                AppSettings.MoveFileWithRetry(initTmp, initPath);
                HlsCacheManifest initSnap;
                lock (manifestLock)
                {
                    SegmentsDownloaded++;
                    manifest.InitUri = plan.InitSegmentUrl;
                    manifest.InitSizeBytes = initWritten;
                    initSnap = BuildManifestSnapshotLocked();
                }
                FlushManifestOutsideLock(initSnap);
            }
            orderedPaths.Add(initPath);
        }

        string[] segPaths = new string[plan.Segments.Count];
        for (int i = 0; i < plan.Segments.Count; i++)
            segPaths[i] = Path.Combine(dir, $"seg_{i:D6}.dat");

        int nextIdx = -1;
        bool manifestDirty = false;
        int segmentsSinceFlush = 0;
        long lastFlushTick = Environment.TickCount64;
        int workers = (_localLimiter.IsLimited || SpeedLimiter.Global.IsLimited) ? 2 : 6;
        var tasks = new List<Task>(workers);

        for (int w = 0; w < workers; w++)
        {
            tasks.Add(Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    int idx = Interlocked.Increment(ref nextIdx);
                    if (idx >= plan.Segments.Count) break;

                    string outFile = segPaths[idx];
                    var seg = plan.Segments[idx];
                    string? ivHex = seg.ExplicitIv != null ? Convert.ToHexString(seg.ExplicitIv) : null;

                    bool cacheValid = false;
                    long existingLen = 0;
                    if (File.Exists(outFile))
                    {
                        existingLen = new FileInfo(outFile).Length;
                        if (existingLen > 0)
                        {
                            lock (manifestLock)
                            {
                                if (entryByIndex.TryGetValue(idx, out var entry) &&
                                    entry.Sequence == seg.Sequence &&
                                    entry.SizeBytes == existingLen &&
                                    string.Equals(entry.Uri, seg.Url, StringComparison.Ordinal) &&
                                    string.Equals(entry.KeyUrl ?? string.Empty, seg.KeyUrl ?? string.Empty, StringComparison.Ordinal) &&
                                    string.Equals(entry.IvHex ?? string.Empty, ivHex ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                                {
                                    cacheValid = true;
                                }
                            }
                        }
                    }

                    if (cacheValid)
                    {
                        Interlocked.Add(ref _downloadedBytes, existingLen);
                        lock (manifestLock) { CachedSegmentsReused++; }
                        onSegmentDone();
                        continue;
                    }

                    byte[]? aesKey = null;
                    byte[]? aesIv = null;
                    if (!string.IsNullOrWhiteSpace(seg.KeyUrl))
                    {
                        aesKey = await GetKeyAsync(seg.KeyUrl, keyCache, keyLock, ct).ConfigureAwait(false);
                        aesIv = seg.ExplicitIv ?? BuildSequenceIv(seg.Sequence);
                    }

                    string tmp = outFile + ".tmp";
                    long writtenBytes = await FetchSegmentToFileWithRetryAsync(
                        seg.Url, tmp, aesKey, aesIv, onBytes, ct).ConfigureAwait(false);
                    AppSettings.MoveFileWithRetry(tmp, outFile);

                    HlsCacheManifest? flushSnapshot = null;
                    lock (manifestLock)
                    {
                        SegmentsDownloaded++;
                        entryByIndex[idx] = new HlsCacheSegmentEntry
                        {
                            Index = idx,
                            Sequence = seg.Sequence,
                            Uri = seg.Url,
                            KeyUrl = seg.KeyUrl,
                            IvHex = ivHex,
                            SizeBytes = writtenBytes
                        };
                        manifestDirty = true;
                        segmentsSinceFlush++;
                        long nowTick = Environment.TickCount64;
                        if (segmentsSinceFlush >= 5 && (nowTick - lastFlushTick >= 2000 || segmentsSinceFlush >= 20))
                        {
                            flushSnapshot = BuildManifestSnapshotLocked();
                            segmentsSinceFlush = 0;
                            manifestDirty = false;
                            lastFlushTick = nowTick;
                        }
                    }

                    if (flushSnapshot != null)
                        FlushManifestOutsideLock(flushSnapshot);

                    onSegmentDone();
                }
            }, ct));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            HlsCacheManifest? finalSnapshot = null;
            lock (manifestLock)
            {
                if (manifestDirty)
                {
                    finalSnapshot = BuildManifestSnapshotLocked();
                    manifestDirty = false;
                    segmentsSinceFlush = 0;
                }
            }
            if (finalSnapshot != null)
                FlushManifestOutsideLock(finalSnapshot);
        }
        orderedPaths.AddRange(segPaths);
        return orderedPaths;
    }

    private async Task<byte[]> GetKeyAsync(
        string keyUrl,
        Dictionary<string, byte[]> cache,
        SemaphoreSlim sem,
        CancellationToken ct)
    {
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (cache.TryGetValue(keyUrl, out var cached)) return cached;
            byte[] key = await FetchBytesAsync(keyUrl, null, ct, MaxKeyBytes).ConfigureAwait(false);
            if (key.Length != 16)
                throw new InvalidDataException($"Invalid AES-128 key length ({key.Length} bytes).");
            cache[keyUrl] = key;
            return key;
        }
        finally
        {
            sem.Release();
        }
    }

    private static byte[] BuildSequenceIv(int sequence)
    {
        byte[] iv = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(8, 8), (ulong)sequence);
        return iv;
    }

    private static byte[]? ParseHexIv(string hex)
    {
        try
        {
            hex = hex.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            if (hex.Length != 32) return null;
            byte[] iv = new byte[16];
            for (int i = 0; i < 16; i++)
                iv[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return iv;
        }
        catch
        {
            return null;
        }
    }

    private async Task<long> FetchSegmentToFileWithRetryAsync(
        string url,
        string destTmpPath,
        byte[]? aesKey,
        byte[]? aesIv,
        Action<int>? onBytes,
        CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var resp = await FastEngine.SendWithSafeRedirectsAsync(
                    SharedClient,
                    new Uri(url),
                    (uri, includeSensitive) => CreateRequest(uri, includeSensitive),
                    HttpCompletionOption.ResponseHeadersRead,
                    ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                if (resp.Content.Headers.ContentLength is long cl && cl > MaxSegmentBytes)
                    throw new InvalidDataException($"HLS response Content-Length ({cl:N0} bytes) exceeds safety limit ({MaxSegmentBytes:N0} bytes).");

                await using var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                return await StreamToFileBoundedAsync(
                    st,
                    destTmpPath,
                    MaxSegmentBytes,
                    aesKey,
                    aesIv,
                    async (n, token) =>
                    {
                        await _localLimiter.ThrottleAsync(n, token).ConfigureAwait(false);
                        await SpeedLimiter.Global.ThrottleAsync(n, token).ConfigureAwait(false);
                        onBytes?.Invoke(n);
                    },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
                throw;
            }
            catch when (attempt < 4)
            {
                try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
            }
            catch
            {
                try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
                throw;
            }
        }
    }

    internal static async Task<long> StreamToFileBoundedAsync(
        Stream source,
        string destTmpPath,
        int maxBytes,
        byte[]? aesKey,
        byte[]? aesIv,
        Func<int, CancellationToken, ValueTask>? onChunk,
        CancellationToken ct)
    {
        byte[] buf = new byte[64 * 1024];
        long totalRead = 0;
        long writtenBytes = 0;

        try
        {
            await using var fs = new FileStream(
                destTmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);

            if (aesKey != null && aesIv != null)
            {
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = aesKey;
                aes.IV = aesIv;
                using var dec = aes.CreateDecryptor();
                await using var crypto = new CryptoStream(fs, dec, CryptoStreamMode.Write, leaveOpen: true);

                int n;
                while ((n = await source.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    totalRead += n;
                    if (totalRead > maxBytes)
                        throw new InvalidDataException($"HLS response exceeded safety limit ({maxBytes:N0} bytes).");

                    if (onChunk != null)
                        await onChunk(n, ct).ConfigureAwait(false);

                    await crypto.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                await crypto.FlushFinalBlockAsync(ct).ConfigureAwait(false);
            }
            else
            {
                int n;
                while ((n = await source.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    totalRead += n;
                    if (totalRead > maxBytes)
                        throw new InvalidDataException($"HLS response exceeded safety limit ({maxBytes:N0} bytes).");

                    if (onChunk != null)
                        await onChunk(n, ct).ConfigureAwait(false);

                    await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }

            await fs.FlushAsync(ct).ConfigureAwait(false);
            writtenBytes = fs.Length;
            return writtenBytes;
        }
        catch
        {
            try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
            throw;
        }
    }

    internal static async Task<byte[]> ReadBoundedStreamAsync(
        Stream st,
        int maxBytes,
        Func<int, CancellationToken, ValueTask>? onChunk,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[64 * 1024];
        long total = 0;
        int n;
        while ((n = await st.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException($"HLS response exceeded safety limit ({maxBytes:N0} bytes).");

            if (onChunk != null)
                await onChunk(n, ct).ConfigureAwait(false);

            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private async Task<string> FetchStringAsync(string url, CancellationToken ct)
    {
        byte[] bytes = await FetchBytesAsync(url, null, ct, MaxPlaylistBytes).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]> FetchBytesAsync(string url, Action<int>? onBytes, CancellationToken ct, int maxBytes = MaxSegmentBytes)
    {
        using var resp = await FastEngine.SendWithSafeRedirectsAsync(
            SharedClient,
            new Uri(url),
            (uri, includeSensitive) => CreateRequest(uri, includeSensitive),
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes)
            throw new InvalidDataException($"HLS response Content-Length ({cl:N0} bytes) exceeds safety limit ({maxBytes:N0} bytes).");

        await using var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadBoundedStreamAsync(
            st,
            maxBytes,
            async (n, token) =>
            {
                await _localLimiter.ThrottleAsync(n, token).ConfigureAwait(false);
                await SpeedLimiter.Global.ThrottleAsync(n, token).ConfigureAwait(false);
                onBytes?.Invoke(n);
            },
            ct).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateRequest(Uri uri, bool includeSensitiveHeaders = true)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        string ua = !string.IsNullOrWhiteSpace(_headers.UserAgent) ? _headers.UserAgent! : FastEngine.DefaultUserAgent;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        string? safeReferer = FastEngine.ApplyRefererPolicy(_headers.Referer, includeSensitiveHeaders, uri);
        if (!string.IsNullOrWhiteSpace(safeReferer))
            req.Headers.TryAddWithoutValidation("Referer", safeReferer);
        if (includeSensitiveHeaders && !string.IsNullOrWhiteSpace(_headers.Cookie))
            req.Headers.TryAddWithoutValidation("Cookie", _headers.Cookie.Trim());
        if (_headers.CustomHeaders != null)
        {
            foreach (var kv in _headers.CustomHeaders)
            {
                string key = kv.Key?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key)) continue;
                if (!includeSensitiveHeaders && FastEngine.IsSensitiveHeaderName(key)) continue;
                req.Headers.TryAddWithoutValidation(key, kv.Value ?? string.Empty);
            }
        }
        return req;
    }

    private static Dictionary<string, string> ParseAttributes(string raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttrRegex().Matches(raw))
        {
            string k = m.Groups[1].Value.Trim();
            string v = m.Groups[2].Value.Trim().Trim('"');
            map[k] = v;
        }
        return map;
    }

    private static string ResolveUrl(string baseUrl, string relativeOrAbsolute)
    {
        if (Uri.TryCreate(relativeOrAbsolute, UriKind.Absolute, out var abs))
            return abs.AbsoluteUri;
        return new Uri(new Uri(baseUrl), relativeOrAbsolute).AbsoluteUri;
    }

    private static void ConcatenateFiles(IReadOnlyList<string> inputs, string outputPath, CancellationToken ct)
    {
        byte[] buf = new byte[512 * 1024];
        using var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 512 * 1024);
        foreach (string f in inputs)
        {
            ct.ThrowIfCancellationRequested();
            using var inFs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 512 * 1024);
            int n;
            while ((n = inFs.Read(buf, 0, buf.Length)) > 0)
                outFs.Write(buf, 0, n);
        }
        outFs.Flush();
    }

    private void CleanupTemp()
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
                return;
            }
            catch { Thread.Sleep(100); }
        }
    }
}
