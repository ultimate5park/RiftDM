using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluxDM.Engine.Media;

namespace FluxDM.Engine;

public static class YtDlpDetector
{
    private static readonly Regex HeightQualityRegex = new(@"^(\d{3,4})p$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] StreamingHosts =
    {
        "youtube.com", "youtu.be", "music.youtube.com",
        "vimeo.com", "twitch.tv", "clips.twitch.tv",
        "tiktok.com", "vm.tiktok.com",
        "instagram.com", "dailymotion.com", "dai.ly",
        "twitter.com", "x.com",
        "reddit.com", "v.redd.it",
        "facebook.com", "fb.watch",
        "bilibili.com", "b23.tv",
        "soundcloud.com", "rumble.com", "kick.com",
        "odysee.com", "streamable.com", "ted.com"
    };

    private static readonly HashSet<string> DirectFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".iso",
        ".exe", ".msi", ".msix", ".apk", ".dmg", ".deb",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".csv",
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".mp3", ".flac", ".wav", ".png", ".jpg", ".jpeg", ".bin"
    };

    private static readonly SemaphoreSlim YtDlpLock = new(1, 1);
    private static readonly SemaphoreSlim JsRuntimeLock = new(1, 1);

    public static bool IsDirectHlsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsYouTubeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        return host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal) || host == "youtu.be";
    }

    public static bool IsStreamingUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

        string path = uri.AbsolutePath;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];

        foreach (string h in StreamingHosts)
        {
            if (host == h || host.EndsWith("." + h, StringComparison.Ordinal))
            {
                string ext = Path.GetExtension(path);
                if (!string.IsNullOrEmpty(ext) && DirectFileExtensions.Contains(ext))
                    return false;
                return true;
            }
        }

        return false;
    }

    public static string? FindExecutable(string exeName)
    {
        string inAppData = Path.Combine(AppSettings.ToolsRoot, exeName);
        if (File.Exists(inAppData)) return inAppData;

        string besideExe = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(besideExe)) return besideExe;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim().Trim('"'), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    /// <summary>
    /// Finds an already-installed JS runtime supported by yt-dlp EJS (deno, qjs/QuickJS-NG, or node).
    /// Returns the argument value for `--js-runtimes`, e.g. `quickjs:C:\...\qjs.exe`.
    /// </summary>
    public static string? FindJsRuntimeSpec()
    {
        string? deno = FindExecutable("deno.exe");
        if (!string.IsNullOrEmpty(deno)) return $"deno:{deno}";

        string? qjs = FindExecutable("qjs.exe");
        if (!string.IsNullOrEmpty(qjs)) return $"quickjs:{qjs}";

        string? node = FindExecutable("node.exe");
        if (!string.IsNullOrEmpty(node)) return $"node:{node}";

        return null;
    }

    /// <summary>
    /// Ensures a yt-dlp-compatible JS runtime exists for solving YouTube's EJS challenges.
    /// Reuses existing deno/qjs/node if installed; otherwise silently downloads the lightweight (~1.8 MB)
    /// QuickJS-NG standalone Windows binary into %APPDATA%\FluxDM\Tools\qjs.exe.
    /// </summary>
    public static async Task<string?> EnsureJsRuntimeSpecAsync(Action<string>? onStatus, CancellationToken ct)
    {
        string? existing = FindJsRuntimeSpec();
        if (!string.IsNullOrEmpty(existing))
            return existing;

        await JsRuntimeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            existing = FindJsRuntimeSpec();
            if (!string.IsNullOrEmpty(existing))
                return existing;

            Directory.CreateDirectory(AppSettings.ToolsRoot);
            string targetPath = Path.Combine(AppSettings.ToolsRoot, "qjs.exe");
            string tmpPath = targetPath + ".downloading";

            string[] urls =
            {
                "https://github.com/quickjs-ng/quickjs/releases/latest/download/qjs-windows-x86_64.exe",
                "https://github.com/quickjs-ng/quickjs/releases/download/v0.18.0/qjs-windows-x86_64.exe"
            };

            onStatus?.Invoke("Setting up JS solver (one-time, ~1.8 MB)...");

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FastEngine.DefaultUserAgent);

            foreach (string url in urls)
            {
                try
                {
                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;

                    await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                    {
                        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                        await dst.FlushAsync(ct).ConfigureAwait(false);
                    }

                    if (new FileInfo(tmpPath).Length > 100 * 1024)
                    {
                        File.Move(tmpPath, targetPath, overwrite: true);
                        return $"quickjs:{targetPath}";
                    }
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }
            }

            return null;
        }
        finally
        {
            JsRuntimeLock.Release();
        }
    }

    public static async Task<string> EnsureYtDlpAsync(Action<string>? onStatus, CancellationToken ct)
    {
        string? existing = FindExecutable("yt-dlp.exe");
        if (!string.IsNullOrEmpty(existing))
            return existing;

        await YtDlpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            existing = FindExecutable("yt-dlp.exe");
            if (!string.IsNullOrEmpty(existing))
                return existing;

            Directory.CreateDirectory(AppSettings.ToolsRoot);
            string targetPath = Path.Combine(AppSettings.ToolsRoot, "yt-dlp.exe");
            string tmpPath = targetPath + ".downloading";

            onStatus?.Invoke("Setting up video extractor (one-time)...");

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FastEngine.DefaultUserAgent);

            const string downloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
            using var resp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true))
            {
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                await dst.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tmpPath, targetPath, overwrite: true);
            return targetPath;
        }
        finally
        {
            YtDlpLock.Release();
        }
    }

    internal static int ParseRequestedHeight(string? quality)
    {
        string q = (quality ?? "best").Trim().ToLowerInvariant();
        if (q is "8k") return 4320;
        if (q is "4k") return 2160;
        if (q is "2k") return 1440;
        var m = HeightQualityRegex.Match(q);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
            return h;
        return 0;
    }

    internal static int NormalizeResolutionBucket(int width, int height)
    {
        int dim = (width > 0 && height > 0) ? Math.Min(width, height) : Math.Max(width, height);
        if (dim < 100) return 0;

        return dim switch
        {
            >= 4000 => 4320,
            >= 2000 => 2160,
            >= 1350 => 1440,
            >= 1000 => 1080,
            >= 680 => 720,
            >= 520 => 540,
            >= 450 => 480,
            >= 330 => 360,
            >= 220 => 240,
            >= 130 => 144,
            _ => dim
        };
    }

    public static async Task<(string? Title, List<ProbedVideoFormat> Formats)> ProbeVideoFormatsAsync(
        string url,
        DownloadHeaders? headers,
        CancellationToken ct)
    {
        var result = new List<ProbedVideoFormat>();

        try
        {
            string ytDlpExe = await EnsureYtDlpAsync(null, ct).ConfigureAwait(false);
            string? jsRuntime = await EnsureJsRuntimeSpecAsync(null, ct).ConfigureAwait(false);

            string? json = await RunMetadataJsonAsync(
                ytDlpExe, jsRuntime, url, headers, TimeSpan.FromSeconds(22), ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(json))
                return (null, result);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? rawTitle = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString()
                : null;
            string? cleanTitle = !string.IsNullOrWhiteSpace(rawTitle) ? FastEngine.SanitizeFileName(rawTitle) : null;

            double duration = GetJsonDouble(root, "duration");
            if (!root.TryGetProperty("formats", out var formatsEl) || formatsEl.ValueKind != JsonValueKind.Array)
                return (cleanTitle, result);

            // 1. Find best audio-only stream (prefer M4A/MP4 for native MP4 muxing)
            long bestM4aAudioBytes = 0;
            double bestM4aAudioScore = -1;
            long bestAnyAudioBytes = 0;
            double bestAnyAudioScore = -1;
            string bestAudioExt = "M4A";

            foreach (var f in formatsEl.EnumerateArray())
            {
                string fmtUrl = GetJsonString(f, "url");
                if (string.IsNullOrWhiteSpace(fmtUrl)) continue;

                string vcodec = GetJsonString(f, "vcodec");
                string acodec = GetJsonString(f, "acodec");
                if (IsCodecNone(acodec) || !IsCodecNone(vcodec)) continue;

                string ext = GetJsonString(f, "ext").ToLowerInvariant();
                if (ext == "mhtml") continue;

                double abr = GetJsonDouble(f, "abr");
                if (abr <= 0) abr = GetJsonDouble(f, "tbr");
                long sz = EstimateFormatBytes(f, duration);

                if (abr > bestAnyAudioScore)
                {
                    bestAnyAudioScore = abr;
                    bestAnyAudioBytes = sz;
                    bestAudioExt = string.IsNullOrWhiteSpace(ext) ? "M4A" : ext.ToUpperInvariant();
                }

                if (ext is "m4a" or "mp4")
                {
                    double score = abr + (acodec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ? 200 : 0);
                    if (score > bestM4aAudioScore)
                    {
                        bestM4aAudioScore = score;
                        bestM4aAudioBytes = sz;
                    }
                }
            }

            bool hasM4aAudio = bestM4aAudioScore >= 0;
            bool hasAnyAudio = bestAnyAudioScore >= 0;

            // 2. Collect every real downloadable video resolution actually available on this page
            var byHeight = new Dictionary<int, (long Bytes, double Score, string Ext)>();

            foreach (var f in formatsEl.EnumerateArray())
            {
                string fmtUrl = GetJsonString(f, "url");
                if (string.IsNullOrWhiteSpace(fmtUrl)) continue;

                string ext = GetJsonString(f, "ext").ToLowerInvariant();
                if (ext is "mhtml" or "jpg" or "jpeg" or "png" or "webp" or "vtt" or "srt") continue;

                string vcodec = GetJsonString(f, "vcodec");
                if (IsCodecNone(vcodec)) continue;

                int w = (int)Math.Round(GetJsonDouble(f, "width"));
                int h = (int)Math.Round(GetJsonDouble(f, "height"));
                int bucket = NormalizeResolutionBucket(w, h);
                if (bucket < 100) continue;

                string acodec = GetJsonString(f, "acodec");
                bool hasAudio = !IsCodecNone(acodec);
                string proto = GetJsonString(f, "protocol").ToLowerInvariant();

                // Only list formats we can genuinely deliver cleanly (combined stream, MP4+M4A native mux pair, or HLS)
                bool playableDirect = hasAudio || (ext == "mp4" && hasM4aAudio) || proto.Contains("m3u8");
                if (!playableDirect) continue;

                double tbr = GetJsonDouble(f, "vbr");
                if (tbr <= 0) tbr = GetJsonDouble(f, "tbr");

                long rawBytes = EstimateFormatBytes(f, duration);
                long totalBytes = rawBytes > 0
                    ? rawBytes + (hasAudio ? 0 : bestM4aAudioBytes)
                    : 0;

                string outExt = (ext == "mp4" || proto.Contains("m3u8")) ? "MP4" : (string.IsNullOrWhiteSpace(ext) ? "MP4" : ext.ToUpperInvariant());
                double score = tbr
                    + (outExt == "MP4" ? 50000 : 0)
                    + (vcodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase) ? 3000 : 0)
                    + (rawBytes > 0 ? 1000 : 0);

                if (!byHeight.TryGetValue(bucket, out var cur) || score > cur.Score)
                {
                    byHeight[bucket] = (totalBytes, score, outExt);
                }
            }

            var orderedHeights = new List<int>(byHeight.Keys);
            orderedHeights.Sort((a, b) => b.CompareTo(a));

            foreach (int h in orderedHeights)
            {
                var info = byHeight[h];
                string qKey = $"{h}p";
                result.Add(new ProbedVideoFormat
                {
                    Quality = qKey,
                    Label = qKey,
                    Badge = qKey,
                    Format = info.Ext,
                    SizeBytes = info.Bytes,
                    SizeText = info.Bytes > 0 ? FormatProbeSize(info.Bytes) : string.Empty
                });
            }

            if (hasM4aAudio || hasAnyAudio)
            {
                long aBytes = hasM4aAudio ? bestM4aAudioBytes : bestAnyAudioBytes;
                string aExt = hasM4aAudio ? "M4A" : bestAudioExt;
                result.Add(new ProbedVideoFormat
                {
                    Quality = "audio",
                    Label = "Audio",
                    Badge = aExt,
                    Format = aExt,
                    SizeBytes = aBytes,
                    SizeText = aBytes > 0 ? FormatProbeSize(aBytes) : string.Empty
                });
            }

            return (cleanTitle, result);
        }
        catch
        {
            return (null, result);
        }
    }

    internal static void ApplyJsRuntimeArgs(System.Collections.ObjectModel.Collection<string> args, string? jsRuntimeSpec)
    {
        if (!string.IsNullOrWhiteSpace(jsRuntimeSpec))
        {
            args.Add("--js-runtimes");
            args.Add(jsRuntimeSpec);
        }
        args.Add("--remote-components");
        args.Add("ejs:github");
    }

    internal static async Task<string?> RunMetadataJsonAsync(
        string ytDlpExe,
        string? jsRuntimeSpec,
        string url,
        DownloadHeaders? headers,
        TimeSpan timeout,
        CancellationToken ct)
    {
        // On YouTube, try clean request first (raw browser Cookie/UA overrides can break non-web InnerTube clients)
        bool isYt = IsYouTubeUrl(url);
        string? json = await RunMetadataJsonCoreAsync(
            ytDlpExe, jsRuntimeSpec, url, includeHeaders: !isYt ? headers : null, timeout, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(json))
            return json;

        // Retry with headers (handles private/age-restricted YouTube videos or cookie-gated sites)
        if (isYt && headers != null && (!string.IsNullOrWhiteSpace(headers.Cookie) || !string.IsNullOrWhiteSpace(headers.Referer)))
        {
            return await RunMetadataJsonCoreAsync(
                ytDlpExe, jsRuntimeSpec, url, includeHeaders: headers, timeout, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<string?> RunMetadataJsonCoreAsync(
        string ytDlpExe,
        string? jsRuntimeSpec,
        string url,
        DownloadHeaders? includeHeaders,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            var psi = new ProcessStartInfo
            {
                FileName = ytDlpExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-J");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--skip-download");

            ApplyJsRuntimeArgs(psi.ArgumentList, jsRuntimeSpec);
            ApplyHeaderArgs(psi.ArgumentList, includeHeaders);
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var reg = timeoutCts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string json = await outTask.ConfigureAwait(false);
            _ = await errTask.ConfigureAwait(false);

            return proc.ExitCode == 0 ? json : null;
        }
        catch
        {
            return null;
        }
    }

    internal static void ApplyHeaderArgs(System.Collections.ObjectModel.Collection<string> args, DownloadHeaders? headers)
    {
        if (headers == null) return;
        if (!string.IsNullOrWhiteSpace(headers.UserAgent))
        {
            args.Add("--user-agent");
            args.Add(headers.UserAgent.Trim());
        }
        if (!string.IsNullOrWhiteSpace(headers.Referer))
        {
            args.Add("--referer");
            args.Add(headers.Referer.Trim());
        }
        if (!string.IsNullOrWhiteSpace(headers.Cookie))
        {
            args.Add("--add-header");
            args.Add("Cookie:" + headers.Cookie.Trim());
        }
        if (headers.CustomHeaders != null)
        {
            foreach (var kv in headers.CustomHeaders)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                args.Add("--add-header");
                args.Add($"{kv.Key.Trim()}:{kv.Value}");
            }
        }
    }

    internal static bool IsCodecNone(string? codec) =>
        string.IsNullOrWhiteSpace(codec) || codec.Equals("none", StringComparison.OrdinalIgnoreCase);

    internal static string GetJsonString(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? string.Empty;
        return string.Empty;
    }

    internal static double GetJsonDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        return 0;
    }

    internal static long EstimateFormatBytes(JsonElement f, double durationSec)
    {
        double exact = GetJsonDouble(f, "filesize");
        if (exact > 0) return (long)exact;

        double approx = GetJsonDouble(f, "filesize_approx");
        if (approx > 0) return (long)approx;

        if (durationSec > 0)
        {
            double tbr = GetJsonDouble(f, "tbr");
            if (tbr <= 0) tbr = GetJsonDouble(f, "vbr") + GetJsonDouble(f, "abr");
            if (tbr > 0) return (long)(tbr * 1000.0 / 8.0 * durationSec);
        }

        return 0;
    }

    private static string FormatProbeSize(long b)
    {
        if (b >= 1024L * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024L * 1024) return $"{b / (1024d * 1024):N1} MB";
        if (b >= 1024L) return $"{b / 1024d:N0} KB";
        return $"{b} B";
    }

    public static async Task<string?> TryProbeTitleAsync(string url, DownloadHeaders? headers, CancellationToken ct)
    {
        string? exe = FindExecutable("yt-dlp.exe");
        if (string.IsNullOrEmpty(exe)) return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(title).140B.%(ext)s");
            ApplyJsRuntimeArgs(psi.ArgumentList, FindJsRuntimeSpec());
            if (!IsYouTubeUrl(url) && !string.IsNullOrWhiteSpace(headers?.Referer))
            {
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add(headers.Referer.Trim());
            }
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            string output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } lines
                ? lines[0].Trim()
                : string.Empty;

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(firstLine) && !firstLine.StartsWith("NA", StringComparison.OrdinalIgnoreCase))
            {
                if (firstLine.EndsWith(".NA", StringComparison.OrdinalIgnoreCase))
                    firstLine = firstLine[..^3] + ".mp4";
                return FastEngine.SanitizeFileName(firstLine);
            }
        }
        catch { }

        return null;
    }
}

