using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDM.Engine;

public static class YtDlpDetector
{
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
    /// Lightweight title probe using already-installed yt-dlp.exe to populate Save As cleanly.
    /// Returns null if yt-dlp.exe isn't installed yet or times out.
    /// </summary>
    public static async Task<(string? Title, List<ProbedVideoFormat> Formats)> ProbeVideoFormatsAsync(
        string url,
        DownloadHeaders? headers,
        CancellationToken ct)
    {
        var result = new List<ProbedVideoFormat>();
        string? exe = FindExecutable("yt-dlp.exe");
        if (string.IsNullOrEmpty(exe))
            return (null, result);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(14));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-J");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--skip-download");

            if (!string.IsNullOrWhiteSpace(headers?.UserAgent))
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add(headers.UserAgent.Trim());
            }
            if (!string.IsNullOrWhiteSpace(headers?.Referer))
            {
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add(headers.Referer.Trim());
            }
            if (!string.IsNullOrWhiteSpace(headers?.Cookie))
            {
                psi.ArgumentList.Add("--add-header");
                psi.ArgumentList.Add("Cookie:" + headers.Cookie.Trim());
            }

            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi);
            if (proc == null) return (null, result);

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string json = await outTask.ConfigureAwait(false);
            _ = await errTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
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

            // 1. Find best audio-only stream size (prefer m4a/aac for MP4 merging)
            long bestAudioBytes = 0;
            double bestAudioScore = -1;
            foreach (var f in formatsEl.EnumerateArray())
            {
                string vcodec = GetJsonString(f, "vcodec");
                string acodec = GetJsonString(f, "acodec");
                if (IsCodecNone(acodec) || !IsCodecNone(vcodec)) continue;

                string ext = GetJsonString(f, "ext");
                double abr = GetJsonDouble(f, "abr");
                if (abr <= 0) abr = GetJsonDouble(f, "tbr");
                long sz = EstimateFormatBytes(f, duration);

                double score = abr + (ext.Equals("m4a", StringComparison.OrdinalIgnoreCase) ? 1000 : 0);
                if (score > bestAudioScore)
                {
                    bestAudioScore = score;
                    bestAudioBytes = sz;
                }
            }

            // 2. Group best video format per resolution height
            var byHeight = new Dictionary<int, (long Bytes, double Score, bool HasAudio, string Ext)>();
            foreach (var f in formatsEl.EnumerateArray())
            {
                string vcodec = GetJsonString(f, "vcodec");
                if (IsCodecNone(vcodec)) continue;

                int height = (int)Math.Round(GetJsonDouble(f, "height"));
                if (height < 144) continue;

                // Bucket close heights to standard labels (e.g., 1080, 720, 480, 360)
                int bucketHeight = height switch
                {
                    >= 2000 => 2160,
                    >= 1350 => 1440,
                    >= 1000 => 1080,
                    >= 680 => 720,
                    >= 450 => 480,
                    >= 340 => 360,
                    >= 220 => 240,
                    _ => height
                };

                string acodec = GetJsonString(f, "acodec");
                bool hasAudio = !IsCodecNone(acodec);
                string ext = GetJsonString(f, "ext");
                double tbr = GetJsonDouble(f, "vbr");
                if (tbr <= 0) tbr = GetJsonDouble(f, "tbr");

                long rawBytes = EstimateFormatBytes(f, duration);
                long totalBytes = rawBytes > 0
                    ? rawBytes + (hasAudio ? 0 : bestAudioBytes)
                    : 0;

                // Prefer MP4 streams and higher bitrate at the same resolution
                double score = tbr + (ext.Equals("mp4", StringComparison.OrdinalIgnoreCase) ? 50000 : 0) + (rawBytes > 0 ? 1000 : 0);

                if (!byHeight.TryGetValue(bucketHeight, out var cur) || score > cur.Score)
                {
                    byHeight[bucketHeight] = (totalBytes, score, hasAudio, string.IsNullOrWhiteSpace(ext) ? "mp4" : ext);
                }
            }

            var orderedHeights = new List<int>(byHeight.Keys);
            orderedHeights.Sort((a, b) => b.CompareTo(a));

            foreach (int h in orderedHeights)
            {
                var info = byHeight[h];
                string qKey = $"{h}p";
                string qLabel = h switch
                {
                    2160 => "4K Ultra HD",
                    1440 => "2K QHD",
                    1080 => "Full HD",
                    720 => "HD",
                    480 => "SD",
                    360 => "Low",
                    _ => $"{h}p"
                };

                result.Add(new ProbedVideoFormat
                {
                    Quality = qKey,
                    Label = qLabel,
                    Badge = qKey,
                    Format = "MP4",
                    SizeBytes = info.Bytes,
                    SizeText = info.Bytes > 0 ? FormatProbeSize(info.Bytes) : string.Empty
                });
            }

            if (bestAudioBytes > 0 || result.Count > 0)
            {
                result.Add(new ProbedVideoFormat
                {
                    Quality = "audio",
                    Label = "Audio Only",
                    Badge = "MP3",
                    Format = "MP3",
                    SizeBytes = bestAudioBytes,
                    SizeText = bestAudioBytes > 0 ? FormatProbeSize(bestAudioBytes) : string.Empty
                });
            }

            return (cleanTitle, result);
        }
        catch
        {
            return (null, result);
        }
    }

    private static bool IsCodecNone(string? codec) =>
        string.IsNullOrWhiteSpace(codec) || codec.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static string GetJsonString(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static double GetJsonDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        return 0;
    }

    private static long EstimateFormatBytes(JsonElement f, double durationSec)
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
            if (!string.IsNullOrWhiteSpace(headers?.Referer))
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

    private static readonly SemaphoreSlim YtDlpLock = new(1, 1);
    private static readonly SemaphoreSlim FfmpegLock = new(1, 1);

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

            onStatus?.Invoke("Setting up video engine (one-time)...");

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

    /// <summary>
    /// Silently downloads and extracts ffmpeg.exe + ffprobe.exe into %APPDATA%\FluxDM\Tools on first video download
    /// so 1080p+/4K DASH audio+video merging works automatically in the background without user setup.
    /// Returns null if offline/unreachable so yt-dlp can gracefully fall back to a combined stream.
    /// </summary>
    public static async Task<string?> EnsureFfmpegAsync(Action<string>? onStatus, CancellationToken ct)
    {
        string? existing = FindExecutable("ffmpeg.exe");
        if (!string.IsNullOrEmpty(existing))
            return existing;

        await FfmpegLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            existing = FindExecutable("ffmpeg.exe");
            if (!string.IsNullOrEmpty(existing))
                return existing;

            Directory.CreateDirectory(AppSettings.ToolsRoot);
            string ffmpegPath = Path.Combine(AppSettings.ToolsRoot, "ffmpeg.exe");
            string ffprobePath = Path.Combine(AppSettings.ToolsRoot, "ffprobe.exe");
            string zipTmp = Path.Combine(AppSettings.ToolsRoot, "ffmpeg_pkg.zip.downloading");

            string[] sources =
            {
                "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
                "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/ffmpeg-master-latest-win64-gpl.zip"
            };

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(6) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FastEngine.DefaultUserAgent);

            foreach (string url in sources)
            {
                try
                {
                    onStatus?.Invoke("Setting up HD media merger (one-time)...");

                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;

                    long? contentLen = resp.Content.Headers.ContentLength;
                    await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var dst = new FileStream(zipTmp, FileMode.Create, FileAccess.Write, FileShare.None, 512 * 1024, useAsync: true))
                    {
                        byte[] copyBuf = new byte[256 * 1024];
                        long copied = 0;
                        int lastPct = -1;
                        int n;
                        while ((n = await src.ReadAsync(copyBuf, ct).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(copyBuf.AsMemory(0, n), ct).ConfigureAwait(false);
                            copied += n;
                            if (contentLen.HasValue && contentLen.Value > 0)
                            {
                                int pct = (int)(copied * 100 / contentLen.Value);
                                if (pct != lastPct && (pct % 5 == 0 || pct == 100))
                                {
                                    lastPct = pct;
                                    onStatus?.Invoke($"Setting up HD media merger ({pct}%)...");
                                }
                            }
                        }
                        await dst.FlushAsync(ct).ConfigureAwait(false);
                    }

                    onStatus?.Invoke("Finishing HD media setup...");

                    bool extractedFfmpeg = false;
                    using (var archive = ZipFile.OpenRead(zipTmp))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            string entryName = Path.GetFileName(entry.FullName);
                            if (string.Equals(entryName, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string tmpExe = ffmpegPath + ".tmp";
                                entry.ExtractToFile(tmpExe, overwrite: true);
                                File.Move(tmpExe, ffmpegPath, overwrite: true);
                                extractedFfmpeg = true;
                            }
                            else if (string.Equals(entryName, "ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string tmpProbe = ffprobePath + ".tmp";
                                entry.ExtractToFile(tmpProbe, overwrite: true);
                                File.Move(tmpProbe, ffprobePath, overwrite: true);
                            }
                        }
                    }

                    try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }

                    if (extractedFfmpeg && File.Exists(ffmpegPath))
                        return ffmpegPath;
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }
                    throw;
                }
                catch
                {
                    try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }
                }
            }

            return null;
        }
        finally
        {
            FfmpegLock.Release();
        }
    }
}

