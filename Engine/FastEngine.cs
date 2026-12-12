using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace RiftDM.Engine;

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

public readonly record struct FileProbeInfo(long Total, bool Ranges, string Name, string? ETag = null, DateTimeOffset? LastModified = null);

public readonly record struct RefreshVerificationResult(bool IsValid, string? ErrorMessage, FileProbeInfo? ProbeInfo);

internal sealed class WorkBlock
{
    public int Index;
    public long Start;
    public long Pos;
    public long End;
    public bool InUse;
}

internal sealed class RestartBlockException : Exception { }

internal sealed class RemoteFileChangedException : IOException
{
    public RemoteFileChangedException(string message) : base(message) { }
}

internal sealed class ServerRateLimitException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public ServerRateLimitException(HttpStatusCode code) : base($"Server returned {(int)code}")
    {
        StatusCode = code;
    }
}

public sealed partial class FastEngine
{
    public const int BlockSize = 8 * 1024 * 1024;
    public const int MinSplitRemainingBytes = 1 * 1024 * 1024;
    private const int MinInitialBlockBytes = 512 * 1024;
    private const int MaxDynamicBlocks = 4096;
    private const int NetBufSize = 256 * 1024;
    private const int MaxAdaptiveConnections = 32;
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";

    private const int MaxTotalRateLimitHits = 8;

