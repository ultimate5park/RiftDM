using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RiftDM.Engine;

public enum DownloadStatus
{
    Queued = 0,
    Probing = 1,
    Downloading = 2,
    Pausing = 3,
    Paused = 4,
    Merging = 5,
    Completed = 6,
    Cancelled = 7,
    Failed = 8
}

public enum DuplicateAction
{
    Ask = 0,
    AddNumbered = 1,
    Overwrite = 2,
    ShowCompleteOrResume = 3
}

public sealed class BlockState
{
    public int Index { get; set; }
    public long Start { get; set; }
    public long Pos { get; set; }
    public long End { get; set; }
}

public sealed class DownloadHeaders
{
    public string? Referer { get; set; }
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }
    public Dictionary<string, string>? CustomHeaders { get; set; }

    public static bool IsSensitiveHeaderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.Trim();
        return string.Equals(n, "Cookie", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Authorization", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("api-key", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
               n.Contains("session", StringComparison.OrdinalIgnoreCase);
    }

    public void ScrubSensitiveHeaders()
    {
        Cookie = null;
        if (CustomHeaders == null || CustomHeaders.Count == 0)
            return;

        List<string>? toRemove = null;
        foreach (var kv in CustomHeaders)
        {
            if (IsSensitiveHeaderName(kv.Key))
            {
                toRemove ??= new List<string>();
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove != null)
        {
            foreach (string key in toRemove)
                CustomHeaders.Remove(key);
            if (CustomHeaders.Count == 0)
                CustomHeaders = null;
        }
    }

    public void ProtectSensitiveHeadersForPersistence()
    {
        if (!string.IsNullOrWhiteSpace(Cookie))
            Cookie = CookieProtector.Protect(Cookie);

        if (CustomHeaders == null || CustomHeaders.Count == 0)
            return;

        var updated = new Dictionary<string, string>(CustomHeaders.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in CustomHeaders)
        {
            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
            if (IsSensitiveHeaderName(kv.Key))
            {
                string? protectedVal = CookieProtector.Protect(kv.Value);
                if (!string.IsNullOrWhiteSpace(protectedVal))
                    updated[kv.Key] = protectedVal;
            }
            else
            {
                updated[kv.Key] = kv.Value;
            }
        }
        CustomHeaders = updated.Count > 0 ? updated : null;
    }

    public void UnprotectSensitiveHeaders()
    {
        Cookie = CookieProtector.Unprotect(Cookie);

        if (CustomHeaders == null || CustomHeaders.Count == 0)
            return;

        var restored = new Dictionary<string, string>(CustomHeaders.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in CustomHeaders)
        {
            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
            if (IsSensitiveHeaderName(kv.Key))
            {
                string? plainVal = CookieProtector.Unprotect(kv.Value);
                if (!string.IsNullOrWhiteSpace(plainVal))
                    restored[kv.Key] = plainVal;
            }
            else
            {
                restored[kv.Key] = kv.Value;
            }
        }
        CustomHeaders = restored.Count > 0 ? restored : null;
    }

    public DownloadHeaders Clone()
    {
        return new DownloadHeaders
        {
            Referer = Referer,
            Cookie = Cookie,
            UserAgent = UserAgent,
            CustomHeaders = CustomHeaders != null
                ? new Dictionary<string, string>(CustomHeaders, StringComparer.OrdinalIgnoreCase)
                : null
        };
    }
}

public sealed class DownloadQueue
{
    public const string MainQueueId = "main";

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "Main Queue";
    public int MaxConcurrent { get; set; } = 3;

    public bool ScheduleEnabled { get; set; } = false;
    public int StartHour { get; set; } = 2;
    public int StartMinute { get; set; } = 0;

    public bool StopEnabled { get; set; } = false;
    public int StopHour { get; set; } = 6;
    public int StopMinute { get; set; } = 0;

    public int DaysMask { get; set; } = 127;

