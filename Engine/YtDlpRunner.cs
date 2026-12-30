using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RiftDM.Engine.Media;

namespace RiftDM.Engine;

public static partial class YtDlpDetector
{
    [GeneratedRegex(@"^(\d{3,4})p$", RegexOptions.IgnoreCase)]
    private static partial Regex HeightQualityRegex();

    [GeneratedRegex(@"^/[^/]+/(video/(?:BV|av)[A-Za-z0-9]+|bangumi/play/[A-Za-z0-9]+)(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex BilibiliPrefixedPathRegex();

    private static int _ytDlpUpdateChecked;

    private static readonly string[] StreamingHosts =
    {
        "youtube.com", "youtu.be", "music.youtube.com",
        "vimeo.com", "twitch.tv", "clips.twitch.tv",
        "tiktok.com", "vm.tiktok.com",
        "instagram.com", "dailymotion.com", "dai.ly",
        "twitter.com", "x.com",
        "reddit.com", "v.redd.it",
        "facebook.com", "fb.watch",
        "bilibili.com", "bilibili.tv", "b23.tv",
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

    private const string ToolsSetupMutexName = @"Local\RiftDM_ToolsSetup_Mutex_v1";
    private static readonly SemaphoreSlim YtDlpLock = new(1, 1);
    private static readonly SemaphoreSlim JsRuntimeLock = new(1, 1);
    private static readonly SemaphoreSlim FfmpegLock = new(1, 1);

    private static Mutex? AcquireCrossProcessToolsMutex(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var m = new Mutex(false, ToolsSetupMutexName);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (m.WaitOne(250))
                        return m;
                }
                catch (AbandonedMutexException)
                {
                    return m;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private static string ProbeCacheDir => Path.Combine(AppSettings.AppDataRoot, "Cache");

    public static bool IsDirectHlsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDirectDashUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExplicitHtmlUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        string ext = Path.GetExtension(uri.AbsolutePath);
        return ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".xhtml", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsYouTubeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        return host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal) || host == "youtu.be";
    }

    /// <summary>
    /// Normalizes known extractor URL variants before probing or invoking yt-dlp.
    /// Strips leading locale/username segments on bilibili.com (e.g. /en/video/BV... -> /video/BV...)
    /// so yt-dlp's BiliBili extractor matches instead of falling back to [generic].
    /// </summary>
    public static string NormalizeExtractorUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return trimmed;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return trimmed;

        string host = uri.Host.ToLowerInvariant();
        if (host == "bilibili.com" || host.EndsWith(".bilibili.com", StringComparison.Ordinal))
        {
            var m = BilibiliPrefixedPathRegex().Match(uri.AbsolutePath);
            if (m.Success)
            {
                string cleanPath = "/" + m.Groups[1].Value + (m.Groups[2].Success ? m.Groups[2].Value : string.Empty);
                return uri.GetLeftPart(UriPartial.Authority) + cleanPath + uri.Query;
            }
        }

        return trimmed;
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

        string inBundledTools = Path.Combine(AppContext.BaseDirectory, "Tools", exeName);
        if (File.Exists(inBundledTools)) return inBundledTools;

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
    /// Prefers fast V8/JSC JIT runtimes (Deno, Node, Bun — ~0.5s YouTube EJS solve) over non-JIT QuickJS (~30-45s).
    /// </summary>
    public static string? FindFastJsRuntimeSpec()
    {
        string? deno = FindExecutable("deno.exe");
        if (!string.IsNullOrEmpty(deno)) return $"deno:{deno}";

        string? node = FindExecutable("node.exe");
        if (!string.IsNullOrEmpty(node)) return $"node:{node}";

        string? bun = FindExecutable("bun.exe");
        if (!string.IsNullOrEmpty(bun)) return $"bun:{bun}";

        return null;
    }

    public static string? FindAnyJsRuntimeSpec()
    {
        string? fast = FindFastJsRuntimeSpec();
        if (!string.IsNullOrEmpty(fast)) return fast;

        string? qjs = FindExecutable("qjs.exe");
        if (!string.IsNullOrEmpty(qjs)) return $"quickjs:{qjs}";

        return null;
    }

    /// <summary>
    /// Ensures a fast JIT JavaScript runtime (Deno, Node, or Bun) is available for instant yt-dlp YouTube EJS solving.
    /// Reuses existing deno/node/bun if already installed; otherwise downloads official Deno (single exe) into %APPDATA%\RiftDM\Tools\deno.exe.
    /// </summary>
    public static async Task<string?> EnsureJsRuntimeSpecAsync(Action<string>? onStatus, CancellationToken ct)
    {
        string? fast = FindFastJsRuntimeSpec();
        if (!string.IsNullOrEmpty(fast))
            return fast;

        await JsRuntimeLock.WaitAsync(ct).ConfigureAwait(false);
        using var crossProcMutex = AcquireCrossProcessToolsMutex(ct);
        try
        {
            fast = FindFastJsRuntimeSpec();
            if (!string.IsNullOrEmpty(fast))
                return fast;

            Directory.CreateDirectory(AppSettings.ToolsRoot);
            string denoTarget = Path.Combine(AppSettings.ToolsRoot, "deno.exe");
            string zipTmp = Path.Combine(AppSettings.ToolsRoot, $"deno_pkg.{Guid.NewGuid():N}.zip.downloading");

            onStatus?.Invoke("Setting up fast JS engine (one-time)...");

            using var http = new HttpClient(ProxyConfig.CreateDefaultHandler(4)) { Timeout = TimeSpan.FromMinutes(4) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FastEngine.DefaultUserAgent);

            const string denoZipUrl = "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip";
            try
            {
                using var resp = await http.GetAsync(denoZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    long? contentLen = resp.Content.Headers.ContentLength;
                    await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var dst = new FileStream(zipTmp, FileMode.Create, FileAccess.Write, FileShare.None, 512 * 1024, useAsync: true))
                    {
                        byte[] buf = new byte[256 * 1024];
                        long copied = 0;
                        int lastPct = -1;
                        int n;
                        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                            copied += n;
                            if (contentLen.HasValue && contentLen.Value > 0)
                            {
                                int pct = (int)(copied * 100 / contentLen.Value);
                                if (pct != lastPct && (pct % 10 == 0 || pct == 100))
                                {
                                    lastPct = pct;
                                    onStatus?.Invoke($"Setting up fast JS engine ({pct}%)...");
                                }
                            }
                        }
                        await dst.FlushAsync(ct).ConfigureAwait(false);
                    }

                    bool denoHashOk = await VerifyFileSha256FromRemoteAsync(
                        http,
                        zipTmp,
                        new[]
                        {
                            "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip.sha256sum"
                        },
                        "deno-x86_64-pc-windows-msvc.zip",
                        ct).ConfigureAwait(false);

                    if (!denoHashOk)
                        throw new CryptographicException("SHA-256 verification failed for downloaded Deno package.");

                    using (var archive = ZipFile.OpenRead(zipTmp))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            if (string.Equals(Path.GetFileName(entry.FullName), "deno.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string tmpExe = denoTarget + ".tmp";
                                entry.ExtractToFile(tmpExe, overwrite: true);
                                File.Move(tmpExe, denoTarget, overwrite: true);
                                break;
                            }
                        }
                    }

                    try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }

                    if (File.Exists(denoTarget))
                        return $"deno:{denoTarget}";
                }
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

            // Fallback to existing QuickJS if Deno download failed
            return FindAnyJsRuntimeSpec();
        }
        finally
        {
            try { crossProcMutex?.ReleaseMutex(); } catch { }
            JsRuntimeLock.Release();
        }
    }

    public static string ManagedFfmpegPath => Path.Combine(AppSettings.ToolsRoot, "ffmpeg.exe");
    public static string ManagedFfprobePath => Path.Combine(AppSettings.ToolsRoot, "ffprobe.exe");

    public static string? FindFfmpegExecutable() => FindExecutable("ffmpeg.exe");

    public static bool IsManagedFfmpegInstalled() => File.Exists(ManagedFfmpegPath);

    public static bool IsFfmpegAvailable() => !string.IsNullOrEmpty(FindFfmpegExecutable());

    public static bool IsFfmpegEnabledAndAvailable()
    {
        try
        {
            return DownloadManager.Instance.Settings.UseOptionalFfmpeg && IsFfmpegAvailable();
        }
        catch
        {
            return IsFfmpegAvailable();
        }
    }

    public static bool RemoveManagedFfmpeg()
    {
        bool removed = false;
        foreach (string p in new[] { ManagedFfmpegPath, ManagedFfprobePath })
        {
            try
            {
                if (File.Exists(p))
                {
                    File.Delete(p);
                    removed = true;
                }
            }
            catch { }
        }
        return removed;
    }

    /// <summary>
    /// On-demand download and SHA-256 verification of the official LGPL static Windows x64 FFmpeg build
    /// from FFmpeg-Builds/FFmpeg-Builds (with gyan.dev release fallback). Extracts only ffmpeg.exe & ffprobe.exe
    /// into %APPDATA%\RiftDM\Tools\. Never runs unless explicitly requested by the user in Settings.
    /// </summary>
    public static async Task<string> InstallFfmpegAsync(IProgress<(double Percent, string Stage)>? progress, CancellationToken ct)
    {
        await FfmpegLock.WaitAsync(ct).ConfigureAwait(false);
        using var crossProcMutex = AcquireCrossProcessToolsMutex(ct);
        try
        {
            Directory.CreateDirectory(AppSettings.ToolsRoot);
            string zipTmp = Path.Combine(AppSettings.ToolsRoot, $"ffmpeg.{Guid.NewGuid():N}.zip");

            var sources = new (string ZipUrl, string ChecksumUrl, string AssetName)[]
            {
                (
                    "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-lgpl.zip",
                    "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/checksums.sha256",
                    "ffmpeg-master-latest-win64-lgpl.zip"
                ),
                (
                    "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
                    "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256",
                    "ffmpeg-release-essentials.zip"
                )
            };

            Exception? lastEx = null;
            using var handler = ProxyConfig.CreateDefaultHandler(maxConnectionsPerServer: 4, connectTimeout: TimeSpan.FromSeconds(15));
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FastEngine.DefaultUserAgent);

            foreach (var src in sources)
            {
                try
                {
                    if (File.Exists(zipTmp)) File.Delete(zipTmp);
                    progress?.Report((0, "Connecting to FFmpeg release..."));

                    using var resp = await http.GetAsync(src.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? -1;

                    await using (var rs = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var fs = new FileStream(zipTmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                    {
                        byte[] buf = new byte[64 * 1024];
                        long done = 0;
                        int n;
                        while ((n = await rs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                        {
                            await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                            done += n;
                            double pct = total > 0 ? Math.Clamp(done * 90.0 / total, 0, 90.0) : 0;
                            progress?.Report((pct, total > 0
                                ? $"Downloading FFmpeg ({FastEngine.FormatBytes(done)} / {FastEngine.FormatBytes(total)})..."
                                : $"Downloading FFmpeg ({FastEngine.FormatBytes(done)})..."));
                        }
                    }

                    progress?.Report((92, "Verifying SHA-256 checksum..."));
                    bool hashOk = await VerifyFileSha256FromRemoteAsync(
                        http, zipTmp, new[] { src.ChecksumUrl }, src.AssetName, ct).ConfigureAwait(false);
                    if (!hashOk)
                        throw new CryptographicException($"SHA-256 verification failed for {src.AssetName}.");

                    progress?.Report((96, "Extracting ffmpeg.exe..."));
                    bool extractedFfmpeg = false;
                    using (var archive = ZipFile.OpenRead(zipTmp))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            string fn = Path.GetFileName(entry.FullName);
                            if (string.Equals(fn, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string tmpExe = ManagedFfmpegPath + ".tmp";
                                entry.ExtractToFile(tmpExe, overwrite: true);
                                File.Move(tmpExe, ManagedFfmpegPath, overwrite: true);
                                extractedFfmpeg = true;
                            }
                            else if (string.Equals(fn, "ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string tmpProbe = ManagedFfprobePath + ".tmp";
                                entry.ExtractToFile(tmpProbe, overwrite: true);
                                File.Move(tmpProbe, ManagedFfprobePath, overwrite: true);
                            }
                        }
                    }

                    if (!extractedFfmpeg || !File.Exists(ManagedFfmpegPath))
                        throw new InvalidDataException("Downloaded FFmpeg archive did not contain ffmpeg.exe.");

                    progress?.Report((100, "FFmpeg installed and verified."));
                    return ManagedFfmpegPath;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
                finally
                {
                    try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }
                }
            }

            throw lastEx ?? new IOException("Failed to download FFmpeg.");
        }
        finally
        {
            FfmpegLock.Release();
        }
    }

    public static async Task<bool> TryMuxWithFfmpegAsync(
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken ct)
    {
        string? ffmpeg = FindFfmpegExecutable();
        if (string.IsNullOrEmpty(ffmpeg)) return false;

        try
        {
            string? outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(audioPath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");
            if (outputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
            }
            psi.ArgumentList.Add(outputPath);

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> drainOut = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> drainErr = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await drainOut.ConfigureAwait(false);
            _ = await drainErr.ConfigureAwait(false);

            return proc.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> EnsureYtDlpAsync(Action<string>? onStatus, CancellationToken ct)
    {
        string? existing = FindExecutable("yt-dlp.exe");
        if (!string.IsNullOrEmpty(existing))
            return existing;

        await YtDlpLock.WaitAsync(ct).ConfigureAwait(false);
        using var crossProcMutex = AcquireCrossProcessToolsMutex(ct);
        try
        {
            existing = FindExecutable("yt-dlp.exe");
            if (!string.IsNullOrEmpty(existing))
                return existing;

            Directory.CreateDirectory(AppSettings.ToolsRoot);
            string targetPath = Path.Combine(AppSettings.ToolsRoot, "yt-dlp.exe");
            string tmpPath = Path.Combine(AppSettings.ToolsRoot, $"yt-dlp.{Guid.NewGuid():N}.downloading");

            onStatus?.Invoke("Setting up video extractor (one-time)...");

            using var http = new HttpClient(ProxyConfig.CreateDefaultHandler(4)) { Timeout = TimeSpan.FromMinutes(3) };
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

            bool ytHashOk = await VerifyFileSha256FromRemoteAsync(
                http,
                tmpPath,
                new[] { "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS" },
                "yt-dlp.exe",
                ct).ConfigureAwait(false);

            if (!ytHashOk)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw new CryptographicException("SHA-256 verification failed for downloaded yt-dlp.exe.");
            }

            File.Move(tmpPath, targetPath, overwrite: true);
            return targetPath;
        }
        finally
        {
            try { crossProcMutex?.ReleaseMutex(); } catch { }
            YtDlpLock.Release();
        }
    }

    /// <summary>
    /// Verifies a downloaded helper binary against its official GitHub Release SHA-256 manifest.
    /// </summary>
    internal static async Task<bool> VerifyFileSha256FromRemoteAsync(
        HttpClient http,
        string filePath,
        string[] checksumUrls,
        string targetAssetName,
        CancellationToken ct)
    {
        string? expectedHex = null;
        foreach (string sumUrl in checksumUrls)
        {
            try
            {
                using var resp = await http.GetAsync(sumUrl, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                expectedHex = ParseExpectedSha256(body, targetAssetName);
                if (!string.IsNullOrEmpty(expectedHex)) break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                RiftLogger.Warn("ToolVerify", $"Could not fetch checksum manifest {RiftLogger.SanitizeUrl(sumUrl)}.", ex);
            }
        }

        if (string.IsNullOrEmpty(expectedHex))
        {
            RiftLogger.Error("ToolVerify", $"No SHA-256 manifest entry found for {targetAssetName}; rejecting unverified binary.");
            return false;
        }

        byte[] actualHash;
        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
        {
            actualHash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        }

        string actualHex = Convert.ToHexString(actualHash).ToLowerInvariant();
        bool match = string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase);
        if (!match)
        {
            RiftLogger.Error("ToolVerify", $"SHA-256 mismatch for {targetAssetName}: expected {expectedHex}, got {actualHex}.");
        }
        return match;
    }

    internal static string? ParseExpectedSha256(string manifestText, string targetAssetName)
    {
        if (string.IsNullOrWhiteSpace(manifestText)) return null;

        string? singleUnnamedHex = null;
        int hexLineCount = 0;

        string[] lines = manifestText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length < 64) continue;

            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            // Format 1: standalone 64-hex hash
            if (parts.Length == 1 && IsHex64(parts[0]))
                return parts[0].ToLowerInvariant();

            // Format 2: GNU sha256sum / yt-dlp SHA2-256SUMS -> "<64-hex>  <filename>"
            if (parts.Length >= 2 && IsHex64(parts[0]))
            {
                string fileToken = parts[^1].TrimStart('*');
                if (string.Equals(Path.GetFileName(fileToken), targetAssetName, StringComparison.OrdinalIgnoreCase))
                    return parts[0].ToLowerInvariant();
                singleUnnamedHex = parts[0].ToLowerInvariant();
                hexLineCount++;
                continue;
            }

            // Format 3: Windows PowerShell Get-FileHash (used by Deno Windows releases!)
            // e.g. "SHA256          <64-hex>   D:\a\deno\...\deno-x86_64-pc-windows-msvc.zip"
            if (parts.Length >= 2 &&
                parts[0].Equals("SHA256", StringComparison.OrdinalIgnoreCase) &&
                IsHex64(parts[1]))
            {
                if (parts.Length >= 3)
                {
                    string fileToken = parts[^1].TrimStart('*');
                    if (string.Equals(Path.GetFileName(fileToken), targetAssetName, StringComparison.OrdinalIgnoreCase))
                        return parts[1].ToLowerInvariant();
                }
                singleUnnamedHex = parts[1].ToLowerInvariant();
                hexLineCount++;
            }
        }

        // Single-entry checksum file (e.g. single-asset .sha256sum where path format varies)
        if (hexLineCount == 1 && !string.IsNullOrEmpty(singleUnnamedHex))
            return singleUnnamedHex;

        return null;
    }

    private static bool IsHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (char c in s)
        {
            bool ok = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// Quietly checks for a yt-dlp update once per session if the managed copy in %APPDATA%\RiftDM\Tools is older than 14 days.
    /// </summary>
    public static void TryAutoUpdateYtDlpInBackground()
    {
        if (!DownloadManager.Instance.Settings.AutoUpdateYtDlp)
        {
            RiftLogger.Info("YtDlpUpdater", "Background yt-dlp auto-update is disabled in Settings.");
            return;
        }

        if (Interlocked.Exchange(ref _ytDlpUpdateChecked, 1) != 0)
            return;

        string managedExe = Path.Combine(AppSettings.ToolsRoot, "yt-dlp.exe");
        if (!File.Exists(managedExe))
        {
            string bundledExe = Path.Combine(AppContext.BaseDirectory, "Tools", "yt-dlp.exe");
            if (!File.Exists(bundledExe)) return;
            managedExe = bundledExe;
        }

        try
        {
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(managedExe)).TotalDays < 14)
                return;
        }
        catch { return; }

        _ = Task.Run(async () =>
        {
            if (!await YtDlpLock.WaitAsync(0).ConfigureAwait(false))
                return;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = managedExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("-U");
                using var proc = Process.Start(psi);
                if (proc == null) return;
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                Task<string> drainOut = proc.StandardOutput.ReadToEndAsync(cts.Token);
                Task<string> drainErr = proc.StandardError.ReadToEndAsync(cts.Token);
                try
                {
                    await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    try { await Task.WhenAll(drainOut, drainErr).ConfigureAwait(false); } catch { }
                    RiftLogger.Info("YtDlpUpdater", $"Background yt-dlp update check finished (exit={proc.ExitCode}).");
                }
                catch (OperationCanceledException)
                {
                    RiftLogger.Warn("YtDlpUpdater", "Background yt-dlp update timed out after 2m; terminating process tree.");
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try
                    {
                        using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await proc.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                RiftLogger.Warn("YtDlpUpdater", "Background yt-dlp update skipped.", ex);
            }
            finally
            {
                YtDlpLock.Release();
            }
        });
    }

    // =========================================================================
    // SHARED DISK PROBE CACHE (Zero redundant yt-dlp calls between Extension & App!)
    // =========================================================================

    private static string GetCachePath(string url)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeExtractorUrl(url)));
        string hex = Convert.ToHexString(hash)[..24].ToLowerInvariant();
        return Path.Combine(ProbeCacheDir, $"probe_{hex}.json");
    }

    public static CachedVideoProbe? TryLoadCachedProbe(string url, TimeSpan maxAge)
    {
        try
        {
            string path = GetCachePath(url);
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            var probe = JsonSerializer.Deserialize(json, RiftJsonContext.Default.CachedVideoProbe);
            if (probe == null || probe.Formats.Count == 0) return null;
            if ((DateTime.UtcNow - probe.ProbedUtc) > maxAge) return null;
            return probe;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveCachedProbe(CachedVideoProbe probe)
    {
        try
        {
            Directory.CreateDirectory(ProbeCacheDir);
            string path = GetCachePath(probe.Url);
            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(probe, RiftJsonContext.Default.CachedVideoProbe);
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public static void InvalidateCachedProbe(string url)
    {
        try
        {
            string path = GetCachePath(url);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    // =========================================================================
    // UNIFIED FORMAT & LANGUAGE ANALYZER (Exact same logic for Panel & Download!)
    // =========================================================================

    internal static int ParseRequestedHeight(string? quality)
    {
        string q = (quality ?? "best").Trim().ToLowerInvariant();
        if (q is "8k") return 4320;
        if (q is "4k") return 2160;
        if (q is "2k") return 1440;
        var m = HeightQualityRegex().Match(q);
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

    /// <summary>
    /// Scores audio language tracks so the video's ORIGINAL track (or English if original isn't marked)
    /// ALWAYS wins over German/Russian/other auto-dubbed tracks and descriptive/DRC variants.
    /// </summary>
    private static double ScoreAudioLanguage(JsonElement f)
    {
        double score = 0;
        string fid = GetJsonString(f, "format_id").ToLowerInvariant();
        string note = GetJsonString(f, "format_note").ToLowerInvariant();
        string lang = GetJsonString(f, "language").ToLowerInvariant();
        double langPref = GetJsonDouble(f, "language_preference");

        // yt-dlp marks original audio tracks with language_preference = 10 and/or "original" in format_note
        if (note.Contains("original"))
            score += 200_000;
        if (note.Contains("default"))
            score += 60_000;

        // language_preference is typically 10 for original, 0 or -1 for dubs
        score += langPref * 10_000;

        // Strong preference for English when original isn't explicitly flagged (prevents German/Russian auto-dubs)
        if (lang == "en" || lang.StartsWith("en-", StringComparison.Ordinal) || lang.StartsWith("en_", StringComparison.Ordinal))
            score += 30_000;

        // Strongly penalize dubbed, descriptive audio, and DRC variants
        if (note.Contains("dub") || note.Contains("descriptive") || note.Contains("commentary"))
            score -= 150_000;
        if (fid.Contains("-drc") || note.Contains("drc"))
            score -= 25_000;

        return score;
    }

    private static Dictionary<string, string>? ReadFormatHttpHeaders(JsonElement f)
    {
        if (!f.TryGetProperty("http_headers", out var hdrEl) || hdrEl.ValueKind != JsonValueKind.Object)
            return null;

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in hdrEl.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                string val = prop.Value.GetString() ?? string.Empty;
                if (!string.IsNullOrEmpty(val))
                    dict[prop.Name] = val;
            }
        }
        return dict.Count > 0 ? dict : null;
    }

    /// <summary>
    /// Single source of truth for selecting the exact video + audio formats and their exact byte sizes.
    /// Used identically by both the browser extension floating panel AND the downloader!
    /// </summary>
    public static CachedVideoProbe AnalyzeFormatsFromJson(string url, string json, bool? allowFfmpegOverride = null)
    {
        var probe = new CachedVideoProbe { Url = url.Trim(), ProbedUtc = DateTime.UtcNow };
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string rawTitle = GetJsonString(root, "title");
        if (!string.IsNullOrWhiteSpace(rawTitle))
            probe.Title = FastEngine.SanitizeFileName(rawTitle);

        double duration = GetJsonDouble(root, "duration");
        if (!root.TryGetProperty("formats", out var formatsEl) || formatsEl.ValueKind != JsonValueKind.Array)
            return probe;

        // 1. Pick the single best ORIGINAL/ENGLISH M4A audio track (and best general audio track)
        string? bestM4aId = null;
        string? bestM4aUrl = null;
        long bestM4aBytes = 0;
        bool bestM4aExact = false;
        double bestM4aScore = double.NegativeInfinity;
        Dictionary<string, string>? bestM4aHeaders = null;

        string? bestAnyAudioId = null;
        string? bestAnyAudioUrl = null;
        string bestAnyAudioExt = "m4a";
        long bestAnyAudioBytes = 0;
        bool bestAnyAudioExact = false;
        double bestAnyAudioScore = double.NegativeInfinity;
        Dictionary<string, string>? bestAnyAudioHeaders = null;

        foreach (var f in formatsEl.EnumerateArray())
        {
            string fid = GetJsonString(f, "format_id");
            string fmtUrl = GetJsonString(f, "url");
            if (string.IsNullOrWhiteSpace(fid) || string.IsNullOrWhiteSpace(fmtUrl)) continue;

            string vc = GetJsonString(f, "vcodec");
            string ac = GetJsonString(f, "acodec");
            if (!IsCodecNone(vc) || IsCodecNone(ac)) continue;

            string ext = GetJsonString(f, "ext").ToLowerInvariant();
            if (ext == "mhtml") continue;

            string proto = GetJsonString(f, "protocol").ToLowerInvariant();
            bool isDirectHttp = proto is "https" or "http" or "" && !fmtUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);

            double abr = GetJsonDouble(f, "abr");
            if (abr <= 0) abr = GetJsonDouble(f, "tbr");
            var (bytes, isExact) = GetFormatSize(f, duration);

            double langScore = ScoreAudioLanguage(f);
            double protoBonus = isDirectHttp ? 5000 : -5000;
            double totalScore = langScore + protoBonus + abr;

            if (totalScore > bestAnyAudioScore)
            {
                bestAnyAudioScore = totalScore;
                bestAnyAudioId = fid;
                bestAnyAudioUrl = isDirectHttp ? fmtUrl : null;
                bestAnyAudioExt = string.IsNullOrWhiteSpace(ext) ? "m4a" : ext;
                bestAnyAudioBytes = bytes;
                bestAnyAudioExact = isExact;
                bestAnyAudioHeaders = ReadFormatHttpHeaders(f);
            }

            if (ext is "m4a" or "mp4")
            {
                double m4aScore = totalScore + (ac.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ? 1000 : 0);
                if (m4aScore > bestM4aScore)
                {
                    bestM4aScore = m4aScore;
                    bestM4aId = fid;
                    bestM4aUrl = isDirectHttp ? fmtUrl : null;
                    bestM4aBytes = bytes;
                    bestM4aExact = isExact;
                    bestM4aHeaders = ReadFormatHttpHeaders(f);
                }
            }
        }

        bool allowFfmpegMux = allowFfmpegOverride ?? IsFfmpegEnabledAndAvailable();

        // 2. For every resolution bucket, find best video-only track (MP4 native, plus WebM/8K/HDR when FFmpeg is enabled) AND best combined track
        var bestVidByBucket = new Dictionary<int, (string Fid, string? Url, long Bytes, bool Exact, double Score, string Ext, bool IsHdr, Dictionary<string, string>? Headers)>();
        var bestMuxByBucket = new Dictionary<int, (string Fid, string? Url, string? HlsUrl, long Bytes, bool Exact, double Score, string Ext, bool IsHdr, Dictionary<string, string>? Headers)>();

        foreach (var f in formatsEl.EnumerateArray())
        {
            string fid = GetJsonString(f, "format_id");
            string fmtUrl = GetJsonString(f, "url");
            if (string.IsNullOrWhiteSpace(fid) || string.IsNullOrWhiteSpace(fmtUrl)) continue;

            string ext = GetJsonString(f, "ext").ToLowerInvariant();
            if (ext is "mhtml" or "jpg" or "jpeg" or "png" or "webp" or "vtt" or "srt") continue;

            string vc = GetJsonString(f, "vcodec");
            if (IsCodecNone(vc)) continue;

            string ac = GetJsonString(f, "acodec");
            bool hasAudio = !IsCodecNone(ac);

            int w = (int)Math.Round(GetJsonDouble(f, "width"));
            int h = (int)Math.Round(GetJsonDouble(f, "height"));
            int bucket = NormalizeResolutionBucket(w, h);
            if (bucket < 100) continue;

            string proto = GetJsonString(f, "protocol").ToLowerInvariant();
            bool isHls = proto.Contains("m3u8") || fmtUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            bool isDirectHttp = (proto is "https" or "http" or "") && !isHls;

            double br = GetJsonDouble(f, "vbr");
            if (br <= 0) br = GetJsonDouble(f, "tbr");
            var (bytes, isExact) = GetFormatSize(f, duration);

            string dynRange = GetJsonString(f, "dynamic_range");
            bool isHdr = !string.IsNullOrWhiteSpace(dynRange) &&
                         !dynRange.Equals("SDR", StringComparison.OrdinalIgnoreCase);

            bool acceptVideoOnly = !hasAudio && !isHls && (ext == "mp4" || (allowFfmpegMux && ext == "webm"));
            if (acceptVideoOnly)
            {
                // Prefer MP4 for zero-FFmpeg native muxing at standard resolutions, while allowing WebM VP9.2/AV1 4K/8K HDR when FFmpeg is installed
                double containerBonus = ext == "mp4" ? 8000 : 0;
                double codecBonus = vc.StartsWith("avc", StringComparison.OrdinalIgnoreCase) ? 3000 :
                                    (vc.StartsWith("hvc", StringComparison.OrdinalIgnoreCase) || vc.StartsWith("hev", StringComparison.OrdinalIgnoreCase) ? 2000 : 1000);
                double hdrBonus = (isHdr && bucket >= 2160) ? 1500 : 0;
                double score = (isDirectHttp ? 50000 : 0) + containerBonus + codecBonus + hdrBonus + (isExact ? 500 : 0) + br;

                if (!bestVidByBucket.TryGetValue(bucket, out var cur) || score > cur.Score)
                {
                    bestVidByBucket[bucket] = (fid, isDirectHttp ? fmtUrl : null, bytes, isExact, score, ext, isHdr, ReadFormatHttpHeaders(f));
                }
            }
            else if (hasAudio)
            {
                double langScore = ScoreAudioLanguage(f);
                double extBonus = ext == "mp4" ? 5000 : 0;
                double protoBonus = isDirectHttp ? 4000 : 0;
                double score = langScore + extBonus + protoBonus + (isExact ? 500 : 0) + br;

                if (!bestMuxByBucket.TryGetValue(bucket, out var cur) || score > cur.Score)
                {
                    bestMuxByBucket[bucket] = (
                        fid,
                        isDirectHttp ? fmtUrl : null,
                        isHls ? fmtUrl : null,
                        bytes,
                        isExact,
                        score,
                        string.IsNullOrWhiteSpace(ext) ? "mp4" : ext,
                        isHdr,
                        ReadFormatHttpHeaders(f));
                }
            }
        }

        // 3. Merge into final ordered resolution list (highest -> lowest)
        var allBuckets = new HashSet<int>(bestVidByBucket.Keys);
        foreach (int b in bestMuxByBucket.Keys) allBuckets.Add(b);
        var ordered = new List<int>(allBuckets);
        ordered.Sort((a, b) => b.CompareTo(a));

        foreach (int h in ordered)
        {
            bool hasVid = bestVidByBucket.TryGetValue(h, out var vid);
            bool useAnyAudioForWebm = hasVid && vid.Ext == "webm" && allowFfmpegMux && bestAnyAudioId != null;
            string? dualAudioId = useAnyAudioForWebm ? (bestAnyAudioId ?? bestM4aId) : bestM4aId;
            string? dualAudioUrl = useAnyAudioForWebm ? (bestAnyAudioUrl ?? bestM4aUrl) : bestM4aUrl;
            long dualAudioBytes = useAnyAudioForWebm ? bestAnyAudioBytes : bestM4aBytes;
            bool dualAudioExact = useAnyAudioForWebm ? bestAnyAudioExact : bestM4aExact;
            string dualAudioExt = useAnyAudioForWebm ? bestAnyAudioExt : "m4a";
            var dualAudioHdrs = useAnyAudioForWebm ? (bestAnyAudioHeaders ?? bestM4aHeaders) : bestM4aHeaders;

            bool hasDual = hasVid && dualAudioId != null && (vid.Ext == "mp4" || allowFfmpegMux);
            bool hasMux = bestMuxByBucket.TryGetValue(h, out var mux);

            // At <=360p, if a direct combined MP4 already exists in the original language, prefer it (zero muxing needed)
            if (hasMux && mux.Ext == "mp4" && string.IsNullOrEmpty(mux.HlsUrl) && h <= 360)
            {
                probe.Formats.Add(new CachedStreamFormat
                {
                    Quality = $"{h}p",
                    Label = mux.IsHdr ? $"{h}p HDR" : $"{h}p",
                    Format = "MP4",
                    IsDualTrack = false,
                    VideoFormatId = mux.Fid,
                    VideoUrl = mux.Url,
                    VideoBytes = mux.Bytes,
                    VideoExt = "mp4",
                    TotalBytes = mux.Bytes,
                    IsSizeExact = mux.Exact,
                    HttpHeaders = mux.Headers
                });
            }
            else if (hasDual)
            {
                long totalBytes = (vid.Bytes > 0 && dualAudioBytes > 0) ? (vid.Bytes + dualAudioBytes) : (vid.Bytes > 0 ? vid.Bytes : dualAudioBytes);
                string outFmt = vid.Ext == "webm" ? "MKV" : "MP4";
                string resLabel = h >= 4320 ? "8K" : (h >= 2160 ? "4K" : $"{h}p");
                string finalLabel = vid.IsHdr ? $"{resLabel} HDR" : $"{h}p";
                probe.Formats.Add(new CachedStreamFormat
                {
                    Quality = $"{h}p",
                    Label = finalLabel,
                    Format = outFmt,
                    IsDualTrack = true,
                    VideoFormatId = vid.Fid,
                    VideoUrl = vid.Url,
                    VideoBytes = vid.Bytes,
                    VideoExt = vid.Ext,
                    AudioFormatId = dualAudioId,
                    AudioUrl = dualAudioUrl,
                    AudioBytes = dualAudioBytes,
                    AudioExt = dualAudioExt,
                    TotalBytes = totalBytes,
                    IsSizeExact = vid.Exact && dualAudioExact,
                    HttpHeaders = vid.Headers ?? dualAudioHdrs
                });
            }
            else if (hasMux)
            {
                string outFmt = !string.IsNullOrEmpty(mux.HlsUrl) ? "MP4" : mux.Ext.ToUpperInvariant();
                probe.Formats.Add(new CachedStreamFormat
                {
                    Quality = $"{h}p",
                    Label = mux.IsHdr ? $"{h}p HDR" : $"{h}p",
                    Format = outFmt,
                    IsDualTrack = false,
                    VideoFormatId = mux.Fid,
                    VideoUrl = mux.Url,
                    VideoBytes = mux.Bytes,
                    VideoExt = mux.Ext,
                    DirectHlsUrl = mux.HlsUrl,
                    TotalBytes = mux.Bytes,
                    IsSizeExact = mux.Exact,
                    HttpHeaders = mux.Headers
                });
            }
        }

        // 4. Add Audio-Only option (Original/English)
        if (bestM4aId != null || bestAnyAudioId != null)
        {
            bool useM4a = bestM4aId != null;
            string aExt = useM4a ? "m4a" : bestAnyAudioExt;
            long aBytes = useM4a ? bestM4aBytes : bestAnyAudioBytes;
            bool aExact = useM4a ? bestM4aExact : bestAnyAudioExact;

            probe.Formats.Add(new CachedStreamFormat
            {
                Quality = "audio",
                Label = "Audio",
                Format = aExt.ToUpperInvariant(),
                IsDualTrack = false,
                VideoFormatId = useM4a ? bestM4aId : bestAnyAudioId,
                VideoUrl = useM4a ? bestM4aUrl : bestAnyAudioUrl,
                VideoBytes = aBytes,
                VideoExt = aExt,
                TotalBytes = aBytes,
                IsSizeExact = aExact,
                HttpHeaders = useM4a ? bestM4aHeaders : bestAnyAudioHeaders
            });
        }

        return probe;
    }

    public static async Task<(string? Title, List<ProbedVideoFormat> Formats)> ProbeVideoFormatsAsync(
        string url,
        DownloadHeaders? headers,
        CancellationToken ct)
    {
        var result = new List<ProbedVideoFormat>();
        try
        {
            url = NormalizeExtractorUrl(url);
            // Check fresh disk cache first (instant!)
            var cached = TryLoadCachedProbe(url, TimeSpan.FromMinutes(25));
            if (cached != null)
            {
                return (cached.Title, ConvertToProbedList(cached));
            }

            string ytDlpExe = await EnsureYtDlpAsync(null, ct).ConfigureAwait(false);
            string? jsRuntime = await EnsureJsRuntimeSpecAsync(null, ct).ConfigureAwait(false);

            string? json = await RunMetadataJsonAsync(
                ytDlpExe, jsRuntime, url, headers, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(json))
                return (null, result);

            var analyzed = AnalyzeFormatsFromJson(url, json);
            if (analyzed.Formats.Count > 0)
            {
                SaveCachedProbe(analyzed);
            }

            return (analyzed.Title, ConvertToProbedList(analyzed));
        }
        catch
        {
            return (null, result);
        }
    }

    private static List<ProbedVideoFormat> ConvertToProbedList(CachedVideoProbe probe)
    {
        var list = new List<ProbedVideoFormat>(probe.Formats.Count);
        foreach (var f in probe.Formats)
        {
            string sizeText = f.TotalBytes > 0
                ? (f.IsSizeExact ? FormatProbeSize(f.TotalBytes) : "~" + FormatProbeSize(f.TotalBytes))
                : string.Empty;

            list.Add(new ProbedVideoFormat
            {
                Quality = f.Quality,
                Label = f.Label,
                Badge = f.Quality == "audio" ? f.Format : f.Quality,
                Format = f.Format,
                SizeBytes = f.TotalBytes,
                SizeText = sizeText
            });
        }
        return list;
    }

    internal static bool HasCachedEjsSolver()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string ytCache = Path.Combine(localAppData, "yt-dlp");
            if (Directory.Exists(ytCache))
            {
                foreach (string f in Directory.EnumerateFiles(ytCache, "*ejs*", SearchOption.AllDirectories))
                {
                    if (new FileInfo(f).Length > 1024) return true;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Holds temporary restricted config/cookie files for a single yt-dlp invocation so
    /// proxy credentials, cookies, and sensitive headers never appear on the process command line
    /// and cookies remain strictly scoped to the target domain.
    /// </summary>
    internal sealed class YtDlpSecretFiles : IDisposable
    {
        private readonly List<string> _paths = new();
        public IReadOnlyList<string> TrackedPaths => _paths;
        public void Track(string path) => _paths.Add(path);
        public void Dispose()
        {
            foreach (string p in _paths)
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
            _paths.Clear();
        }
    }

    private static string WriteTempSecretFile(string prefix, string ext, string content, YtDlpSecretFiles tracker)
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RiftDM", "Temp");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{prefix}-{Guid.NewGuid():N}{ext}");
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        tracker.Track(path);
        return path;
    }

    internal static string BuildNetscapeCookieJar(string targetUrl, string rawCookieHeader)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return string.Empty;

        string domain = uri.Host.Trim().ToLowerInvariant();
        string isSecure = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "TRUE" : "FALSE";
        var sb = new StringBuilder();
        sb.AppendLine("# Netscape HTTP Cookie File");
        sb.AppendLine("# Scoped strictly to target origin by RiftDM");

        int count = 0;
        foreach (string part in rawCookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string name = part[..eq].Trim().Replace("\r", "").Replace("\n", "").Replace("\t", "");
            string val = part[(eq + 1)..].Trim().Replace("\r", "").Replace("\n", "").Replace("\t", "");
            if (string.IsNullOrEmpty(name)) continue;
            sb.Append(domain).Append("\tFALSE\t/\t").Append(isSecure).Append("\t0\t")
              .Append(name).Append('\t').AppendLine(val);
            count++;
        }

        return count > 0 ? sb.ToString() : string.Empty;
    }

    internal static void ApplyJsRuntimeArgs(
        System.Collections.ObjectModel.Collection<string> args,
        string? jsRuntimeSpec,
        YtDlpSecretFiles? secretFiles = null)
    {
        if (!string.IsNullOrWhiteSpace(jsRuntimeSpec))
        {
            args.Add("--js-runtimes");
            args.Add(jsRuntimeSpec);
        }
        if (IsFfmpegEnabledAndAvailable())
        {
            string? ffmpegExe = FindFfmpegExecutable();
            string? ffmpegDir = !string.IsNullOrEmpty(ffmpegExe) ? Path.GetDirectoryName(ffmpegExe) : null;
            if (!string.IsNullOrEmpty(ffmpegDir))
            {
                args.Add("--ffmpeg-location");
                args.Add(ffmpegDir);
            }
        }
        // Only fetch remote EJS challenge solver when not already cached locally (saves ~1-2s per probe)
        if (!HasCachedEjsSolver())
        {
            args.Add("--remote-components");
            args.Add("ejs:github");
        }

        var (shouldPassProxy, proxyVal) = ProxyConfig.GetYtDlpProxyArgument();
        if (shouldPassProxy)
        {
            if (secretFiles != null && ProxyConfig.HasManualProxyCredentials() && !string.IsNullOrEmpty(proxyVal))
            {
                string safeVal = proxyVal.Replace("\\", "\\\\").Replace("\"", "\\\"");
                string confPath = WriteTempSecretFile("proxy", ".conf", $"--proxy \"{safeVal}\"\n", secretFiles);
                args.Add("--config-location");
                args.Add(confPath);
            }
            else
            {
                args.Add("--proxy");
                args.Add(proxyVal);
            }
        }
    }

    internal static async Task<string?> RunMetadataJsonAsync(
        string ytDlpExe,
        string? jsRuntimeSpec,
        string url,
        DownloadHeaders? headers,
        TimeSpan timeout,
        CancellationToken ct)
    {
        url = NormalizeExtractorUrl(url);
        bool isYt = IsYouTubeUrl(url);
        string? json = await RunMetadataJsonCoreAsync(
            ytDlpExe, jsRuntimeSpec, url, includeHeaders: !isYt ? headers : null, timeout, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(json))
            return json;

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

            using var secretFiles = new YtDlpSecretFiles();
            ApplyJsRuntimeArgs(psi.ArgumentList, jsRuntimeSpec, secretFiles);
            ApplyHeaderArgs(psi.ArgumentList, includeHeaders, url, secretFiles);
            psi.ArgumentList.Add("--");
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

    internal static void ApplyHeaderArgs(
        System.Collections.ObjectModel.Collection<string> args,
        DownloadHeaders? headers,
        string? targetUrl = null,
        YtDlpSecretFiles? secretFiles = null)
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
            string? cookieJar = (!string.IsNullOrWhiteSpace(targetUrl) && secretFiles != null)
                ? BuildNetscapeCookieJar(targetUrl, headers.Cookie)
                : null;
            if (!string.IsNullOrWhiteSpace(cookieJar) && secretFiles != null)
            {
                string jarPath = WriteTempSecretFile("cookies", ".txt", cookieJar, secretFiles);
                args.Add("--cookies");
                args.Add(jarPath);
            }
            else if (secretFiles != null)
            {
                string safeCookie = headers.Cookie.Trim().Replace("\\", "\\\\").Replace("\"", "\\\"");
                string confPath = WriteTempSecretFile("hdr", ".conf", $"--add-header \"Cookie:{safeCookie}\"\n", secretFiles);
                args.Add("--config-location");
                args.Add(confPath);
            }
            else
            {
                args.Add("--add-header");
                args.Add("Cookie:" + headers.Cookie.Trim());
            }
        }
        if (headers.CustomHeaders != null)
        {
            var sensitiveConfig = new StringBuilder();
            foreach (var kv in headers.CustomHeaders)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                string k = kv.Key.Trim();
                string v = (kv.Value ?? string.Empty).Replace("\r", "").Replace("\n", "");
                if (secretFiles != null && FastEngine.IsSensitiveHeaderName(k))
                {
                    string safeHdr = $"{k}:{v}".Replace("\\", "\\\\").Replace("\"", "\\\"");
                    sensitiveConfig.Append("--add-header \"").Append(safeHdr).AppendLine("\"");
                }
                else
                {
                    args.Add("--add-header");
                    args.Add($"{k}:{v}");
                }
            }
            if (secretFiles != null && sensitiveConfig.Length > 0)
            {
                string confPath = WriteTempSecretFile("authhdr", ".conf", sensitiveConfig.ToString(), secretFiles);
                args.Add("--config-location");
                args.Add(confPath);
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

    internal static (long Bytes, bool IsExact) GetFormatSize(JsonElement f, double durationSec)
    {
        double exact = GetJsonDouble(f, "filesize");
        if (exact > 0) return ((long)exact, true);

        double approx = GetJsonDouble(f, "filesize_approx");
        if (approx > 0) return ((long)approx, false);

        if (durationSec > 0)
        {
            double br = GetJsonDouble(f, "vbr") + GetJsonDouble(f, "abr");
            if (br <= 0) br = GetJsonDouble(f, "tbr");
            if (br > 0) return ((long)(br * 1000.0 / 8.0 * durationSec), false);
        }

        return (0, false);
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
        url = NormalizeExtractorUrl(url);
        var cached = TryLoadCachedProbe(url, TimeSpan.FromMinutes(25));
        if (cached != null && !string.IsNullOrWhiteSpace(cached.Title))
            return cached.Title + ".mp4";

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
            using var secretFiles = new YtDlpSecretFiles();
            ApplyJsRuntimeArgs(psi.ArgumentList, FindAnyJsRuntimeSpec(), secretFiles);
            if (!IsYouTubeUrl(url) && !string.IsNullOrWhiteSpace(headers?.Referer))
            {
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add(headers.Referer.Trim());
            }
            psi.ArgumentList.Add("--");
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
    private NativeDashEngine? _dashEngine;
    private FastEngine? _activeDirectVideo;
    private FastEngine? _activeDirectAudio;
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

    public long DownloadedBytes => _hlsEngine != null ? _hlsEngine.DownloadedBytes : (_dashEngine != null ? _dashEngine.DownloadedBytes : Interlocked.Read(ref _downloaded));
    public long TotalBytes => _hlsEngine != null ? _hlsEngine.TotalBytes : (_dashEngine != null ? _dashEngine.TotalBytes : Interlocked.Read(ref _total));
    public double SpeedBytesPerSec => _hlsEngine != null ? _hlsEngine.SpeedBytesPerSec : (_dashEngine != null ? _dashEngine.SpeedBytesPerSec : Volatile.Read(ref _speed));
    public double Percent => _hlsEngine != null ? _hlsEngine.Percent : (_dashEngine != null ? _dashEngine.Percent : Volatile.Read(ref _percent));
    public double EtaSeconds => _hlsEngine != null ? _hlsEngine.EtaSeconds : (_dashEngine != null ? _dashEngine.EtaSeconds : Volatile.Read(ref _etaSeconds));
    public string? DetectedTitle { get; private set; }
    public string? FinalPath { get; private set; }
    public string? Error { get; private set; }

    public event Action<string>? StatusMessage;
    public event Action<string>? TitleResolved;
    public event Action? OwnershipConfirmed;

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
        _url = YtDlpDetector.NormalizeExtractorUrl(url);
        _saveDir = saveDir;
        _customName = customName?.Trim() ?? string.Empty;
        _quality = string.IsNullOrWhiteSpace(quality) ? "best" : quality;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _speedLimitKBps = Math.Max(0, speedLimitKBps);
        _overwriteExisting = overwriteExisting;
    }

    private string TempRunDir => Path.Combine(AppSettings.AppDataRoot, "Temp", "stream_" + _runId);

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

            // Guard: Never feed a raw YouTube /videoplayback stream URL into yt-dlp's [generic] extractor
            string effectiveUrl = _url;
            if (effectiveUrl.Contains("/videoplayback", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(_headers.Referer) && YtDlpDetector.IsYouTubeUrl(_headers.Referer))
                {
                    effectiveUrl = _headers.Referer.Trim();
                }
                else
                {
                    // Raw direct media stream URL -> download directly with FastEngine instead of yt-dlp [generic]
                    var directFmt = new CachedStreamFormat
                    {
                        Quality = "best",
                        Format = "MP4",
                        IsDualTrack = false,
                        VideoUrl = effectiveUrl,
                        VideoExt = "mp4"
                    };
                    return await TryRunDirectFastEngineAsync(directFmt, Path.GetFileNameWithoutExtension(_customName), ct).ConfigureAwait(false);
                }
            }

            // Fast path 1: Direct .m3u8 HLS playlist -> pure C# NativeHlsEngine
            if (YtDlpDetector.IsDirectHlsUrl(effectiveUrl))
            {
                return await RunNativeHlsAsync(effectiveUrl, string.IsNullOrWhiteSpace(_customName) ? "video.mp4" : _customName, ct).ConfigureAwait(false);
            }

            // Fast path 1b: Direct .mpd MPEG-DASH manifest -> pure C# NativeDashEngine (falls back to yt-dlp for exotic live profiles)
            if (YtDlpDetector.IsDirectDashUrl(effectiveUrl))
            {
                var dashResult = await RunNativeDashAsync(effectiveUrl, string.IsNullOrWhiteSpace(_customName) ? "video.mp4" : _customName, ct).ConfigureAwait(false);
                if (dashResult is DownloadStatus.Completed or DownloadStatus.Paused or DownloadStatus.Cancelled)
                    return dashResult;
                if (!string.IsNullOrWhiteSpace(Error) && Error.Contains("DRM", StringComparison.OrdinalIgnoreCase))
                    return DownloadStatus.Failed;
                Error = null;
            }

            // Fast path 2: Instant hit on disk Probe Cache (populated by browser extension -> ZERO yt-dlp wait!)
            CachedVideoProbe? probe = YtDlpDetector.TryLoadCachedProbe(effectiveUrl, TimeSpan.FromMinutes(30));
            bool usedCache = probe != null;

            string? ytDlpPath = null;
            if (probe == null)
            {
                ytDlpPath = await YtDlpDetector.EnsureYtDlpAsync(msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);
                _jsRuntimeSpec = await YtDlpDetector.EnsureJsRuntimeSpecAsync(msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);

                StatusMessage?.Invoke("Resolving stream formats...");
                string? metaJson = await YtDlpDetector.RunMetadataJsonAsync(
                    ytDlpPath, _jsRuntimeSpec, effectiveUrl, _headers, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(metaJson))
                {
                    probe = YtDlpDetector.AnalyzeFormatsFromJson(effectiveUrl, metaJson);
                    if (probe.Formats.Count > 0)
                        YtDlpDetector.SaveCachedProbe(probe);
                }
            }

            CachedStreamFormat? chosen = probe != null ? SelectCachedFormat(probe, _quality) : null;
            string cleanTitle = probe?.Title ?? string.Empty;

            if (chosen != null)
            {
                string ext = "." + (chosen.Format ?? "mp4").ToLowerInvariant();
                string display = BuildFinalFileName(cleanTitle, ext);
                DetectedTitle = display;
                TitleResolved?.Invoke(display);
                OwnershipConfirmed?.Invoke();

                if (chosen.TotalBytes > 0)
                    Interlocked.Exchange(ref _total, chosen.TotalBytes);

                // Direct HLS stream
                if (!string.IsNullOrWhiteSpace(chosen.DirectHlsUrl))
                {
                    return await RunNativeHlsAsync(chosen.DirectHlsUrl, BuildFinalFileName(cleanTitle, ".mp4"), ct).ConfigureAwait(false);
                }

                // FASTEST PATH: Download direct signed stream URLs via multi-connection C# FastEngine
                bool canDirectFast = chosen.IsDualTrack
                    ? (!string.IsNullOrWhiteSpace(chosen.VideoUrl) && !string.IsNullOrWhiteSpace(chosen.AudioUrl))
                    : !string.IsNullOrWhiteSpace(chosen.VideoUrl);

                if (canDirectFast)
                {
                    var fastResult = await TryRunDirectFastEngineAsync(chosen, cleanTitle, ct).ConfigureAwait(false);
                    if (fastResult is DownloadStatus.Completed or DownloadStatus.Paused or DownloadStatus.Cancelled)
                        return fastResult;

                    // If cached URL expired (e.g., 403), invalidate cache and re-probe once before falling back
                    if (usedCache)
                    {
                        YtDlpDetector.InvalidateCachedProbe(_url);
                        ytDlpPath ??= await YtDlpDetector.EnsureYtDlpAsync(msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);
                        _jsRuntimeSpec ??= await YtDlpDetector.EnsureJsRuntimeSpecAsync(msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);

                        StatusMessage?.Invoke("Refreshing expired stream link...");
                        string? freshJson = await YtDlpDetector.RunMetadataJsonAsync(
                            ytDlpPath, _jsRuntimeSpec, _url, _headers, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(freshJson))
                        {
                            var freshProbe = YtDlpDetector.AnalyzeFormatsFromJson(_url, freshJson);
                            if (freshProbe.Formats.Count > 0)
                            {
                                YtDlpDetector.SaveCachedProbe(freshProbe);
                                var freshChosen = SelectCachedFormat(freshProbe, _quality);
                                if (freshChosen != null &&
                                    ((freshChosen.IsDualTrack && !string.IsNullOrWhiteSpace(freshChosen.VideoUrl) && !string.IsNullOrWhiteSpace(freshChosen.AudioUrl)) ||
                                     (!freshChosen.IsDualTrack && !string.IsNullOrWhiteSpace(freshChosen.VideoUrl))))
                                {
                                    Error = null;
                                    var retryRes = await TryRunDirectFastEngineAsync(freshChosen, freshProbe.Title, ct).ConfigureAwait(false);
                                    if (retryRes is DownloadStatus.Completed or DownloadStatus.Paused or DownloadStatus.Cancelled)
                                        return retryRes;
                                }
                            }
                        }
                    }
                }
            }

            // Fallback path: let yt-dlp download tracks, then mux natively in pure C#
            ytDlpPath ??= await YtDlpDetector.EnsureYtDlpAsync(msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);
            _jsRuntimeSpec ??= await YtDlpDetector.EnsureJsRuntimeSpecAsync(msg => StatusMessage?.Invoke(msg), ct).ConfigureAwait(false);

            if (chosen != null && chosen.IsDualTrack && !string.IsNullOrWhiteSpace(chosen.VideoFormatId) && !string.IsNullOrWhiteSpace(chosen.AudioFormatId))
            {
                return await RunDualTrackYtDlpFallbackAsync(ytDlpPath, chosen, cleanTitle, ct).ConfigureAwait(false);
            }

            string singleSelector = chosen?.VideoFormatId ?? BuildFallbackFormatSelector(_quality);
            string singleExt = "." + (chosen?.Format ?? (_quality.Equals("audio", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp4")).ToLowerInvariant();
            return await RunSingleTrackYtDlpFallbackAsync(ytDlpPath, singleSelector, singleExt, cleanTitle, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (_cancelRequested)
            {
                CleanupTempDir();
                return DownloadStatus.Cancelled;
            }
            if (_pauseRequested)
                return DownloadStatus.Paused;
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

    private static CachedStreamFormat? SelectCachedFormat(CachedVideoProbe probe, string quality)
    {
        if (probe.Formats.Count == 0) return null;
        string q = (quality ?? "best").Trim().ToLowerInvariant();

        if (q == "audio")
            return probe.Formats.Find(f => f.Quality.Equals("audio", StringComparison.OrdinalIgnoreCase));

        if (q == "best" || q == "auto")
            return probe.Formats.Find(f => !f.Quality.Equals("audio", StringComparison.OrdinalIgnoreCase)) ?? probe.Formats[0];

        // Exact resolution match first
        var exact = probe.Formats.Find(f => f.Quality.Equals(q, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        // Closest resolution <= requested height
        int reqH = YtDlpDetector.ParseRequestedHeight(q);
        if (reqH > 0)
        {
            CachedStreamFormat? bestUnder = null;
            int bestUnderH = -1;
            CachedStreamFormat? closest = null;
            int minDiff = int.MaxValue;

            foreach (var f in probe.Formats)
            {
                if (f.Quality.Equals("audio", StringComparison.OrdinalIgnoreCase)) continue;
                int fh = YtDlpDetector.ParseRequestedHeight(f.Quality);
                if (fh <= 0) continue;

                if (fh <= reqH && fh > bestUnderH)
                {
                    bestUnderH = fh;
                    bestUnder = f;
                }
                int diff = Math.Abs(fh - reqH);
                if (diff < minDiff)
                {
                    minDiff = diff;
                    closest = f;
                }
            }

            if (bestUnder != null) return bestUnder;
            if (closest != null) return closest;
        }

        return probe.Formats[0];
    }

    /// <summary>
    /// Downloads direct signed video (+ audio) URLs using our own multi-connection C# FastEngine
    /// (smooth, instant start, zero Python staggering) and muxes natively via NativeMp4Muxer.
    /// </summary>
    private async Task<DownloadStatus> TryRunDirectFastEngineAsync(CachedStreamFormat fmt, string cleanTitle, CancellationToken ct)
    {
        string workDir = TempRunDir;
        Directory.CreateDirectory(workDir);

        DownloadHeaders trackHeaders = BuildTrackHeaders(fmt);
        // 8 connections for general streams, 6 for YouTube googlevideo (smooth & avoids 403/429 spikes)
        int conns = YtDlpDetector.IsYouTubeUrl(_url) ? 6 : 8;

        try
        {
            StatusMessage?.Invoke("Connecting...");

            var vProbe = await FastEngine.ProbeAsync(fmt.VideoUrl!, trackHeaders, ct).ConfigureAwait(false);
            FileProbeInfo? aProbe = null;
            if (fmt.IsDualTrack && !string.IsNullOrWhiteSpace(fmt.AudioUrl))
            {
                aProbe = await FastEngine.ProbeAsync(fmt.AudioUrl!, trackHeaders, ct).ConfigureAwait(false);
            }

            long exactTotal = (vProbe.Total > 0 ? vProbe.Total : fmt.VideoBytes)
                            + (aProbe.HasValue ? (aProbe.Value.Total > 0 ? aProbe.Value.Total : fmt.AudioBytes) : 0);
            if (exactTotal > 0)
                Interlocked.Exchange(ref _total, exactTotal);

            string vDest = Path.Combine(workDir, $"fast_video.{(string.IsNullOrWhiteSpace(fmt.VideoExt) ? "mp4" : fmt.VideoExt)}");
            string aDest = Path.Combine(workDir, $"fast_audio.{(string.IsNullOrWhiteSpace(fmt.AudioExt) ? "m4a" : fmt.AudioExt)}");
            string vBlocksPath = Path.Combine(workDir, "fast_video.blocks.json");
            string aBlocksPath = Path.Combine(workDir, "fast_audio.blocks.json");

            bool vAlreadyDone = File.Exists(vDest) && vProbe.Total > 0 && new FileInfo(vDest).Length == vProbe.Total;
            bool aAlreadyDone = !fmt.IsDualTrack || (aProbe.HasValue && File.Exists(aDest) && aProbe.Value.Total > 0 && new FileInfo(aDest).Length == aProbe.Value.Total);

            long vFixedDone = vAlreadyDone ? new FileInfo(vDest).Length : 0;
            long aFixedDone = (fmt.IsDualTrack && aAlreadyDone && File.Exists(aDest)) ? new FileInfo(aDest).Length : 0;

            FastEngine? vEngine = null;
            List<BlockState>? vPersisted = null;
            if (!vAlreadyDone)
            {
                vEngine = new FastEngine(
                    fmt.VideoUrl!, vDest, vProbe.Total, vProbe.Ranges, conns,
                    adaptive: false, headers: trackHeaders,
                    existingRunId: _runId + "_v",
                    overwriteExisting: true,
                    speedLimitKBps: _speedLimitKBps,
                    expectedETag: vProbe.ETag,
                    expectedLastModified: vProbe.LastModified);
                vPersisted = TryLoadSavedTrackBlocks(vBlocksPath, vEngine.PartFilePath, vProbe.Total);
            }

            FastEngine? aEngine = null;
            List<BlockState>? aPersisted = null;
            if (fmt.IsDualTrack && !aAlreadyDone && aProbe.HasValue && !string.IsNullOrWhiteSpace(fmt.AudioUrl))
            {
                aEngine = new FastEngine(
                    fmt.AudioUrl!, aDest, aProbe.Value.Total, aProbe.Value.Ranges, Math.Min(4, conns),
                    adaptive: false, headers: trackHeaders,
                    existingRunId: _runId + "_a",
                    overwriteExisting: true,
                    speedLimitKBps: _speedLimitKBps,
                    expectedETag: aProbe.Value.ETag,
                    expectedLastModified: aProbe.Value.LastModified);
                aPersisted = TryLoadSavedTrackBlocks(aBlocksPath, aEngine.PartFilePath, aProbe.Value.Total);
            }

            lock (_lk)
            {
                _activeDirectVideo = vEngine;
                _activeDirectAudio = aEngine;
            }

            TaskCompletionSource<EngineState>? vTcs = null;
            if (vEngine != null)
            {
                vTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
                vEngine.StateChanged += st =>
                {
                    if (st is EngineState.Completed or EngineState.Cancelled or EngineState.Failed or EngineState.Paused)
                        vTcs.TrySetResult(st);
                };
            }

            TaskCompletionSource<EngineState>? aTcs = null;
            if (aEngine != null)
            {
                aTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
                aEngine.StateChanged += st =>
                {
                    if (st is EngineState.Completed or EngineState.Cancelled or EngineState.Failed or EngineState.Paused)
                        aTcs.TrySetResult(st);
                };
            }

            StatusMessage?.Invoke("Downloading...");
            if (vEngine != null)
            {
                if (vPersisted != null) vEngine.StartFromPersisted(vPersisted, conns);
                else vEngine.StartFresh();
            }
            if (aEngine != null)
            {
                if (aPersisted != null) aEngine.StartFromPersisted(aPersisted, Math.Min(4, conns));
                else aEngine.StartFresh();
            }

            long initialDone = vFixedDone + aFixedDone + (vEngine?.Done ?? 0) + (aEngine?.Done ?? 0);
            Interlocked.Exchange(ref _downloaded, initialDone);

            // Live smooth speed/progress aggregator while FastEngine workers run in parallel
            var samples = new Queue<(DateTime T, long Bytes)>();
            samples.Enqueue((DateTime.UtcNow, initialDone));

            var pendingTasks = new List<Task>(2);
            if (vTcs != null) pendingTasks.Add(vTcs.Task);
            if (aTcs != null) pendingTasks.Add(aTcs.Task);
            Task allDoneTask = pendingTasks.Count > 0 ? Task.WhenAll(pendingTasks) : Task.CompletedTask;

            while (!allDoneTask.IsCompleted)
            {
                await Task.WhenAny(allDoneTask, Task.Delay(250, CancellationToken.None)).ConfigureAwait(false);
                long done = vFixedDone + aFixedDone + (vEngine?.Done ?? 0) + (aEngine?.Done ?? 0);
                Interlocked.Exchange(ref _downloaded, done);

                var now = DateTime.UtcNow;
                samples.Enqueue((now, done));
                while (samples.Count > 1 && (now - samples.Peek().T).TotalSeconds > 3.5)
                    samples.Dequeue();
                var oldest = samples.Peek();
                double dt = (now - oldest.T).TotalSeconds;
                double spd = dt > 0 ? Math.Max(0, (done - oldest.Bytes) / dt) : 0;
                Volatile.Write(ref _speed, spd);

                long tot = Interlocked.Read(ref _total);
                if (tot > 0)
                {
                    Volatile.Write(ref _percent, Math.Clamp(done * 100.0 / tot, 0, 99.5));
                    if (spd > 0 && tot > done)
                        Volatile.Write(ref _etaSeconds, (tot - done) / spd);
                }
            }

            EngineState vSt = vTcs != null ? await vTcs.Task.ConfigureAwait(false) : EngineState.Completed;
            EngineState aSt = aTcs != null ? await aTcs.Task.ConfigureAwait(false) : EngineState.Completed;

            lock (_lk)
            {
                _activeDirectVideo = null;
                _activeDirectAudio = null;
            }

            if (_cancelRequested) { CleanupTempDir(); return DownloadStatus.Cancelled; }
            if (_pauseRequested)
            {
                if (vEngine != null && vSt != EngineState.Completed)
                    SaveTrackBlocks(vBlocksPath, vEngine.FlushAndExportBlocks());
                if (aEngine != null && aSt != EngineState.Completed)
                    SaveTrackBlocks(aBlocksPath, aEngine.FlushAndExportBlocks());
                long pausedDone = vFixedDone + aFixedDone + (vEngine?.Done ?? 0) + (aEngine?.Done ?? 0);
                Interlocked.Exchange(ref _downloaded, pausedDone);
                return DownloadStatus.Paused;
            }

            if (vSt != EngineState.Completed || aSt != EngineState.Completed)
            {
                Error = vEngine?.Error ?? aEngine?.Error ?? "Direct stream transfer interrupted.";
                return DownloadStatus.Failed;
            }

            string finalExt = "." + (fmt.Format ?? "mp4").ToLowerInvariant();
            string finalDest = GetTargetPath(Path.Combine(_saveDir, BuildFinalFileName(cleanTitle, finalExt)));

            if (fmt.IsDualTrack && (aEngine != null || aAlreadyDone))
            {
                Volatile.Write(ref _speed, 0);
                Volatile.Write(ref _etaSeconds, 0);

                string vFinal = vEngine?.FinalPath ?? vDest;
                string aFinal = aEngine?.FinalPath ?? aDest;
                bool isNativeMp4Pair =
                    string.Equals(fmt.VideoExt, "mp4", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(fmt.AudioExt, "m4a", StringComparison.OrdinalIgnoreCase);

                if (isNativeMp4Pair)
                {
                    StatusMessage?.Invoke("Muxing MP4 (native)...");
                    await Task.Run(() =>
                    {
                        NativeMp4Muxer.MuxVideoAndAudio(
                            vFinal,
                            aFinal,
                            finalDest,
                            p => StatusMessage?.Invoke($"Muxing MP4 ({p * 100.0:F0}%)..."),
                            ct);
                    }, ct).ConfigureAwait(false);
                }
                else
                {
                    StatusMessage?.Invoke("Muxing media (FFmpeg)...");
                    bool muxed = await YtDlpDetector.TryMuxWithFfmpegAsync(vFinal, aFinal, finalDest, ct).ConfigureAwait(false);
                    if (!muxed)
                        throw new IOException("FFmpeg muxing failed for non-MP4 stream tracks.");
                }
            }
            else
            {
                string vFinal = vEngine?.FinalPath ?? vDest;
                File.Move(vFinal, finalDest, overwrite: _overwriteExisting);
            }

            MarkOfTheWebHelper.TryApply(finalDest, _url, _headers.Referer);
            FinalPath = finalDest;
            if (File.Exists(finalDest))
            {
                long len = new FileInfo(finalDest).Length;
                Interlocked.Exchange(ref _downloaded, len);
                Interlocked.Exchange(ref _total, len);
            }
            Volatile.Write(ref _percent, 100.0);
            Volatile.Write(ref _speed, 0);
            CleanupTempDir();
            return DownloadStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            if (_cancelRequested) { CleanupTempDir(); return DownloadStatus.Cancelled; }
            return DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            lock (_lk)
            {
                _activeDirectVideo = null;
                _activeDirectAudio = null;
            }
            Error = ex.Message;
            return DownloadStatus.Failed;
        }
    }

    private static List<BlockState>? TryLoadSavedTrackBlocks(string blocksJsonPath, string partPath, long expectedTotal)
    {
        try
        {
            if (expectedTotal <= 0 || !File.Exists(blocksJsonPath) || !File.Exists(partPath))
                return null;
            string json = File.ReadAllText(blocksJsonPath);
            var blocks = JsonSerializer.Deserialize(json, RiftJsonContext.Default.ListBlockState);
            if (blocks == null || blocks.Count == 0) return null;
            long coveredEnd = 0;
            foreach (var b in blocks)
            {
                if (b.End > coveredEnd) coveredEnd = b.End;
            }
            return coveredEnd == expectedTotal ? blocks : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveTrackBlocks(string blocksJsonPath, List<BlockState> blocks)
    {
        try
        {
            if (blocks.Count == 0) return;
            string json = JsonSerializer.Serialize(blocks, RiftJsonContext.Default.ListBlockState);
            string tmp = blocksJsonPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, blocksJsonPath, overwrite: true);
        }
        catch { }
    }

    private DownloadHeaders BuildTrackHeaders(CachedStreamFormat fmt)
    {
        var h = new DownloadHeaders
        {
            UserAgent = FastEngine.DefaultUserAgent,
            Referer = YtDlpDetector.IsYouTubeUrl(_url) ? "https://www.youtube.com/" : _headers.Referer,
            Cookie = YtDlpDetector.IsYouTubeUrl(_url) ? null : _headers.Cookie
        };

        if (fmt.HttpHeaders != null)
        {
            foreach (var kv in fmt.HttpHeaders)
            {
                if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    h.UserAgent = kv.Value;
                else if (kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                    h.Referer = kv.Value;
                else if (kv.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) && !YtDlpDetector.IsYouTubeUrl(_url))
                    h.Cookie = kv.Value;
            }
        }
        return h;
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
        hls.TransferStarted += () => OwnershipConfirmed?.Invoke();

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

    private async Task<DownloadStatus> RunNativeDashAsync(string dashUrl, string fileName, CancellationToken ct)
    {
        string safeName = FastEngine.SanitizeFileName(fileName);
        if (!safeName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
            !safeName.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            safeName = Path.GetFileNameWithoutExtension(safeName) + ".mp4";
        }

        DetectedTitle = safeName;
        TitleResolved?.Invoke(safeName);

        string targetPath = GetTargetPath(Path.Combine(_saveDir, safeName));
        var dash = new NativeDashEngine(dashUrl, targetPath, TempRunDir, _quality, _headers, _speedLimitKBps);
        dash.StatusMessage += msg => StatusMessage?.Invoke(msg);
        dash.TransferStarted += () => OwnershipConfirmed?.Invoke();

        lock (_lk) { _dashEngine = dash; }
        try
        {
            DownloadStatus status = await dash.RunAsync().ConfigureAwait(false);
            FinalPath = dash.FinalPath;
            Error = dash.Error;
            Interlocked.Exchange(ref _downloaded, dash.DownloadedBytes);
            Interlocked.Exchange(ref _total, dash.TotalBytes);
            Volatile.Write(ref _percent, dash.Percent);
            return status;
        }
        finally
        {
            lock (_lk) { _dashEngine = null; }
        }
    }

    private async Task<DownloadStatus> RunDualTrackYtDlpFallbackAsync(string ytDlpPath, CachedStreamFormat fmt, string cleanTitle, CancellationToken ct)
    {
        string workDir = TempRunDir;
        Directory.CreateDirectory(workDir);
        _downloadedTracks.Clear();
        _completedPriorTrackBytes = 0;

        string formatArg = $"{fmt.VideoFormatId},{fmt.AudioFormatId}";
        string outTemplate = Path.Combine(workDir, "track_%(format_id)s.%(ext)s");

        StatusMessage?.Invoke("Downloading video & audio tracks...");
        bool useHeaders = !YtDlpDetector.IsYouTubeUrl(_url);
        int exitCode = await RunYtDlpProcessAsync(ytDlpPath, formatArg, outTemplate, useHeaders, ct).ConfigureAwait(false);

        if (_cancelRequested) { CleanupTempDir(); return DownloadStatus.Cancelled; }
        if (_pauseRequested) return DownloadStatus.Paused;
        if (exitCode != 0)
            return await RunSingleTrackYtDlpFallbackAsync(ytDlpPath, BuildFallbackFormatSelector(_quality), ".mp4", cleanTitle, ct).ConfigureAwait(false);

        string? videoFile = null;
        string? audioFile = null;
        foreach (var (path, vc, ac) in _downloadedTracks)
        {
            if (!File.Exists(path)) continue;
            if (!YtDlpDetector.IsCodecNone(vc) && videoFile == null) videoFile = path;
            else if (!YtDlpDetector.IsCodecNone(ac) && audioFile == null) audioFile = path;
        }

        if (string.IsNullOrEmpty(videoFile) || string.IsNullOrEmpty(audioFile))
        {
            Error = "Could not locate both video and audio tracks for native MP4 muxing.";
            return DownloadStatus.Failed;
        }

        string finalDest = GetTargetPath(Path.Combine(_saveDir, BuildFinalFileName(cleanTitle, ".mp4")));
        StatusMessage?.Invoke("Muxing MP4 (native)...");
        Volatile.Write(ref _speed, 0);

        await Task.Run(() =>
        {
            NativeMp4Muxer.MuxVideoAndAudio(
                videoFile, audioFile, finalDest,
                p => StatusMessage?.Invoke($"Muxing MP4 ({p * 100.0:F0}%)..."),
                ct);
        }, ct).ConfigureAwait(false);

        MarkOfTheWebHelper.TryApply(finalDest, _url, _headers.Referer);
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

    private async Task<DownloadStatus> RunSingleTrackYtDlpFallbackAsync(string ytDlpPath, string formatArg, string fallbackExt, string cleanTitle, CancellationToken ct)
    {
        string workDir = TempRunDir;
        Directory.CreateDirectory(workDir);
        _downloadedTracks.Clear();
        _completedPriorTrackBytes = 0;

        string outTemplate = Path.Combine(workDir, "media_%(format_id)s.%(ext)s");
        StatusMessage?.Invoke("Downloading stream...");
        bool useHeaders = !YtDlpDetector.IsYouTubeUrl(_url);
        int exitCode = await RunYtDlpProcessAsync(ytDlpPath, formatArg, outTemplate, useHeaders, ct).ConfigureAwait(false);

        if (exitCode != 0 && !_cancelRequested && !_pauseRequested)
        {
            string broad = BuildFallbackFormatSelector(_quality);
            if (!string.Equals(broad, formatArg, StringComparison.Ordinal))
            {
                Error = null;
                exitCode = await RunYtDlpProcessAsync(ytDlpPath, broad, outTemplate, useHeaders, ct).ConfigureAwait(false);
            }
        }

        if (_cancelRequested) { CleanupTempDir(); return DownloadStatus.Cancelled; }
        if (_pauseRequested) return DownloadStatus.Paused;
        if (exitCode != 0) return DownloadStatus.Failed;

        string? downloadedFile = null;
        foreach (var (p, _, _) in _downloadedTracks)
            if (File.Exists(p)) { downloadedFile = p; break; }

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
        if (string.IsNullOrWhiteSpace(ext)) ext = fallbackExt;

        if (NativeTsToMp4Remuxer.IsMpegTsFile(downloadedFile))
        {
            string finalMp4 = GetTargetPath(Path.Combine(_saveDir, BuildFinalFileName(cleanTitle, ".mp4")));
            StatusMessage?.Invoke("Muxing TS to MP4 (native)...");
            await Task.Run(() =>
            {
                NativeTsToMp4Remuxer.RemuxFilesToMp4(
                    new[] { downloadedFile }, finalMp4, Path.Combine(workDir, "ts_mux"),
                    p => StatusMessage?.Invoke($"Muxing MP4 ({p * 100.0:F0}%)..."),
                    ct);
            }, ct).ConfigureAwait(false);
            FinalPath = finalMp4;
        }
        else
        {
            string finalFile = GetTargetPath(Path.Combine(_saveDir, BuildFinalFileName(cleanTitle, ext)));
            File.Move(downloadedFile, finalFile, overwrite: _overwriteExisting);
            FinalPath = finalFile;
        }

        if (!string.IsNullOrWhiteSpace(FinalPath) && File.Exists(FinalPath))
        {
            MarkOfTheWebHelper.TryApply(FinalPath, _url, _headers.Referer);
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

    private async Task<int> RunYtDlpProcessAsync(string ytDlpPath, string formatArg, string outputTemplate, bool includeHeaders, CancellationToken ct)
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

        using var secretFiles = new YtDlpDetector.YtDlpSecretFiles();
        YtDlpDetector.ApplyJsRuntimeArgs(psi.ArgumentList, _jsRuntimeSpec, secretFiles);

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
        psi.ArgumentList.Add("before_dl:RIFTMETA|%(title)s|%(ext)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("after_move:RIFTTRACK|%(filepath)s|%(vcodec)s|%(acodec)s");
        psi.ArgumentList.Add("--progress-template");
        psi.ArgumentList.Add("download:RIFTPROG|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s|%(progress._percent_str)s");

        if (includeHeaders)
            YtDlpDetector.ApplyHeaderArgs(psi.ArgumentList, _headers, _url, secretFiles);

        psi.ArgumentList.Add("--");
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
                    if (line.StartsWith("RIFTPROG|", StringComparison.Ordinal))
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
            Error = stderrLines.Count > 0 ? stderrLines[^1] : $"yt-dlp exited with code {exitCode}.";
        return exitCode;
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
        int n = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{name}({n}){ext}");
            n++;
        } while (File.Exists(candidate));
        return candidate;
    }

    private void ParseOutputLine(string line)
    {
        if (line.StartsWith("RIFTMETA|", StringComparison.Ordinal))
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
                    OwnershipConfirmed?.Invoke();
                }
            }
            return;
        }

        if (line.StartsWith("RIFTTRACK|", StringComparison.Ordinal))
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
                        _completedPriorTrackBytes += new FileInfo(path).Length;
                        Interlocked.Exchange(ref _downloaded, _completedPriorTrackBytes);
                    }
                }
            }
            return;
        }

        if (line.StartsWith("RIFTPROG|", StringComparison.Ordinal))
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
        NativeDashEngine? dash;
        FastEngine? dv, da;
        lock (_lk)
        {
            hls = _hlsEngine;
            dash = _dashEngine;
            dv = _activeDirectVideo;
            da = _activeDirectAudio;
        }
        hls?.Pause();
        dash?.Pause();
        // Use Pause() instead of Stop() so partial .rdpart tracks are preserved for true resume!
        if (dv != null)
        {
            if (dv.RangesSupported) dv.Pause();
            else dv.Stop();
        }
        if (da != null)
        {
            if (da.RangesSupported) da.Pause();
            else da.Stop();
        }
        KillProcess();
    }

    public void Cancel()
    {
        _cancelRequested = true;
        NativeHlsEngine? hls;
        NativeDashEngine? dash;
        FastEngine? dv, da;
        lock (_lk)
        {
            hls = _hlsEngine;
            dash = _dashEngine;
            dv = _activeDirectVideo;
            da = _activeDirectAudio;
        }
        hls?.Cancel();
        dash?.Cancel();
        dv?.Stop();
        da?.Stop();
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
