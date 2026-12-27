using System;
using System.Buffers;
using System.Collections.Concurrent;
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

public readonly record struct FileProbeInfo(long Total, bool Ranges, string Name, string? ETag = null, DateTimeOffset? LastModified = null, string? ResolvedUrl = null);

public readonly record struct RefreshVerificationResult(bool IsValid, string? ErrorMessage, FileProbeInfo? ProbeInfo);

internal sealed class WorkBlock
{
    public int Index;
    public long Start;
    public long Pos;
    public long End;
    public bool InUse;
    public double RateBps;
}

internal sealed class RestartBlockException : Exception { }

internal sealed class StallTimeoutException : IOException
{
    public StallTimeoutException(string message) : base(message) { }
}

internal sealed class RemoteFileChangedException : IOException
{
    public RemoteFileChangedException(string message) : base(message) { }
}

internal sealed class ServerRateLimitException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public int? RetryAfterMs { get; }
    public ServerRateLimitException(HttpStatusCode code, int? retryAfterMs = null) : base($"Server returned {(int)code}")
    {
        StatusCode = code;
        RetryAfterMs = retryAfterMs;
    }
}

public sealed partial class FastEngine
{
    public const int BlockSize = 8 * 1024 * 1024;
    public const int MinSplitRemainingBytes = 1 * 1024 * 1024;
    private const int MinInitialBlockBytes = 512 * 1024;
    private const int MaxDynamicBlocks = 4096;
    private const int NetBufSize = 64 * 1024;
    private const int ThrottledWriteCoalesceBytes = 64 * 1024;
    private const int WriteCoalesceMaxIntervalMs = 150;
    private const double MinSplitRemainingSeconds = 2.0;
    private const int DefaultStaggerMs = 8;
    private const int RateLimitedStaggerMs = 45;
    private const long RateLimitedHostTtlMs = 30L * 60 * 1000;
    private const int MaxSanitizedFileNameLength = 160;
    private const int MaxAdaptiveConnections = 32;

    private static readonly ConcurrentDictionary<string, long> RateLimitedHosts = new(StringComparer.OrdinalIgnoreCase);
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

    private const int MaxConsecutiveRateLimitFailures = 8;
    private const int MaxTotalForbiddenHits = 6;

