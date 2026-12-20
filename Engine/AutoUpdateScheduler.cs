using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

public enum AutoUpdateBannerKind
{
    None,
    AvailableToDownload,
    ReadyToInstall,
    SilentInstallFallback
}

public sealed record AutoUpdateNotification(
    AutoUpdateBannerKind Kind,
    UpdateCheckResult? UpdateInfo,
    string? VerifiedInstallerPath,
    string? VerifiedSha256,
    string Message);

/// <summary>
/// Lightweight background update scheduler supporting 4 user-selectable modes:
///   1. Manual           - Never checks in background.
///   2. CheckAndNotify   - Checks on schedule (Daily/Weekly/Monthly) and notifies user.
///   3. DownloadAndNotify- Downloads &amp; SHA-256 verifies while idle of transfers, notifies to install.
///   4. AutoInstallIdle  - Downloads &amp; verifies, then installs silently when outside Active Hours
///                         (or PC idle >= 15 min) with zero active downloads; automatically falls back
///                         to DownloadAndNotify if Portable, UAC-blocked, or silent launch fails.
/// </summary>
public sealed partial class AutoUpdateScheduler
{
    public const string ModeManual = "Manual";
    public const string ModeCheckAndNotify = "CheckAndNotify";
    public const string ModeDownloadAndNotify = "DownloadAndNotify";
    public const string ModeAutoInstallIdle = "AutoInstallIdle";

    public const string FreqDaily = "Daily";
    public const string FreqWeekly = "Weekly";
    public const string FreqMonthly = "Monthly";

