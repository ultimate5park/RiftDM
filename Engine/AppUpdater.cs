using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleasePageUrl,
    string? InstallerAssetName,
    string? InstallerDownloadUrl,
    long InstallerSizeBytes,
    string? ChecksumsAssetName,
    string? ChecksumsDownloadUrl,
    string StatusMessage);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double Percent,
    string Stage);

public sealed record UpdateInstallPackage(
    string InstallerPath,
    string ExpectedSha256,
    string ActualSha256);

/// <summary>
/// Checks GitHub Releases for newer RiftDM versions, downloads the Windows x64 setup executable
/// with strict HTTPS GitHub-host redirect validation, verifies integrity against SHA256SUMS.txt,
/// and launches the verified installer (100% Native AOT safe).
/// </summary>
public static partial class AppUpdater
{
    private const int MaxRedirects = 8;

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256HexRegex();

    public static string UpdatesDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RiftDM", "Updates");

    public static bool IsTrustedGitHubUrl(string? url, bool allowLoopback = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        if (allowLoopback &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (uri.Scheme != Uri.UriSchemeHttps) return false;

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string repoSlug,
        string currentVersion,
        CancellationToken ct = default)
    {
        string repo = NormalizeRepoSlug(repoSlug);
        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
        {
            return new UpdateCheckResult(
                false, currentVersion, currentVersion, string.Empty,
                null, null, 0, null, null,
                $"You are running RiftDM v{currentVersion}. Automatic update checks will activate once the public repository link is connected.");
        }

        using var handler = ProxyConfig.CreateDefaultHandler(4, TimeSpan.FromSeconds(10));
        handler.AllowAutoRedirect = false;
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        using var resp = await SendTrustedGetAsync(
            http, new Uri(apiUrl), currentVersion, acceptGitHubJson: true,
            HttpCompletionOption.ResponseContentRead, allowLoopback: false, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateCheckResult(
                false, currentVersion, currentVersion, $"https://github.com/{repo}/releases",
                null, null, 0, null, null,
                $"No published GitHub Releases found for {repo}. Installed version: v{currentVersion}.");
        }

        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseReleaseJson(json, repo, currentVersion);
    }

    public static UpdateCheckResult ParseReleaseJson(string json, string repoSlug, string currentVersion)
    {
        string repo = NormalizeRepoSlug(repoSlug);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? (tEl.GetString() ?? string.Empty).Trim()
            : string.Empty;

        string htmlUrl = root.TryGetProperty("html_url", out var uEl) && uEl.ValueKind == JsonValueKind.String
            ? (uEl.GetString() ?? string.Empty).Trim()
            : $"https://github.com/{repo}/releases";

        string cleanRemote = tag.TrimStart('v', 'V');
        bool hasUpdate = Version.TryParse(cleanRemote, out var remoteVer) &&
                         Version.TryParse(currentVersion, out var localVer) &&
                         remoteVer > localVer;

        string? installerName = null;
        string? installerUrl = null;
        long installerSize = 0;
        int installerRank = -1;

        string? checksumsName = null;
        string? checksumsUrl = null;
        int checksumsRank = -1;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? (nEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                string dlUrl = asset.TryGetProperty("browser_download_url", out var dEl) && dEl.ValueKind == JsonValueKind.String
                    ? (dEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                long size = asset.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out long sv)
                    ? sv
                    : 0;

                if (string.IsNullOrEmpty(name) || !IsTrustedGitHubUrl(dlUrl))
                    continue;

                int iRank = ScoreInstallerAsset(name);
                if (iRank > installerRank)
                {
                    installerRank = iRank;
                    installerName = name;
                    installerUrl = dlUrl;
                    installerSize = size;
                }

                int cRank = ScoreChecksumsAsset(name);
                if (cRank > checksumsRank)
                {
                    checksumsRank = cRank;
                    checksumsName = name;
                    checksumsUrl = dlUrl;
                }
            }
        }

        string status = hasUpdate
            ? (installerUrl != null && checksumsUrl != null
                ? $"Update available: v{cleanRemote} (installed: v{currentVersion}). Ready for verified 1-click install."
                : $"Update available: v{cleanRemote} (installed: v{currentVersion}).")
            : $"RiftDM is up to date (v{currentVersion}).";

        return new UpdateCheckResult(
            UpdateAvailable: hasUpdate,
            CurrentVersion: currentVersion,
            LatestVersion: string.IsNullOrEmpty(cleanRemote) ? currentVersion : cleanRemote,
            ReleasePageUrl: htmlUrl,
            InstallerAssetName: installerName,
            InstallerDownloadUrl: installerUrl,
            InstallerSizeBytes: installerSize,
            ChecksumsAssetName: checksumsName,
            ChecksumsDownloadUrl: checksumsUrl,
            StatusMessage: status);
    }