    public string LastStartTriggerDate { get; set; } = string.Empty;
    public string LastStopTriggerDate { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsRunning { get; set; }

    public DownloadQueue Clone()
    {
        return new DownloadQueue
        {
            Id = Id,
            Name = Name,
            MaxConcurrent = MaxConcurrent,
            ScheduleEnabled = ScheduleEnabled,
            StartHour = StartHour,
            StartMinute = StartMinute,
            StopEnabled = StopEnabled,
            StopHour = StopHour,
            StopMinute = StopMinute,
            DaysMask = DaysMask,
            LastStartTriggerDate = LastStartTriggerDate,
            LastStopTriggerDate = LastStopTriggerDate,
            IsRunning = IsRunning
        };
    }
}

public sealed class DownloadRecord
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string PageUrl { get; set; } = string.Empty;
    public string SaveDir { get; set; } = string.Empty;
    public string CustomFileName { get; set; } = string.Empty;
    public string ResolvedFileName { get; set; } = string.Empty;
    public string FinalPath { get; set; } = string.Empty;
    public string PartFilePath { get; set; } = string.Empty;
    public long TotalBytes { get; set; } = -1;
    public long DownloadedBytes { get; set; }
    public bool RangesSupported { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public bool NeedsRefreshVerification { get; set; }
    public int Connections { get; set; } = 8;
    public bool AdaptiveConnections { get; set; } = true;
    public bool OverwriteExisting { get; set; } = false;

    // Optional per-download speed cap in KB/s (0 = follow global speed limit)
    public int SpeedLimitKBps { get; set; } = 0;

    // User notes / description
    public string Description { get; set; } = string.Empty;

    public string QueueId { get; set; } = DownloadQueue.MainQueueId;

    // Backend streaming video support
    public bool UseYtDlp { get; set; } = false;
    public string YtDlpQuality { get; set; } = "best";

    public string Category { get; set; } = "Other";
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public bool UserPaused { get; set; } = false;
    public string? Error { get; set; }
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public DownloadHeaders Headers { get; set; } = new();
    public List<BlockState> Blocks { get; set; } = new();

    public DownloadRecord CloneForPersistence()
    {
        var clonedHeaders = Headers?.Clone() ?? new DownloadHeaders();

        // Never persist cookies or sensitive auth headers for completed/cancelled transfers;
        // protect active/paused/queued credentials at rest via Windows DPAPI.
        if (Status is DownloadStatus.Completed or DownloadStatus.Cancelled)
        {
            clonedHeaders.ScrubSensitiveHeaders();
        }
        else
        {
            clonedHeaders.ProtectSensitiveHeadersForPersistence();
        }

        var clonedBlocks = new List<BlockState>(Blocks?.Count ?? 0);
        if (Blocks != null)
        {
            foreach (var b in Blocks)
            {
                clonedBlocks.Add(new BlockState
                {
                    Index = b.Index,
                    Start = b.Start,
                    Pos = b.Pos,
                    End = b.End
                });
            }
        }

        return new DownloadRecord
        {
            Id = Id,
            Url = Url,
            PageUrl = PageUrl,
            SaveDir = SaveDir,
            CustomFileName = CustomFileName,
            ResolvedFileName = ResolvedFileName,
            FinalPath = FinalPath,
            PartFilePath = PartFilePath,
            TotalBytes = TotalBytes,
            DownloadedBytes = DownloadedBytes,
            RangesSupported = RangesSupported,
            ETag = ETag,
            LastModified = LastModified,
            NeedsRefreshVerification = NeedsRefreshVerification,
            Connections = Connections,
            AdaptiveConnections = AdaptiveConnections,
            OverwriteExisting = OverwriteExisting,
            SpeedLimitKBps = SpeedLimitKBps,
            Description = Description,
            QueueId = QueueId,
            UseYtDlp = UseYtDlp,
            YtDlpQuality = YtDlpQuality,
            Category = Category,
            Status = Status,
            UserPaused = UserPaused,
            Error = Error,
            AddedUtc = AddedUtc,
            CompletedUtc = CompletedUtc,
            Headers = clonedHeaders,
            Blocks = clonedBlocks
        };
    }
}

public sealed class AppSettingsData
{
    public bool ShowDownloadProgressDialog { get; set; } = true;
    public bool ShowDownloadCompleteDialog { get; set; } = true;
    public string DefaultSaveDir { get; set; } = string.Empty;
    public int DefaultConnections { get; set; } = 8;
    public bool AdaptiveConnections { get; set; } = true;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public string DefaultYtDlpQuality { get; set; } = "best";

