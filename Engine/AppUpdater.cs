using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    string StatusMessage,
    string? InstallerApiUrl = null,
    string? ChecksumsApiUrl = null);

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
/// with strict HTTPS GitHub-host redirect validation, retries with GitHub REST API asset fallback
/// on timeout/5xx, verifies integrity against SHA256SUMS.txt, and launches the verified installer.
/// </summary>
public static partial class AppUpdater
{
    private const int MaxRedirects = 8;
    private static readonly TimeSpan DefaultMetadataTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DefaultStreamReadTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// When true, blocks unsigned update installers even if SHA256SUMS.txt matches.
    /// Keep false while SignPath Foundation approval is pending; flip to true once signed releases ship.
    /// Regardless of this flag, a tampered, revoked, or untrusted Authenticode signature is ALWAYS rejected.
    /// </summary>
    public static bool RequireSignedUpdates { get; set; } = false;

    /// <summary>
    /// Optional uppercase SHA-1/SHA-256 signer certificate thumbprint for Authenticode publisher pinning.
    /// Populate with your SignPath Foundation certificate thumbprint when enabling RequireSignedUpdates.
    /// </summary>
    public static string? ExpectedSignerThumbprint { get; set; } = null;

    internal static TimeSpan? MetadataTimeoutOverrideForTests { get; set; }
    internal static TimeSpan? StreamReadTimeoutOverrideForTests { get; set; }

    public readonly record struct AuthenticodeCheckResult(bool IsSigned, bool IsValid, int WinTrustCode, string Message);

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
               host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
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

        using var handler = ProxyConfig.CreateDefaultHandler(4, TimeSpan.FromSeconds(15));
        handler.AllowAutoRedirect = false;
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(MetadataTimeoutOverrideForTests ?? TimeSpan.FromSeconds(20));