public sealed class YtDlpRunner
{
    private readonly string _runId;
    private readonly string _url;
    private readonly string _saveDir;
    private readonly string _customName;
    private readonly string _quality;
    private readonly DownloadHeaders _headers;
    private readonly int _speedLimitKBps;
    private readonly bool _overwriteExisting;

    private Process? _proc;
    private NativeHlsEngine? _hlsEngine;
    private readonly object _lk = new();
    private CancellationTokenSource? _cts;

    private string? _jsRuntimeSpec;
    private long _completedPriorTrackBytes;
    private long _downloaded;
    private long _total = -1;
    private double _speed;
    private double _percent;
    private double _etaSeconds = -1;
    private bool _pauseRequested;
    private bool _cancelRequested;

    private readonly List<(string Path, string VCodec, string ACodec)> _downloadedTracks = new();

    public long DownloadedBytes => _hlsEngine != null ? _hlsEngine.DownloadedBytes : Interlocked.Read(ref _downloaded);
    public long TotalBytes => _hlsEngine != null ? _hlsEngine.TotalBytes : Interlocked.Read(ref _total);
    public double SpeedBytesPerSec => _hlsEngine != null ? _hlsEngine.SpeedBytesPerSec : Volatile.Read(ref _speed);
    public double Percent => _hlsEngine != null ? _hlsEngine.Percent : Volatile.Read(ref _percent);
    public double EtaSeconds => _hlsEngine != null ? _hlsEngine.EtaSeconds : Volatile.Read(ref _etaSeconds);
    public string? DetectedTitle { get; private set; }
    public string? FinalPath { get; private set; }
    public string? Error { get; private set; }