    // Duplicate download policy
    public DuplicateAction DuplicateDownloadAction { get; set; } = DuplicateAction.Ask;

    // Global speed limiter
    public bool SpeedLimitEnabled { get; set; } = false;
    public int SpeedLimitKBps { get; set; } = 500;

    // System tray & Windows startup behavior
    public bool StartWithWindows { get; set; } = false;
    public string ExtraExtensionId { get; set; } = string.Empty;
    public string? InterceptFileTypes { get; set; } = AppSettings.DefaultInterceptFileTypes;
    public int MinInterceptSizeKB { get; set; } = 0;
    public string ExcludedSites { get; set; } = string.Empty;

    // Appearance & theme (synced to browser extension)
    public string ThemeMode { get; set; } = "Dark";
    public string BackgroundStyle { get; set; } = "Single";
    public string BackgroundColor { get; set; } = "#0D1119";
    public string BackgroundGradientEndColor { get; set; } = "#1E1B4B";
    public string BackgroundGradientDirection { get; set; } = "Diagonal";
    public string AccentColor { get; set; } = "#0284C7";
    public string TransparencyEffect { get; set; } = "Solid";
    public bool SyncThemeToExtension { get; set; } = true;
    public bool ShowTopToolbar { get; set; } = true;
    public bool ShowFloatingSelectionBar { get; set; } = true;
    public string ProgressDialogStyle { get; set; } = "Standard";
    public double SidebarWidth { get; set; } = 188;
    public List<CustomFolderItem> CustomFolders { get; set; } = new();
    public List<string> RecentSaveFolders { get; set; } = new();
    public int? CaptureWindowX { get; set; }
    public int? CaptureWindowY { get; set; }
    public int? DownloadWindowX { get; set; }
    public int? DownloadWindowY { get; set; }

    // Network / Proxy configuration (System | Direct | Manual)
    public string ProxyMode { get; set; } = "System";
    public string ProxyProtocol { get; set; } = "HTTP";
    public string ProxyHost { get; set; } = string.Empty;
    public int ProxyPort { get; set; } = 8080;
    public bool ProxyBypassLocal { get; set; } = true;
    public bool ProxyUseAuth { get; set; } = false;
    public string ProxyUsername { get; set; } = string.Empty;
    public string? ProxyPasswordEncrypted { get; set; }

