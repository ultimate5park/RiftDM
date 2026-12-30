using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace RiftDM.Engine;

public sealed record BatchLinkEntry(string Url, string FileName, string Extension);

public sealed record BatchParseResult(List<BatchLinkEntry> Items, int DuplicatesRemoved, bool Truncated);

/// <summary>
/// Pure C# multi-URL extractor and sequence pattern expander for RiftDM's Batch Link Grabber.
/// Supports pasted prose, numeric sequences ([001:100], [01:10:2], [10:1]), and alphabetic ranges ([a:f], [A:Z]).
/// </summary>
public static partial class BatchLinkParser
{
    public const int DefaultMaxUrls = 1000;

    [GeneratedRegex(@"(?:https?|ftps?|ftpes)://(?:[^\s<>""'`\)\[\]]|\[[^\s\[\]]*\])+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlExtractRegex();

    [GeneratedRegex(@"\[(\d+|[A-Za-z]):(\d+|[A-Za-z])(?::(\d+))?\]")]
    private static partial Regex SequenceTokenRegex();

    public static BatchParseResult ParseAndExpand(string? rawText, int maxUrls = DefaultMaxUrls)
    {
        var items = new List<BatchLinkEntry>();
        if (string.IsNullOrWhiteSpace(rawText))
            return new BatchParseResult(items, 0, false);

        int cap = Math.Clamp(maxUrls, 1, 5000);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int duplicates = 0;
        bool truncated = false;

        foreach (Match m in UrlExtractRegex().Matches(rawText))
        {
            string rawUrl = m.Value.TrimEnd('.', ',', ';', '!', '?');
            if (string.IsNullOrWhiteSpace(rawUrl)) continue;

            var expanded = ExpandSequenceUrl(rawUrl, cap - items.Count + 1, out bool hitCap);
            if (hitCap) truncated = true;

            foreach (string url in expanded)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    !DownloadManager.IsSupportedDownloadScheme(uri.Scheme))
                {
                    continue;
                }

                if (!seen.Add(uri.AbsoluteUri))
                {
                    duplicates++;
                    continue;
                }

                if (items.Count >= cap)
                {
                    truncated = true;
                    return new BatchParseResult(items, duplicates, truncated);
                }

                string fileName = ExtractDisplayFileName(uri);
                string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
                items.Add(new BatchLinkEntry(uri.AbsoluteUri, fileName, ext));
            }

            if (truncated && items.Count >= cap)
                break;
        }

        return new BatchParseResult(items, duplicates, truncated);
    }

    public static List<string> ExpandSequenceUrl(string url, int maxCount, out bool hitCap)
    {
        hitCap = false;
        var current = new List<string> { url };
        int cap = Math.Max(1, maxCount);

        while (true)
        {
            bool expandedAny = false;
            var next = new List<string>();

            foreach (string candidate in current)
            {
                Match m = SequenceTokenRegex().Match(candidate);
                if (!m.Success)
                {
                    next.Add(candidate);
                    continue;
                }

                string startTok = m.Groups[1].Value;
                string endTok = m.Groups[2].Value;
                string stepTok = m.Groups[3].Value;

                if (!TryBuildSequenceValues(startTok, endTok, stepTok, cap - next.Count + 1, out var values, out bool seqCapped))
                {
                    next.Add(candidate);
                    continue;
                }

                expandedAny = true;
                if (seqCapped) hitCap = true;

                string prefix = candidate[..m.Index];
                string suffix = candidate[(m.Index + m.Length)..];
                foreach (string v in values)
                {
                    if (next.Count >= cap)
                    {
                        hitCap = true;
                        break;
                    }
                    next.Add(prefix + v + suffix);
                }

                if (next.Count >= cap)
                {
                    hitCap = true;
                    break;
                }
            }

            current = next;
            if (!expandedAny || hitCap)
                break;
        }

        return current;
    }

    private static bool TryBuildSequenceValues(
        string startTok,
        string endTok,
        string stepTok,
        int maxCount,
        out List<string> values,
        out bool hitCap)
    {
        values = new List<string>();
        hitCap = false;

        int step = 1;
        if (!string.IsNullOrEmpty(stepTok) && (!int.TryParse(stepTok, out step) || step <= 0))
            return false;

        // Numeric range: e.g., [001:100] or [10:1] or [01:10:2]
        if (long.TryParse(startTok, out long sNum) && long.TryParse(endTok, out long eNum))
        {
            int padWidth = 0;
            if ((startTok.Length > 1 && startTok[0] == '0') || (endTok.Length > 1 && endTok[0] == '0'))
                padWidth = Math.Max(startTok.Length, endTok.Length);

            int dir = sNum <= eNum ? 1 : -1;
            long delta = (long)step * dir;
            for (long n = sNum; dir > 0 ? n <= eNum : n >= eNum; n += delta)
            {
                if (values.Count >= maxCount)
                {
                    hitCap = true;
                    break;
                }
                values.Add(padWidth > 0 ? n.ToString().PadLeft(padWidth, '0') : n.ToString());
            }
            return values.Count > 0;
        }

        // Single-letter alphabetic range: e.g., [a:f] or [A:Z]
        if (startTok.Length == 1 && endTok.Length == 1 &&
            char.IsLetter(startTok[0]) && char.IsLetter(endTok[0]) &&
            char.IsUpper(startTok[0]) == char.IsUpper(endTok[0]))
        {
            int sChar = startTok[0];
            int eChar = endTok[0];
            int dir = sChar <= eChar ? 1 : -1;
            int delta = step * dir;
            for (int c = sChar; dir > 0 ? c <= eChar : c >= eChar; c += delta)
            {
                if (values.Count >= maxCount)
                {
                    hitCap = true;
                    break;
                }
                values.Add(((char)c).ToString());
            }
            return values.Count > 0;
        }

        return false;
    }

    public static string ExtractDisplayFileName(Uri uri)
    {
        try
        {
            string seg = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(seg))
                return FastEngine.SanitizeFileName(seg);
        }
        catch { }
        return FastEngine.GetCleanFallbackDisplayName(uri.AbsoluteUri, isProbing: false);
    }

    public static HashSet<string> ParseExtensionFilter(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (string tok in raw.Split(new[] { ' ', ',', ';', '|', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string clean = tok.Trim().TrimStart('*', '.').ToLowerInvariant();
            if (!string.IsNullOrEmpty(clean))
                set.Add(clean);
        }
        return set;
    }
}