    public event Action<string>? StatusMessage;
    public event Action<string>? TitleResolved;

    public YtDlpRunner(
        string url,
        string saveDir,
        string customName,
        string quality,
        DownloadHeaders? headers,
        int speedLimitKBps = 0,
        bool overwriteExisting = false,
        string? runId = null)
    {
        _runId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N")[..12] : runId;
        _url = url;
        _saveDir = saveDir;
        _customName = customName?.Trim() ?? string.Empty;
        _quality = string.IsNullOrWhiteSpace(quality) ? "best" : quality;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _speedLimitKBps = Math.Max(0, speedLimitKBps);
        _overwriteExisting = overwriteExisting;
    }

    private string TempRunDir => Path.Combine(AppSettings.AppDataRoot, "Temp", "stream_" + _runId);

    private sealed class StreamPlan
    {
        public string CleanTitle = string.Empty;
        public bool IsNativeMuxPair;
        public string? VideoFormatId;
        public string? AudioFormatId;
        public string? SingleFormatId;
        public string? DirectHlsUrl;
        public string FinalExtension = ".mp4";
        public long EstimatedTotalBytes;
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
            Directory.CreateDirectory(_saveDir);

            // Fast path 1: Direct .m3u8 HLS playlist -> 100% pure C# NativeHlsEngine (zero yt-dlp, zero FFmpeg)
            if (YtDlpDetector.IsDirectHlsUrl(_url))
            {
                return await RunNativeHlsAsync(_url, string.IsNullOrWhiteSpace(_customName) ? "video.mp4" : _customName, ct).ConfigureAwait(false);
            }