    // Optional GitHub repo slug (owner/repo) for Check for Updates & Auto-Update Preferences
    public string UpdateRepo { get; set; } = string.Empty;
    public string UpdateMode { get; set; } = "CheckAndNotify";
    public string UpdateCheckFrequency { get; set; } = "Weekly";
    public int UpdateCheckHour { get; set; } = 10;
    public int UpdateCheckMinute { get; set; } = 0;
    public int UpdateActiveHoursStart { get; set; } = 8;
    public int UpdateActiveHoursEnd { get; set; } = 22;
    public DateTime? LastUpdateCheckUtc { get; set; }
    public string DismissedUpdateVersion { get; set; } = string.Empty;
    public bool AutoUpdateYtDlp { get; set; } = true;
    public bool UseOptionalFfmpeg { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;

    // Clear Completed & Remove confirmation preferences
    public bool SkipClearCompletedConfirm { get; set; } = false;
    public bool ClearCompletedAlsoDeleteFiles { get; set; } = false;
    public bool SkipRemoveConfirm { get; set; } = false;
    public bool RemoveAlsoDeleteFiles { get; set; } = false;

    // Resizable column widths
    public double ColNameWidth { get; set; } = 250;
    public double ColSizeWidth { get; set; } = 98;
    public double ColProgressWidth { get; set; } = 114;
    public double ColStatusWidth { get; set; } = 104;
    public double ColSpeedWidth { get; set; } = 84;
    public double ColEtaWidth { get; set; } = 68;
    public double ColQueueWidth { get; set; } = 110;
    public double ColCategoryWidth { get; set; } = 96;
    public double ColSourceWidth { get; set; } = 78;
    public double ColDateAddedWidth { get; set; } = 132;
    public double ColSaveDirWidth { get; set; } = 190;
    public double ColUrlWidth { get; set; } = 240;

    // Column visibility preferences
    public bool ShowColSize { get; set; } = true;
    public bool ShowColProgress { get; set; } = true;
    public bool ShowColStatus { get; set; } = true;
    public bool ShowColSpeed { get; set; } = true;
    public bool ShowColEta { get; set; } = true;
    public bool ShowColQueue { get; set; } = false;
    public bool ShowColCategory { get; set; } = false;
    public bool ShowColSource { get; set; } = false;
    public bool ShowColDateAdded { get; set; } = false;
    public bool ShowColSaveDir { get; set; } = false;
    public bool ShowColUrl { get; set; } = false;
}

public sealed class IpcRequest
{
    public string Action { get; set; } = "focus";
    public string? Url { get; set; }
    public string? PageUrl { get; set; }
    public string? Referer { get; set; }
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }
    public string? FileName { get; set; }
    public string? SaveDir { get; set; }
    public string? Quality { get; set; }
    public long ExpectedSizeBytes { get; set; }
    public bool? UseYtDlp { get; set; }
    public bool AutoStart { get; set; }
    public string? HandoffId { get; set; }
    public List<string>? Urls { get; set; }
    public Dictionary<string, string>? CustomHeaders { get; set; }
}

public sealed class NativeHostMessage
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = "ping";

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("pageUrl")]
    public string? PageUrl { get; set; }

    [JsonPropertyName("referer")]
    public string? Referer { get; set; }

    [JsonPropertyName("cookie")]
    public string? Cookie { get; set; }

    [JsonPropertyName("userAgent")]
    public string? UserAgent { get; set; }

    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    [JsonPropertyName("saveDir")]
    public string? SaveDir { get; set; }

    [JsonPropertyName("quality")]
    public string? Quality { get; set; }

    [JsonPropertyName("sizeBytes")]
    public long ExpectedSizeBytes { get; set; }

    [JsonPropertyName("useYtDlp")]
    public bool? UseYtDlp { get; set; }

    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; }

    [JsonPropertyName("handoffId")]
    public string? HandoffId { get; set; }

    [JsonPropertyName("urls")]
    public List<string>? Urls { get; set; }

    [JsonPropertyName("customHeaders")]
    public Dictionary<string, string>? CustomHeaders { get; set; }
}

public sealed class ProbedVideoFormat
{
    [JsonPropertyName("quality")]
    public string Quality { get; set; } = "best";

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("badge")]
    public string Badge { get; set; } = "MP4";

    [JsonPropertyName("format")]
    public string Format { get; set; } = "MP4";

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("sizeText")]
    public string SizeText { get; set; } = string.Empty;
}

public static class AppVersionInfo
{
    public const string Current = "1.0.141.0";
    private static string _buildChannel = string.Empty;

    public static string BuildChannel => _buildChannel;
    public static bool IsPreRelease => !string.IsNullOrEmpty(_buildChannel);
    public static string DisplayVersion => FormatDisplayVersion(GetRuntimeVersion(), _buildChannel);
    public static string DisplayVersionWithV => $"v{DisplayVersion}";

    public static void SetBuildChannel(string? channel)
    {
        _buildChannel = NormalizeChannel(channel);
    }