public sealed class YtDlpRunner
{
    private readonly string _url;
    private readonly string _saveDir;
    private readonly string _customName;
    private readonly string _quality;
    private readonly DownloadHeaders _headers;
    private readonly int _speedLimitKBps;
    private readonly bool _overwriteExisting;

    private Process? _proc;
    private readonly object _lk = new();
    private CancellationTokenSource? _cts;

    private long _downloaded;
    private long _total = -1;
    private double _speed;
    private double _percent;
    private double _etaSeconds = -1;
    private bool _pauseRequested;
    private bool _cancelRequested;

    public long DownloadedBytes => Interlocked.Read(ref _downloaded);
    public long TotalBytes => Interlocked.Read(ref _total);
    public double SpeedBytesPerSec => Volatile.Read(ref _speed);
    public double Percent => Volatile.Read(ref _percent);
    public double EtaSeconds => Volatile.Read(ref _etaSeconds);
    public string? DetectedTitle { get; private set; }
    public string? FinalPath { get; private set; }
    public string? Error { get; private set; }

    public event Action<string>? StatusMessage;
    public event Action<string>? TitleResolved;

    public YtDlpRunner(string url, string saveDir, string customName, string quality, DownloadHeaders? headers, int speedLimitKBps = 0, bool overwriteExisting = false)
    {
        _url = url;
        _saveDir = saveDir;
        _customName = customName?.Trim() ?? string.Empty;
        _quality = string.IsNullOrWhiteSpace(quality) ? "best" : quality;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _speedLimitKBps = Math.Max(0, speedLimitKBps);
        _overwriteExisting = overwriteExisting;
    }

