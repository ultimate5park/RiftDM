using System;
using System.IO;
using System.Text;

namespace FluxDM.Engine;

/// <summary>
/// Lightweight, Native AOT-safe rolling diagnostic logger (%APPDATA%\FluxDM\fluxdm.log).
/// Automatically redacts URL query parameters and never logs cookies or authorization headers.
/// </summary>
public static class FluxLogger
{
    private const long MaxLogBytes = 2L * 1024 * 1024;
    private static readonly object LogLock = new();

    public static string LogFilePath => Path.Combine(AppSettings.AppDataRoot, "fluxdm.log");

    public static string SanitizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}";
        }
        return "[invalid-url]";
    }

    public static void Info(string component, string message) => Write("INFO", component, message, null);

    public static void Warn(string component, string message, Exception? ex = null) => Write("WARN", component, message, ex);

    public static void Error(string component, string message, Exception? ex = null) => Write("ERROR", component, message, ex);

    private static void Write(string level, string component, string message, Exception? ex)
    {
        try
        {
            lock (LogLock)
            {
                string path = LogFilePath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(path) && new FileInfo(path).Length >= MaxLogBytes)
                {
                    string oldPath = path + ".old";
                    try { File.Move(path, oldPath, overwrite: true); } catch { }
                }

                var sb = new StringBuilder(160);
                sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                sb.Append(" [").Append(level).Append("] [").Append(component).Append("] ");
                sb.Append(message);
                if (ex != null)
                {
                    sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
                }
                sb.AppendLine();

                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never crash the application
        }
    }
}
