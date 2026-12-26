using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace RiftDM.Engine;

public static class AppSettings
{
    private static readonly object SettingsSaveLock = new();
    private static volatile bool _loadFailedDueToIoLock;

    internal static bool IsSaveBlockedByLoadLock => _loadFailedDueToIoLock;
    internal static void ResetLoadGuardForTests() => _loadFailedDueToIoLock = false;

    private static string? ReadAllTextWithRetry(string path, out bool transientLockFailure)
    {
        transientLockFailure = false;
        int[] delaysMs = { 50, 120, 250 };
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= delaysMs.Length)
                {
                    transientLockFailure = true;
                    RiftLogger.Error("AppSettings", $"settings.json remained locked after {attempt + 1} attempts.", ex);
                    return null;
                }
                Thread.Sleep(delaysMs[attempt]);
            }
        }
    }

    private static void QuarantineCorruptFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            string dest = $"{path}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Move(path, dest, overwrite: true);
            RiftLogger.Warn("AppSettings", $"Quarantined corrupt settings file to {Path.GetFileName(dest)}.");
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("AppSettings", "Could not quarantine corrupt settings file.", ex);
        }
    }

    internal static string? CustomAppDataRootOverride { get; set; }

    public static string AppDataRoot =>
        !string.IsNullOrWhiteSpace(CustomAppDataRootOverride)
            ? CustomAppDataRootOverride!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RiftDM");

    public static string ToolsRoot => Path.Combine(AppDataRoot, "Tools");

    public static string SettingsFilePath => Path.Combine(AppDataRoot, "settings.json");

    public static string DefaultDownloadsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static readonly string[] CategoryFolderNames =
    {
        "Archives", "Audio", "Documents", "Other", "Software", "Videos"
    };

    public const string DefaultInterceptFileTypes =
        "ZIP RAR 7Z TAR GZ BZ2 XZ ISO IMG " +
        "EXE MSI MSIX APK DMG DEB RPM " +
        "MP4 MKV AVI MOV WMV WEBM FLV M4V " +
        "MP3 FLAC WAV AAC OGG M4A OPUS " +
        "PDF DOC DOCX XLS XLSX PPT PPTX EPUB " +
        "BIN PKG TORRENT";

    private static readonly char[] FileTypeDelimiters = { ' ', '\t', '\r', '\n', ',', ';', '|' };

    public static List<string> ParseInterceptExtensions(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string token in raw.Split(FileTypeDelimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            string clean = token.Trim().TrimStart('*', '.').ToLowerInvariant();
            if (clean.Length is < 1 or > 12)
                continue;

            bool valid = true;
            for (int i = 0; i < clean.Length; i++)
            {
                char ch = clean[i];
                if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
                {
                    valid = false;
                    break;
                }
            }

            if (valid && seen.Add(clean))
                result.Add(clean);
        }

        return result;
    }

    public static string FormatInterceptFileTypes(string? raw)
    {
        var list = ParseInterceptExtensions(raw);
        if (list.Count == 0)
            return string.Empty;

        for (int i = 0; i < list.Count; i++)
            list[i] = list[i].ToUpperInvariant();

        return string.Join(" ", list);
    }

    public static List<string> ParseExcludedSites(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string token in raw.Split(FileTypeDelimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            string entry = token.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(entry)) continue;

            if (entry.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                entry.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(entry, UriKind.Absolute, out var uri))
                    entry = uri.Host.ToLowerInvariant();
            }
            else
            {
                int slash = entry.IndexOf('/');
                if (slash >= 0) entry = entry[..slash];
            }

            if (entry.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                entry = entry[4..];

            entry = entry.Trim('.');
            if (entry.Length < 1 || entry.Length > 253 || entry.Contains(' '))
                continue;

            bool valid = true;
            for (int i = 0; i < entry.Length; i++)
            {
                char ch = entry[i];
                if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '.' or '-'))
                {
                    valid = false;
                    break;
                }
            }

            if (valid && seen.Add(entry))
                result.Add(entry);
        }

        return result;
    }

    public static string FormatExcludedSites(string? raw)
    {
        var list = ParseExcludedSites(raw);
        return list.Count == 0 ? string.Empty : string.Join(", ", list);
    }

    public static string GetCategoryFolderName(string? category) => (category ?? string.Empty).Trim() switch
    {
        "Video" or "Videos" => "Videos",
        "Compressed" or "Archives" => "Archives",
        "Programs" or "Software" => "Software",
        "Documents" => "Documents",
        "Music" or "Audio" => "Audio",
        _ => "Other"
    };

    public static bool PathsEqual(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
        try
        {
            string a = Path.GetFullPath(pathA.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string b = Path.GetFullPath(pathB.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(
                pathA.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                pathB.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string GetCategoryDirectory(string? baseDir, string? category)
    {
        string root = string.IsNullOrWhiteSpace(baseDir) ? DefaultDownloadsFolder : baseDir.Trim();
        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string sub = GetCategoryFolderName(category);

        // Avoid double-nesting if baseDir already ends with a RiftDM category folder
        string leaf = Path.GetFileName(trimmedRoot);
        if (string.Equals(leaf, sub, StringComparison.OrdinalIgnoreCase))
            return trimmedRoot;

        return Path.Combine(trimmedRoot, sub);
    }

    public static void EnsureCategoryFolders(string? baseDir)
    {
        string root = string.IsNullOrWhiteSpace(baseDir) ? DefaultDownloadsFolder : baseDir.Trim();
        try
        {
            Directory.CreateDirectory(root);
            foreach (string folder in CategoryFolderNames)
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("AppSettings", "Could not pre-create category folders.", ex);
        }
    }


    public static AppSettingsData Load()
    {
        try
        {
            string path = SettingsFilePath;
            if (File.Exists(path))
            {
                string? json = ReadAllTextWithRetry(path, out bool locked);
                if (locked || json == null)
                {
                    _loadFailedDueToIoLock = true;
                    return CreateDefaults();
                }

                AppSettingsData? data;
                try
                {
                    data = JsonSerializer.Deserialize(json, RiftJsonContext.Default.AppSettingsData);
                }
                catch (JsonException jex)
                {
                    RiftLogger.Error("AppSettings", "settings.json is corrupt; quarantining before using defaults.", jex);
                    QuarantineCorruptFile(path);
                    _loadFailedDueToIoLock = false;
                    return CreateDefaults();
                }

                if (data != null)
                {
                    _loadFailedDueToIoLock = false;
                    if (string.IsNullOrWhiteSpace(data.DefaultSaveDir))
                        data.DefaultSaveDir = DefaultDownloadsFolder;
                    data.DefaultConnections = Math.Clamp(data.DefaultConnections, 1, 32);
                    data.MaxConcurrentDownloads = Math.Clamp(data.MaxConcurrentDownloads, 1, 10);
                    if (data.SpeedLimitKBps < 10) data.SpeedLimitKBps = 500;
                    if (string.IsNullOrWhiteSpace(data.DefaultYtDlpQuality))
                        data.DefaultYtDlpQuality = "best";
                    if (!string.Equals(data.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase))
                        data.ThemeMode = "Dark";
                    else
                        data.ThemeMode = "Light";
                    string defaultBg = data.ThemeMode == "Light" ? "#F8FAFC" : "#0D1119";
                    string defaultBgEnd = data.ThemeMode == "Light" ? "#DBEAFE" : "#1E1B4B";
                    data.BackgroundStyle = NormalizeBackgroundStyle(data.BackgroundStyle);
                    data.BackgroundColor = NormalizeHexColor(data.BackgroundColor, defaultBg);
                    data.BackgroundGradientEndColor = NormalizeHexColor(data.BackgroundGradientEndColor, defaultBgEnd);
                    data.BackgroundGradientDirection = NormalizeGradientDirection(data.BackgroundGradientDirection);
                    data.AccentColor = NormalizeHexColor(data.AccentColor, "#0284C7");
                    data.TransparencyEffect = NormalizeTransparencyEffect(data.TransparencyEffect);
                    data.SidebarWidth = Math.Clamp(data.SidebarWidth <= 0 ? 188 : data.SidebarWidth, 140, 320);
                    data.CustomFolders ??= new List<CustomFolderItem>();
                    data.RecentSaveFolders ??= new List<string>();
                    if (!string.Equals(data.ProgressDialogStyle, "Radial", StringComparison.OrdinalIgnoreCase))
                        data.ProgressDialogStyle = "Standard";
                    else
                        data.ProgressDialogStyle = "Radial";

                    if (data.ProxyMode is not ("System" or "Direct" or "Manual"))
                        data.ProxyMode = "System";
                    if (data.ProxyProtocol is not ("HTTP" or "HTTPS" or "SOCKS5"))
                        data.ProxyProtocol = "HTTP";
                    data.ProxyPort = Math.Clamp(data.ProxyPort <= 0 ? 8080 : data.ProxyPort, 1, 65535);

                    data.UpdateMode = AutoUpdateScheduler.NormalizeMode(data.UpdateMode);
                    data.UpdateCheckFrequency = AutoUpdateScheduler.NormalizeFrequency(data.UpdateCheckFrequency);
                    data.UpdateCheckHour = Math.Clamp(data.UpdateCheckHour, 0, 23);
                    data.UpdateCheckMinute = Math.Clamp(data.UpdateCheckMinute, 0, 59);
                    data.UpdateActiveHoursStart = Math.Clamp(data.UpdateActiveHoursStart, 0, 23);
                    data.UpdateActiveHoursEnd = Math.Clamp(data.UpdateActiveHoursEnd, 0, 23);
                    data.DismissedUpdateVersion ??= string.Empty;
                    data.InterceptFileTypes = data.InterceptFileTypes == null
                        ? DefaultInterceptFileTypes
                        : FormatInterceptFileTypes(data.InterceptFileTypes);
                    data.MinInterceptSizeKB = Math.Clamp(data.MinInterceptSizeKB, 0, 1_048_576);
                    data.ExcludedSites = FormatExcludedSites(data.ExcludedSites);

                    if (data.ColNameWidth < 100) data.ColNameWidth = 290;
                    if (data.ColSizeWidth < 50) data.ColSizeWidth = 88;
                    if (data.ColProgressWidth < 60) data.ColProgressWidth = 124;
                    if (data.ColStatusWidth < 60) data.ColStatusWidth = 118;
                    if (data.ColSpeedWidth < 55) data.ColSpeedWidth = 92;
                    if (data.ColEtaWidth < 50) data.ColEtaWidth = 80;
                    if (data.ColQueueWidth < 55) data.ColQueueWidth = 110;
                    if (data.ColCategoryWidth < 55) data.ColCategoryWidth = 96;
                    if (data.ColSourceWidth < 50) data.ColSourceWidth = 78;
                    if (data.ColDateAddedWidth < 80) data.ColDateAddedWidth = 132;
                    if (data.ColSaveDirWidth < 80) data.ColSaveDirWidth = 190;
                    if (data.ColUrlWidth < 80) data.ColUrlWidth = 240;
                    return data;
                }
            }
            else
            {
                _loadFailedDueToIoLock = false;
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Error("AppSettings", "Failed to load settings.json; using defaults.", ex);
        }

        return CreateDefaults();
    }

    private static AppSettingsData CreateDefaults()
    {
        return new AppSettingsData
        {
            ShowDownloadProgressDialog = true,
            ShowDownloadCompleteDialog = true,
            DefaultSaveDir = DefaultDownloadsFolder,
            DefaultConnections = 8,
            AdaptiveConnections = true,
            MaxConcurrentDownloads = 3,
            DefaultYtDlpQuality = "best",
            DuplicateDownloadAction = DuplicateAction.Ask,
            SpeedLimitEnabled = false,
            SpeedLimitKBps = 500,
            CloseToTray = true,
            MinimizeToTray = true,
            UpdateMode = AutoUpdateScheduler.ModeCheckAndNotify,
            UpdateCheckFrequency = AutoUpdateScheduler.FreqWeekly,
            UpdateCheckHour = 10,
            UpdateCheckMinute = 0,
            UpdateActiveHoursStart = 8,
            UpdateActiveHoursEnd = 22,
            InterceptFileTypes = DefaultInterceptFileTypes,
            MinInterceptSizeKB = 0
        };
    }

    public static void AddRecentSaveFolder(AppSettingsData settings, string? folderPath)
    {
        if (settings == null || string.IsNullOrWhiteSpace(folderPath)) return;
        string cleaned;
        try { cleaned = Path.GetFullPath(folderPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { cleaned = folderPath.Trim(); }
        if (string.IsNullOrWhiteSpace(cleaned)) return;

        settings.RecentSaveFolders ??= new List<string>();
        settings.RecentSaveFolders.RemoveAll(p => PathsEqual(p, cleaned));
        settings.RecentSaveFolders.Insert(0, cleaned);
        if (settings.RecentSaveFolders.Count > 10)
            settings.RecentSaveFolders.RemoveRange(10, settings.RecentSaveFolders.Count - 10);
    }

    public static void Save(AppSettingsData data)
    {
        lock (SettingsSaveLock)
        {
            if (_loadFailedDueToIoLock && File.Exists(SettingsFilePath))
            {
                RiftLogger.Warn("AppSettings", "Skipping settings.json overwrite because the initial load failed due to a transient file lock.");
                return;
            }
            string tmp = SettingsFilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                Directory.CreateDirectory(AppDataRoot);
                string json = JsonSerializer.Serialize(data, RiftJsonContext.Default.AppSettingsData);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }
                MoveFileWithRetry(tmp, SettingsFilePath);
            }
            catch (Exception ex)
            {
                RiftLogger.Error("AppSettings", "Failed to save settings.json.", ex);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    internal static void MoveFileWithRetry(string sourceTmp, string destPath, int maxAttempts = 5)
    {
        int attempts = Math.Max(1, maxAttempts);
        int delayMs = 25;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourceTmp, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < attempts && (ex is IOException or UnauthorizedAccessException))
            {
                System.Threading.Thread.Sleep(delayMs);
                delayMs = Math.Min(250, delayMs * 2);
            }
        }
    }

    public static string NormalizeTransparencyEffect(string? effect)
    {
        return (effect ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "mica" => "Mica",
            "acrylic" => "Acrylic",
            "frosted" or "liquidglass" or "liquid glass" or "liquid" => "Frosted",
            _ => "Solid"
        };
    }

    public static string NormalizeBackgroundStyle(string? style)
    {
        return string.Equals(style?.Trim(), "Gradient", StringComparison.OrdinalIgnoreCase)
            ? "Gradient"
            : "Single";
    }

    public static string NormalizeGradientDirection(string? direction)
    {
        return (direction ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "vertical" => "Vertical",
            "horizontal" => "Horizontal",
            _ => "Diagonal"
        };
    }

    public static bool TryParseHexRgb(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6) return false;
        return byte.TryParse(s.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(s.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(s.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out b);
    }

    public static string NormalizeHexColor(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length == 7 && TryParseHexRgb(s, out _, out _, out _))
            return s.ToUpperInvariant();
        return fallback;
    }

    public static double ComputeRelativeLuminance(byte r, byte g, byte b) =>
        (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;

    public static bool IsMidToneLowContrastLuminance(double luminance) =>
        luminance > 0.24 && luminance < 0.66;
}