    public async Task<DownloadStatus> RunAsync()
    {
        _pauseRequested = false;
        _cancelRequested = false;
        Error = null;
        _cts = new CancellationTokenSource();

        try
        {
            string ytDlpPath = await YtDlpDetector.EnsureYtDlpAsync(
                msg => StatusMessage?.Invoke(msg), _cts.Token).ConfigureAwait(false);

            string? ffmpegPath = await YtDlpDetector.EnsureFfmpegAsync(
                msg => StatusMessage?.Invoke(msg), _cts.Token).ConfigureAwait(false);
            bool hasFfmpeg = !string.IsNullOrEmpty(ffmpegPath);

            Directory.CreateDirectory(_saveDir);

            string outputTemplate = string.IsNullOrWhiteSpace(_customName)
                ? Path.Combine(_saveDir, "%(title).160B.%(ext)s")
                : Path.Combine(_saveDir, Path.GetFileNameWithoutExtension(FastEngine.SanitizeFileName(_customName)) + ".%(ext)s");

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
            if (_overwriteExisting)
            {
                psi.ArgumentList.Add("--force-overwrites");
            }

            if (_speedLimitKBps > 0)
            {
                // yt-dlp applies --limit-rate per concurrent fragment, so force 1 fragment when capped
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

            if (hasFfmpeg)
            {
                psi.ArgumentList.Add("--ffmpeg-location");
                psi.ArgumentList.Add(Path.GetDirectoryName(ffmpegPath!)!);
            }

            ApplyQualityArgs(psi.ArgumentList, _quality, hasFfmpeg);

            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outputTemplate);

            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("before_dl:FLUXMETA|%(title)s|%(ext)s");

            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("after_move:FLUXFILE|%(filepath)s");

            psi.ArgumentList.Add("--progress-template");
            psi.ArgumentList.Add("download:FLUXPROG|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s|%(progress._percent_str)s");

            if (!string.IsNullOrWhiteSpace(_headers.UserAgent))
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add(_headers.UserAgent.Trim());
            }
            if (!string.IsNullOrWhiteSpace(_headers.Referer))
            {
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add(_headers.Referer.Trim());
            }
            if (!string.IsNullOrWhiteSpace(_headers.Cookie))
            {
                psi.ArgumentList.Add("--add-header");
                psi.ArgumentList.Add("Cookie:" + _headers.Cookie.Trim());
            }
            if (_headers.CustomHeaders != null)
            {
                foreach (var kv in _headers.CustomHeaders)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    psi.ArgumentList.Add("--add-header");
                    psi.ArgumentList.Add($"{kv.Key.Trim()}:{kv.Value}");
                }
            }

            psi.ArgumentList.Add(_url);

            StatusMessage?.Invoke("Extracting stream info (yt-dlp)...");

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

            await proc.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            int exitCode = proc.ExitCode;
            lock (_lk) { _proc = null; }
            proc.Dispose();

            if (_cancelRequested)
            {
                CleanupPartialFiles();
                return DownloadStatus.Cancelled;
            }

            if (_pauseRequested)
                return DownloadStatus.Paused;

