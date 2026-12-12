using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FluxDM.Engine;

public enum CompletionPowerAction
{
    None = 0,
    Shutdown = 1,
    Sleep = 2,
    Hibernate = 3,
    Restart = 4
}

/// <summary>
/// Executes Windows power management actions (Shut down, Sleep, Hibernate, Restart)
/// and non-admin Wi-Fi disconnection (netsh wlan disconnect) — 100% Native AOT compatible.
/// </summary>
public static partial class SystemPowerHelper
{
    [LibraryImport("PowrProf.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    /// <summary>
    /// Disconnects active Windows Wi-Fi networks without requiring Administrator privileges
    /// and without disabling the wireless adapter.
    /// </summary>
    public static bool DisconnectWiFi()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            if (RunNetshWlanDisconnect("wlan disconnect interface=*"))
            {
                FluxLogger.Info("Power", "Disconnected Wi-Fi (all wireless interfaces).");
                return true;
            }

            if (RunNetshWlanDisconnect("wlan disconnect"))
            {
                FluxLogger.Info("Power", "Disconnected Wi-Fi.");
                return true;
            }

            FluxLogger.Warn("Power", "netsh wlan disconnect reported no active Wi-Fi interface to disconnect.");
            return false;
        }
        catch (Exception ex)
        {
            FluxLogger.Error("Power", "Failed to disconnect Wi-Fi.", ex);
            return false;
        }
    }

    private static bool RunNetshWlanDisconnect(string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo("netsh.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc == null) return false;
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }
        return proc.ExitCode == 0;
    }

    public static void Execute(CompletionPowerAction action, bool forceProcesses)
    {
        if (!OperatingSystem.IsWindows() || action == CompletionPowerAction.None)
            return;

        try
        {
            switch (action)
            {
                case CompletionPowerAction.Shutdown:
                {
                    string args = forceProcesses ? "/s /f /t 5" : "/s /t 5";
                    Process.Start(new ProcessStartInfo("shutdown.exe", args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    FluxLogger.Info("Power", $"Triggered Windows shutdown (force={forceProcesses}).");
                    break;
                }

                case CompletionPowerAction.Restart:
                {
                    string args = forceProcesses ? "/r /f /t 5" : "/r /t 5";
                    Process.Start(new ProcessStartInfo("shutdown.exe", args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    FluxLogger.Info("Power", $"Triggered Windows restart (force={forceProcesses}).");
                    break;
                }

                case CompletionPowerAction.Sleep:
                    FluxLogger.Info("Power", $"Triggered Windows sleep (force={forceProcesses}).");
                    SetSuspendState(hibernate: false, forceCritical: forceProcesses, disableWakeEvent: false);
                    break;

                case CompletionPowerAction.Hibernate:
                    FluxLogger.Info("Power", $"Triggered Windows hibernate (force={forceProcesses}).");
                    SetSuspendState(hibernate: true, forceCritical: forceProcesses, disableWakeEvent: false);
                    break;
            }
        }
        catch (Exception ex)
        {
            FluxLogger.Error("Power", $"Failed to execute power action {action}.", ex);
        }
    }
}