            string ytDlpPath = await YtDlpDetector.EnsureYtDlpAsync(
                msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);

            _jsRuntimeSpec = await YtDlpDetector.EnsureJsRuntimeSpecAsync(
                msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);

            StatusMessage?.Invoke("Resolving stream formats...");
            string? metaJson = await YtDlpDetector.RunMetadataJsonAsync(
                ytDlpPath, _jsRuntimeSpec, _url, _headers, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

            StreamPlan plan = !string.IsNullOrWhiteSpace(metaJson)
                ? BuildStreamPlanFromJson(metaJson, _quality)
                : new StreamPlan
                {
                    SingleFormatId = BuildFallbackFormatSelector(_quality),
                    FinalExtension = _quality.Equals("audio", StringComparison.OrdinalIgnoreCase) ? ".m4a" : ".mp4"
                };

            if (!string.IsNullOrWhiteSpace(plan.CleanTitle))
            {
                string display = BuildFinalFileName(plan.CleanTitle, plan.FinalExtension);
                DetectedTitle = display;
                TitleResolved?.Invoke(display);
            }

            if (plan.EstimatedTotalBytes > 0)
                Interlocked.Exchange(ref _total, plan.EstimatedTotalBytes);

            if (!string.IsNullOrWhiteSpace(plan.DirectHlsUrl))
            {
                string fileName = BuildFinalFileName(plan.CleanTitle, ".mp4");
                return await RunNativeHlsAsync(plan.DirectHlsUrl, fileName, ct).ConfigureAwait(false);
            }

            if (plan.IsNativeMuxPair && !string.IsNullOrWhiteSpace(plan.VideoFormatId) && !string.IsNullOrWhiteSpace(plan.AudioFormatId))
            {
                return await RunDualTrackNativeMuxAsync(ytDlpPath, plan, ct).ConfigureAwait(false);
            }

            return await RunSingleTrackAsync(ytDlpPath, plan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (_cancelRequested)
            {
                CleanupTempDir();
                return DownloadStatus.Cancelled;
            }
            return DownloadStatus.Paused;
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

    private async Task<DownloadStatus> RunNativeHlsAsync(string hlsUrl, string fileName, CancellationToken ct)
    {
        string safeName = FastEngine.SanitizeFileName(fileName);
        if (!safeName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            safeName = Path.GetFileNameWithoutExtension(safeName) + ".mp4";

        DetectedTitle = safeName;
        TitleResolved?.Invoke(safeName);

        string targetPath = GetTargetPath(Path.Combine(_saveDir, safeName));
        var hls = new NativeHlsEngine(hlsUrl, targetPath, TempRunDir, _quality, _headers, _speedLimitKBps);
        hls.StatusMessage += msg => StatusMessage?.Invoke(msg);

        lock (_lk) { _hlsEngine = hls; }
        try
        {
            DownloadStatus status = await hls.RunAsync().ConfigureAwait(false);
            FinalPath = hls.FinalPath;
            Error = hls.Error;
            Interlocked.Exchange(ref _downloaded, hls.DownloadedBytes);
            Interlocked.Exchange(ref _total, hls.TotalBytes);
            Volatile.Write(ref _percent, hls.Percent);
            return status;
        }
        finally
        {
            lock (_lk) { _hlsEngine = null; }
        }
    }

    private async Task<DownloadStatus> RunDualTrackNativeMuxAsync(string ytDlpPath, StreamPlan plan, CancellationToken ct)
    {
        string workDir = TempRunDir;
        Directory.CreateDirectory(workDir);
        _downloadedTracks.Clear();
        _completedPriorTrackBytes = 0;

        string formatArg = $"{plan.VideoFormatId},{plan.AudioFormatId}";
        string outTemplate = Path.Combine(workDir, "track_%(format_id)s.%(ext)s");

        StatusMessage?.Invoke("Downloading video & audio tracks...");
        bool useHeaders = !YtDlpDetector.IsYouTubeUrl(_url);
        int exitCode = await RunYtDlpProcessAsync(ytDlpPath, formatArg, outTemplate, useHeaders, ct).ConfigureAwait(false);

        // If YouTube failed without headers (e.g., age-restricted) retry once with headers
        if (exitCode != 0 && !useHeaders && !_cancelRequested && !_pauseRequested &&
            (!string.IsNullOrWhiteSpace(_headers.Cookie) || !string.IsNullOrWhiteSpace(_headers.Referer)))
        {
            Error = null;
            exitCode = await RunYtDlpProcessAsync(ytDlpPath, formatArg, outTemplate, includeHeaders: true, ct).ConfigureAwait(false);
        }

        if (_cancelRequested) { CleanupTempDir(); return DownloadStatus.Cancelled; }
        if (_pauseRequested) return DownloadStatus.Paused;
        if (exitCode != 0)
        {
            // Fallback to single combined stream if dual-track failed
            Error = null;
            plan.IsNativeMuxPair = false;
            plan.SingleFormatId = BuildFallbackFormatSelector(_quality);
            return await RunSingleTrackAsync(ytDlpPath, plan, ct).ConfigureAwait(false);
        }

        string? videoFile = null;
        string? audioFile = null;

        foreach (var (path, vc, ac) in _downloadedTracks)
        {
            if (!File.Exists(path)) continue;
            bool hasV = !YtDlpDetector.IsCodecNone(vc);
            bool hasA = !YtDlpDetector.IsCodecNone(ac);
            if (hasV && videoFile == null) videoFile = path;
            else if (hasA && audioFile == null) audioFile = path;
        }

        if (videoFile == null || audioFile == null)
        {
            foreach (string f in Directory.GetFiles(workDir, "track_*.*"))
            {
                if (f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase))
                    continue;
                string fn = Path.GetFileName(f);
                if (videoFile == null && fn.StartsWith($"track_{plan.VideoFormatId}.", StringComparison.OrdinalIgnoreCase))
                    videoFile = f;
                else if (audioFile == null && fn.StartsWith($"track_{plan.AudioFormatId}.", StringComparison.OrdinalIgnoreCase))
                    audioFile = f;
            }
        }

        if (string.IsNullOrEmpty(videoFile) || string.IsNullOrEmpty(audioFile))
        {
            Error = "Could not locate both video and audio tracks for native MP4 muxing.";
            return DownloadStatus.Failed;
        }

        string finalName = BuildFinalFileName(plan.CleanTitle, ".mp4");
        string finalDest = GetTargetPath(Path.Combine(_saveDir, finalName));

        StatusMessage?.Invoke("Muxing MP4 (native)...");
        Volatile.Write(ref _speed, 0);
        Volatile.Write(ref _etaSeconds, 0);

        await Task.Run(() =>
        {
            NativeMp4Muxer.MuxVideoAndAudio(
                videoFile,
                audioFile,
                finalDest,
                p => StatusMessage?.Invoke($"Muxing MP4 ({p * 100.0:F0}%)..."),
                ct);
        }, ct).ConfigureAwait(false);

        FinalPath = finalDest;
        if (File.Exists(finalDest))
        {
            long len = new FileInfo(finalDest).Length;
            Interlocked.Exchange(ref _downloaded, len);
            Interlocked.Exchange(ref _total, len);
        }
        Volatile.Write(ref _percent, 100.0);
        CleanupTempDir();
        return DownloadStatus.Completed;
    }

    private async Task<DownloadStatus> RunSingleTrackAsync(string ytDlpPath, StreamPlan plan, CancellationToken ct)
    {
        string workDir = TempRunDir;
        Directory.CreateDirectory(workDir);
        _downloadedTracks.Clear();
        _completedPriorTrackBytes = 0;

        string formatArg = string.IsNullOrWhiteSpace(plan.SingleFormatId)
            ? BuildFallbackFormatSelector(_quality)
            : plan.SingleFormatId;

        string outTemplate = Path.Combine(workDir, "media_%(format_id)s.%(ext)s");

        StatusMessage?.Invoke("Downloading stream...");
        bool useHeaders = !YtDlpDetector.IsYouTubeUrl(_url);
        int exitCode = await RunYtDlpProcessAsync(ytDlpPath, formatArg, outTemplate, useHeaders, ct).ConfigureAwait(false);

        if (exitCode != 0 && !_cancelRequested && !_pauseRequested)
        {
            // Retry with broad fallback selector (and opposite header setting if needed)
            string fallbackArg = BuildFallbackFormatSelector(_quality);
            if (!string.Equals(fallbackArg, formatArg, StringComparison.Ordinal))
            {
                Error = null;
                exitCode = await RunYtDlpProcessAsync(ytDlpPath, fallbackArg, outTemplate, useHeaders, ct).ConfigureAwait(false);
            }
            if (exitCode != 0 && !useHeaders && (!string.IsNullOrWhiteSpace(_headers.Cookie) || !string.IsNullOrWhiteSpace(_headers.Referer)))
            {
                Error = null;
                exitCode = await RunYtDlpProcessAsync(ytDlpPath, fallbackArg, outTemplate, includeHeaders: true, ct).ConfigureAwait(false);
            }
        }

        if (_cancelRequested) { CleanupTempDir(); return DownloadStatus.Cancelled; }
        if (_pauseRequested) return DownloadStatus.Paused;
        if (exitCode != 0) return DownloadStatus.Failed;

        string? downloadedFile = null;
        foreach (var (p, _, _) in _downloadedTracks)
        {
            if (File.Exists(p)) { downloadedFile = p; break; }
        }
        if (downloadedFile == null)
        {
            foreach (string f in Directory.GetFiles(workDir, "media_*.*"))
            {
                if (!f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase))
                {
                    downloadedFile = f;
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(downloadedFile) || !File.Exists(downloadedFile))
        {
            Error = "Downloaded media file not found.";
            return DownloadStatus.Failed;
        }

        string ext = Path.GetExtension(downloadedFile);
        if (string.IsNullOrWhiteSpace(ext)) ext = plan.FinalExtension;

        if (NativeTsToMp4Remuxer.IsMpegTsFile(downloadedFile))
        {
            string finalMp4 = GetTargetPath(Path.Combine(_saveDir, BuildFinalFileName(plan.CleanTitle, ".mp4")));
            StatusMessage?.Invoke("Muxing TS to MP4 (native)...");
            await Task.Run(() =>
            {
                NativeTsToMp4Remuxer.RemuxFilesToMp4(
                    new[] { downloadedFile },
                    finalMp4,
                    Path.Combine(workDir, "ts_mux"),
                    p => StatusMessage?.Invoke($"Muxing MP4 ({p * 100.0:F0}%)..."),
                    ct);
            }, ct).ConfigureAwait(false);

            FinalPath = finalMp4;
        }
        else
        {
            string finalFile = GetTargetPath(Path.Combine(_saveDir, BuildFinalFileName(plan.CleanTitle, ext)));
            File.Move(downloadedFile, finalFile, overwrite: _overwriteExisting);
            FinalPath = finalFile;
        }

        if (!string.IsNullOrWhiteSpace(FinalPath) && File.Exists(FinalPath))
        {
            long len = new FileInfo(FinalPath).Length;
            Interlocked.Exchange(ref _downloaded, len);
            Interlocked.Exchange(ref _total, len);
        }
        Volatile.Write(ref _percent, 100.0);
        Volatile.Write(ref _speed, 0);
        CleanupTempDir();
        return DownloadStatus.Completed;
    }

    private async Task<int> RunYtDlpProcessAsync(
        string ytDlpPath,
        string formatArg,
        string outputTemplate,
        bool includeHeaders,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add("--no-simulate");
        psi.ArgumentList.Add("--progress");
        psi.ArgumentList.Add("--newline");
        psi.ArgumentList.Add("--continue");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--no-post-overwrites");

        YtDlpDetector.ApplyJsRuntimeArgs(psi.ArgumentList, _jsRuntimeSpec);

        if (_speedLimitKBps > 0)
        {
            psi.ArgumentList.Add("--concurrent-fragments");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("--limit-rate");
            psi.ArgumentList.Add($"{_speedLimitKBps}K");
        }
        else
        {
            psi.ArgumentList.Add("--concurrent-fragments");
            psi.ArgumentList.Add("4");
        }

        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(formatArg);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputTemplate);

        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("before_dl:FLUXMETA|%(title)s|%(ext)s");

        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("after_move:FLUXTRACK|%(filepath)s|%(vcodec)s|%(acodec)s");

        psi.ArgumentList.Add("--progress-template");
        psi.ArgumentList.Add("download:FLUXPROG|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s|%(progress._percent_str)s");

        if (includeHeaders)
            YtDlpDetector.ApplyHeaderArgs(psi.ArgumentList, _headers);

        psi.ArgumentList.Add(_url);

        var proc = new Process { StartInfo = psi };
        lock (_lk) { _proc = proc; }

        var stderrLines = new List<string>();
        proc.Start();

        var stdoutTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                ParseOutputLine(line);
        });

        var stderrTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (line.StartsWith("FLUXPROG|", StringComparison.Ordinal))
                        ParseOutputLine(line);
                    else
                    {
                        lock (stderrLines)
                        {
                            stderrLines.Add(line.Trim());
                            if (stderrLines.Count > 10) stderrLines.RemoveAt(0);
                        }
                    }
                }
            }
        });

        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        int exitCode = proc.ExitCode;
        lock (_lk) { _proc = null; }
        proc.Dispose();

        if (exitCode != 0 && !_cancelRequested && !_pauseRequested)
        {
            Error = stderrLines.Count > 0 ? stderrLines[^1] : $"yt-dlp exited with code {exitCode}.";
        }
        return exitCode;
    }

    private static StreamPlan BuildStreamPlanFromJson(string json, string quality)
    {
        var plan = new StreamPlan();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string rawTitle = YtDlpDetector.GetJsonString(root, "title");
        if (!string.IsNullOrWhiteSpace(rawTitle))
            plan.CleanTitle = FastEngine.SanitizeFileName(rawTitle);

        double duration = YtDlpDetector.GetJsonDouble(root, "duration");
        string q = (quality ?? "best").Trim().ToLowerInvariant();

        if (!root.TryGetProperty("formats", out var formatsEl) || formatsEl.ValueKind != JsonValueKind.Array)
        {
            plan.SingleFormatId = BuildFallbackFormatSelector(q);
            plan.FinalExtension = q == "audio" ? ".m4a" : ".mp4";
            return plan;
        }

        // 1. Best M4A/MP4 audio-only stream
        string? bestM4aId = null;
        double bestM4aScore = -1;
        long bestM4aBytes = 0;

        string? bestAnyAudioId = null;
        string bestAnyAudioExt = ".m4a";
        double bestAnyAudioScore = -1;
        long bestAnyAudioBytes = 0;

        foreach (var f in formatsEl.EnumerateArray())
        {
            string fid = YtDlpDetector.GetJsonString(f, "format_id");
            string fmtUrl = YtDlpDetector.GetJsonString(f, "url");
            if (string.IsNullOrWhiteSpace(fid) || string.IsNullOrWhiteSpace(fmtUrl)) continue;

            string vc = YtDlpDetector.GetJsonString(f, "vcodec");
            string ac = YtDlpDetector.GetJsonString(f, "acodec");
            if (!YtDlpDetector.IsCodecNone(vc) || YtDlpDetector.IsCodecNone(ac)) continue;

            string ext = YtDlpDetector.GetJsonString(f, "ext").ToLowerInvariant();
            if (ext == "mhtml") continue;

            string proto = YtDlpDetector.GetJsonString(f, "protocol").ToLowerInvariant();
            double abr = YtDlpDetector.GetJsonDouble(f, "abr");
            if (abr <= 0) abr = YtDlpDetector.GetJsonDouble(f, "tbr");
            long bytes = YtDlpDetector.EstimateFormatBytes(f, duration);

            double score = abr + (proto.Contains("m3u8") ? -500 : 0);
            if (score > bestAnyAudioScore)
            {
                bestAnyAudioScore = score;
                bestAnyAudioId = fid;
                bestAnyAudioExt = string.IsNullOrWhiteSpace(ext) ? ".m4a" : "." + ext;
                bestAnyAudioBytes = bytes;
            }

            if (ext is "m4a" or "mp4")
            {
                double m4aScore = score + (ac.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ? 200 : 0);
                if (m4aScore > bestM4aScore)
                {
                    bestM4aScore = m4aScore;
                    bestM4aId = fid;
                    bestM4aBytes = bytes;
                }
            }
        }

        if (q == "audio")
        {
            plan.SingleFormatId = bestM4aId ?? bestAnyAudioId ?? "ba[ext=m4a]/ba/b/best";
            plan.FinalExtension = bestM4aId != null ? ".m4a" : bestAnyAudioExt;
            plan.EstimatedTotalBytes = bestM4aId != null ? bestM4aBytes : bestAnyAudioBytes;
            return plan;
        }

        int targetHeight = YtDlpDetector.ParseRequestedHeight(q);

        // 2. Find best MP4 video-only AND best combined stream matching requested height
        string? bestMp4VidId = null;
        double bestMp4VidScore = -1;
        long bestMp4VidBytes = 0;
        int bestMp4VidHeight = 0;

        string? bestMuxedId = null;
        string bestMuxedExt = ".mp4";
        string? bestMuxedHlsUrl = null;
        double bestMuxedScore = -1;
        long bestMuxedBytes = 0;
        int bestMuxedHeight = 0;

        // Track closest fallback in case requested height is lower than all available heights
        string? fallbackAnyId = null;
        string fallbackAnyExt = ".mp4";
        int fallbackMinDiff = int.MaxValue;

        foreach (var f in formatsEl.EnumerateArray())
        {
            string fid = YtDlpDetector.GetJsonString(f, "format_id");
            string fmtUrl = YtDlpDetector.GetJsonString(f, "url");
            if (string.IsNullOrWhiteSpace(fid) || string.IsNullOrWhiteSpace(fmtUrl)) continue;

            string ext = YtDlpDetector.GetJsonString(f, "ext").ToLowerInvariant();
            if (ext is "mhtml" or "jpg" or "jpeg" or "png" or "webp") continue;

            string vc = YtDlpDetector.GetJsonString(f, "vcodec");
            if (YtDlpDetector.IsCodecNone(vc)) continue;

            string ac = YtDlpDetector.GetJsonString(f, "acodec");
            bool hasAudio = !YtDlpDetector.IsCodecNone(ac);

            int w = (int)Math.Round(YtDlpDetector.GetJsonDouble(f, "width"));
            int h = (int)Math.Round(YtDlpDetector.GetJsonDouble(f, "height"));
            int bucket = YtDlpDetector.NormalizeResolutionBucket(w, h);
            if (bucket < 100) continue;

            if (hasAudio && targetHeight > 0)
            {
                int diff = Math.Abs(bucket - targetHeight);
                if (diff < fallbackMinDiff)
                {
                    fallbackMinDiff = diff;
                    fallbackAnyId = fid;
                    fallbackAnyExt = string.IsNullOrWhiteSpace(ext) ? ".mp4" : "." + ext;
                }
            }

            if (targetHeight > 0 && bucket > targetHeight) continue;

            string proto = YtDlpDetector.GetJsonString(f, "protocol").ToLowerInvariant();
            double br = YtDlpDetector.GetJsonDouble(f, "vbr");
            if (br <= 0) br = YtDlpDetector.GetJsonDouble(f, "tbr");
            long bytes = YtDlpDetector.EstimateFormatBytes(f, duration);

            if (!hasAudio && ext == "mp4" && !proto.Contains("m3u8"))
            {
                double codecBonus = vc.StartsWith("avc", StringComparison.OrdinalIgnoreCase) ? 3000 :
                                    (vc.StartsWith("hvc", StringComparison.OrdinalIgnoreCase) || vc.StartsWith("hev", StringComparison.OrdinalIgnoreCase) ? 2000 : 1000);
                double score = bucket * 10000.0 + codecBonus + br;
                if (score > bestMp4VidScore)
                {
                    bestMp4VidScore = score;
                    bestMp4VidId = fid;
                    bestMp4VidBytes = bytes;
                    bestMp4VidHeight = bucket;
                }
            }
            else if (hasAudio)
            {
                double extBonus = ext == "mp4" ? 5000 : 0;
                double score = bucket * 10000.0 + extBonus + br;
                if (score > bestMuxedScore)
                {
                    bestMuxedScore = score;
                    bestMuxedId = fid;
                    bestMuxedExt = string.IsNullOrWhiteSpace(ext) ? ".mp4" : "." + ext;
                    bestMuxedBytes = bytes;
                    bestMuxedHeight = bucket;
                    bestMuxedHlsUrl = (proto.Contains("m3u8") && fmtUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) ? fmtUrl : null;
                }
            }
        }

        // If a single combined MP4 already matches the exact requested height at <=360p (e.g., YouTube format 18), use it directly for instant finish
        if (bestMuxedId != null && bestMuxedExt == ".mp4" && string.IsNullOrEmpty(bestMuxedHlsUrl) &&
            bestMuxedHeight > 0 && bestMuxedHeight >= bestMp4VidHeight && bestMuxedHeight <= 360)
        {
            plan.SingleFormatId = bestMuxedId;
            plan.FinalExtension = ".mp4";
            plan.EstimatedTotalBytes = bestMuxedBytes;
            return plan;
        }

        if (bestMp4VidId != null && bestM4aId != null && bestMp4VidHeight >= bestMuxedHeight)
        {
            plan.IsNativeMuxPair = true;
            plan.VideoFormatId = bestMp4VidId;
            plan.AudioFormatId = bestM4aId;
            plan.FinalExtension = ".mp4";
            plan.EstimatedTotalBytes = (bestMp4VidBytes > 0 && bestM4aBytes > 0) ? (bestMp4VidBytes + bestM4aBytes) : 0;
            return plan;
        }

        if (!string.IsNullOrWhiteSpace(bestMuxedHlsUrl))
        {
            plan.DirectHlsUrl = bestMuxedHlsUrl;
            plan.FinalExtension = ".mp4";
            return plan;
        }

        if (bestMuxedId != null)
        {
            plan.SingleFormatId = bestMuxedId;
            plan.FinalExtension = bestMuxedExt;
            plan.EstimatedTotalBytes = bestMuxedBytes;
            return plan;
        }

        if (fallbackAnyId != null)
        {
            plan.SingleFormatId = fallbackAnyId;
            plan.FinalExtension = fallbackAnyExt;
            return plan;
        }

        plan.SingleFormatId = BuildFallbackFormatSelector(q);
        plan.FinalExtension = ".mp4";
        return plan;
    }

    private static string BuildFallbackFormatSelector(string quality)
    {
        string q = (quality ?? "best").Trim().ToLowerInvariant();
        if (q == "audio") return "ba[ext=m4a]/ba/b/best";
        int maxH = YtDlpDetector.ParseRequestedHeight(q);
        return maxH > 0
            ? $"b[height<={maxH}][ext=mp4]/b[height<={maxH}]/b/best"
            : "b[ext=mp4]/b/best";
    }

    private string BuildFinalFileName(string title, string ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
        if (!ext.StartsWith('.')) ext = "." + ext;

        string baseName = !string.IsNullOrWhiteSpace(_customName)
            ? Path.GetFileNameWithoutExtension(FastEngine.SanitizeFileName(_customName))
            : (!string.IsNullOrWhiteSpace(title) ? FastEngine.SanitizeFileName(title) : "video");

        if (string.IsNullOrWhiteSpace(baseName)) baseName = "video";
        return FastEngine.SanitizeFileName(baseName + ext);
    }

    private string GetTargetPath(string path)
    {
        if (_overwriteExisting || !File.Exists(path)) return path;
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

    private void ParseOutputLine(string line)
    {
        if (line.StartsWith("FLUXMETA|", StringComparison.Ordinal))
        {
            string[] parts = line.Split('|');
            if (parts.Length >= 3)
            {
                string title = parts[1].Trim();
                if (!string.IsNullOrWhiteSpace(title) && title != "NA" && string.IsNullOrWhiteSpace(DetectedTitle))
                {
                    string display = BuildFinalFileName(title, _quality.Equals("audio", StringComparison.OrdinalIgnoreCase) ? ".m4a" : ".mp4");
                    DetectedTitle = display;
                    TitleResolved?.Invoke(display);
                }
            }
            return;
        }

        if (line.StartsWith("FLUXTRACK|", StringComparison.Ordinal))
        {
            string[] p = line.Split('|');
            if (p.Length >= 4)
            {
                string path = p[1].Trim();
                string vc = p[2].Trim();
                string ac = p[3].Trim();
                if (!string.IsNullOrWhiteSpace(path) && path != "NA")
                {
                    _downloadedTracks.Add((path, vc, ac));
                    if (File.Exists(path))
                    {
                        long len = new FileInfo(path).Length;
                        _completedPriorTrackBytes += len;
                        Interlocked.Exchange(ref _downloaded, _completedPriorTrackBytes);
                    }
                }
            }
            return;
        }

        if (line.StartsWith("FLUXPROG|", StringComparison.Ordinal))
        {
            string[] p = line.Split('|');
            if (p.Length >= 7)
            {
                if (TryParseLong(p[1], out long dl))
                {
                    long combinedDone = _completedPriorTrackBytes + dl;
                    Interlocked.Exchange(ref _downloaded, combinedDone);

                    long knownTotal = Interlocked.Read(ref _total);
                    if (knownTotal <= 0)
                    {
                        if (TryParseLong(p[2], out long tot) && tot > 0)
                            Interlocked.Exchange(ref _total, _completedPriorTrackBytes + tot);
                        else if (TryParseLong(p[3], out long est) && est > 0)
                            Interlocked.Exchange(ref _total, _completedPriorTrackBytes + est);
                    }
                    else if (combinedDone > knownTotal)
                    {
                        Interlocked.Exchange(ref _total, combinedDone);
                    }

                    long curTotal = Interlocked.Read(ref _total);
                    if (curTotal > 0)
                        Volatile.Write(ref _percent, Math.Clamp(combinedDone * 100.0 / curTotal, 0, 99.5));
                }

                if (TryParseDouble(p[4], out double spd))
                {
                    Volatile.Write(ref _speed, Math.Max(0, spd));
                    long curTotal = Interlocked.Read(ref _total);
                    long curDone = Interlocked.Read(ref _downloaded);
                    if (spd > 0 && curTotal > curDone)
                        Volatile.Write(ref _etaSeconds, (curTotal - curDone) / spd);
                }

                if (Interlocked.Read(ref _total) <= 0)
                {
                    if (TryParseDouble(p[5], out double eta))
                        Volatile.Write(ref _etaSeconds, Math.Max(0, eta));

                    string pctRaw = p[6].Trim().TrimEnd('%');
                    if (TryParseDouble(pctRaw, out double pct))
                        Volatile.Write(ref _percent, Math.Clamp(pct, 0, 99.5));
                }
            }
        }
    }

    private static bool TryParseLong(string s, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(s) || s.Equals("NA", StringComparison.OrdinalIgnoreCase) || s.Equals("None", StringComparison.OrdinalIgnoreCase))
            return false;
        if (long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            value = (long)d;
            return true;
        }
        return false;
    }

    private static bool TryParseDouble(string s, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(s) || s.Equals("NA", StringComparison.OrdinalIgnoreCase) || s.Equals("None", StringComparison.OrdinalIgnoreCase))
            return false;
        return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public void Pause()
    {
        _pauseRequested = true;
        NativeHlsEngine? hls;
        lock (_lk) { hls = _hlsEngine; }
        hls?.Pause();
        KillProcess();
    }

    public void Cancel()
    {
        _cancelRequested = true;
        NativeHlsEngine? hls;
        lock (_lk) { hls = _hlsEngine; }
        hls?.Cancel();
        KillProcess();
    }

    private void KillProcess()
    {
        try { _cts?.Cancel(); } catch { }
        Process? p;
        lock (_lk) { p = _proc; }
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
    }

    private void CleanupTempDir()
    {
        string dir = TempRunDir;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                return;
            }
            catch { Thread.Sleep(100); }
        }
    }
}