    public static readonly TimeSpan IdleInstallThreshold = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);

    public static AutoUpdateScheduler Instance { get; } = new();

    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _stateLock = new();
    private Timer? _timer;
    private CancellationTokenSource? _cts;
    private string _repoSlug = string.Empty;
    private UpdateCheckResult? _cachedUpdate;
    private UpdateInstallPackage? _cachedPackage;
    private bool _silentInstallAttemptedForVersion;
    private AutoUpdateNotification _currentNotification = new(AutoUpdateBannerKind.None, null, null, null, string.Empty);

    public event Action<AutoUpdateNotification>? NotificationChanged;

    public AutoUpdateNotification CurrentNotification
    {
        get { lock (_stateLock) return _currentNotification; }
    }

    private AutoUpdateScheduler() { }

    public static string NormalizeMode(string? mode)
    {
        return (mode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "manual" => ModeManual,
            "downloadandnotify" => ModeDownloadAndNotify,
            "autoinstallidle" => ModeAutoInstallIdle,
            _ => ModeCheckAndNotify
        };
    }

    public static string NormalizeFrequency(string? freq)
    {
        return (freq ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "daily" => FreqDaily,
            "monthly" => FreqMonthly,
            _ => FreqWeekly
        };
    }

    public static bool IsCheckDue(AppSettingsData settings, DateTime nowLocal, DateTime nowUtc)
    {
        string mode = NormalizeMode(settings.UpdateMode);
        if (mode == ModeManual)
            return false;

        string freq = NormalizeFrequency(settings.UpdateCheckFrequency);
        DateTime? lastUtc = settings.LastUpdateCheckUtc;

        if (freq == FreqDaily)
        {
            int hour = Math.Clamp(settings.UpdateCheckHour, 0, 23);
            int minute = Math.Clamp(settings.UpdateCheckMinute, 0, 59);
            var todaySlotLocal = new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, hour, minute, 0, nowLocal.Kind);
            if (nowLocal < todaySlotLocal)
            {
                // Before today's target time: only due if we never checked or missed yesterday's slot by > 24h
                if (!lastUtc.HasValue) return true;
                var yesterdaySlotLocal = todaySlotLocal.AddDays(-1);
                var lastLocal = DateTime.SpecifyKind(lastUtc.Value, DateTimeKind.Utc).ToLocalTime();
                return lastLocal < yesterdaySlotLocal;
            }

            if (!lastUtc.HasValue) return true;
            var lastLocalToday = DateTime.SpecifyKind(lastUtc.Value, DateTimeKind.Utc).ToLocalTime();
            return lastLocalToday < todaySlotLocal;
        }

        if (!lastUtc.HasValue)
            return true;

        TimeSpan interval = freq == FreqMonthly ? TimeSpan.FromDays(30) : TimeSpan.FromDays(7);
        return (nowUtc - lastUtc.Value) >= interval;
    }

    public static bool IsWithinActiveHours(int currentHour, int startHour, int endHour)
    {
        int cur = ((currentHour % 24) + 24) % 24;
        int start = Math.Clamp(startHour, 0, 23);
        int end = Math.Clamp(endHour, 0, 23);

        if (start == end) return false;
        if (start < end)
            return cur >= start && cur < end;

        // Overnight active hours (e.g. 22:00 to 06:00)
        return cur >= start || cur < end;
    }

    public static bool CanAttemptSilentIdleInstall(
        AppSettingsData settings,
        bool hasActiveTransfers,
        bool isInstalledCopy,
        bool isWritableWithoutUac,
        DateTime nowLocal,
        TimeSpan systemIdle)
    {
        if (NormalizeMode(settings.UpdateMode) != ModeAutoInstallIdle)
            return false;
        if (hasActiveTransfers)
            return false;
        if (!isInstalledCopy || !isWritableWithoutUac)
            return false;

        bool insideActiveHours = IsWithinActiveHours(nowLocal.Hour, settings.UpdateActiveHoursStart, settings.UpdateActiveHoursEnd);
        return !insideActiveHours || systemIdle >= IdleInstallThreshold;
    }

    public static TimeSpan GetSystemIdleTime()
    {
        if (!OperatingSystem.IsWindows())
            return TimeSpan.Zero;

        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (GetLastInputInfo(ref info))
            {
                uint nowTick = unchecked((uint)Environment.TickCount);
                uint idleMs = unchecked(nowTick - info.dwTime);
                return TimeSpan.FromMilliseconds(idleMs);
            }
        }
        catch { }
        return TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [LibraryImport("user32.dll", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public void Start(string defaultRepoSlug)
    {
        lock (_stateLock)
        {
            _repoSlug = (defaultRepoSlug ?? string.Empty).Trim().Trim('/');
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            _timer?.Dispose();
            _timer = new Timer(_ => _ = RunTickSafeAsync(), null, InitialDelay, PollInterval);
        }
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            _timer?.Dispose();
            _timer = null;
            try { _cts?.Cancel(); } catch { }
            _cts?.Dispose();
            _cts = null;
        }
    }

    public void NotifySettingsChanged()
    {
        var settings = DownloadManager.Instance.Settings;
        if (NormalizeMode(settings.UpdateMode) == ModeManual)
        {
            PublishNotification(new AutoUpdateNotification(AutoUpdateBannerKind.None, null, null, null, string.Empty));
            return;
        }

        // Kick a lightweight evaluation pass soon without blocking Settings Save
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200).ConfigureAwait(false);
                await RunTickSafeAsync().ConfigureAwait(false);
            }
            catch { }
        });
    }

    public void RecordManualCheckResult(UpdateCheckResult result)
    {
        var settings = DownloadManager.Instance.Settings;
        settings.LastUpdateCheckUtc = DateTime.UtcNow;
        AppSettings.Save(settings);

        if (!result.UpdateAvailable)
        {
            lock (_stateLock)
            {
                _cachedUpdate = null;
                _cachedPackage = null;
                _silentInstallAttemptedForVersion = false;
            }
            PublishNotification(new AutoUpdateNotification(AutoUpdateBannerKind.None, null, null, null, string.Empty));
            return;
        }

        lock (_stateLock)
        {
            if (_cachedUpdate == null || !string.Equals(_cachedUpdate.LatestVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                _cachedUpdate = result;
                _cachedPackage = null;
                _silentInstallAttemptedForVersion = false;
            }
        }
    }

    public void RecordVerifiedPackageReady(UpdateCheckResult update, UpdateInstallPackage pkg)
    {
        lock (_stateLock)
        {
            _cachedUpdate = update;
            _cachedPackage = pkg;
        }
    }

    public bool TryGetReadyPackageForVersion(string version, out UpdateInstallPackage? pkg)
    {
        lock (_stateLock)
        {
            if (_cachedUpdate != null &&
                _cachedPackage != null &&
                string.Equals(_cachedUpdate.LatestVersion, version, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(_cachedPackage.InstallerPath))
            {
                pkg = _cachedPackage;
                return true;
            }
        }
        pkg = null;
        return false;
    }

    public void DismissCurrentNotification()
    {
        string? ver;
        lock (_stateLock)
        {
            ver = _currentNotification.UpdateInfo?.LatestVersion;
        }
        if (!string.IsNullOrWhiteSpace(ver))
        {
            var settings = DownloadManager.Instance.Settings;
            settings.DismissedUpdateVersion = ver;
            AppSettings.Save(settings);
        }
        PublishNotification(new AutoUpdateNotification(AutoUpdateBannerKind.None, null, null, null, string.Empty));
    }

    private string ResolveRepoSlug(AppSettingsData settings)
    {
        if (!string.IsNullOrWhiteSpace(_repoSlug)) return _repoSlug;
        return (settings.UpdateRepo ?? string.Empty).Trim().Trim('/');
    }

    private async Task RunTickSafeAsync()
    {
        CancellationToken ct;
        lock (_stateLock)
        {
            if (_cts == null || _cts.IsCancellationRequested) return;
            ct = _cts.Token;
        }

        if (!await _runGate.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            var settings = DownloadManager.Instance.Settings;
            string mode = NormalizeMode(settings.UpdateMode);
            if (mode == ModeManual)
                return;

            string repo = ResolveRepoSlug(settings);
            if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
                return;

            UpdateCheckResult? update;
            lock (_stateLock) { update = _cachedUpdate; }

            DateTime nowLocal = DateTime.Now;
            DateTime nowUtc = DateTime.UtcNow;

            if (IsCheckDue(settings, nowLocal, nowUtc))
            {
                try
                {
                    var checkedResult = await AppUpdater.CheckForUpdatesAsync(repo, AppVersionInfo.Current, ct).ConfigureAwait(false);
                    settings.LastUpdateCheckUtc = DateTime.UtcNow;
                    AppSettings.Save(settings);

                    if (checkedResult.UpdateAvailable)
                    {
                        bool isNewVer = update == null || !string.Equals(update.LatestVersion, checkedResult.LatestVersion, StringComparison.OrdinalIgnoreCase);
                        lock (_stateLock)
                        {
                            _cachedUpdate = checkedResult;
                            if (isNewVer)
                            {
                                _cachedPackage = null;
                                _silentInstallAttemptedForVersion = false;
                            }
                        }
                        update = checkedResult;
                    }
                    else
                    {
                        lock (_stateLock)
                        {
                            _cachedUpdate = null;
                            _cachedPackage = null;
                            _silentInstallAttemptedForVersion = false;
                        }
                        PublishNotification(new AutoUpdateNotification(AutoUpdateBannerKind.None, null, null, null, string.Empty));
                        return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    RiftLogger.Info("AutoUpdate", $"Scheduled update check skipped: {ex.Message}");
                    return;
                }
            }

            if (update == null || !update.UpdateAvailable)
                return;

            // Respect user dismissal for this specific version (unless AutoInstallIdle hasn't installed yet)
            bool dismissed = string.Equals(settings.DismissedUpdateVersion, update.LatestVersion, StringComparison.OrdinalIgnoreCase);

            // Mode 1: Auto-check & notify only
            if (mode == ModeCheckAndNotify)
            {
                if (!dismissed)
                {
                    PublishNotification(new AutoUpdateNotification(
                        AutoUpdateBannerKind.AvailableToDownload,
                        update,
                        null,
                        null,
                        $"RiftDM v{update.LatestVersion} is available."));
                }
                return;
            }

            // Mode 2 & Mode 3 require downloading & verifying the official installer (only while no user downloads are active)
            bool canAutoDownload = !string.IsNullOrWhiteSpace(update.InstallerDownloadUrl) &&
                                   !string.IsNullOrWhiteSpace(update.ChecksumsDownloadUrl);
            if (!canAutoDownload)
            {
                if (!dismissed)
                {
                    PublishNotification(new AutoUpdateNotification(
                        AutoUpdateBannerKind.AvailableToDownload,
                        update,
                        null,
                        null,
                        $"RiftDM v{update.LatestVersion} is available on GitHub Releases."));
                }
                return;
            }

            UpdateInstallPackage? pkg;
            lock (_stateLock) { pkg = _cachedPackage; }
            if (pkg != null && !File.Exists(pkg.InstallerPath))
            {
                pkg = null;
                lock (_stateLock) { _cachedPackage = null; }
            }

            if (pkg == null)
            {
                if (DownloadManager.Instance.HasActiveTransfers())
                    return;

                try
                {
                    pkg = await AppUpdater.DownloadAndVerifyInstallerAsync(update, progress: null, ct: ct).ConfigureAwait(false);
                    lock (_stateLock) { _cachedPackage = pkg; }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    RiftLogger.Warn("AutoUpdate", $"Background update download failed for v{update.LatestVersion}.", ex);
                    if (!dismissed)
                    {
                        PublishNotification(new AutoUpdateNotification(
                            AutoUpdateBannerKind.AvailableToDownload,
                            update,
                            null,
                            null,
                            $"RiftDM v{update.LatestVersion} is available (open Updates to download)."));
                    }
                    return;
                }
            }

            // Mode 2: Auto-download & notify user to install manually
            if (mode == ModeDownloadAndNotify)
            {
                if (!dismissed)
                {
                    PublishNotification(new AutoUpdateNotification(
                        AutoUpdateBannerKind.ReadyToInstall,
                        update,
                        pkg.InstallerPath,
                        pkg.ActualSha256,
                        $"RiftDM v{update.LatestVersion} is downloaded, SHA-256 verified, and ready to install."));
                }
                return;
            }

            // Mode 3: Auto-download & silent install when idle — with automatic fallback to manual install prompt
            if (mode == ModeAutoInstallIdle)
            {
                bool isInstalled = AppUpdater.IsInstalledEnvironment();
                bool canWriteNoUac = isInstalled && AppUpdater.CanInstallWithoutUac();

                if (!isInstalled || !canWriteNoUac)
                {
                    if (!dismissed)
                    {
                        string reason = !isInstalled ? "portable build" : "administrator permission required";
                        PublishNotification(new AutoUpdateNotification(
                            AutoUpdateBannerKind.SilentInstallFallback,
                            update,
                            pkg.InstallerPath,
                            pkg.ActualSha256,
                            $"RiftDM v{update.LatestVersion} is verified and ready (auto-install skipped: {reason})."));
                    }
                    return;
                }

                bool alreadyTried;
                lock (_stateLock) { alreadyTried = _silentInstallAttemptedForVersion; }
                if (alreadyTried)
                    return;

                bool hasActive = DownloadManager.Instance.HasActiveTransfers();
                TimeSpan idle = GetSystemIdleTime();
                if (CanAttemptSilentIdleInstall(settings, hasActive, isInstalled, canWriteNoUac, DateTime.Now, idle))
                {
                    lock (_stateLock) { _silentInstallAttemptedForVersion = true; }
                    if (AppUpdater.TryLaunchInstallerSilent(pkg.InstallerPath, out string? failReason, pkg.ActualSha256))
                    {
                        RiftLogger.Info("AutoUpdate", $"Launched silent idle installer for RiftDM v{update.LatestVersion}.");
                        return;
                    }

                    // UAC / SmartScreen blocked or failed -> fall back cleanly to verified manual install prompt
                    RiftLogger.Warn("AutoUpdate", $"Silent install fallback for v{update.LatestVersion}: {failReason}");
                    PublishNotification(new AutoUpdateNotification(
                        AutoUpdateBannerKind.SilentInstallFallback,
                        update,
                        pkg.InstallerPath,
                        pkg.ActualSha256,
                        $"RiftDM v{update.LatestVersion} is downloaded & verified — click Install Now to finish manually."));
                }
                else if (!dismissed)
                {
                    PublishNotification(new AutoUpdateNotification(
                        AutoUpdateBannerKind.ReadyToInstall,
                        update,
                        pkg.InstallerPath,
                        pkg.ActualSha256,
                        $"RiftDM v{update.LatestVersion} is ready (installs automatically when idle, or install now)."));
                }
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    private void PublishNotification(AutoUpdateNotification notification)
    {
        lock (_stateLock)
        {
            if (_currentNotification.Kind == notification.Kind &&
                string.Equals(_currentNotification.Message, notification.Message, StringComparison.Ordinal) &&
                string.Equals(_currentNotification.VerifiedInstallerPath, notification.VerifiedInstallerPath, StringComparison.Ordinal))
            {
                return;
            }
            _currentNotification = notification;
        }
        NotificationChanged?.Invoke(notification);
    }
}
