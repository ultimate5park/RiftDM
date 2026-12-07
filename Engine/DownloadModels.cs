using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace FluxDM.Engine;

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

/// <summary>
/// Represents an 8 MB fixed block in the direct-write sparse .fdpart file.
/// Pos tracks the exact contiguous byte offset written within [Start, End).
/// </summary>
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

    public bool HasAny =>
        !string.IsNullOrWhiteSpace(Referer) ||
        !string.IsNullOrWhiteSpace(Cookie) ||
        !string.IsNullOrWhiteSpace(UserAgent) ||
        (CustomHeaders != null && CustomHeaders.Count > 0);
}

public sealed class DownloadRecord
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string SaveDir { get; set; } = string.Empty;
    public string CustomFileName { get; set; } = string.Empty;
    public string ResolvedFileName { get; set; } = string.Empty;
    public string FinalPath { get; set; } = string.Empty;
    public string PartFilePath { get; set; } = string.Empty;
    public long TotalBytes { get; set; } = -1;
    public long DownloadedBytes { get; set; }
    public bool RangesSupported { get; set; }
    public int Connections { get; set; } = 8;
    public bool AdaptiveConnections { get; set; } = true;
    public string Category { get; set; } = "Other";
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public string? Error { get; set; }
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public DownloadHeaders Headers { get; set; } = new();
    public List<BlockState> Blocks { get; set; } = new();
}

public sealed class AppSettingsData
{
    public bool AutoCloseWhenFinished { get; set; } = false;
    public string DefaultSaveDir { get; set; } = string.Empty;
    public int DefaultConnections { get; set; } = 8;
    public bool AdaptiveConnections { get; set; } = true;
    public int MaxConcurrentDownloads { get; set; } = 3;

    // Clear Completed confirmation preferences
    public bool SkipClearCompletedConfirm { get; set; } = false;
    public bool ClearCompletedAlsoDeleteFiles { get; set; } = false;

    // Saved resizable column widths in MainWindow
    public double ColNameWidth { get; set; } = 330;
    public double ColSizeWidth { get; set; } = 88;
    public double ColProgressWidth { get; set; } = 136;
    public double ColStatusWidth { get; set; } = 116;
    public double ColSpeedWidth { get; set; } = 92;
    public double ColEtaWidth { get; set; } = 78;
}

public sealed class IpcRequest
{
    public string Action { get; set; } = "focus";
    public string? Url { get; set; }
    public string? Referer { get; set; }
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }
    public string? FileName { get; set; }
    public string? SaveDir { get; set; }
    public bool AutoStart { get; set; }
    public Dictionary<string, string>? CustomHeaders { get; set; }
}

public sealed class LegacyQueuedDownload
{
    public string Url { get; set; } = string.Empty;
    public string SaveDir { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<DownloadRecord>))]
[JsonSerializable(typeof(AppSettingsData))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(List<LegacyQueuedDownload>))]
internal partial class FluxJsonContext : JsonSerializerContext
{
}