    // Tracks concurrent active FastEngine transfers globally and per-host so starting a 2nd download
    // or browsing the same site shares bandwidth and server concurrency limits without starving active transfers.
    private static int _activeEngineCount;
    private static readonly ConcurrentDictionary<string, int> ActiveHostTransfers = new(StringComparer.OrdinalIgnoreCase);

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
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            // Redirects are followed manually via SendWithSafeRedirectsAsync so manually attached
            // Cookie / Authorization headers are stripped whenever the host, port, or scheme changes.
            AllowAutoRedirect = false,
            UseCookies = false
        };
        ProxyConfig.ApplyToHandler(handler);

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static bool IsBidiOrControlFormatChar(char ch)
    {
        if (ch < 0x20 || ch == 0x7F) return true;
        return ch is '\u200E' or '\u200F' or '\u061C' or '\uFEFF'
            or (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069');
    }

    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "download.bin";

        // Strip Unicode bidirectional override/isolate characters (prevents RLO extension spoofing) and control chars
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char ch in name)
        {
            if (!IsBidiOrControlFormatChar(ch))
                sb.Append(ch);
        }
        name = sb.ToString();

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

        // Keep filenames <= 160 chars so deep Downloads subfolders + ".{id}.rdpart" stay safely under MAX_PATH (260)
        if (name.Length > MaxSanitizedFileNameLength)
        {
            string ext = Path.GetExtension(name);
            if (ext.Length > 32) ext = string.Empty;
            string baseName = ext.Length > 0 ? name[..^ext.Length] : name;
            int maxBase = Math.Max(1, MaxSanitizedFileNameLength - ext.Length);
            name = baseName[..Math.Min(baseName.Length, maxBase)].TrimEnd(' ', '.') + ext;
            if (string.IsNullOrWhiteSpace(name)) return "download.bin";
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

    public static string FormatBytes(long b)
    {
        if (b >= 1024L * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024L * 1024) return $"{b / (1024d * 1024):N1} MB";
        if (b >= 1024L) return $"{b / 1024d:N1} KB";
        return $"{b} B";
    }

    private const int MaxSafeRedirects = 10;

    internal static bool IsSensitiveHeaderName(string name) =>
        DownloadHeaders.IsSensitiveHeaderName(name);

    internal static bool ShouldForwardSensitiveHeaders(Uri from, Uri to)
    {
        if (!string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase))
            return false;
        if (from.Port != to.Port)
            return false;
        if (!string.Equals(from.Scheme, to.Scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    internal static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        Func<Uri, bool, HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        int maxRedirects = MaxSafeRedirects)
    {
        Uri currentUri = initialUri;
        bool includeSensitive = true;

        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            var req = requestFactory(currentUri, includeSensitive);
            HttpResponseMessage resp;
            try
            {
                resp = await client.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            }
            catch
            {
                req.Dispose();
                throw;
            }

            bool isRedirect = resp.StatusCode is
                HttpStatusCode.MovedPermanently or
                HttpStatusCode.Found or
                HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or
                HttpStatusCode.PermanentRedirect;

            if (!isRedirect || resp.Headers.Location == null)
                return resp;

            Uri location = resp.Headers.Location;
            resp.Dispose();
            req.Dispose();

            if (hop == maxRedirects)
                throw new HttpRequestException($"Too many redirects (more than {maxRedirects}).");

            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Redirected to unsupported URI scheme '{nextUri.Scheme}'.");
            }

            if (includeSensitive && !ShouldForwardSensitiveHeaders(currentUri, nextUri))
            {
                includeSensitive = false;
            }

            currentUri = nextUri;
        }

        throw new HttpRequestException($"Too many redirects (more than {maxRedirects}).");
    }

    internal static string? ApplyRefererPolicy(string? referer, bool includeSensitiveHeaders, Uri? targetUri)
    {
        if (string.IsNullOrWhiteSpace(referer))
            return null;

        string trimmed = referer.Trim();
        if (includeSensitiveHeaders)
            return trimmed;

        // Cross-origin redirect: enforce strict-origin-when-cross-origin (omit on HTTPS -> HTTP downgrade).
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var refUri))
            return null;
        if (!string.Equals(refUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(refUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        if (targetUri != null &&
            string.Equals(refUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return refUri.GetLeftPart(UriPartial.Authority) + "/";
    }

    private static void ApplyHeaders(HttpRequestMessage req, DownloadHeaders? headers, bool includeSensitiveHeaders = true)
    {
        string ua = !string.IsNullOrWhiteSpace(headers?.UserAgent)
            ? headers.UserAgent!
            : DefaultUserAgent;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);

        string? safeReferer = ApplyRefererPolicy(headers?.Referer, includeSensitiveHeaders, req.RequestUri);
        if (!string.IsNullOrWhiteSpace(safeReferer))
            req.Headers.TryAddWithoutValidation("Referer", safeReferer);

        if (includeSensitiveHeaders && !string.IsNullOrWhiteSpace(headers?.Cookie))
            req.Headers.TryAddWithoutValidation("Cookie", headers.Cookie.Trim());

        bool hasCustomAccept = false;
        if (headers?.CustomHeaders != null)
        {
            foreach (var kv in headers.CustomHeaders)
            {
                string key = kv.Key?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key)) continue;
                if (string.Equals(key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(key, "Accept", StringComparison.OrdinalIgnoreCase)) hasCustomAccept = true;
                if (!includeSensitiveHeaders && IsSensitiveHeaderName(key)) continue;
                req.Headers.TryAddWithoutValidation(key, kv.Value ?? string.Empty);
            }
        }

        if (!hasCustomAccept)
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
    }

    internal static bool IsGoogleDriveHost(Uri? uri)
    {
        if (uri == null) return false;
        return uri.Host.Equals("drive.google.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("drive.usercontent.google.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extracts the direct confirmation download URL from Google Drive's large-file virus-scan warning HTML page
    /// (supports both the modern drive.usercontent.google.com download-form and legacy uc-download-link anchor).
    /// </summary>
    internal static string? TryExtractGoogleDriveConfirmUrl(string html, Uri currentUri, bool allowLoopbackForTests = false)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        bool isDrive = IsGoogleDriveHost(currentUri);
        if (!isDrive && !(allowLoopbackForTests && (currentUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) || currentUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))))
            return null;

        // 1. Modern format: <form id="download-form" action="https://drive.usercontent.google.com/download" ...>
        var formMatch = Regex.Match(html, @"<form\b[^>]*\bid\s*=\s*[""']download-form[""'][^>]*\baction\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!formMatch.Success)
        {
            formMatch = Regex.Match(html, @"<form\b[^>]*\baction\s*=\s*[""']([^""']*drive\.usercontent\.google\.com/download[^""']*)[""'][^>]*>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        }

        if (formMatch.Success)
        {
            string actionRaw = WebUtility.HtmlDecode(formMatch.Groups[1].Value.Trim());
            string formBody = formMatch.Groups[2].Value;
            if (Uri.TryCreate(currentUri, actionRaw, out var actionUri))
            {
                var queryParts = new List<string>();
                foreach (Match inp in Regex.Matches(formBody, @"<input\b[^>]*>", RegexOptions.IgnoreCase))
                {
                    string tag = inp.Value;
                    var nameM = Regex.Match(tag, @"\bname\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    if (!nameM.Success) continue;
                    var valM = Regex.Match(tag, @"\bvalue\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                    string k = WebUtility.HtmlDecode(nameM.Groups[1].Value);
                    string v = valM.Success ? WebUtility.HtmlDecode(valM.Groups[1].Value) : string.Empty;
                    queryParts.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}");
                }

                if (queryParts.Count > 0)
                {
                    string sep = string.IsNullOrEmpty(actionUri.Query) ? "?" : "&";
                    string candidate = actionUri.AbsoluteUri + sep + string.Join("&", queryParts);
                    if (Uri.TryCreate(candidate, UriKind.Absolute, out var finalUri) &&
                        IsAllowedGoogleDriveTarget(finalUri, allowLoopbackForTests))
                    {
                        return finalUri.AbsoluteUri;
                    }
                }
            }
        }

        // 2. Legacy format: <a id="uc-download-link" href="/uc?export=download&amp;confirm=...&amp;id=...">
        var linkMatch = Regex.Match(html, @"<a\b[^>]*\bid\s*=\s*[""']uc-download-link[""'][^>]*\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (!linkMatch.Success)
            linkMatch = Regex.Match(html, @"href\s*=\s*[""']([^""']*[?&]confirm=[^""']+)[""']", RegexOptions.IgnoreCase);

        if (linkMatch.Success)
        {
            string href = WebUtility.HtmlDecode(linkMatch.Groups[1].Value.Trim());
            if (Uri.TryCreate(currentUri, href, out var confirmUri) &&
                IsAllowedGoogleDriveTarget(confirmUri, allowLoopbackForTests))
            {
                return confirmUri.AbsoluteUri;
            }
        }

        return null;
    }

    private static bool IsAllowedGoogleDriveTarget(Uri uri, bool allowLoopbackForTests)
    {
        if (allowLoopbackForTests &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return uri.Scheme == Uri.UriSchemeHttps && IsGoogleDriveHost(uri);
    }

    private static async Task<string?> TryReadGoogleDriveConfirmFromResponseAsync(HttpResponseMessage resp, Uri requestUri, CancellationToken ct)
    {
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            return null;
        Uri effectiveUri = resp.RequestMessage?.RequestUri ?? requestUri;
        if (!IsGoogleDriveHost(effectiveUri) && !IsGoogleDriveHost(requestUri))
            return null;

        try
        {
            await using var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buf = new byte[16 * 1024];
            int total = 0;
            int n;
            while (total < 512 * 1024 && (n = await st.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, 512 * 1024 - total)), ct).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                total += n;
            }
            string html = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            return TryExtractGoogleDriveConfirmUrl(html, effectiveUri);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<FileProbeInfo> ProbeAsync(string url, DownloadHeaders? headers = null, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        var probeUri = new Uri(url);
        HttpResponseMessage resp = await SendWithSafeRedirectsAsync(
            SharedClient,
            probeUri,
            (uri, includeSensitive) =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                ApplyHeaders(req, headers, includeSensitive);
                req.Headers.Range = new RangeHeaderValue(0, 0);
                return req;
            },
            HttpCompletionOption.ResponseHeadersRead,
            timeoutCts.Token).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
        {
            resp.Dispose();
            resp = await SendWithSafeRedirectsAsync(
                SharedClient,
                probeUri,
                (uri, includeSensitive) =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    ApplyHeaders(req, headers, includeSensitive);
                    return req;
                },
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
        }

        // Google Drive large-file virus-scan confirmation bypass (max 1 hop)
        string? driveConfirmUrl = await TryReadGoogleDriveConfirmFromResponseAsync(resp, probeUri, timeoutCts.Token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(driveConfirmUrl))
        {
            resp.Dispose();
            var confirmUri = new Uri(driveConfirmUrl);
            resp = await SendWithSafeRedirectsAsync(
                SharedClient,
                confirmUri,
                (uri, includeSensitive) =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    ApplyHeaders(req, headers, includeSensitive);
                    req.Headers.Range = new RangeHeaderValue(0, 0);
                    return req;
                },
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);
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

            // Drain the tiny 1-byte Range: bytes=0-0 body so SocketsHttpHandler returns the warm TCP+TLS socket
            // to the connection pool for Worker 0 instead of closing and re-handshaking.
            if (resp.StatusCode == HttpStatusCode.PartialContent &&
                (resp.Content.Headers.ContentLength ?? -1) is >= 0 and <= 1024)
            {
                try
                {
                    await using var drainStream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                    byte[] drainBuf = new byte[1024];
                    int drained = 0;
                    while (drained < drainBuf.Length)
                    {
                        int r = await drainStream.ReadAsync(drainBuf.AsMemory(drained, drainBuf.Length - drained), timeoutCts.Token).ConfigureAwait(false);
                        if (r <= 0) break;
                        drained += r;
                    }
                }
                catch { }
            }

            return new FileProbeInfo(total, ranges && total > 0, SanitizeFileName(name), etag, lastMod, driveConfirmUrl);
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

            using var resp = await SendWithSafeRedirectsAsync(
                SharedClient,
                new Uri(newUrl),
                (uri, includeSensitive) =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    ApplyHeaders(req, headers, includeSensitive);
                    req.Headers.Range = new RangeHeaderValue(sampleStart, sampleStart + sampleLen - 1);
                    return req;
                },
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);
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
    private bool _adaptive;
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
    private int _forbiddenHits;
    internal const int RateLimitStepDownCooldownMs = 350;
    internal const int DefaultZeroByteQuietCooldownMs = 4_000;
    internal const int DefaultRecoveryCleanWindowMs = 15_000;
    internal const int DefaultRecoverySecondWindowMs = 45_000;
    internal const int DefaultRecoveryRejectWindowMs = 5_000;
    internal const int DefaultRecoveryPollIntervalMs = 3_000;
    private const int MaxRecoveryProbes = 2;

    private int _consecutiveRateLimitFailures;
    private long _lastRateLimitStepDownTick;
    private int _requestedConn;
    private int _recoveryCeiling;
    private int _recoveryProbesUsed;
    private int _anySuccessHeaderReceived;
    private int _pendingRetirements;
    private long _firstZeroByteRateLimitTick;
    private long _lastStepDownOrErrorTick;
    private long _lastRecoveryProbeTick;
    private string? _statusMessage;
    private int _relaunchCount;
    private bool _isSparse;
    private int _registeredActiveEngine;
    private volatile int _state = (int)EngineState.Idle;

    public volatile bool Cancel;
    public volatile bool Paused;
    public volatile string? Error;

    public event Action<EngineState>? StateChanged;
    public event Action<string?>? StatusMessageChanged;

    public string? StatusMessage => Volatile.Read(ref _statusMessage);
    internal int RecoveryProbesAttempted => Volatile.Read(ref _recoveryProbesUsed);
    internal int? ZeroByteQuietCooldownMsOverride { get; set; }
    internal int? RecoveryCleanWindowMsOverride { get; set; }
    internal int? RecoverySecondWindowMsOverride { get; set; }
    internal int? RecoveryRejectWindowMsOverride { get; set; }
    internal int? RecoveryPollIntervalMsOverride { get; set; }

    private void SetStatusMessage(string? message)
    {
        string? prev = Interlocked.Exchange(ref _statusMessage, message);
        if (!string.Equals(prev, message, StringComparison.Ordinal))
            StatusMessageChanged?.Invoke(message);
    }

    private void ResetConnectionHealthState(int targetConn)
    {
        lock (_lk)
        {
            _requestedConn = targetConn;
            _recoveryCeiling = targetConn;
            _pendingRetirements = 0;
        }
        Interlocked.Exchange(ref _recoveryProbesUsed, 0);
        Interlocked.Exchange(ref _anySuccessHeaderReceived, 0);
        Interlocked.Exchange(ref _firstZeroByteRateLimitTick, 0);
        Volatile.Write(ref _lastStepDownOrErrorTick, 0);
        Volatile.Write(ref _lastRecoveryProbeTick, 0);
        SetStatusMessage(null);
    }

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
    public bool AdaptiveEnabled => _adaptive;
    public string? ConnectionCapReason { get; private set; }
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
        ResetConnectionHealthState(_targetConn);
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

    internal Action? BeforeFlushHookForTests { get; set; }

    /// <summary>
    /// Captures block offsets FIRST and flushes written bytes to disk SECOND so every byte up to
    /// the returned offsets is guaranteed durable on disk before downloads.json is saved
    /// (crash-recovery invariant: flushed disk bytes >= saved block offsets).
    /// </summary>
    public bool TryFlushAndExportBlocks(out List<BlockState> snapshot)
    {
        snapshot = ExportBlocks();
        BeforeFlushHookForTests?.Invoke();
        SafeFileHandle? h;
        lock (_lk) { h = _writeHandle; }
        if (h != null && !h.IsClosed && !h.IsInvalid)
        {
            try
            {
                RandomAccess.FlushToDisk(h);
            }
            catch (Exception ex)
            {
                RiftLogger.Warn("FastEngine", "RandomAccess.FlushToDisk failed; skipping checkpoint update.", ex);
                return false;
            }
        }
        return true;
    }

    public List<BlockState> FlushAndExportBlocks()
    {
        TryFlushAndExportBlocks(out var snapshot);
        return snapshot;
    }

    internal static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{name}({n}){ext}");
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

    /// <summary>
    /// Computes contiguous per-connection slice size so large files (e.g. 2 GB across 8 connections)
    /// use 8 long-lived HTTP range streams (matching IDM) instead of 256+ small 8 MB requests that
    /// trigger HTTP 429 rate limits on hosts like Gofile.io, while keeping small files split across workers.
    /// </summary>
    public static long ComputeInitialBlockSize(long totalBytes, int connections)
    {
        if (totalBytes <= 0) return BlockSize;
        int conns = Math.Clamp(connections, 1, MaxAdaptiveConnections);
        long equalSlice = (totalBytes + conns - 1) / conns;
        return Math.Max(MinInitialBlockBytes, equalSlice);
    }

    internal static int? ParseRetryAfterMs(HttpResponseHeaders? headers)
    {
        var ra = headers?.RetryAfter;
        if (ra == null) return null;

        if (ra.Delta.HasValue)
        {
            double ms = ra.Delta.Value.TotalMilliseconds;
            if (ms > 0) return (int)Math.Clamp(ms, 1000, 60_000);
        }
        else if (ra.Date.HasValue)
        {
            double ms = (ra.Date.Value - DateTimeOffset.UtcNow).TotalMilliseconds;
            if (ms > 0) return (int)Math.Clamp(ms, 1000, 60_000);
        }
        return null;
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
                long blockLen = ComputeInitialBlockSize(_total, _targetConn);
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
        ResetConnectionHealthState(_targetConn);
        LaunchWorkers(_targetConn);
    }

    /// <summary>
    /// Losslessly coalesces fragmented/legacy 8 MB blocks into contiguous slices matching targetConnections:
    /// 1. Merges adjacent blocks whenever the preceding block is complete OR the following block is untouched,
    ///    preserving 100% of already-downloaded byte ranges without re-downloading a single byte.
    /// 2. If fewer unfinished runs remain than targetConnections, proportionally slices the largest remaining
    ///    runs (down to MinInitialBlockBytes) so all workers immediately run long-lived parallel streams.
    /// </summary>
    public static List<BlockState> CoalesceBlocks(List<BlockState> blocks, long totalBytes, int targetConnections)
    {
        if (blocks == null || blocks.Count == 0)
            return new List<BlockState>();

        int conns = Math.Clamp(targetConnections, 1, MaxAdaptiveConnections);

        // Validate contiguity before touching anything; if non-contiguous, preserve clamped copies safely
        var normalized = new List<BlockState>(blocks.Count);
        long cursor = 0;
        bool isContiguous = totalBytes > 0;
        foreach (var b in blocks)
        {
            long pos = Math.Clamp(b.Pos, b.Start, b.End);
            normalized.Add(new BlockState { Index = normalized.Count, Start = b.Start, Pos = pos, End = b.End });
            if (isContiguous)
            {
                if (b.Start != cursor || b.End < b.Start)
                    isContiguous = false;
                else
                    cursor = b.End;
            }
        }
        if (!isContiguous || cursor != totalBytes)
            return normalized;

        // Phase 1: Merge all adjacent compatible runs
        var merged = new List<BlockState>(normalized.Count);
        foreach (var cur in normalized)
        {
            if (cur.End == cur.Start && merged.Count > 0)
                continue;

            if (merged.Count == 0)
            {
                merged.Add(cur);
                continue;
            }

            var prev = merged[^1];
            bool prevComplete = prev.Pos >= prev.End;
            bool curUntouched = cur.Pos <= cur.Start;

            if (prevComplete)
            {
                // [prev.Start..prev.End) done + [cur.Start..cur.Pos) done => [prev.Start..cur.Pos) done
                prev.Pos = cur.Pos;
                prev.End = cur.End;
            }
            else if (curUntouched)
            {
                // [prev.Pos..prev.End) remaining + [cur.Start..cur.End) remaining => [prev.Pos..cur.End) remaining
                prev.End = cur.End;
            }
            else
            {
                // Unfinished gap followed by already-downloaded data cannot merge without re-downloading
                merged.Add(cur);
            }
        }

        // Phase 2: If fewer unfinished runs exist than targetConnections, balance slices across largest runs
        int unfinishedCount = 0;
        long totalRemaining = 0;
        foreach (var b in merged)
        {
            long rem = b.End - b.Pos;
            if (rem > 0)
            {
                unfinishedCount++;
                totalRemaining += rem;
            }
        }

        if (totalRemaining <= 0 || unfinishedCount >= conns)
        {
            for (int i = 0; i < merged.Count; i++)
                merged[i].Index = i;
            return merged;
        }

        int[] sliceCounts = new int[merged.Count];
        for (int i = 0; i < merged.Count; i++)
            sliceCounts[i] = (merged[i].End - merged[i].Pos) > 0 ? 1 : 0;

        int extraBudget = conns - unfinishedCount;
        while (extraBudget > 0)
        {
            int bestIdx = -1;
            double bestScore = 0;
            for (int i = 0; i < merged.Count; i++)
            {
                if (sliceCounts[i] <= 0) continue;
                long rem = merged[i].End - merged[i].Pos;
                int nextSlices = sliceCounts[i] + 1;
                if (rem / nextSlices < MinInitialBlockBytes) continue;

                double score = (double)rem / sliceCounts[i];
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0) break;
            sliceCounts[bestIdx]++;
            extraBudget--;
        }

        var result = new List<BlockState>(merged.Count + conns);
        for (int i = 0; i < merged.Count; i++)
        {
            var b = merged[i];
            int parts = sliceCounts[i];
            if (parts <= 1)
            {
                result.Add(new BlockState { Index = result.Count, Start = b.Start, Pos = b.Pos, End = b.End });
                continue;
            }

            long rem = b.End - b.Pos;
            long partLen = (rem + parts - 1) / parts;
            long segStart = b.Pos;

            for (int p = 0; p < parts && segStart < b.End; p++)
            {
                long segEnd = (p == parts - 1) ? b.End : Math.Min(segStart + partLen, b.End);
                if (p == 0)
                {
                    // First slice keeps the block's already-downloaded prefix [b.Start..b.Pos)
                    result.Add(new BlockState { Index = result.Count, Start = b.Start, Pos = b.Pos, End = segEnd });
                }
                else
                {
                    result.Add(new BlockState { Index = result.Count, Start = segStart, Pos = segStart, End = segEnd });
                }
                segStart = segEnd;
            }
        }

        return result;
    }

    public void StartFromPersisted(List<BlockState> persistedBlocks, int connections)
    {
        if (!_ranges || persistedBlocks == null || persistedBlocks.Count == 0 || !File.Exists(_partPath))
        {
            StartFresh();
            return;
        }

        _targetConn = Math.Clamp(connections, 1, MaxAdaptiveConnections);
        ResetConnectionHealthState(_targetConn);
        var coalesced = CoalesceBlocks(persistedBlocks, _total, _targetConn);
        if (coalesced.Count != persistedBlocks.Count)
        {
            RiftLogger.Info("FastEngine", $"Coalesced {persistedBlocks.Count} persisted blocks into {coalesced.Count} contiguous slice(s) for {_targetConn} connection(s).");
        }

        long highestWrittenOffset = 0;
        foreach (var pb in coalesced)
        {
            long pos = Math.Clamp(pb.Pos, pb.Start, pb.End);
            if (pos > highestWrittenOffset) highestWrittenOffset = pos;
        }

        try
        {
            long partLen = new FileInfo(_partPath).Length;
            if (partLen < highestWrittenOffset || (_total > 0 && partLen > _total))
            {
                RiftLogger.Warn("FastEngine", $"Partial file length ({partLen:N0}) does not match persisted offsets (max {highestWrittenOffset:N0}, total {_total:N0}); restarting cleanly.");
                StartFresh();
                return;
            }
        }
        catch
        {
            StartFresh();
            return;
        }

        long verifiedDone = 0;

        lock (_lk)
        {
            _blocks.Clear();
            for (int i = 0; i < coalesced.Count; i++)
            {
                var pb = coalesced[i];
                long pos = Math.Clamp(pb.Pos, pb.Start, pb.End);
                _blocks.Add(new WorkBlock { Index = i, Start = pb.Start, Pos = pos, End = pb.End, InUse = false });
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
        SetStatusMessage(null);
        State = EngineState.Pausing;
        CancelActiveToken();

        if (Volatile.Read(ref _active) == 0)
        {
            CloseWriteHandle();
            State = EngineState.Paused;
        }
    }

    public void Resume(int newConn, bool? adaptive = null)
    {
        if (!_ranges || State != EngineState.Paused) return;
        Paused = false;
        Error = null;
        _rateLimitHits = 0;
        _forbiddenHits = 0;
        _consecutiveRateLimitFailures = 0;
        _lastRateLimitStepDownTick = 0;
        _relaunchCount = 0;
        _targetConn = Math.Clamp(newConn, 1, MaxAdaptiveConnections);
        ResetConnectionHealthState(_targetConn);
        if (adaptive.HasValue)
            _adaptive = _ranges && adaptive.Value;

        long verifiedDone = 0;
        lock (_lk)
        {
            var snapshot = new List<BlockState>(_blocks.Count);
            foreach (var b in _blocks)
            {
                long pos = Math.Clamp(b.Pos, b.Start, b.End);
                snapshot.Add(new BlockState { Index = b.Index, Start = b.Start, Pos = pos, End = b.End });
            }

            var coalesced = CoalesceBlocks(snapshot, _total, _targetConn);
            if (coalesced.Count != snapshot.Count)
            {
                RiftLogger.Info("FastEngine", $"Coalesced {snapshot.Count} paused blocks into {coalesced.Count} contiguous slice(s) for {_targetConn} connection(s).");
            }

            _blocks.Clear();
            for (int i = 0; i < coalesced.Count; i++)
            {
                var cb = coalesced[i];
                long pos = Math.Clamp(cb.Pos, cb.Start, cb.End);
                _blocks.Add(new WorkBlock { Index = i, Start = cb.Start, Pos = pos, End = cb.End, InUse = false });
                verifiedDone += (pos - cb.Start);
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
        SetStatusMessage(null);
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
            _pendingRetirements = 0;
        }

        RegisterActiveEngine();
        State = EngineState.Downloading;
        Interlocked.Exchange(ref _active, spawnCount);

        int staggerMs = ComputeWorkerStaggerMs(_url, _ranges, _total, spawnCount);
        for (int i = 0; i < spawnCount; i++)
        {
            int wid = Interlocked.Increment(ref _nextWorkerId);
            int startDelayMs = staggerMs > 0 ? i * staggerMs : 0;
            _ = Task.Run(() => RunWorkerAsync(wid, token, startDelayMs));
        }

        if (_adaptive && _ranges)
        {
            ConnectionCapReason = null;
            _ = Task.Run(() => RunAdaptiveScalerAsync(token));
        }
        else if (_ranges)
        {
            ConnectionCapReason = $"Fixed at {spawnCount} connection{(spawnCount == 1 ? "" : "s")}";
        }
        else
        {
            ConnectionCapReason = "Single connection (server does not support range requests)";
        }

        if (_ranges && _requestedConn > 1)
        {
            _ = Task.Run(() => RunConnectionRecoveryMonitorAsync(token));
        }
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

            // Stop scaling permanently once the server signals any rate or concurrency limit
            if (Volatile.Read(ref _rateLimitHits) > 0 || Volatile.Read(ref _forbiddenHits) > 0)
            {
                int cap = Math.Max(1, Volatile.Read(ref _targetConn));
                ConnectionCapReason = $"Server connection limit reached ({cap} connection{(cap == 1 ? "" : "s")})";
                return;
            }

            int potentialSlots = CountPotentialWorkerSlots();
            int currentActive = Volatile.Read(ref _active);
            int currentTarget = Volatile.Read(ref _targetConn);
            int activeEngines = Math.Max(1, Volatile.Read(ref _activeEngineCount));
            int effectiveMaxConn = activeEngines > 1
                ? Math.Max(4, MaxAdaptiveConnections / activeEngines)
                : MaxAdaptiveConnections;
            int spareSlots = potentialSlots - currentTarget;

            if (spareSlots <= 0)
            {
                ConnectionCapReason = $"All file segments claimed ({currentTarget} connection{(currentTarget == 1 ? "" : "s")})";
                return;
            }
            if (currentTarget >= effectiveMaxConn)
            {
                ConnectionCapReason = $"Reached maximum connection cap ({effectiveMaxConn})";
                return;
            }
            if (_localLimiter.IsLimited || SpeedLimiter.Global.IsLimited)
                continue;

            if (prevSpeed <= 0)
            {
                prevSpeed = speed;
                if (speed > 256 * 1024 && currentActive >= currentTarget)
                    SpawnExtraWorkers(Math.Min(4, Math.Min(spareSlots, effectiveMaxConn - currentTarget)), token);
                continue;
            }

            if (speed >= prevSpeed * 1.08 && speed > 256 * 1024)
            {
                plateauSteps = 0;
                prevSpeed = speed;
                int add = Math.Min(4, Math.Min(spareSlots, effectiveMaxConn - currentTarget));
                if (add > 0) SpawnExtraWorkers(add, token);
            }
            else
            {
                plateauSteps++;
                if (plateauSteps >= 3)
                {
                    ConnectionCapReason = $"Line saturated at {currentTarget} connection{(currentTarget == 1 ? "" : "s")}";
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
            _ = Task.Run(() => RunWorkerAsync(wid, token, 0));
        }
    }

    private async Task RunConnectionRecoveryMonitorAsync(CancellationToken token)
    {
        long prevDone = Done;
        int pollMs = Math.Max(40, RecoveryPollIntervalMsOverride ?? DefaultRecoveryPollIntervalMs);

        while (!Cancel && !Paused && !token.IsCancellationRequested)
        {
            try { await Task.Delay(pollMs, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            if (Cancel || Paused || token.IsCancellationRequested || State != EngineState.Downloading)
                return;

            long curDone = Done;
            bool bytesFlowing = curDone > prevDone;
            prevDone = curDone;

            if (!bytesFlowing)
                continue;

            if (Volatile.Read(ref _consecutiveRateLimitFailures) > 0 || !string.IsNullOrEmpty(StatusMessage))
                continue;

            long nowTick = Environment.TickCount64;
            long lastErr = Volatile.Read(ref _lastStepDownOrErrorTick);
            if (lastErr == 0)
                continue;

            int cleanWindow1 = RecoveryCleanWindowMsOverride ?? DefaultRecoveryCleanWindowMs;
            int cleanWindow2 = RecoverySecondWindowMsOverride ?? DefaultRecoverySecondWindowMs;
            bool shouldSpawn = false;
            int newTarget = 0;

            lock (_lk)
            {
                if (_targetConn >= _recoveryCeiling || _targetConn >= _requestedConn)
                    continue;

                int probesUsed = Volatile.Read(ref _recoveryProbesUsed);
                if (probesUsed >= MaxRecoveryProbes)
                    return;

                long requiredMs = probesUsed == 0 ? cleanWindow1 : cleanWindow2;
                if ((nowTick - lastErr) < requiredMs)
                    continue;

                if (Volatile.Read(ref _active) <= 0)
                    return;

                int slots = CountPotentialWorkerSlots();
                if (slots <= _targetConn)
                    continue;

                _targetConn = Math.Min(MaxAdaptiveConnections, _targetConn + 1);
                Interlocked.Increment(ref _recoveryProbesUsed);
                Volatile.Write(ref _lastRecoveryProbeTick, nowTick);
                Volatile.Write(ref _lastStepDownOrErrorTick, nowTick);
                newTarget = _targetConn;
                shouldSpawn = true;
            }

            if (shouldSpawn)
            {
                RiftLogger.Info("FastEngine", $"Network stable; probing connection recovery up to {newTarget} connection(s).");
                Interlocked.Increment(ref _active);
                int wid = Interlocked.Increment(ref _nextWorkerId);
                _ = Task.Run(() => RunWorkerAsync(wid, token, 0));
            }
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

    internal static void MarkHostRateLimited(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            RateLimitedHosts[uri.Host] = Environment.TickCount64;
        }
    }

    internal static bool IsKnownRateLimitedHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return false;

        if (!RateLimitedHosts.TryGetValue(uri.Host, out long ts))
            return false;

        if (Environment.TickCount64 - ts > RateLimitedHostTtlMs)
        {
            RateLimitedHosts.TryRemove(uri.Host, out _);
            return false;
        }

        return true;
    }

    internal static void ClearRateLimitedHostsForTests() => RateLimitedHosts.Clear();

    private void RegisterActiveEngine()
    {
        if (Interlocked.Exchange(ref _registeredActiveEngine, 1) != 0)
            return;

        Interlocked.Increment(ref _activeEngineCount);
        if (Uri.TryCreate(_url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            ActiveHostTransfers.AddOrUpdate(uri.Host, 1, (_, c) => c + 1);
        }
    }

    private void UnregisterActiveEngine()
    {
        if (Interlocked.Exchange(ref _registeredActiveEngine, 0) == 0)
            return;

        Interlocked.Decrement(ref _activeEngineCount);
        if (Uri.TryCreate(_url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            ActiveHostTransfers.AddOrUpdate(uri.Host, 0, (_, c) => Math.Max(0, c - 1));
        }
    }

    internal static int GetActiveHostTransferCount(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return ActiveHostTransfers.TryGetValue(uri.Host, out int count) ? count : 0;
        }
        return 0;
    }

    internal static int ComputeWorkerStaggerMs(string url, bool ranges, long totalBytes, int spawnCount)
    {
        if (!ranges || totalBytes < 10L * 1024 * 1024 || spawnCount <= 1)
            return 0;

        if (IsKnownRateLimitedHost(url) || GetActiveHostTransferCount(url) > 1)
            return RateLimitedStaggerMs;

        return DefaultStaggerMs;
    }

    internal static bool ShouldSplitBlock(long remainingBytes, double donorRateBps)
    {
        if (remainingBytes < MinSplitRemainingBytes)
            return false;

        if (donorRateBps <= 0)
            return true;

        return (remainingBytes / donorRateBps) > MinSplitRemainingSeconds;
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
                    if (b.InUse && rem > bestRem && ShouldSplitBlock(rem, b.RateBps))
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

    private async Task RunWorkerAsync(int workerId, CancellationToken token, int startDelayMs = 0)
    {
        byte[] workerBuf = ArrayPool<byte>.Shared.Rent(NetBufSize);
        bool countedAsPendingRetirement = false;
        try
        {
            if (startDelayMs > 0)
            {
                try { await Task.Delay(startDelayMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            while (!Cancel && !Paused && !token.IsCancellationRequested)
            {
                var block = ClaimNextBlock();
                if (block == null) break;

                bool retired = false;
                try
                {
                    retired = await DownloadBlockAsync(workerId, block, workerBuf, token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lk)
                    {
                        block.InUse = false;
                        block.RateBps = 0;
                        _workerRates.Remove(workerId);
                    }
                }

                if (retired)
                {
                    countedAsPendingRetirement = true;
                    break;
                }
                if (!_ranges) break;
            }
        }
        catch (Exception ex)
        {
            if (!Cancel && !Paused)
            {
                if (IsDiskFullException(ex))
                {
                    if (_ranges)
                    {
                        Error = "Not enough disk space. Free up space and resume to continue.";
                        Paused = true;
                    }
                    else
                    {
                        Error = "Not enough disk space.";
                        Cancel = true;
                    }
                    CancelActiveToken();
                }
                else
                {
                    // On ranged downloads, never let one starved/dropped worker abort healthy sibling workers:
                    // step down _targetConn and retire this worker so surviving connections finish its block.
                    bool retiredGracefully = false;
                    if (_ranges && !IsFatalDownloadError(ex))
                    {
                        lock (_lk)
                        {
                            int effectiveActive = Volatile.Read(ref _active) - _pendingRetirements;
                            if (_targetConn > 1 && effectiveActive > 1)
                            {
                                _targetConn = Math.Max(1, _targetConn - 1);
                                _pendingRetirements++;
                                Volatile.Write(ref _lastStepDownOrErrorTick, Environment.TickCount64);
                                retiredGracefully = true;
                                countedAsPendingRetirement = true;
                            }
                        }
                    }

                    if (retiredGracefully)
                    {
                        RiftLogger.Info("FastEngine", $"Worker {workerId} retired after transient error ({ex.Message}); continuing with {_targetConn} connection(s).");
                    }
                    else
                    {
                        Error = ex.Message;
                        Cancel = true;
                        CancelActiveToken();
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workerBuf);
            int remainingActive = Interlocked.Decrement(ref _active);
            if (countedAsPendingRetirement)
            {
                lock (_lk)
                {
                    if (_pendingRetirements > 0) _pendingRetirements--;
                }
            }
            if (remainingActive == 0)
                OnWorkersStopped();
        }
    }

    private const int MaxConsecutiveBlockAttempts = 8;
    private const int MaxTotalBlockRetries = 60;
    private const long TailFastReconnectBytes = 2L * 1024 * 1024;
    private static readonly TimeSpan DefaultResponseHeadersTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DefaultNormalReadStallTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DefaultTailReadStallTimeout = TimeSpan.FromSeconds(12);

    private const int HResultDiskFull = unchecked((int)0x80070070);
    private const int HResultHandleDiskFull = unchecked((int)0x80070027);

    internal static bool IsDiskFullException(Exception? ex)
    {
        while (ex != null)
        {
            if (ex is IOException ioEx &&
                (ioEx.HResult == HResultDiskFull || ioEx.HResult == HResultHandleDiskFull))
            {
                return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }

    internal static bool IsFatalDownloadError(Exception ex)
    {
        if (ex is RemoteFileChangedException or UnauthorizedAccessException or DirectoryNotFoundException)
            return true;
        if (IsDiskFullException(ex))
            return true;
        if (ex is IOException ioEx &&
            (ioEx.Message.Contains("Invalid Content-Range", StringComparison.OrdinalIgnoreCase) ||
             ioEx.Message.Contains("Output file handle is closed", StringComparison.OrdinalIgnoreCase) ||
             ioEx.Message.Contains("returned an HTML page instead of the expected file", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private bool IsHtmlDestination()
    {
        string ext = Path.GetExtension(_destPath);
        return string.Equals(ext, ".html", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".htm", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".xhtml", StringComparison.OrdinalIgnoreCase);
    }

    private bool HasExplicitNonHtmlExtension()
    {
        string ext = Path.GetExtension(_destPath);
        return !string.IsNullOrEmpty(ext) && !IsHtmlDestination();
    }

    internal TimeSpan? ResponseHeadersTimeoutOverride { get; set; }
    internal TimeSpan? NormalReadStallTimeoutOverride { get; set; }
    internal TimeSpan? TailReadStallTimeoutOverride { get; set; }

    private async Task<bool> DownloadBlockAsync(int workerId, WorkBlock block, byte[] buf, CancellationToken token)
    {
        int attempt = 0;
        int totalRetries = 0;
        int tailTrickleRestarts = 0;
        bool forceFreshConnection = false;
        bool triedDriveConfirm = false;
        int maxBufLen = Math.Min(NetBufSize, buf.Length);
        var initialUri = new Uri(_url);

        while (!Cancel && !Paused && !token.IsCancellationRequested)
        {
            long pos, end;
            lock (_lk)
            {
                pos = block.Pos;
                end = block.End;
            }
            if (pos >= end) return false;

            long posBeforeAttempt = pos;
            bool sentIfRange = false;
            bool useFreshSocket = forceFreshConnection;
            bool receivedBodyBytes = false;

            try
            {
                TimeSpan headerTimeout = ResponseHeadersTimeoutOverride ?? DefaultResponseHeadersTimeout;
                HttpResponseMessage resp;
                using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    headerCts.CancelAfter(headerTimeout);
                    try
                    {
                        resp = await SendWithSafeRedirectsAsync(
                            SharedClient,
                            initialUri,
                            (uri, includeSensitive) =>
                            {
                                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                                ApplyHeaders(req, _headers, includeSensitive);
                                if (useFreshSocket)
                                    req.Headers.ConnectionClose = true;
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
                                return req;
                            },
                            HttpCompletionOption.ResponseHeadersRead,
                            headerCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!Cancel && !Paused && !token.IsCancellationRequested)
                    {
                        throw new StallTimeoutException($"Response headers timed out after {headerTimeout.TotalSeconds:F0}s");
                    }
                }

                using var ownedResp = resp;

                if (resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    Interlocked.Increment(ref _forbiddenHits);
                    MarkHostRateLimited(_url);
                    throw new ServerRateLimitException(resp.StatusCode);
                }

                if (resp.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout
                    or HttpStatusCode.InternalServerError)
                {
                    Interlocked.Increment(ref _rateLimitHits);
                    MarkHostRateLimited(_url);
                    throw new ServerRateLimitException(resp.StatusCode, ParseRetryAfterMs(resp.Headers));
                }

                if (_ranges)
                {
                    if (resp.StatusCode == HttpStatusCode.OK && sentIfRange)
                    {
                        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
                        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) && !IsHtmlDestination())
                        {
                            // Anti-bot challenge or transient WAF HTML page — treat as rate-limit/403 rather than file-changed
                            Interlocked.Increment(ref _rateLimitHits);
                            MarkHostRateLimited(_url);
                            throw new ServerRateLimitException(HttpStatusCode.ServiceUnavailable);
                        }
                        throw new RemoteFileChangedException("The file on the server changed since this download started. Use Redownload to fetch the updated file.");
                    }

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
                Interlocked.Increment(ref _anySuccessHeaderReceived);

                if (!_ranges)
                {
                    string? nonRangeMediaType = resp.Content.Headers.ContentType?.MediaType;
                    if (string.Equals(nonRangeMediaType, "text/html", StringComparison.OrdinalIgnoreCase) &&
                        HasExplicitNonHtmlExtension())
                    {
                        if (!triedDriveConfirm)
                        {
                            triedDriveConfirm = true;
                            string? driveConfirmUrl = await TryReadGoogleDriveConfirmFromResponseAsync(resp, initialUri, token).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(driveConfirmUrl))
                            {
                                resp.Dispose();
                                initialUri = new Uri(driveConfirmUrl);
                                continue;
                            }
                        }
                        throw new IOException("Server returned an HTML page instead of the expected file.");
                    }
                }

                await using var st = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var handle = _writeHandle ?? throw new IOException("Output file handle is closed.");

                var sw = Stopwatch.StartNew();
                long winStartMs = 0;
                long winBytes = 0;
                int slowStrikes = 0;
                int buffered = 0;
                long lastFlushMs = 0;

                // One linked CTS per HTTP attempt (re-armed via CancelAfter) eliminates per-read allocations & timer churn.
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);

                async ValueTask FlushBufferedAsync()
                {
                    if (buffered <= 0) return;

                    int toWrite;
                    lock (_lk)
                    {
                        long allowed = block.End - pos;
                        toWrite = (int)Math.Min(buffered, Math.Max(0, allowed));
                    }
                    buffered = 0;
                    if (toWrite <= 0) return;

                    await RandomAccess.WriteAsync(handle, buf.AsMemory(0, toWrite), pos, token).ConfigureAwait(false);

                    pos += toWrite;
                    lock (_lk)
                    {
                        // Guard against any concurrent shrink that could make Pos slightly exceed End
                        if (pos > block.End) pos = block.End;
                        block.Pos = pos;
                    }
                    Interlocked.Add(ref _done, toWrite);
                    lastFlushMs = sw.ElapsedMilliseconds;
                }

                while (!Cancel && !Paused && !token.IsCancellationRequested)
                {
                    long curEnd;
                    lock (_lk) { curEnd = block.End; }
                    long rem = curEnd - (pos + buffered);
                    if (rem <= 0)
                    {
                        await FlushBufferedAsync().ConfigureAwait(false);
                        break;
                    }

                    int space = maxBufLen - buffered;
                    if (space <= 0)
                    {
                        await FlushBufferedAsync().ConfigureAwait(false);
                        continue;
                    }

                    int want = (int)Math.Min(space, rem);
                    bool isTailRead = _ranges && (Volatile.Read(ref _active) <= 1 || rem <= TailFastReconnectBytes);
                    TimeSpan readTimeout = isTailRead
                        ? (TailReadStallTimeoutOverride ?? DefaultTailReadStallTimeout)
                        : (NormalReadStallTimeoutOverride ?? DefaultNormalReadStallTimeout);

                    int n;
                    readCts.CancelAfter(readTimeout);
                    try
                    {
                        n = await st.ReadAsync(buf.AsMemory(buffered, want), readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!Cancel && !Paused && !token.IsCancellationRequested)
                    {
                        if (buffered > 0)
                        {
                            try { await FlushBufferedAsync().ConfigureAwait(false); } catch { }
                        }
                        throw new StallTimeoutException(isTailRead
                            ? $"Tail connection stalled for {readTimeout.TotalSeconds:F0}s ({FormatBytes(rem)} remaining)"
                            : $"Connection read stalled for {readTimeout.TotalSeconds:F0}s");
                    }
                    readCts.CancelAfter(Timeout.Infinite);
                    if (readCts.IsCancellationRequested && !Cancel && !Paused && !token.IsCancellationRequested)
                    {
                        // Timer fired right as ReadAsync completed; flush any buffered bytes and break to obtain a fresh CTS.
                        if (n > 0)
                        {
                            int raceEff;
                            lock (_lk)
                            {
                                curEnd = block.End;
                                raceEff = (int)Math.Min(n, Math.Max(0, curEnd - (pos + buffered)));
                            }
                            if (raceEff > 0) buffered += raceEff;
                        }
                        await FlushBufferedAsync().ConfigureAwait(false);
                        throw new RestartBlockException();
                    }

                    if (n <= 0)
                    {
                        await FlushBufferedAsync().ConfigureAwait(false);
                        break;
                    }

                    int eff;
                    lock (_lk)
                    {
                        curEnd = block.End;
                        eff = (int)Math.Min(n, Math.Max(0, curEnd - (pos + buffered)));
                    }
                    if (eff <= 0)
                    {
                        await FlushBufferedAsync().ConfigureAwait(false);
                        break;
                    }

                    await _localLimiter.ThrottleAsync(eff, token).ConfigureAwait(false);
                    await SpeedLimiter.Global.ThrottleAsync(eff, token).ConfigureAwait(false);

                    buffered += eff;
                    receivedBodyBytes = true;
                    if (_ranges && attempt != 0)
                        attempt = 0;
                    if (forceFreshConnection)
                        forceFreshConnection = false;
                    if (Volatile.Read(ref _consecutiveRateLimitFailures) != 0)
                        Interlocked.Exchange(ref _consecutiveRateLimitFailures, 0);
                    if (Volatile.Read(ref _firstZeroByteRateLimitTick) != 0)
                        Interlocked.Exchange(ref _firstZeroByteRateLimitTick, 0);
                    if (Volatile.Read(ref _statusMessage) != null)
                        SetStatusMessage(null);
                    winBytes += eff;

                    long nowMs = sw.ElapsedMilliseconds;
                    int coalesceLimit = (_localLimiter.IsLimited || SpeedLimiter.Global.IsLimited)
                        ? Math.Min(ThrottledWriteCoalesceBytes, maxBufLen)
                        : maxBufLen;

                    if (buffered >= coalesceLimit ||
                        (pos + buffered) >= curEnd ||
                        (nowMs - lastFlushMs) >= WriteCoalesceMaxIntervalMs)
                    {
                        await FlushBufferedAsync().ConfigureAwait(false);
                    }

                    if (nowMs - winStartMs >= 2000)
                    {
                        double rate = winBytes * 1000.0 / (nowMs - winStartMs);
                        lock (_lk)
                        {
                            _workerRates[workerId] = rate;
                            block.RateBps = rate;
                        }
                        winBytes = 0;
                        winStartMs = nowMs;

                        long checkEnd;
                        lock (_lk) { checkEnd = block.End; }
                        long checkRem = checkEnd - pos;
                        if (_ranges && Volatile.Read(ref _rateLimitHits) == 0 && !_localLimiter.IsLimited && !SpeedLimiter.Global.IsLimited)
                        {
                            if (nowMs > 6000 && checkRem > TailFastReconnectBytes)
                            {
                                if (IsWorkerSlow(workerId, rate))
                                {
                                    slowStrikes++;
                                    if (slowStrikes >= 2)
                                    {
                                        await FlushBufferedAsync().ConfigureAwait(false);
                                        throw new RestartBlockException();
                                    }
                                }
                                else
                                {
                                    slowStrikes = 0;
                                }
                            }
                            else if ((Volatile.Read(ref _active) <= 1 || checkRem <= TailFastReconnectBytes) && tailTrickleRestarts < 3)
                            {
                                if (rate < 1024 && nowMs >= 4000)
                                {
                                    slowStrikes++;
                                    if (slowStrikes >= 3)
                                    {
                                        tailTrickleRestarts++;
                                        await FlushBufferedAsync().ConfigureAwait(false);
                                        throw new StallTimeoutException($"Tail connection stalled below 1 KB/s ({FormatBytes(checkRem)} remaining)");
                                    }
                                }
                                else
                                {
                                    slowStrikes = 0;
                                }
                            }
                        }
                    }
                }

                if (buffered > 0 && !Cancel && !Paused && !token.IsCancellationRequested)
                {
                    await FlushBufferedAsync().ConfigureAwait(false);
                }

                if (Cancel || Paused || token.IsCancellationRequested) return false;
                long finalEnd;
                lock (_lk) { finalEnd = block.End; }
                if (pos >= finalEnd) return false;
                if (!_ranges)
                {
                    if (_total > 0 && pos < _total)
                        throw new IOException($"Connection closed early ({pos:N0} of {_total:N0} bytes received).");
                    // Mark unknown-size non-range block complete so it can never be re-claimed in a loop.
                    lock (_lk)
                    {
                        block.Pos = pos;
                        block.End = pos;
                    }
                    return false;
                }
                throw new IOException("Connection closed early.");
            }
            catch (OperationCanceledException) when (Cancel || Paused || token.IsCancellationRequested)
            {
                return false;
            }
            catch (RestartBlockException)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return false;
                forceFreshConnection = true;
                Interlocked.Increment(ref _restarts);
            }
            catch (StallTimeoutException ex)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return false;
                bool madeProgress = pos > posBeforeAttempt;
                attempt++;
                totalRetries++;
                forceFreshConnection = true;
                Interlocked.Increment(ref _restarts);
                RiftLogger.Info("FastEngine", $"{ex.Message}; reconnecting on a fresh socket at offset {pos:N0} (attempt {attempt}/{MaxConsecutiveBlockAttempts}).");

                if (!_ranges || attempt >= MaxConsecutiveBlockAttempts || totalRetries >= MaxTotalBlockRetries)
                    throw new IOException(ex.Message, ex);

                int reconnectDelayMs = madeProgress ? 200 : Math.Min(2000, 350 * attempt);
                try { await Task.Delay(reconnectDelayMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            catch (ServerRateLimitException ex)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return false;
                forceFreshConnection = true;

                long nowTick = Environment.TickCount64;
                Volatile.Write(ref _lastStepDownOrErrorTick, nowTick);

                int rejectWindowMs = RecoveryRejectWindowMsOverride ?? DefaultRecoveryRejectWindowMs;
                long lastProbeTick = Volatile.Read(ref _lastRecoveryProbeTick);
                bool rejectedRecoveryProbe = lastProbeTick > 0 && (nowTick - lastProbeTick) <= rejectWindowMs;

                bool isTransientLimit = ex.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests;
                bool zeroProgress = Volatile.Read(ref _anySuccessHeaderReceived) == 0 && Done == 0;
                if (isTransientLimit && zeroProgress)
                {
                    Interlocked.CompareExchange(ref _firstZeroByteRateLimitTick, nowTick, 0);
                }

                // Many CDNs, WAFs, and file hosts return 403 / 429 / 503 / 502 when total concurrent streams
                // from the same IP exceed their cap (e.g. while browsing or starting a 2nd download).
                // Step down target connections gently by 1 per cooldown window so a single burst never collapses N -> 1,
                // EXCEPT when zero workers have received any successful header after a full cooldown on 503/429
                // (strict per-IP limit_req servers like Vultr), where collapsing to 1 worker lets the window reset quietly.
                bool shouldRetire = false;
                bool burstBackoff = false;
                int steppedTarget = 0;
                if (_ranges)
                {
                    lock (_lk)
                    {
                        int effectiveActive = Volatile.Read(ref _active) - _pendingRetirements;

                        if (rejectedRecoveryProbe)
                        {
                            _recoveryCeiling = Math.Max(1, Math.Min(_recoveryCeiling, _targetConn - 1));
                        }

                        long firstZeroTick = Volatile.Read(ref _firstZeroByteRateLimitTick);
                        bool zeroByteWall = isTransientLimit &&
                                            zeroProgress &&
                                            firstZeroTick > 0 &&
                                            (nowTick - firstZeroTick) >= RateLimitStepDownCooldownMs;

                        if (zeroByteWall && effectiveActive > 1)
                        {
                            _targetConn = 1;
                            _lastRateLimitStepDownTick = nowTick;
                            steppedTarget = 1;
                            _pendingRetirements++;
                            block.InUse = false;
                            shouldRetire = true;
                        }
                        else if (effectiveActive > _targetConn && effectiveActive > 1)
                        {
                            // Excess worker waking up after _targetConn was already collapsed/stepped down
                            steppedTarget = _targetConn;
                            _pendingRetirements++;
                            block.InUse = false;
                            shouldRetire = true;
                        }
                        else if (_targetConn > 1 && effectiveActive > 1)
                        {
                            if (_lastRateLimitStepDownTick == 0 || (nowTick - _lastRateLimitStepDownTick) >= RateLimitStepDownCooldownMs)
                            {
                                _targetConn = Math.Max(1, _targetConn - 1);
                                _lastRateLimitStepDownTick = nowTick;
                                steppedTarget = _targetConn;

                                if (!rejectedRecoveryProbe)
                                {
                                    int floor = (isTransientLimit && _targetConn == 1 && _requestedConn >= 2) ? 2 : _targetConn;
                                    _recoveryCeiling = Math.Min(_recoveryCeiling, Math.Max(_targetConn, floor));
                                }

                                _pendingRetirements++;
                                block.InUse = false;
                                shouldRetire = true;
                            }
                            else
                            {
                                burstBackoff = true;
                            }
                        }
                    }
                }

                if (shouldRetire)
                {
                    RiftLogger.Info("FastEngine", $"Server returned HTTP {(int)ex.StatusCode}; stepped down to {steppedTarget} connection(s) and retired excess worker.");
                    return true;
                }

                if (burstBackoff)
                {
                    int cooldownWaitMs = RateLimitStepDownCooldownMs + Random.Shared.Next(60, 220);
                    try { await Task.Delay(cooldownWaitMs, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                    continue;
                }

                // Final surviving worker: if 403 persists even with 1 connection, the link/session is genuinely expired.
                if (ex.StatusCode == HttpStatusCode.Forbidden)
                {
                    attempt++;
                    if (attempt >= 3)
                    {
                        SetStatusMessage(null);
                        throw new IOException("Server returned 403 Forbidden (link may have expired — use Refresh Download Address).");
                    }

                    int delay403 = (800 * attempt) + Random.Shared.Next(100, 400);
                    SetStatusMessage($"Access denied (HTTP 403) — retrying in {Math.Ceiling(delay403 / 1000.0):F0}s...");
                    try { await Task.Delay(delay403, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                    continue;
                }

                // Last remaining worker (target == 1) on 429/503/502/504/408 — obey Retry-After or quiet cooldown with jitter
                int consec = Interlocked.Increment(ref _consecutiveRateLimitFailures);
                if (consec >= MaxConsecutiveRateLimitFailures)
                {
                    SetStatusMessage(null);
                    throw new IOException($"Server rate-limited the download (HTTP {(int)ex.StatusCode}).");
                }

                int jitterMs = Random.Shared.Next(200, 900);
                int quietCooldownMs = ZeroByteQuietCooldownMsOverride ?? DefaultZeroByteQuietCooldownMs;
                int baseDelayMs = (zeroProgress && consec == 1)
                    ? quietCooldownMs
                    : (1500 << Math.Min(consec - 1, 4));
                int backoffMs = ex.RetryAfterMs ?? Math.Min(20_000, baseDelayMs + jitterMs);

                SetStatusMessage($"Server busy (HTTP {(int)ex.StatusCode}) — retrying in {Math.Ceiling(backoffMs / 1000.0):F0}s ({consec}/{MaxConsecutiveRateLimitFailures})...");
                RiftLogger.Info("FastEngine", $"HTTP {(int)ex.StatusCode} on final worker (attempt {consec}/{MaxConsecutiveRateLimitFailures}); backing off {backoffMs} ms.");

                try { await Task.Delay(backoffMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            catch (RemoteFileChangedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (Cancel || Paused || token.IsCancellationRequested) return false;
                if (IsFatalDownloadError(ex)) throw;

                bool madeProgress = pos > posBeforeAttempt;
                attempt++;
                totalRetries++;
                forceFreshConnection = true;

                // Non-range downloads can only retry if zero body bytes were received yet (connection/header hiccup).
                // Once any body bytes arrive (buffered or flushed), a mid-stream drop/truncation must fail immediately.
                if (!_ranges)
                {
                    if (pos > 0 || receivedBodyBytes || attempt >= 3 || totalRetries >= 3)
                        throw;
                }
                else if (attempt >= MaxConsecutiveBlockAttempts || totalRetries >= MaxTotalBlockRetries)
                {
                    throw;
                }

                int retryDelayMs = madeProgress
                    ? 300 + Random.Shared.Next(0, 250)
                    : Math.Min(8000, (900 * attempt) + Random.Shared.Next(100, 450));
                try { await Task.Delay(retryDelayMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
        }
        return false;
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
        SetStatusMessage(null);
        if (Cancel && Error == null)
        {
            UnregisterActiveEngine();
            CloseWriteHandle();
            DeletePartFile();
            State = EngineState.Cancelled;
            return;
        }
        if (Error != null && Paused && _ranges && !AllBlocksComplete())
        {
            UnregisterActiveEngine();
            CloseWriteHandle();
            State = EngineState.Paused;
            return;
        }
        if (Error != null)
        {
            UnregisterActiveEngine();
            CloseWriteHandle();
            if (!_ranges) DeletePartFile();
            State = EngineState.Failed;
            return;
        }
        if (Paused && !AllBlocksComplete())
        {
            UnregisterActiveEngine();
            CloseWriteHandle();
            State = EngineState.Paused;
            return;
        }

        if (_ranges && !AllBlocksComplete() && Interlocked.Increment(ref _relaunchCount) <= 8)
        {
            LaunchWorkers(Math.Max(1, Volatile.Read(ref _targetConn)));
            return;
        }

        UnregisterActiveEngine();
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

            if (_isSparse)
            {
                SafeFileHandle? sparseHandle;
                lock (_lk) { sparseHandle = _writeHandle; }
                if (sparseHandle != null && !sparseHandle.IsClosed && !sparseHandle.IsInvalid)
                {
                    if (SparseFileHelper.TryClearSparse(sparseHandle))
                        _isSparse = false;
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