            if (exitCode == 0)
            {
                if (!string.IsNullOrWhiteSpace(FinalPath) && File.Exists(FinalPath))
                {
                    long len = new FileInfo(FinalPath).Length;
                    Interlocked.Exchange(ref _downloaded, len);
                    Interlocked.Exchange(ref _total, len);
                }
                Volatile.Write(ref _percent, 100.0);
                Volatile.Write(ref _speed, 0);
                return DownloadStatus.Completed;
            }

            Error = stderrLines.Count > 0 ? stderrLines[^1] : $"yt-dlp exited with code {exitCode}.";
            return DownloadStatus.Failed;
        }
        catch (OperationCanceledException)
        {
            if (_cancelRequested) return DownloadStatus.Cancelled;
            if (_pauseRequested) return DownloadStatus.Paused;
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

    private static void ApplyQualityArgs(System.Collections.ObjectModel.Collection<string> args, string quality, bool hasFfmpeg)
    {
        string q = (quality ?? "best").Trim().ToLowerInvariant();
        if (q == "audio")
        {
            args.Add("-f");
            args.Add("ba[ext=m4a]/ba/b");
            if (hasFfmpeg) { args.Add("-x"); args.Add("--audio-format"); args.Add("mp3"); }
            return;
        }

        int maxHeight = q switch
        {
            "2160p" or "4k" => 2160,
            "1440p" or "2k" => 1440,
            "1080p" => 1080,
            "720p" => 720,
            "480p" => 480,
            "360p" => 360,
            _ => 0
        };

        args.Add("-f");
        if (maxHeight > 0)
        {
            args.Add(hasFfmpeg
                ? $"bv*[height<={maxHeight}][ext=mp4]+ba[ext=m4a]/bv*[height<={maxHeight}]+ba/b[height<={maxHeight}]/best"
                : $"b[height<={maxHeight}][ext=mp4]/b[height<={maxHeight}]/b");
        }
        else
        {
            args.Add(hasFfmpeg
                ? "bv*[ext=mp4]+ba[ext=m4a]/bv*+ba/b"
                : "b[ext=mp4]/b");
        }

        if (hasFfmpeg)
        {
            args.Add("--merge-output-format");
            args.Add("mp4");
        }
    }

    private void ParseOutputLine(string line)
    {
        if (line.StartsWith("FLUXMETA|", StringComparison.Ordinal))
        {
            string[] parts = line.Split('|');
            if (parts.Length >= 3)
            {
                string title = parts[1].Trim();
                string ext = parts[2].Trim();
                if (!string.IsNullOrWhiteSpace(title) && title != "NA")
                {
                    string display = string.IsNullOrWhiteSpace(ext) || ext == "NA"
                        ? FastEngine.SanitizeFileName(title)
                        : FastEngine.SanitizeFileName($"{title}.{ext}");

                    if (!string.IsNullOrWhiteSpace(_customName))
                        display = FastEngine.ApplyCustomFileName(_customName, display);

                    DetectedTitle = display;
                    TitleResolved?.Invoke(display);
                }
            }
            return;
        }

        if (line.StartsWith("FLUXFILE|", StringComparison.Ordinal))
        {
            string path = line["FLUXFILE|".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(path) && path != "NA")
                FinalPath = path;
            return;
        }

        if (line.StartsWith("FLUXPROG|", StringComparison.Ordinal))
        {
            string[] p = line.Split('|');
            if (p.Length >= 7)
            {
                if (TryParseLong(p[1], out long dl))
                    Interlocked.Exchange(ref _downloaded, dl);

                if (TryParseLong(p[2], out long tot) && tot > 0)
                    Interlocked.Exchange(ref _total, tot);
                else if (TryParseLong(p[3], out long est) && est > 0)
                    Interlocked.Exchange(ref _total, est);

                if (TryParseDouble(p[4], out double spd))
                    Volatile.Write(ref _speed, Math.Max(0, spd));

                if (TryParseDouble(p[5], out double eta))
                    Volatile.Write(ref _etaSeconds, Math.Max(0, eta));

                string pctRaw = p[6].Trim().TrimEnd('%');
                if (TryParseDouble(pctRaw, out double pct))
                    Volatile.Write(ref _percent, Math.Clamp(pct, 0, 100));
            }
            return;
        }

        if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[ExtractAudio]", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage?.Invoke("Post-processing media...");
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
        KillProcess();
    }

    public void Cancel()
    {
        _cancelRequested = true;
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

    private void CleanupPartialFiles()
    {
        if (string.IsNullOrWhiteSpace(DetectedTitle) || !Directory.Exists(_saveDir)) return;
        try
        {
            string stem = Path.GetFileNameWithoutExtension(DetectedTitle);
            if (string.IsNullOrWhiteSpace(stem)) return;
            foreach (string file in Directory.GetFiles(_saveDir, stem + "*.part*"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }
}