    public static string NormalizeChannel(string? channel)
    {
        if (string.IsNullOrWhiteSpace(channel)) return string.Empty;
        string c = channel.Trim();
        if (c.Equals("beta", StringComparison.OrdinalIgnoreCase)) return "Beta";
        if (c.Equals("alpha", StringComparison.OrdinalIgnoreCase)) return "Alpha";
        if (c.Equals("rc", StringComparison.OrdinalIgnoreCase)) return "RC";
        return c;
    }

    public static string FormatDisplayVersion(string version, string? channel = null)
    {
        string v = string.IsNullOrWhiteSpace(version) ? Current : version.Trim();
        string ch = NormalizeChannel(channel ?? _buildChannel);
        return string.IsNullOrEmpty(ch) ? v : $"{v} {ch}";
    }

    public static string GetRuntimeVersion()
    {
        var asmName = typeof(AppVersionInfo).Assembly.GetName();
        if (string.Equals(asmName.Name, "RiftDM", StringComparison.OrdinalIgnoreCase) &&
            asmName.Version is Version v &&
            (v.Major > 0 || v.Minor > 0 || v.Build > 0))
        {
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}.{Math.Max(0, v.Revision)}";
        }
        return Current;
    }

    public static int CompareVersions(string? a, string? b)
    {
        int[] pa = ParseNumericSegments(a);
        int[] pb = ParseNumericSegments(b);
        int len = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            int va = i < pa.Length ? pa[i] : 0;
            int vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va > vb ? 1 : -1;
        }
        return 0;
    }

    private static int[] ParseNumericSegments(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<int>();
        string clean = raw.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V'))
            clean = clean[1..];
        int suffixIdx = clean.IndexOfAny(new[] { '-', '+' });
        if (suffixIdx >= 0) clean = clean[..suffixIdx];

        string[] parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int[] nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            int.TryParse(parts[i], out nums[i]);
        }
        return nums;
    }
}

public sealed class NativeHostResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = AppVersionInfo.GetRuntimeVersion();

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = AppVersionInfo.BuildChannel;

    [JsonPropertyName("appRunning")]
    public bool AppRunning { get; set; }

    [JsonPropertyName("delivered")]
    public bool Delivered { get; set; }

    [JsonPropertyName("videoTitle")]
    public string? VideoTitle { get; set; }

    [JsonPropertyName("formats")]
    public List<ProbedVideoFormat>? Formats { get; set; }

    [JsonPropertyName("theme")]
    public ThemePaletteDto? Theme { get; set; }

    [JsonPropertyName("syncTheme")]
    public bool SyncTheme { get; set; } = true;

    [JsonPropertyName("interceptExtensions")]
    public List<string>? InterceptExtensions { get; set; }

    [JsonPropertyName("minSizeBytes")]
    public long? MinSizeBytes { get; set; }

    [JsonPropertyName("excludedSites")]
    public List<string>? ExcludedSites { get; set; }

    [JsonPropertyName("handoffId")]
    public string? HandoffId { get; set; }

    [JsonPropertyName("handoffStatus")]
    public string? HandoffStatus { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class ThemePaletteDto
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "Dark";

    [JsonPropertyName("effect")]
    public string Effect { get; set; } = "Solid";

    [JsonPropertyName("backgroundStyle")]
    public string BackgroundStyle { get; set; } = "Single";

    [JsonPropertyName("windowBg")]
    public string WindowBg { get; set; } = "#0D1119";

    [JsonPropertyName("windowBgEnd")]
    public string WindowBgEnd { get; set; } = "#1E1B4B";

    [JsonPropertyName("gradientDirection")]
    public string GradientDirection { get; set; } = "Diagonal";

    [JsonPropertyName("titleBarBg")]
    public string TitleBarBg { get; set; } = "#090D14";

    [JsonPropertyName("surfaceBg")]
    public string SurfaceBg { get; set; } = "#121826";

    [JsonPropertyName("border")]
    public string Border { get; set; } = "#1E293B";

    [JsonPropertyName("rowBorder")]
    public string RowBorder { get; set; } = "#151C2A";

    [JsonPropertyName("buttonBg")]
    public string ButtonBg { get; set; } = "#1A2232";

    [JsonPropertyName("buttonHover")]
    public string ButtonHover { get; set; } = "#232E42";

    [JsonPropertyName("accent")]
    public string Accent { get; set; } = "#0284C7";

    [JsonPropertyName("accentHover")]
    public string AccentHover { get; set; } = "#0369A1";

    [JsonPropertyName("accentSoft")]
    public string AccentSoft { get; set; } = "#1B3252";

    [JsonPropertyName("accentText")]
    public string AccentText { get; set; } = "#38BDF8";

    [JsonPropertyName("accentFg")]
    public string AccentFg { get; set; } = "#FFFFFF";

    [JsonPropertyName("textPrimary")]
    public string TextPrimary { get; set; } = "#F1F5F9";

    [JsonPropertyName("textSecondary")]
    public string TextSecondary { get; set; } = "#CBD5E1";

    [JsonPropertyName("textMuted")]
    public string TextMuted { get; set; } = "#94A3B8";
}

