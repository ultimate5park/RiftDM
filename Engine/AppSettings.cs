using System;
using System.IO;
using System.Text.Json;

namespace FluxDM.Engine;

public static class AppSettings
{
    public static string AppDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDM");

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
                    if (data.ColNameWidth < 120) data.ColNameWidth = 330;
                    if (data.ColSizeWidth < 55) data.ColSizeWidth = 88;
                    if (data.ColProgressWidth < 80) data.ColProgressWidth = 136;
                    if (data.ColStatusWidth < 70) data.ColStatusWidth = 116;
                    if (data.ColSpeedWidth < 60) data.ColSpeedWidth = 92;
                    if (data.ColEtaWidth < 55) data.ColEtaWidth = 78;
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
            MaxConcurrentDownloads = 3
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
