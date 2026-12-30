using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia;
using RiftDM.Engine;

namespace RiftDM;

internal sealed class Program
{
    internal const string MutexName = @"Local\RiftDM_SingleInstance_Mutex_v1";
    private static Mutex? _instanceMutex;

    public static IpcRequest? StartupRequest { get; private set; }
    public static bool StartMinimized { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        AppVersionInfo.SetBuildChannel(RiftBuildInfo.BuildChannel);
        if (HasFlag(args, "--register-host"))
        {
            NativeHostRegistrar.RegisterForCurrentUser();
            return;
        }

        if (HasFlag(args, "--install-extension"))
        {
            BrowserExtensionHelper.InstallExtension("default");
            return;
        }

        if (HasFlag(args, "--install-extension-all"))
        {
            BrowserExtensionHelper.InstallExtension("all");
            return;
        }

        if (HasFlag(args, "--unregister-host"))
        {
            NativeHostRegistrar.UnregisterForCurrentUser();
            BrowserExtensionHelper.UnregisterStoreExternalExtensions();
            StartupHelper.SetEnabled(false);
            return;
        }

        if (HasFlag(args, "--quit"))
        {
            SingleInstanceIpc.TrySendToRunningInstance(new IpcRequest { Action = "quit" });
            WaitForExistingInstanceExit(TimeSpan.FromSeconds(3));
            return;
        }

        if (IsNativeMessagingLaunch(args))
        {
            NativeMessagingHost.Run();
            return;
        }

        var req = ParseArgs(args);

        _instanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SingleInstanceIpc.TrySendToRunningInstance(req ?? new IpcRequest { Action = "focus" });
            return;
        }

        StartupRequest = req;

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            RiftLogger.Error("Startup", $"Fatal startup error: {ex}", ex);
            throw;
        }
        finally
        {
            try { _instanceMutex?.ReleaseMutex(); } catch { }
            _instanceMutex?.Dispose();
        }
    }

    private static bool HasFlag(string[]? args, string flag)
    {
        if (args == null || args.Length == 0) return false;
        foreach (string a in args)
        {
            if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void WaitForExistingInstanceExit(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (!Mutex.TryOpenExisting(MutexName, out var existing))
                    return;
                existing.Dispose();
            }
            catch
            {
                return;
            }
            Thread.Sleep(120);
        }
    }

    private static bool IsNativeMessagingLaunch(string[]? args)
    {
        if (args == null || args.Length == 0) return false;
        foreach (string a in args)
        {
            if (string.IsNullOrEmpty(a)) continue;
            if (a.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--native-host", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static IpcRequest? ParseArgs(string[] args)
    {
        if (args == null || args.Length == 0)
            return null;

        var req = new IpcRequest { Action = "add" };
        bool hasUrl = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if ((a == "--url" || a == "-u") && i + 1 < args.Length)
            {
                req.Url = args[++i];
                hasUrl = true;
            }
            else if ((a == "--referer" || a == "-r") && i + 1 < args.Length)
            {
                req.Referer = args[++i];
            }
            else if ((a == "--cookie" || a == "-c") && i + 1 < args.Length)
            {
                req.Cookie = args[++i];
            }
            else if ((a == "--ua" || a == "--user-agent") && i + 1 < args.Length)
            {
                req.UserAgent = args[++i];
            }
            else if ((a == "--filename" || a == "-o") && i + 1 < args.Length)
            {
                req.FileName = args[++i];
            }
            else if ((a == "--dir" || a == "-d") && i + 1 < args.Length)
            {
                req.SaveDir = args[++i];
            }
            else if ((a == "--quality" || a == "-q") && i + 1 < args.Length)
            {
                req.Quality = args[++i];
            }
            else if (a == "--start")
            {
                req.AutoStart = true;
            }
            else if (a == "--minimized" || a == "-m")
            {
                StartMinimized = true;
            }
            else if ((a == "--header" || a == "-H") && i + 1 < args.Length)
            {
                string raw = args[++i];
                int sep = raw.IndexOf(':');
                if (sep > 0)
                {
                    string key = raw[..sep].Trim();
                    string val = raw[(sep + 1)..].Trim();
                    if (!string.IsNullOrEmpty(key))
                    {
                        req.CustomHeaders ??= new Dictionary<string, string>();
                        req.CustomHeaders[key] = val;
                    }
                }
            }
            else if (!hasUrl && (a.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 a.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                                 a.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) ||
                                 a.StartsWith("ftps://", StringComparison.OrdinalIgnoreCase) ||
                                 a.StartsWith("ftpes://", StringComparison.OrdinalIgnoreCase)))
            {
                req.Url = a;
                hasUrl = true;
            }
        }

        return hasUrl ? req : null;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 16 * 1024 * 1024 })
            .WithInterFont()
            .LogToTrace();
}
