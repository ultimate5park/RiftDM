using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia;
using FluxDM.Engine;

namespace FluxDM;

internal sealed class Program
{
    private const string MutexName = @"Local\FluxDM_SingleInstance_Mutex_v1";
    private static Mutex? _instanceMutex;

    public static IpcRequest? StartupRequest { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        var req = ParseArgs(args);

        _instanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Forward request (or focus signal) to the already-running FluxDM instance
            SingleInstanceIpc.TrySendToRunningInstance(req ?? new IpcRequest { Action = "focus" });
            return;
        }

        StartupRequest = req;

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            try { _instanceMutex?.ReleaseMutex(); } catch { }
            _instanceMutex?.Dispose();
        }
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
            else if (a == "--start")
            {
                req.AutoStart = true;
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
                                 a.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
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
            .WithInterFont()
            .LogToTrace();
}
