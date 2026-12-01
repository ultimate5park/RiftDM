using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluxDM.Engine;

public sealed class AppSettingsData
{
    public bool AutoCloseWhenFinished { get; set; } = false;
}

[JsonSerializable(typeof(AppSettingsData))]
internal partial class AppSettingsJsonContext : JsonSerializerContext
{
}

public static class AppSettings
{
    public static string SettingsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDM", "settings.json");

    public static AppSettingsData Load()
    {
        try
        {
            string path = SettingsFilePath;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var data = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettingsData);
                if (data != null) return data;
            }
        }
        catch { }

        return new AppSettingsData();
    }

    public static void Save(AppSettingsData data)
    {
        try
        {
            string path = SettingsFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(data, AppSettingsJsonContext.Default.AppSettingsData);
            File.WriteAllText(path, json);
        }
        catch { }
    }
}
