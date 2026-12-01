using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluxDM.Engine;

public sealed class QueuedDownload
{
    public string Url { get; set; } = string.Empty;
    public string SaveDir { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}

[JsonSerializable(typeof(List<QueuedDownload>))]
internal partial class QueueJsonContext : JsonSerializerContext
{
}

public static class QueueStore
{
    public static string QueueFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDM", "queue.json");

    public static void Add(string url, string saveDir, string fileName)
    {
        string path = QueueFilePath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        List<QueuedDownload> items = new();
        if (File.Exists(path))
        {
            try
            {
                string existing = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize(existing, QueueJsonContext.Default.ListQueuedDownload);
                if (parsed != null) items = parsed;
            }
            catch
            {
                items = new List<QueuedDownload>();
            }
        }

        items.Add(new QueuedDownload
        {
            Url = url,
            SaveDir = saveDir,
            FileName = fileName,
            AddedUtc = DateTime.UtcNow
        });

        string json = JsonSerializer.Serialize(items, QueueJsonContext.Default.ListQueuedDownload);
        File.WriteAllText(path, json);
    }
}