    /// <summary>
    /// Parses a SHA256SUMS.txt manifest and returns the lowercase 64-char SHA-256 hex digest
    /// matching targetFileName (case-insensitive, supports standard "hash  file" and "hash *file" formats).
    /// </summary>
    public static string? ParseExpectedSha256(string manifestText, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(manifestText) || string.IsNullOrWhiteSpace(targetFileName))
            return null;

        string targetBase = Path.GetFileName(targetFileName.Trim());
        string[] lines = manifestText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        string? singleBareHash = null;
        int nonEmptyLines = 0;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;
            nonEmptyLines++;

            // Single bare hash with no filename
            if (Sha256HexRegex().IsMatch(line))
            {
                singleBareHash = line.ToLowerInvariant();
                continue;
            }

            // Standard sha256sum format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
            int firstSpace = line.IndexOfAny(new[] { ' ', '\t' });
            if (firstSpace != 64) continue;

            string hashPart = line[..64];
            if (!Sha256HexRegex().IsMatch(hashPart)) continue;

            string filePart = line[64..].Trim().TrimStart('*').Trim('"');
            if (filePart.StartsWith("./", StringComparison.Ordinal) || filePart.StartsWith(".\\", StringComparison.Ordinal))
                filePart = filePart[2..];

            if (string.Equals(Path.GetFileName(filePart), targetBase, StringComparison.OrdinalIgnoreCase))
            {
                return hashPart.ToLowerInvariant();
            }
        }

        return nonEmptyLines == 1 ? singleBareHash : null;
    }

    public static async Task<UpdateInstallPackage> DownloadAndVerifyInstallerAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default,
        string? destinationDirOverride = null,
        bool allowLoopbackForTests = false)
    {
        if (string.IsNullOrWhiteSpace(update.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(update.InstallerAssetName))
            throw new InvalidOperationException("No Windows installer (.exe) asset was found on this GitHub Release.");

        if (string.IsNullOrWhiteSpace(update.ChecksumsDownloadUrl))
            throw new InvalidOperationException("SHA256SUMS.txt was not found on this release — please download manually via Open Release Page.");

        if (!IsTrustedGitHubUrl(update.InstallerDownloadUrl, allowLoopbackForTests) ||
            !IsTrustedGitHubUrl(update.ChecksumsDownloadUrl, allowLoopbackForTests))
        {
            throw new InvalidOperationException("Blocked untrusted update download URL.");
        }

        string safeFileName = FastEngine.SanitizeFileName(Path.GetFileName(update.InstallerAssetName));
        if (!safeFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unexpected installer filename: {safeFileName}");

        string targetDir = string.IsNullOrWhiteSpace(destinationDirOverride) ? UpdatesDirectory : destinationDirOverride;
        Directory.CreateDirectory(targetDir);
        CleanupStaleInstallers(targetDir);

        string finalPath = Path.Combine(targetDir, safeFileName);
        string tempPath = finalPath + ".tmp";
        DeleteQuietly(tempPath);

        using var handler = ProxyConfig.CreateDefaultHandler(4, TimeSpan.FromSeconds(15));
        handler.AllowAutoRedirect = false;
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        // Step 1: Download & parse SHA256SUMS.txt first so we fail fast if checksum is missing
        progress?.Report(new UpdateDownloadProgress(0, update.InstallerSizeBytes, 0, "Fetching SHA256SUMS.txt..."));
        string checksumsText;
        using (var sumCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            sumCts.CancelAfter(TimeSpan.FromSeconds(20));
            using var sumResp = await SendTrustedGetAsync(
                http, new Uri(update.ChecksumsDownloadUrl), update.CurrentVersion,
                acceptGitHubJson: false, HttpCompletionOption.ResponseContentRead,
                allowLoopbackForTests, sumCts.Token).ConfigureAwait(false);
            sumResp.EnsureSuccessStatusCode();
            checksumsText = await sumResp.Content.ReadAsStringAsync(sumCts.Token).ConfigureAwait(false);
        }

        string? expectedHash = ParseExpectedSha256(checksumsText, update.InstallerAssetName);
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            throw new InvalidDataException(
                $"SHA256SUMS.txt does not contain a valid SHA-256 entry for {update.InstallerAssetName}.");
        }

        // Step 2: Stream the setup executable to disk with progress reporting
        try
        {
            using var resp = await SendTrustedGetAsync(
                http, new Uri(update.InstallerDownloadUrl), update.CurrentVersion,
                acceptGitHubJson: false, HttpCompletionOption.ResponseHeadersRead,
                allowLoopbackForTests, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? update.InstallerSizeBytes;
            long received = 0;

            progress?.Report(new UpdateDownloadProgress(0, totalBytes, 0, $"Downloading {safeFileName}..."));

            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                byte[] buffer = new byte[128 * 1024];
                var sw = Stopwatch.StartNew();
                long lastReportMs = -250;

                int n;
                while ((n = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    received += n;

                    if (sw.ElapsedMilliseconds - lastReportMs >= 100 || (totalBytes > 0 && received >= totalBytes))
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        double pct = totalBytes > 0 ? Math.Clamp(received * 100.0 / totalBytes, 0, 100) : 0;
                        string stage = totalBytes > 0
                            ? $"Downloading {safeFileName}... {FastEngine.FormatBytes(received)} / {FastEngine.FormatBytes(totalBytes)} ({pct:F0}%)"
                            : $"Downloading {safeFileName}... {FastEngine.FormatBytes(received)}";
                        progress?.Report(new UpdateDownloadProgress(received, totalBytes, pct, stage));
                    }
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            // Step 3: Verify SHA-256 of the exact bytes written to disk
            progress?.Report(new UpdateDownloadProgress(received, totalBytes, 100, "Verifying SHA-256 checksum..."));
            string actualHash;
            await using (var verifyFs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                byte[] hashBytes = await SHA256.HashDataAsync(verifyFs, ct).ConfigureAwait(false);
                actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            byte[] expectedAscii = Encoding.ASCII.GetBytes(expectedHash);
            byte[] actualAscii = Encoding.ASCII.GetBytes(actualHash);
            if (expectedAscii.Length != actualAscii.Length ||
                !CryptographicOperations.FixedTimeEquals(expectedAscii, actualAscii))
            {
                DeleteQuietly(tempPath);
                throw new InvalidDataException(
                    $"SHA-256 checksum mismatch! Expected {expectedHash[..12]}..., got {actualHash[..12]}... — update aborted.");
            }

            // Step 4: Atomically promote verified .tmp -> final .exe and tag Mark-of-the-Web
            File.Move(tempPath, finalPath, overwrite: true);
            MarkOfTheWebHelper.TryApply(finalPath, update.InstallerDownloadUrl, update.ReleasePageUrl);

            progress?.Report(new UpdateDownloadProgress(received, totalBytes, 100, "SHA-256 verified! Launching installer..."));
            return new UpdateInstallPackage(finalPath, expectedHash, actualHash);
        }
        catch
        {
            DeleteQuietly(tempPath);
            throw;
        }
    }

    public static void LaunchInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
            throw new FileNotFoundException("Verified installer executable was not found.", installerPath);

        if (!installerPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to launch a non-executable update file.");

        Process.Start(new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath) ?? UpdatesDirectory
        });
    }

    private static async Task<HttpResponseMessage> SendTrustedGetAsync(
        HttpClient http,
        Uri initialUri,
        string currentVersion,
        bool acceptGitHubJson,
        HttpCompletionOption completionOption,
        bool allowLoopback,
        CancellationToken ct)
    {
        Uri currentUri = initialUri;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsTrustedGitHubUrl(currentUri.AbsoluteUri, allowLoopback))
                throw new InvalidOperationException($"Blocked redirect to untrusted host '{currentUri.Host}'.");

            var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.UserAgent.ParseAdd($"RiftDM/{currentVersion}");
            if (acceptGitHubJson && currentUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                req.Headers.Accept.ParseAdd("application/vnd.github+json");

            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(req, completionOption, ct).ConfigureAwait(false);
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

            Uri loc = resp.Headers.Location;
            resp.Dispose();
            req.Dispose();

            if (hop == MaxRedirects)
                throw new HttpRequestException($"Too many redirects while downloading update (>{MaxRedirects}).");

            currentUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
        }

        throw new HttpRequestException($"Too many redirects while downloading update (>{MaxRedirects}).");
    }

    private static int ScoreInstallerAsset(string name)
    {
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return -1;
        if (name.StartsWith("RiftDM-Setup-", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith("-x64.exe", StringComparison.OrdinalIgnoreCase))
            return 100;
        if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
            name.Contains("x64", StringComparison.OrdinalIgnoreCase))
            return 80;
        if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
            return 60;
        return 20;
    }

    private static int ScoreChecksumsAsset(string name)
    {
        if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase)) return 90;
        if (name.Contains("SHA256", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            return 70;
        return -1;
    }

    private static string NormalizeRepoSlug(string? repoSlug)
    {
        string repo = (repoSlug ?? string.Empty).Trim().Trim('/');
        if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            repo = repo["https://github.com/".Length..].Trim('/');
        return repo;
    }

    private static void CleanupStaleInstallers(string dir)
    {
        try
        {
            foreach (string file in Directory.GetFiles(dir))
            {
                if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    DeleteQuietly(file);
                }
            }
        }
        catch { }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