public sealed class NativeHostManifest
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "com.riftdm.host";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "RiftDM Native Messaging Host";

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "stdio";

    [JsonPropertyName("allowed_origins")]
    public List<string> AllowedOrigins { get; set; } = new();
}

public sealed class CachedStreamFormat
{
    public string Quality { get; set; } = "best";
    public string Label { get; set; } = string.Empty;
    public string Format { get; set; } = "MP4";
    public bool IsDualTrack { get; set; }
    public string? VideoFormatId { get; set; }
    public string? VideoUrl { get; set; }
    public long VideoBytes { get; set; }
    public string? VideoExt { get; set; }
    public string? AudioFormatId { get; set; }
    public string? AudioUrl { get; set; }
    public long AudioBytes { get; set; }
    public string? AudioExt { get; set; }
    public string? DirectHlsUrl { get; set; }
    public long TotalBytes { get; set; }
    public bool IsSizeExact { get; set; }
    public Dictionary<string, string>? HttpHeaders { get; set; }
}

public sealed class CachedVideoProbe
{
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime ProbedUtc { get; set; } = DateTime.UtcNow;
    public List<CachedStreamFormat> Formats { get; set; } = new();
}

public sealed class LegacyQueuedDownload
{
    public string Url { get; set; } = string.Empty;
    public string SaveDir { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class CustomFolderItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

public sealed class HlsCacheSegmentEntry
{
    public int Index { get; set; }
    public int Sequence { get; set; }
    public string Uri { get; set; } = string.Empty;
    public string? KeyUrl { get; set; }
    public string? IvHex { get; set; }
    public long SizeBytes { get; set; }
}

public sealed class HlsCacheManifest
{
    public string PlaylistIdentity { get; set; } = string.Empty;
    public string? InitUri { get; set; }
    public long InitSizeBytes { get; set; }
    public List<HlsCacheSegmentEntry> Segments { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CustomFolderItem))]
[JsonSerializable(typeof(List<CustomFolderItem>))]
[JsonSerializable(typeof(HlsCacheSegmentEntry))]
[JsonSerializable(typeof(HlsCacheManifest))]
[JsonSerializable(typeof(List<BlockState>))]
[JsonSerializable(typeof(List<DownloadRecord>))]
[JsonSerializable(typeof(List<DownloadQueue>))]
[JsonSerializable(typeof(AppSettingsData))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(NativeHostMessage))]
[JsonSerializable(typeof(ProbedVideoFormat))]
[JsonSerializable(typeof(List<ProbedVideoFormat>))]
[JsonSerializable(typeof(ThemePaletteDto))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(NativeHostResponse))]
[JsonSerializable(typeof(NativeHostManifest))]
[JsonSerializable(typeof(CachedStreamFormat))]
[JsonSerializable(typeof(CachedVideoProbe))]
[JsonSerializable(typeof(List<LegacyQueuedDownload>))]
internal partial class RiftJsonContext : JsonSerializerContext
{
}