        HttpResponseMessage resp;
        try
        {
            resp = await SendTrustedGetAsync(
                http, new Uri(apiUrl), currentVersion, acceptHeader: "application/vnd.github+json",
                HttpCompletionOption.ResponseContentRead, allowLoopback: false, reqCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out connecting to GitHub Releases. Please check your connection and try again.");
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    false, currentVersion, currentVersion, $"https://github.com/{repo}/releases",
                    null, null, 0, null, null,
                    $"No published GitHub Releases found for {repo}. Installed version: v{currentVersion}.");
            }

            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
            return ParseReleaseJson(json, repo, currentVersion);
        }
    }

    public static UpdateCheckResult ParseReleaseJson(string json, string repoSlug, string currentVersion, bool? currentIsPreReleaseOverride = null)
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

        bool remoteIsPreRelease =
            (root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True) ||
            tag.Contains('-', StringComparison.Ordinal);

        string cleanRemote = tag.TrimStart('v', 'V');
        bool localIsPreRelease = currentIsPreReleaseOverride ?? AppVersionInfo.IsPreRelease;
        int cmp = AppVersionInfo.CompareVersions(cleanRemote, currentVersion);
        bool hasUpdate = !string.IsNullOrEmpty(cleanRemote) &&
                         (cmp > 0 || (cmp == 0 && localIsPreRelease && !remoteIsPreRelease));

        string? installerName = null;
        string? installerUrl = null;
        string? installerApiUrl = null;
        long installerSize = 0;
        int installerRank = -1;

        string? checksumsName = null;
        string? checksumsUrl = null;
        string? checksumsApiUrl = null;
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
                string apiAssetUrl = asset.TryGetProperty("url", out var aEl) && aEl.ValueKind == JsonValueKind.String
                    ? (aEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                long size = asset.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out long sv)
                    ? sv
                    : 0;

                if (string.IsNullOrEmpty(name) || !IsTrustedGitHubUrl(dlUrl))
                    continue;

                string? trustedApiUrl = IsTrustedGitHubUrl(apiAssetUrl) ? apiAssetUrl : null;

                int iRank = ScoreInstallerAsset(name);
                if (iRank > installerRank)
                {
                    installerRank = iRank;
                    installerName = name;
                    installerUrl = dlUrl;
                    installerApiUrl = trustedApiUrl;
                    installerSize = size;
                }

                int cRank = ScoreChecksumsAsset(name);
                if (cRank > checksumsRank)
                {
                    checksumsRank = cRank;
                    checksumsName = name;
                    checksumsUrl = dlUrl;
                    checksumsApiUrl = trustedApiUrl;
                }
            }
        }

        bool isStableUpgradeFromBeta = hasUpdate && cmp == 0 && localIsPreRelease && !remoteIsPreRelease;
        string channelLabel = string.IsNullOrEmpty(AppVersionInfo.BuildChannel) ? "pre-release" : AppVersionInfo.BuildChannel;
        string status = hasUpdate
            ? (isStableUpgradeFromBeta
                ? $"Stable release available: v{cleanRemote} (installed: v{currentVersion} {channelLabel})." +
                  (installerUrl != null && checksumsUrl != null ? " Ready for verified 1-click install." : string.Empty)
                : (installerUrl != null && checksumsUrl != null
                    ? $"Update available: v{cleanRemote} (installed: v{currentVersion}). Ready for verified 1-click install."
                    : $"Update available: v{cleanRemote} (installed: v{currentVersion})."))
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
            StatusMessage: status,
            InstallerApiUrl: installerApiUrl,
            ChecksumsApiUrl: checksumsApiUrl);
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

            if (Sha256HexRegex().IsMatch(line))
            {
                singleBareHash = line.ToLowerInvariant();
                continue;
            }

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

        if (!string.IsNullOrWhiteSpace(update.InstallerApiUrl) && !IsTrustedGitHubUrl(update.InstallerApiUrl, allowLoopbackForTests))
            throw new InvalidOperationException("Blocked untrusted update API URL.");
        if (!string.IsNullOrWhiteSpace(update.ChecksumsApiUrl) && !IsTrustedGitHubUrl(update.ChecksumsApiUrl, allowLoopbackForTests))
            throw new InvalidOperationException("Blocked untrusted checksums API URL.");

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

        // Step 1: Download & parse SHA256SUMS.txt with automatic retry + GitHub API asset fallback
        progress?.Report(new UpdateDownloadProgress(0, update.InstallerSizeBytes, 0, "Fetching SHA256SUMS.txt..."));
        string checksumsText;
        using (var sumResp = await FetchAssetWithFallbackAsync(
            http,
            primaryUrl: update.ChecksumsDownloadUrl,
            apiFallbackUrl: update.ChecksumsApiUrl,
            currentVersion: update.CurrentVersion,
            completionOption: HttpCompletionOption.ResponseContentRead,
            stageLabel: "SHA256SUMS.txt",
            allowLoopback: allowLoopbackForTests,
            progress: progress,
            totalBytesHint: update.InstallerSizeBytes,
            ct: ct).ConfigureAwait(false))
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(MetadataTimeoutOverrideForTests ?? DefaultMetadataTimeout);
            try
            {
                checksumsText = await sumResp.Content.ReadAsStringAsync(readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out reading SHA256SUMS.txt from GitHub. Please try again or use Open Release Page.");
            }
        }

        string? expectedHash = ParseExpectedSha256(checksumsText, update.InstallerAssetName);
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            throw new InvalidDataException(
                $"SHA256SUMS.txt does not contain a valid SHA-256 entry for {update.InstallerAssetName}.");
        }

        // Step 2: Stream the setup executable to disk with progress reporting & per-read stall timeout
        try
        {
            using var resp = await FetchAssetWithFallbackAsync(
                http,
                primaryUrl: update.InstallerDownloadUrl,
                apiFallbackUrl: update.InstallerApiUrl,
                currentVersion: update.CurrentVersion,
                completionOption: HttpCompletionOption.ResponseHeadersRead,
                stageLabel: safeFileName,
                allowLoopback: allowLoopbackForTests,
                progress: progress,
                totalBytesHint: update.InstallerSizeBytes,
                ct: ct).ConfigureAwait(false);

            long totalBytes = resp.Content.Headers.ContentLength ?? update.InstallerSizeBytes;
            long received = 0;

            progress?.Report(new UpdateDownloadProgress(0, totalBytes, 0, $"Downloading {safeFileName}..."));

            TimeSpan readTimeout = StreamReadTimeoutOverrideForTests ?? DefaultStreamReadTimeout;
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                byte[] buffer = new byte[128 * 1024];
                var sw = Stopwatch.StartNew();
                long lastReportMs = -250;

                while (true)
                {
                    int n;
                    using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        readCts.CancelAfter(readTimeout);
                        try
                        {
                            n = await netStream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"Download of {safeFileName} stalled for {readTimeout.TotalSeconds:F0}s. Please try again or use Open Release Page.");
                        }
                    }

                    if (n <= 0) break;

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

            // Step 3b: Verify Windows Authenticode signature (blocks tampered/revoked signatures always;
            // enforces presence when RequireSignedUpdates is enabled).
            var authCheck = VerifyInstallerAuthenticode(tempPath, RequireSignedUpdates);
            if (!authCheck.IsValid)
            {
                DeleteQuietly(tempPath);
                throw new InvalidDataException($"Installer signature verification failed: {authCheck.Message}");
            }

            // Step 4: Atomically promote verified .tmp -> final .exe (skip Zone.Identifier on internal verified updater so /VERYSILENT is not blocked)
            File.Move(tempPath, finalPath, overwrite: true);

            progress?.Report(new UpdateDownloadProgress(received, totalBytes, 100, "SHA-256 verified! Launching installer..."));
            return new UpdateInstallPackage(finalPath, expectedHash, actualHash);
        }
        catch
        {
            DeleteQuietly(tempPath);
            throw;
        }
    }

    private static async Task<HttpResponseMessage> FetchAssetWithFallbackAsync(
        HttpClient http,
        string primaryUrl,
        string? apiFallbackUrl,
        string currentVersion,
        HttpCompletionOption completionOption,
        string stageLabel,
        bool allowLoopback,
        IProgress<UpdateDownloadProgress>? progress,
        long totalBytesHint,
        CancellationToken ct)
    {
        var candidates = new List<(string Url, string? Accept, string Label)>
        {
            (primaryUrl, null, "GitHub Release CDN")
        };

        if (!string.IsNullOrWhiteSpace(apiFallbackUrl) &&
            !string.Equals(apiFallbackUrl, primaryUrl, StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add((apiFallbackUrl, "application/octet-stream", "GitHub API mirror"));
        }
        else
        {
            // One clean retry against the primary URL on transient timeout/5xx if no API URL is present
            candidates.Add((primaryUrl, null, "retry"));
        }

        TimeSpan perAttemptTimeout = MetadataTimeoutOverrideForTests ?? DefaultMetadataTimeout;
        Exception? lastError = null;

        for (int i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (url, accept, label) = candidates[i];

            if (i > 0)
            {
                progress?.Report(new UpdateDownloadProgress(0, totalBytesHint, 0, $"Retrying {stageLabel} via {label}..."));
            }

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(perAttemptTimeout);

            try
            {
                var resp = await SendTrustedGetAsync(
                    http, new Uri(url), currentVersion, acceptHeader: accept,
                    completionOption, allowLoopback, attemptCts.Token).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode)
                    return resp;

                int code = (int)resp.StatusCode;
                bool transient = resp.StatusCode is
                    HttpStatusCode.BadGateway or
                    HttpStatusCode.ServiceUnavailable or
                    HttpStatusCode.GatewayTimeout or
                    HttpStatusCode.TooManyRequests or
                    HttpStatusCode.RequestTimeout;
                resp.Dispose();

                lastError = new HttpRequestException($"GitHub returned HTTP {code} while fetching {stageLabel}.");
                if (!transient || i == candidates.Count - 1)
                    throw lastError;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                lastError = new TimeoutException($"Timed out fetching {stageLabel} from GitHub. Please try again or use Open Release Page.");
                RiftLogger.Warn("AppUpdater", $"Attempt {i + 1} timed out for {stageLabel} ({label}).");
                if (i == candidates.Count - 1)
                    throw lastError;
            }
            catch (HttpRequestException ex)
            {
                lastError = ex;
                RiftLogger.Warn("AppUpdater", $"Attempt {i + 1} HTTP error for {stageLabel} ({label}): {ex.Message}");
                if (i == candidates.Count - 1)
                    throw;
            }
        }

        throw lastError ?? new TimeoutException($"Failed to fetch {stageLabel} from GitHub.");
    }

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdProvRevocationCheckChainExcludeRoot = 0x00000080;
    private const uint WtdUiContextExecute = 0;
    private const int TrustENoSignature = unchecked((int)0x800B0100);
    private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [LibraryImport("wintrust.dll", SetLastError = true)]
    private static partial int WinVerifyTrust(
        IntPtr hwnd,
        ref Guid pgActionID,
        ref WinTrustData pWVTData);

    /// <summary>
    /// Verifies the Windows Authenticode signature of a downloaded installer via WinVerifyTrust.
    /// - Valid trusted signature -> (IsSigned: true, IsValid: true)
    /// - Unsigned file -> valid only when requireSigned is false
    /// - Tampered, expired, revoked, or untrusted signature -> ALWAYS invalid
    /// </summary>
    public static AuthenticodeCheckResult VerifyInstallerAuthenticode(string filePath, bool requireSigned = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new AuthenticodeCheckResult(false, false, -1, "Installer file does not exist.");

        if (!OperatingSystem.IsWindows())
        {
            return requireSigned
                ? new AuthenticodeCheckResult(false, false, -1, "Authenticode verification requires Windows.")
                : new AuthenticodeCheckResult(false, true, 0, "Authenticode check skipped on non-Windows platform.");
        }

        IntPtr filePathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;
        Guid actionId = WinTrustActionGenericVerifyV2;
        var trustData = new WinTrustData();
        bool stateOpened = false;

        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeWholeChain,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdProvRevocationCheckChainExcludeRoot,
                dwUIContext = WtdUiContextExecute
            };

            int result = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
            stateOpened = true;

            if (result == 0)
            {
                if (!string.IsNullOrWhiteSpace(ExpectedSignerThumbprint))
                {
                    string expectedThumb = ExpectedSignerThumbprint.Replace(" ", "").Replace(":", "").Trim();
                    try
                    {
#pragma warning disable SYSLIB0057
                        using var signerCert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
                        string sha1 = signerCert.GetCertHashString() ?? string.Empty;
                        string sha256 = signerCert.GetCertHashString(HashAlgorithmName.SHA256) ?? string.Empty;
                        bool matched = string.Equals(sha1, expectedThumb, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(sha256, expectedThumb, StringComparison.OrdinalIgnoreCase);
                        if (!matched)
                        {
                            return new AuthenticodeCheckResult(
                                true, false, -1,
                                "Installer is signed by an unexpected publisher certificate.");
                        }
                    }
                    catch (Exception ex)
                    {
                        return new AuthenticodeCheckResult(
                            true, false, -1,
                            $"Could not verify installer publisher certificate: {ex.Message}");
                    }
                }
                return new AuthenticodeCheckResult(true, true, 0, "Valid Authenticode signature.");
            }

            if (result == TrustENoSignature || result == TrustESubjectFormUnknown)
            {
                return requireSigned
                    ? new AuthenticodeCheckResult(false, false, result, "Installer is not Authenticode-signed.")
                    : new AuthenticodeCheckResult(false, true, result, "Installer is unsigned (allowed until signed releases are required).");
            }

            return new AuthenticodeCheckResult(
                true, false, result,
                $"Authenticode signature check failed (WinVerifyTrust 0x{unchecked((uint)result):X8}).");
        }
        finally
        {
            if (stateOpened)
            {
                try
                {
                    trustData.dwStateAction = WtdStateActionClose;
                    WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
                }
                catch { }
            }
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeHGlobal(fileInfoPtr);
            if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    public static bool IsInstalledEnvironment(string? appBaseDir = null)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            return File.Exists(Path.Combine(dir, "unins000.exe"));
        }
        catch
        {
            return false;
        }
    }

    public static bool CanInstallWithoutUac(string? appBaseDir = null)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            string probe = Path.Combine(dir, $".riftdm-write-probe-{Guid.NewGuid():N}.tmp");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyFileSha256(string filePath, string expectedSha256, out string actualSha256)
    {
        actualSha256 = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedSha256))
            return false;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        actualSha256 = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void VerifyInstallerBeforeLaunch(string installerPath, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
            throw new FileNotFoundException("Verified installer executable was not found.", installerPath);

        if (!installerPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to launch a non-executable update file.");

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            if (!VerifyFileSha256(installerPath, expectedSha256, out string actual))
            {
                DeleteQuietly(installerPath);
                throw new InvalidDataException($"Pre-launch SHA-256 re-verification failed (got {actual}). Cached installer deleted.");
            }
        }

        var authCheck = VerifyInstallerAuthenticode(installerPath, RequireSignedUpdates);
        if (!authCheck.IsValid)
        {
            DeleteQuietly(installerPath);
            throw new InvalidDataException($"Pre-launch Authenticode verification failed: {authCheck.Message}");
        }
    }

    public static bool TryLaunchInstallerSilent(string installerPath, out string? failureReason, string? expectedSha256 = null)
    {
        failureReason = null;
        try
        {
            VerifyInstallerBeforeLaunch(installerPath, expectedSha256);

            var proc = Process.Start(new ProcessStartInfo(installerPath)
            {
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? UpdatesDirectory
            });
            if (proc == null)
            {
                failureReason = "Windows did not start the silent installer.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("AppUpdater", "Silent installer launch failed; falling back to manual install notification.", ex);
            failureReason = ex.Message;
            return false;
        }
    }

    public static void LaunchInstaller(string installerPath, string? expectedSha256 = null)
    {
        VerifyInstallerBeforeLaunch(installerPath, expectedSha256);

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
        string? acceptHeader,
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
            if (!string.IsNullOrEmpty(acceptHeader) &&
                (currentUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
                 (allowLoopback && hop == 0)))
            {
                req.Headers.Accept.ParseAdd(acceptHeader);
            }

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