    [GeneratedRegex(@"filename\*\s*=\s*(?:[^'\s;]*'[^'\s;]*')?([^;\r\n""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CdFileNameStarRegex();

    [GeneratedRegex(@"filename\s*=\s*""?([^"";\r\n]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex CdFileNameRegex();

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static HttpClient _sharedClient = CreateClient();
    private static HttpClient SharedClient => Volatile.Read(ref _sharedClient);

    static FastEngine()
    {
        ProxyConfig.Changed += () => Volatile.Write(ref _sharedClient, CreateClient());
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 128,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseCookies = false
        };
        ProxyConfig.ApplyToHandler(handler);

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

    /// <summary>
    /// Applies a manually entered filename while strictly preserving the original server file extension.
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

        return SanitizeFileName(safeCustom.TrimEnd('.') + origExt);
    }

    /// <summary>
    /// Extracts a clean display name from a URL while metadata is still being resolved,
    /// avoiding displaying long raw URLs in the download list.
    /// </summary>
    public static string GetCleanFallbackDisplayName(string? url, bool isProbing = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Download";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return "Download";

        string? queryName = ExtractFileNameFromQuery(uri.Query);
        if (!string.IsNullOrWhiteSpace(queryName))
            return SanitizeFileName(queryName);

        string pathName = Path.GetFileName(uri.AbsolutePath);
        if (!string.IsNullOrWhiteSpace(pathName))
        {
            try { pathName = Uri.UnescapeDataString(pathName); } catch { }
            string ext = Path.GetExtension(pathName);
            if (!string.IsNullOrEmpty(ext) && ext.Length is >= 2 and <= 6 && !pathName.Contains('?'))
                return SanitizeFileName(pathName);
        }

        string host = uri.Host;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            host = host[4..];

        return isProbing ? $"Resolving ({host})..." : $"{host} download";
    }

    private static string? ExtractFileNameFromContentDispositionHeader(string? rawHeader)
    {
        if (string.IsNullOrWhiteSpace(rawHeader)) return null;

        var star = CdFileNameStarRegex().Match(rawHeader);
        if (star.Success)
        {
            string v = star.Groups[1].Value.Trim('"', ' ');
            try { v = Uri.UnescapeDataString(v); } catch { }
            v = Path.GetFileName(v);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }

        var plain = CdFileNameRegex().Match(rawHeader);
        if (plain.Success)
        {
            string v = plain.Groups[1].Value.Trim('"', ' ');
            try { v = Uri.UnescapeDataString(v); } catch { }
            v = Path.GetFileName(v);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }

        return null;
    }

    private static string? ExtractFileNameFromQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.TrimStart('?');
        foreach (string part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string key = part[..eq].Trim();
            string rawVal = part[(eq + 1)..];
            string val;
            try { val = Uri.UnescapeDataString(rawVal.Replace('+', ' ')); } catch { val = rawVal; }

            if (key.Equals("response-content-disposition", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("rscd", StringComparison.OrdinalIgnoreCase))
            {
                string? cdName = ExtractFileNameFromContentDispositionHeader(val);
                if (!string.IsNullOrWhiteSpace(cdName)) return cdName;
            }
            else if (key.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("file", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("download", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = Path.GetFileName(val.Trim('"', ' '));
                if (!string.IsNullOrWhiteSpace(candidate) && candidate.Contains('.'))
                    return candidate;
            }
        }
        return null;
    }

    private static string ExtensionFromMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return ".bin";
        return mediaType.ToLowerInvariant() switch
        {
            "application/pdf" => ".pdf",
            "application/zip" or "application/x-zip-compressed" => ".zip",
            "application/x-rar-compressed" or "application/vnd.rar" => ".rar",
            "application/x-7z-compressed" => ".7z",
            "application/gzip" or "application/x-gzip" => ".gz",
            "application/x-msdownload" or "application/vnd.microsoft.portable-executable" => ".exe",
            "application/x-msi" => ".msi",
            "application/x-iso9660-image" => ".iso",
            "video/mp4" => ".mp4",
            "video/x-matroska" => ".mkv",
            "video/webm" => ".webm",
            "audio/mpeg" => ".mp3",
            "audio/mp4" => ".m4a",
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "text/plain" => ".txt",
            "text/csv" => ".csv",
            _ => ".bin"
        };
    }

    public static string DetectCategory(string? fileName)
    {
        string ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".m4v" or ".ts" or ".vtt" or ".srt" or ".ass" or ".ssa" or ".ttml" or ".dfxp" or ".sbv" => "Video",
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

            if (string.Equals(drive.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) &&
                requiredBytes >= 4L * 1024 * 1024 * 1024)
            {
                throw new IOException(
                    $"Drive {drive.Name} is formatted as FAT32 and cannot store files 4 GB or larger ({FormatBytes(requiredBytes)}). Choose an NTFS or exFAT drive.");
            }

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
                    ranges = true;
            }

            string? name = null;

            // 1. Parsed Content-Disposition header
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

            // 2. Raw Content-Disposition fallback (handles non-RFC quotes/spaces on file hosts)
            if (string.IsNullOrWhiteSpace(name) &&
                resp.Content.Headers.TryGetValues("Content-Disposition", out var rawCdValues))
            {
                foreach (string rawCd in rawCdValues)
                {
                    name = ExtractFileNameFromContentDispositionHeader(rawCd);
                    if (!string.IsNullOrWhiteSpace(name)) break;
                }
            }

            var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(url);

            // 3. Query string parameters (S3 / R2 / signed CDN links)
            if (string.IsNullOrWhiteSpace(name))
            {
                name = ExtractFileNameFromQuery(finalUri.Query);
            }

            // 4. Final redirected URL path
            if (string.IsNullOrWhiteSpace(name))
            {
                string raw = Path.GetFileName(finalUri.AbsolutePath);
                try { raw = Uri.UnescapeDataString(raw); } catch { }
                if (!string.IsNullOrWhiteSpace(raw))
                    name = raw;
            }

            // 5. Fallback filename using Content-Type extension
            if (string.IsNullOrWhiteSpace(name))
            {
                string ext = ExtensionFromMediaType(resp.Content.Headers.ContentType?.MediaType);
                name = "download" + ext;
            }
            else if (string.IsNullOrEmpty(Path.GetExtension(name)))
            {
                string ext = ExtensionFromMediaType(resp.Content.Headers.ContentType?.MediaType);
                if (ext != ".bin") name += ext;
            }

            string? etag = resp.Headers.ETag?.ToString();
            DateTimeOffset? lastMod = resp.Content.Headers.LastModified;
            return new FileProbeInfo(total, ranges && total > 0, SanitizeFileName(name), etag, lastMod);
        }
    }


    public static bool IsStrongETag(string? etag)
    {
        if (string.IsNullOrWhiteSpace(etag)) return false;
        string t = etag.Trim();
        return t.StartsWith('"') && t.EndsWith('"') && !t.StartsWith("W/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies that a refreshed download URL points to the exact same file as an existing partial .rdpart
    /// before resuming: checks size, strong ETag, and performs a bit-for-bit overlap comparison (up to 64 KB)
    /// against bytes already written on disk.
    /// </summary>
    public static async Task<RefreshVerificationResult> VerifyRefreshOverlapAsync(
        string newUrl,
        DownloadHeaders? headers,
        string partFilePath,
        long expectedTotalBytes,
        string? previousETag,
        IReadOnlyList<BlockState> blocks,
        CancellationToken ct = default)
    {
        FileProbeInfo probe;
        try
        {
            probe = await ProbeAsync(newUrl, headers, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new RefreshVerificationResult(false, "Could not probe refreshed download address: " + ex.Message, null);
        }

        if (!probe.Ranges)
        {
            return new RefreshVerificationResult(false, "Refreshed link does not support resumable range requests.", probe);
        }

        if (expectedTotalBytes > 0 && probe.Total > 0 && probe.Total != expectedTotalBytes)
        {
            return new RefreshVerificationResult(
                false,
                $"Refreshed link points to a different file size ({FormatBytes(probe.Total)} vs {FormatBytes(expectedTotalBytes)}). Partial progress preserved.",
                probe);
        }

        if (IsStrongETag(previousETag) && IsStrongETag(probe.ETag) &&
            !string.Equals(previousETag!.Trim(), probe.ETag!.Trim(), StringComparison.Ordinal))
        {
            return new RefreshVerificationResult(
                false,
                "Refreshed link points to a different version of the file (ETag mismatch). Partial progress preserved.",
                probe);
        }

        // Locate up to 64 KB of already-downloaded bytes in the .rdpart file for exact byte comparison
        long sampleStart = -1;
        int sampleLen = 0;
        const int MaxSampleBytes = 64 * 1024;

        foreach (var b in blocks)
        {
            long written = b.Pos - b.Start;
            if (written > sampleLen)
            {
                int take = (int)Math.Min(written, MaxSampleBytes);
                sampleStart = b.Pos - take;
                sampleLen = take;
                if (sampleLen >= MaxSampleBytes) break;
            }
        }

        if (sampleStart < 0 || sampleLen <= 0 || !File.Exists(partFilePath))
        {
            return new RefreshVerificationResult(true, null, probe);
        }

        byte[] localBytes = new byte[sampleLen];
        try
        {
            using var fs = new FileStream(partFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < sampleStart + sampleLen)
            {
                return new RefreshVerificationResult(false, "Local partial file is shorter than recorded block state.", probe);
            }
            fs.Position = sampleStart;
            int readTotal = 0;
            while (readTotal < sampleLen)
            {
                int n = await fs.ReadAsync(localBytes.AsMemory(readTotal, sampleLen - readTotal), ct).ConfigureAwait(false);
                if (n <= 0) break;
                readTotal += n;
            }
            if (readTotal != sampleLen)
            {
                return new RefreshVerificationResult(false, "Could not read local partial file slice for verification.", probe);
            }
        }
        catch (Exception ex)
        {
            return new RefreshVerificationResult(false, "Error reading partial file for verification: " + ex.Message, probe);
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var req = new HttpRequestMessage(HttpMethod.Get, newUrl);
            ApplyHeaders(req, headers);
            req.Headers.Range = new RangeHeaderValue(sampleStart, sampleStart + sampleLen - 1);

            using var resp = await SharedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.PartialContent)
            {
                return new RefreshVerificationResult(false, $"Refreshed link rejected verification range (HTTP {(int)resp.StatusCode}).", probe);
            }

            var cr = resp.Content.Headers.ContentRange;
            if (cr == null || !cr.HasRange || cr.From != sampleStart)
            {
                return new RefreshVerificationResult(false, "Refreshed link returned unexpected byte range during verification.", probe);
            }

            byte[] remoteBytes = new byte[sampleLen];
            await using var st = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            int got = 0;
            while (got < sampleLen)
            {
                int n = await st.ReadAsync(remoteBytes.AsMemory(got, sampleLen - got), timeoutCts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                got += n;
            }

            if (got != sampleLen || !localBytes.AsSpan().SequenceEqual(remoteBytes))
            {
                return new RefreshVerificationResult(
                    false,
                    "Refreshed link does not match the partially downloaded file (content mismatch). Partial progress preserved.",
                    probe);
            }

            return new RefreshVerificationResult(true, null, probe);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new RefreshVerificationResult(false, "Overlap verification failed: " + ex.Message, probe);
        }
    }

    private readonly string _url;
    private readonly string _destPath;
    private readonly string _runId;
    private readonly string _partPath;
    private readonly long _total;
    private readonly bool _ranges;
    private readonly bool _adaptive;
    private readonly bool _overwriteExisting;
    private readonly string? _expectedETag;
    private readonly DateTimeOffset? _expectedLastModified;
    private readonly DownloadHeaders _headers;
    private readonly SpeedLimiter _localLimiter = new();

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
    private int _dynamicSplits;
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
                StateChanged?.Invoke(value);
        }
    }

    public string? FinalPath { get; private set; }
    public string PartFilePath => _partPath;
    public long Done => Interlocked.Read(ref _done);
    public long Total => _total;
    public int Active => Volatile.Read(ref _active);
    public int TargetConnections => Volatile.Read(ref _targetConn);
    public int Restarts => Volatile.Read(ref _restarts);
    public int DynamicSplits => Volatile.Read(ref _dynamicSplits);
    public int BlockCount { get { lock (_lk) return _blocks.Count; } }
    public bool RangesSupported => _ranges;
    public bool IsSparseDirectWrite => _isSparse;
    public void SetSpeedLimitKBps(int kbps) => _localLimiter.SetLimitKBps(kbps);

    public FastEngine(
        string url,
        string destPath,
        long total,
        bool ranges,
        int conn,
        bool adaptive = true,
        DownloadHeaders? headers = null,
        string? existingRunId = null,
        string? existingPartPath = null,
        bool overwriteExisting = false,
        int speedLimitKBps = 0,
        string? expectedETag = null,
        DateTimeOffset? expectedLastModified = null)
    {
        _url = url;
        _destPath = destPath;
        _total = total;
        _ranges = ranges && total > 0;
        _adaptive = _ranges && adaptive;
        _overwriteExisting = overwriteExisting;
        _expectedETag = expectedETag;
        _expectedLastModified = expectedLastModified;
        _localLimiter.SetLimitKBps(speedLimitKBps);
        _targetConn = _ranges ? Math.Clamp(conn, 1, MaxAdaptiveConnections) : 1;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _runId = string.IsNullOrWhiteSpace(existingRunId)
            ? Guid.NewGuid().ToString("N")[..12]
            : existingRunId;
        _partPath = string.IsNullOrWhiteSpace(existingPartPath)
            ? $"{_destPath}.{_runId}.rdpart"
            : existingPartPath;
    }

    public List<BlockState> ExportBlocks()
    {
        lock (_lk)
        {
            var list = new List<BlockState>(_blocks.Count);
            foreach (var b in _blocks)
            {
                list.Add(new BlockState { Index = b.Index, Start = b.Start, Pos = b.Pos, End = b.End });
            }
            return list;
        }
    }

    /// <summary>
    /// Flushes written data to disk before capturing block offsets so crash recovery never trusts unflushed RAM buffers.
    /// </summary>
    public List<BlockState> FlushAndExportBlocks()
    {
        SafeFileHandle? h;
        lock (_lk) { h = _writeHandle; }
        if (h != null && !h.IsClosed && !h.IsInvalid)
        {
            try { RandomAccess.FlushToDisk(h); } catch { }
        }
        return ExportBlocks();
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
                fs.SetLength(_total);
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
            try { RandomAccess.FlushToDisk(h); } catch { }
            try { h.Dispose(); } catch { }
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
                _blocks.Add(new WorkBlock { Index = 0, Start = 0, Pos = 0, End = _total > 0 ? _total : long.MaxValue });
            }
            else
            {
                long blockLen = BlockSize;
                if (_total < (long)BlockSize * Math.Max(1, _targetConn))
                {
                    blockLen = Math.Clamp(_total / Math.Max(1, _targetConn), MinInitialBlockBytes, BlockSize);
                }

                int count = (int)((_total + blockLen - 1) / blockLen);
                for (int i = 0; i < count; i++)
                {
                    long st = (long)i * blockLen;
                    long en = Math.Min(st + blockLen, _total);
                    _blocks.Add(new WorkBlock { Index = i, Start = st, Pos = st, End = en });
                }
            }
        }

        Interlocked.Exchange(ref _done, 0);
        if (Paused)
        {
            CloseWriteHandle();
            State = EngineState.Paused;
            return;
        }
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
                _blocks.Add(new WorkBlock { Index = pb.Index, Start = pb.Start, Pos = pos, End = pb.End, InUse = false });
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
        if (!_ranges) return;
        if (State == EngineState.Paused || State == EngineState.Completed || State == EngineState.Cancelled)
            return;

        Paused = true;
        State = EngineState.Pausing;
        CancelActiveToken();

        if (Volatile.Read(ref _active) == 0)
        {
            CloseWriteHandle();
            State = EngineState.Paused;
        }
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
            OpenSparsePartFile(isResume: true);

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

        int splittableSlots = CountPotentialWorkerSlots();
        int spawnCount = Math.Min(initialWorkers, Math.Max(unfinished, splittableSlots));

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
            _ = Task.Run(() => RunAdaptiveScalerAsync(token));
    }

    private int CountUnfinishedBlocks()
    {
        lock (_lk)
        {
            int count = 0;
            foreach (var b in _blocks)
                if (b.Pos < b.End) count++;
            return count;
        }
    }

    private int CountAvailableBlocks()
    {
        lock (_lk)
        {
            int count = 0;
            foreach (var b in _blocks)
                if (!b.InUse && b.Pos < b.End) count++;
            return count;
        }
    }

    private async Task RunAdaptiveScalerAsync(CancellationToken token)
    {
        long prevBytes = Done;
        double prevSpeed = 0;
        int plateauSteps = 0;

        while (!Cancel && !Paused && !token.IsCancellationRequested)
        {
            try { await Task.Delay(3000, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            if (Cancel || Paused || token.IsCancellationRequested) return;

            long nowBytes = Done;
            double speed = Math.Max(0, (nowBytes - prevBytes) / 3.0);
            prevBytes = nowBytes;

            if (Volatile.Read(ref _rateLimitHits) > 0)
            {
                int cur = Volatile.Read(ref _targetConn);
                if (cur > 2) Volatile.Write(ref _targetConn, Math.Max(2, cur / 2));
                return;
            }

            int available = CountAvailableBlocks();
            int currentActive = Volatile.Read(ref _active);
            int currentTarget = Volatile.Read(ref _targetConn);

            if (available <= 1 || currentTarget >= MaxAdaptiveConnections)
                return;
            if (_localLimiter.IsLimited || SpeedLimiter.Global.IsLimited)
                continue;

            if (prevSpeed <= 0)
            {
                prevSpeed = speed;
                if (speed > 64 * 1024 && currentActive >= currentTarget)
                    SpawnExtraWorkers(Math.Min(2, Math.Min(available - 1, MaxAdaptiveConnections - currentTarget)), token);
                continue;
            }

            if (speed >= prevSpeed * 1.08 && speed > 64 * 1024)
            {
                plateauSteps = 0;
                prevSpeed = speed;
                int add = Math.Min(2, Math.Min(available - 1, MaxAdaptiveConnections - currentTarget));
                if (add > 0) SpawnExtraWorkers(add, token);
            }
            else
            {
                plateauSteps++;
                if (plateauSteps >= 2) return;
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

    private int CountPotentialWorkerSlots()
    {
        lock (_lk)
        {
            if (!_ranges) return 1;
            long totalRem = 0;
            int unfinished = 0;
            foreach (var b in _blocks)
            {
                long rem = b.End - b.Pos;
                if (rem > 0)
                {
                    unfinished++;
                    totalRem += rem;
                }
            }
            if (unfinished == 0) return 0;
            int bySize = (int)Math.Max(1, totalRem / (MinSplitRemainingBytes / 2));
            return Math.Max(unfinished, bySize);
        }
    }

    private WorkBlock? ClaimNextBlock()
    {
        lock (_lk)
        {
            if (_active > _targetConn) return null;

            // 1. Prefer any unclaimed unfinished block first
            for (int i = 0; i < _blocks.Count; i++)
            {
                var b = _blocks[i];
                if (!b.InUse && b.Pos < b.End)
                {
                    b.InUse = true;
                    return b;
                }
            }

            // 2. Dynamic block splitting (work-stealing): split the largest active block in half
            if (_ranges && _blocks.Count < MaxDynamicBlocks)
            {
                int bestIdx = -1;
                long bestRem = MinSplitRemainingBytes - 1;

                for (int i = 0; i < _blocks.Count; i++)
                {
                    var b = _blocks[i];
                    long rem = b.End - b.Pos;
                    if (b.InUse && rem > bestRem)
                    {
                        bestRem = rem;
                        bestIdx = i;
                    }
                }

                if (bestIdx >= 0)
                {
                    var donor = _blocks[bestIdx];
                    long mid = donor.Pos + (bestRem / 2);
                    long oldEnd = donor.End;
                    donor.End = mid;

                    var stolen = new WorkBlock
                    {
                        Index = bestIdx + 1,
                        Start = mid,
                        Pos = mid,
                        End = oldEnd,
                        InUse = true
                    };

                    _blocks.Insert(bestIdx + 1, stolen);
                    for (int k = bestIdx + 1; k < _blocks.Count; k++)
                        _blocks[k].Index = k;

                    Interlocked.Increment(ref _dynamicSplits);
                    return stolen;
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
                OnWorkersStopped();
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
                bool sentIfRange = false;
                if (_ranges)
                {
                    req.Headers.Range = new RangeHeaderValue(pos, end - 1);
                    if (IsStrongETag(_expectedETag))
                    {
                        req.Headers.TryAddWithoutValidation("If-Range", _expectedETag!.Trim());
                        sentIfRange = true;
                    }
                    else if (_expectedLastModified.HasValue)
                    {
                        req.Headers.IfRange = new RangeConditionHeaderValue(_expectedLastModified.Value);
                        sentIfRange = true;
                    }
                }

                using var resp = await SharedClient.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable)
                {
                    Interlocked.Increment(ref _rateLimitHits);
                    throw new ServerRateLimitException(resp.StatusCode);
                }

                if (_ranges)
                {
                    if (resp.StatusCode == HttpStatusCode.OK && sentIfRange)
                        throw new RemoteFileChangedException("The file on the server changed since this download started. Use Redownload to fetch the updated file.");

                    if (resp.StatusCode != HttpStatusCode.PartialContent)
                        throw new IOException($"Server ignored the range request (HTTP {(int)resp.StatusCode}).");

                    var cr = resp.Content.Headers.ContentRange;
                    if (cr == null || !cr.HasRange || cr.From != pos || !cr.To.HasValue || cr.To.Value < pos)
                    {
                        throw new IOException($"Invalid Content-Range header ({cr?.ToString() ?? "missing"}) for requested offset {pos}.");
                    }

                    if (cr.HasLength && cr.Length.HasValue && _total > 0 && cr.Length.Value != _total)
                    {
                        throw new RemoteFileChangedException($"Remote file size changed ({cr.Length.Value:N0} bytes vs expected {_total:N0} bytes).");
                    }
                }

                resp.EnsureSuccessStatusCode();

                await using var st = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var handle = _writeHandle ?? throw new IOException("Output file handle is closed.");

                var sw = Stopwatch.StartNew();
                long winStartMs = 0;
                long winBytes = 0;
                int slowStrikes = 0;

                while (!Cancel && !Paused && !token.IsCancellationRequested)
                {
                    long curEnd;
                    lock (_lk) { curEnd = block.End; }
                    long rem = curEnd - pos;
                    if (rem <= 0) break;

                    int want = (int)Math.Min(buf.Length, rem);
                    int n = await st.ReadAsync(buf.AsMemory(0, want), token)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(20), token)
                        .ConfigureAwait(false);

                    if (n <= 0) break;

                    int eff;
                    lock (_lk)
                    {
                        curEnd = block.End;
                        eff = (int)Math.Min(n, curEnd - pos);
                    }
                    if (eff <= 0) break;

                    await _localLimiter.ThrottleAsync(eff, token).ConfigureAwait(false);
                    await SpeedLimiter.Global.ThrottleAsync(eff, token).ConfigureAwait(false);

                    await RandomAccess.WriteAsync(handle, buf.AsMemory(0, eff), pos, token).ConfigureAwait(false);

                    pos += eff;
                    lock (_lk)
                    {
                        // Guard against any concurrent shrink that could make Pos slightly exceed End
                        if (pos > block.End) pos = block.End;
                        block.Pos = pos;
                    }
                    Interlocked.Add(ref _done, eff);
                    winBytes += eff;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - winStartMs >= 2000)
                    {
                        double rate = winBytes * 1000.0 / (nowMs - winStartMs);
                        lock (_lk) { _workerRates[workerId] = rate; }
                        winBytes = 0;
                        winStartMs = nowMs;

                        long checkEnd;
                        lock (_lk) { checkEnd = block.End; }
                        if (_ranges && !_localLimiter.IsLimited && !SpeedLimiter.Global.IsLimited && nowMs > 6000 && (checkEnd - pos) > 2 * 1024 * 1024)
                        {
                            if (IsWorkerSlow(workerId, rate))
                            {
                                slowStrikes++;
                                if (slowStrikes >= 2)
                                    throw new RestartBlockException();
                            }
                            else
                            {
                                slowStrikes = 0;
                            }
                        }
                    }
                }

                if (Cancel || Paused || token.IsCancellationRequested) return;
                long finalEnd;
                lock (_lk) { finalEnd = block.End; }
                if (pos >= finalEnd) return;
                if (!_ranges)
                {
                    if (_total > 0 && pos < _total)
                        throw new IOException($"Connection closed early ({pos:N0} of {_total:N0} bytes received).");
                    return;
                }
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
            catch (ServerRateLimitException ex)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return;

                int totalHits = Volatile.Read(ref _rateLimitHits);
                int curTarget = Volatile.Read(ref _targetConn);
                if (curTarget > 1)
                    Volatile.Write(ref _targetConn, Math.Max(1, curTarget / 2));

                if (totalHits >= MaxTotalRateLimitHits)
                {
                    string hint = ex.StatusCode == HttpStatusCode.Forbidden
                        ? "Server returned 403 Forbidden (link may have expired — use Refresh Download Address)."
                        : $"Server rate-limited the download (HTTP {(int)ex.StatusCode}).";
                    throw new IOException(hint);
                }

                attempt++;
                if (attempt >= 4)
                {
                    string hint = ex.StatusCode == HttpStatusCode.Forbidden
                        ? "Server returned 403 Forbidden (link may have expired — use Refresh Download Address)."
                        : $"Server returned HTTP {(int)ex.StatusCode} repeatedly.";
                    throw new IOException(hint);
                }

                int delayMs = Math.Min(6000, 1200 * attempt);
                try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                // Retire excess workers after backoff so remaining workers don't hammer the server
                if (Volatile.Read(ref _active) > Volatile.Read(ref _targetConn))
                    return;
            }
            catch (RemoteFileChangedException)
            {
                throw;
            }
            catch (Exception)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return;
                attempt++;
                if (!_ranges || attempt >= 5) throw;
                try { await Task.Delay(1000 * attempt, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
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
                if (b.Pos < b.End) return false;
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

            if (_total > 0)
            {
                long actualLen = new FileInfo(_partPath).Length;
                if (actualLen != _total)
                    throw new IOException($"Completed file size mismatch ({actualLen:N0} bytes vs expected {_total:N0} bytes).");
            }

            string finalTarget = _overwriteExisting ? _destPath : GetUniquePath(_destPath);
            File.Move(_partPath, finalTarget, overwrite: _overwriteExisting);
            MarkOfTheWebHelper.TryApply(finalTarget, _url, _headers.Referer);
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
                if (File.Exists(_partPath)) File.Delete(_partPath);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}
