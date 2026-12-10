using System;
using System.IO;
using System.Text.Json;

namespace FluxDM.Engine;

public static class AppSettings
{
    public static string AppDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDM");

    public static string ToolsRoot => Path.Combine(AppDataRoot, "Tools");

    public static string SettingsFilePath => Path.Combine(AppDataRoot, "settings.json");

    public static string DefaultDownloadsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static AppSettingsData Load()
    {
        try
        {
            string path = SettingsFilePath;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var data = JsonSerializer.Deserialize(json, FluxJsonContext.Default.AppSettingsData);
                if (data != null)
                {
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
                    if (string.IsNullOrWhiteSpace(data.BackgroundColor))
                        data.BackgroundColor = data.ThemeMode == "Light" ? "#F8FAFC" : "#0D1119";
                    if (string.IsNullOrWhiteSpace(data.AccentColor))
                        data.AccentColor = "#0284C7";
                    if (data.TransparencyEffect is not ("Solid" or "Mica" or "Acrylic" or "Frosted"))
                        data.TransparencyEffect = "Solid";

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
        }
        catch { }

        return new AppSettingsData
        {
            AutoCloseWhenFinished = false,
            DefaultSaveDir = DefaultDownloadsFolder,
            DefaultConnections = 8,
            AdaptiveConnections = true,
            MaxConcurrentDownloads = 3,
            DefaultYtDlpQuality = "best",
            DuplicateDownloadAction = DuplicateAction.Ask,
            SpeedLimitEnabled = false,
            SpeedLimitKBps = 500,
            CloseToTray = true,
            MinimizeToTray = true
        };
    }

    public static void Save(AppSettingsData data)
    {
        try
        {
            Directory.CreateDirectory(AppDataRoot);
            string json = JsonSerializer.Serialize(data, FluxJsonContext.Default.AppSettingsData);
            string tmp = SettingsFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SettingsFilePath, overwrite: true);
        }
        catch { }
    }
}
