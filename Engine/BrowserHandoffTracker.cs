using System;
using System.IO;
using System.Text.RegularExpressions;

namespace RiftDM.Engine;

/// <summary>
/// Lightweight, zero-port cross-process status tracker for safe browser download handoffs.
/// Keeps browser downloads paused until RiftDM confirms user action or a valid initial response;
/// resumes automatically in the browser if cancelled, failed, or timed out.
/// </summary>
public static partial class BrowserHandoffTracker
{
    public const string StatusPending = "pending";
    public const string StatusConfirmed = "confirmed";
    public const string StatusCancelled = "cancelled";
    public const string StatusFailed = "failed";
    public const string StatusUnknown = "unknown";

    private static readonly TimeSpan StaleAge = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex ValidIdRegex();

    internal static string HandoffsDirectory =>
        !string.IsNullOrWhiteSpace(AppSettings.CustomAppDataRootOverride)
            ? Path.Combine(AppSettings.CustomAppDataRootOverride!, "Handoffs")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RiftDM", "Handoffs");

    public static bool IsValidId(string? handoffId) =>
        !string.IsNullOrWhiteSpace(handoffId) && ValidIdRegex().IsMatch(handoffId.Trim());

    private static string? GetPath(string? handoffId)
    {
        if (!IsValidId(handoffId)) return null;
        return Path.Combine(HandoffsDirectory, handoffId!.Trim() + ".status");
    }

    public static void SetStatus(string? handoffId, string status)
    {
        string? path = GetPath(handoffId);
        if (path == null) return;

        string normalized = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not (StatusPending or StatusConfirmed or StatusCancelled or StatusFailed))
            return;

        string tmp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        try
        {
            Directory.CreateDirectory(HandoffsDirectory);
            File.WriteAllText(tmp, normalized);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static string GetStatus(string? handoffId, bool consumeIfTerminal = true)
    {
        string? path = GetPath(handoffId);
        if (path == null) return StatusUnknown;

        try
        {
            if (!File.Exists(path))
                return StatusUnknown;

            string raw = File.ReadAllText(path).Trim().ToLowerInvariant();
            if (raw is StatusConfirmed or StatusCancelled or StatusFailed)
            {
                if (consumeIfTerminal)
                {
                    try { File.Delete(path); } catch { }
                }
                return raw;
            }

            if (raw == StatusPending)
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
                if (age > StaleAge)
                {
                    try { File.Delete(path); } catch { }
                    return StatusUnknown;
                }
                return StatusPending;
            }

            return StatusUnknown;
        }
        catch
        {
            return StatusPending;
        }
    }

    public static void CleanupStaleFiles()
    {
        try
        {
            if (!Directory.Exists(HandoffsDirectory)) return;
            DateTime cutoff = DateTime.UtcNow - StaleAge;
            foreach (string file in Directory.GetFiles(HandoffsDirectory, "*.status"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// Formats a Windows system tray tooltip safely under Win32 NOTIFYICONDATAW.szTip's 127-char limit.
    /// </summary>
    public static string BuildSafeTrayTooltip(
        string appTitle,
        int activeCount,
        string? singleDisplayName,
        int singlePercent,
        int aggregatePercent,
        bool hasAggregateTotal,
        string speedText)
    {
        const int MaxTrayChars = 120;
        string title = string.IsNullOrWhiteSpace(appTitle) ? "RiftDM" : appTitle.Trim();

        string tip;
        if (activeCount == 1 && !string.IsNullOrWhiteSpace(singleDisplayName) && singlePercent >= 0)
        {
            string name = singleDisplayName.Trim();
            if (name.Length > 48)
                name = name[..47].TrimEnd() + "…";
            tip = $"{title} — {name} · {Math.Clamp(singlePercent, 0, 100)}% ({speedText})";
        }
        else if (activeCount > 0 && hasAggregateTotal)
        {
            tip = $"{title} — {activeCount} active · {Math.Clamp(aggregatePercent, 0, 100)}% ({speedText})";
        }
        else if (activeCount > 0)
        {
            tip = $"{title} — {activeCount} active ({speedText})";
        }
        else
        {
            tip = title;
        }

        if (tip.Length > MaxTrayChars)
            tip = tip[..(MaxTrayChars - 1)].TrimEnd() + "…";
        return tip;
    }
}
