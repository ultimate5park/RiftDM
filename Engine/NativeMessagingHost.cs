using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace RiftDM.Engine;

public static class NativeMessagingHost
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;

    public static void Run()
    {
        using Stream stdin = Console.OpenStandardInput();
        using Stream stdout = Console.OpenStandardOutput();

        while (true)
        {
            string? rawJson = ReadMessage(stdin);
            if (rawJson == null)
                break;

            NativeHostResponse response = HandleMessage(rawJson);
            WriteMessage(stdout, response);
        }
    }

    internal static bool IsValidHttpUrl([NotNullWhen(true)] string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    internal static NativeHostResponse HandleMessage(string rawJson)
    {
        try
        {
            var msg = JsonSerializer.Deserialize(rawJson, RiftJsonContext.Default.NativeHostMessage);
            if (msg == null)
                return new NativeHostResponse { Ok = false, Error = "Invalid empty message." };

            string action = (msg.Action ?? "ping").Trim().ToLowerInvariant();

            if (action == "ping" || action == "get_theme" || action == "get_config")
            {
                bool running = IsMainAppRunning();
                var settings = AppSettings.Load();
                var theme = settings.SyncThemeToExtension ? ThemeManager.BuildPalette(settings) : null;
                return new NativeHostResponse
                {
                    Ok = true,
                    AppRunning = running,
                    Delivered = true,
                    Theme = theme,
                    SyncTheme = settings.SyncThemeToExtension,
                    InterceptExtensions = AppSettings.ParseInterceptExtensions(settings.InterceptFileTypes),
                    MinSizeBytes = (long)Math.Max(0, settings.MinInterceptSizeKB) * 1024L,
                    ExcludedSites = AppSettings.ParseExcludedSites(settings.ExcludedSites)
                };
            }

            if (action == "handoff_status")
            {
                string status = BrowserHandoffTracker.GetStatus(msg.HandoffId, consumeIfTerminal: true);
                return new NativeHostResponse
                {
                    Ok = true,
                    AppRunning = IsMainAppRunning(),
                    Delivered = true,
                    HandoffId = msg.HandoffId,
                    HandoffStatus = status
                };
            }

            if (action == "probe_video")
            {
                if (!IsValidHttpUrl(msg.Url))
                    return new NativeHostResponse { Ok = false, Error = "Only valid http:// and https:// URLs are supported." };

                var headers = new DownloadHeaders
                {
                    Referer = string.IsNullOrWhiteSpace(msg.Referer) ? null : msg.Referer.Trim(),
                    Cookie = string.IsNullOrWhiteSpace(msg.Cookie) ? null : msg.Cookie.Trim(),
                    UserAgent = string.IsNullOrWhiteSpace(msg.UserAgent) ? null : msg.UserAgent.Trim()
                };

                var (title, formats) = YtDlpDetector.ProbeVideoFormatsAsync(
                    msg.Url.Trim(), headers, System.Threading.CancellationToken.None)
                    .GetAwaiter().GetResult();

                return new NativeHostResponse
                {
                    Ok = formats.Count > 0 || !string.IsNullOrWhiteSpace(title),
                    AppRunning = IsMainAppRunning(),
                    Delivered = true,
                    VideoTitle = title,
                    Formats = formats
                };
            }

            if (action == "focus")
            {
                var focusReq = new IpcRequest { Action = "focus" };
                bool sent = SendOrLaunchAndSend(focusReq, launchHidden: false);
                return new NativeHostResponse
                {
                    Ok = sent,
                    AppRunning = sent,
                    Delivered = sent,
                    Error = sent ? null : "Could not launch or reach RiftDM."
                };
            }

            if (action == "batch_add")
            {
                var validUrls = new System.Collections.Generic.List<string>();
                if (msg.Urls != null)
                {
                    foreach (string u in msg.Urls)
                    {
                        if (validUrls.Count >= BatchLinkParser.DefaultMaxUrls) break;
                        if (IsValidHttpUrl(u))
                            validUrls.Add(u.Trim());
                    }
                }

                if (validUrls.Count == 0)
                    return new NativeHostResponse { Ok = false, Error = "No valid http:// or https:// URLs provided." };

                var batchReq = new IpcRequest
                {
                    Action = "batch_add",
                    Urls = validUrls,
                    PageUrl = string.IsNullOrWhiteSpace(msg.PageUrl) ? null : msg.PageUrl.Trim(),
                    Referer = string.IsNullOrWhiteSpace(msg.Referer) ? null : msg.Referer.Trim(),
                    UserAgent = string.IsNullOrWhiteSpace(msg.UserAgent) ? null : msg.UserAgent.Trim()
                };

                bool delivered = SendOrLaunchAndSend(batchReq, launchHidden: true);
                return new NativeHostResponse
                {
                    Ok = delivered,
                    AppRunning = delivered,
                    Delivered = delivered,
                    Error = delivered ? null : "Could not deliver batch links to RiftDM."
                };
            }

            if (action == "add")
            {
                if (!IsValidHttpUrl(msg.Url))
                    return new NativeHostResponse { Ok = false, Error = "Only valid http:// and https:// URLs are supported." };

                string? handoffId = BrowserHandoffTracker.IsValidId(msg.HandoffId) ? msg.HandoffId!.Trim() : null;
                if (handoffId != null)
                {
                    BrowserHandoffTracker.CleanupStaleFiles();
                    BrowserHandoffTracker.SetStatus(handoffId, BrowserHandoffTracker.StatusPending);
                }

                var ipcReq = new IpcRequest
                {
                    Action = "add",
                    Url = msg.Url.Trim(),
                    PageUrl = string.IsNullOrWhiteSpace(msg.PageUrl) ? null : msg.PageUrl.Trim(),
                    Referer = string.IsNullOrWhiteSpace(msg.Referer) ? null : msg.Referer.Trim(),
                    Cookie = string.IsNullOrWhiteSpace(msg.Cookie) ? null : msg.Cookie.Trim(),
                    UserAgent = string.IsNullOrWhiteSpace(msg.UserAgent) ? null : msg.UserAgent.Trim(),
                    FileName = string.IsNullOrWhiteSpace(msg.FileName) ? null : msg.FileName.Trim(),
                    SaveDir = string.IsNullOrWhiteSpace(msg.SaveDir) ? null : msg.SaveDir.Trim(),
                    Quality = string.IsNullOrWhiteSpace(msg.Quality) ? null : msg.Quality.Trim(),
                    ExpectedSizeBytes = msg.ExpectedSizeBytes > 0 ? msg.ExpectedSizeBytes : 0,
                    UseYtDlp = msg.UseYtDlp,
                    AutoStart = msg.AutoStart,
                    HandoffId = handoffId,
                    CustomHeaders = msg.CustomHeaders
                };

                bool delivered = SendOrLaunchAndSend(ipcReq, launchHidden: true);
                if (!delivered && handoffId != null)
                {
                    BrowserHandoffTracker.SetStatus(handoffId, BrowserHandoffTracker.StatusFailed);
                }

                return new NativeHostResponse
                {
                    Ok = delivered,
                    AppRunning = delivered,
                    Delivered = delivered,
                    HandoffId = handoffId,
                    HandoffStatus = handoffId != null
                        ? (delivered ? BrowserHandoffTracker.StatusPending : BrowserHandoffTracker.StatusFailed)
                        : null,
                    Error = delivered ? null : "Could not deliver download to RiftDM."
                };
            }

            return new NativeHostResponse { Ok = false, Error = $"Unknown action: {action}" };
        }
        catch (Exception ex)
        {
            return new NativeHostResponse { Ok = false, Error = ex.Message };
        }
    }

    private static bool IsMainAppRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(Program.MutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool SendOrLaunchAndSend(IpcRequest req, bool launchHidden)
    {
        if (SingleInstanceIpc.TrySendToRunningInstance(req))
            return true;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = launchHidden ? "--minimized" : string.Empty,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };
            Process.Start(psi);
        }
        catch
        {
            return false;
        }

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(150);
            if (SingleInstanceIpc.TrySendToRunningInstance(req))
                return true;
        }

        return false;
    }

    private static string? ReadMessage(Stream stdin)
    {
        byte[] lenBuf = new byte[4];
        if (!ReadExact(stdin, lenBuf, 4))
            return null;

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (length == 0 || length > MaxMessageBytes)
            return null;

        byte[] payload = new byte[length];
        if (!ReadExact(stdin, payload, (int)length))
            return null;

        return Encoding.UTF8.GetString(payload);
    }

    private static bool ReadExact(Stream s, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = s.Read(buffer, offset, count - offset);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private static void WriteMessage(Stream stdout, NativeHostResponse response)
    {
        string json = JsonSerializer.Serialize(response, RiftJsonContext.Default.NativeHostResponse);
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)payload.Length);

        stdout.Write(lenBuf, 0, 4);
        stdout.Write(payload, 0, payload.Length);
        stdout.Flush();
    }
}
