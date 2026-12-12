using System;
using System.IO;
using System.Text;

namespace RiftDM.Engine;

/// <summary>
/// Writes the standard Windows Mark-of-the-Web (Zone.Identifier NTFS Alternate Data Stream)
/// onto completed downloads so Windows SmartScreen protects downloaded executables and archives.
/// Safely no-ops on non-NTFS volumes (FAT32/exFAT) and non-Windows platforms.
/// </summary>
public static class MarkOfTheWebHelper
{
    public static bool TryApply(string? filePath, string? hostUrl, string? referrerUrl = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        try
        {
            string adsPath = filePath + ":Zone.Identifier";
            string safeHost = RiftLogger.SanitizeUrl(hostUrl);
            string safeRef = RiftLogger.SanitizeUrl(referrerUrl);

            var sb = new StringBuilder(160);
            sb.Append("[ZoneTransfer]\r\n");
            sb.Append("ZoneId=3\r\n");
            if (!string.IsNullOrWhiteSpace(safeRef) && safeRef != "[invalid-url]")
                sb.Append("ReferrerUrl=").Append(safeRef).Append("\r\n");
            if (!string.IsNullOrWhiteSpace(safeHost) && safeHost != "[invalid-url]")
                sb.Append("HostUrl=").Append(safeHost).Append("\r\n");

            File.WriteAllText(adsPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex)
        {
            // Non-NTFS filesystems (FAT32/exFAT) or restricted paths don't support ADS — ignore safely
            RiftLogger.Warn("MarkOfTheWeb", $"Skipped Zone.Identifier on {Path.GetFileName(filePath)}.", ex);
            return false;
        }
    }
}
