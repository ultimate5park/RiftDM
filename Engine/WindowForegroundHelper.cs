using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;

namespace FluxDM.Engine;

/// <summary>
/// Reliably brings a FluxDM dialog or window in front of the active browser (Chrome/Edge/Brave)
/// on Windows, working around Windows' background foreground lock without leaving the window
/// permanently pinned on top. 100% Native AOT compatible via LibraryImport.
/// </summary>
public static partial class WindowForegroundHelper
{
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    public static void BringToFront(Window window, bool keepTopmost = false)
    {
        if (window == null) return;

        void ApplyNow()
        {
            try
            {
                if (!window.IsVisible) return;

                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;

                // Pulse Topmost so Windows lifts the window above Chrome/Edge immediately
                window.Topmost = true;
                window.Activate();

                if (OperatingSystem.IsWindows())
                {
                    IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    if (hwnd != IntPtr.Zero)
                    {
                        ForceWin32Foreground(hwnd);
                    }
                }

                if (!keepTopmost)
                {
                    // Release Topmost shortly after focus settles so the user can switch back to the browser freely
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(180).ConfigureAwait(false);
                        Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                if (window.IsVisible)
                                    window.Topmost = false;
                            }
                            catch { }
                        });
                    });
                }
            }
            catch { }
        }

        // Run immediately and once more after layout/handle creation completes
        ApplyNow();
        Dispatcher.UIThread.Post(ApplyNow, DispatcherPriority.Background);
    }

    private static void ForceWin32Foreground(IntPtr targetHwnd)
    {
        IntPtr fgHwnd = GetForegroundWindow();
        uint curTid = GetCurrentThreadId();
        uint fgTid = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;

        bool attached = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
                attached = AttachThreadInput(fgTid, curTid, true);

            ShowWindow(targetHwnd, SW_SHOW);
            ShowWindow(targetHwnd, SW_RESTORE);
            BringWindowToTop(targetHwnd);
            SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attached)
                AttachThreadInput(fgTid, curTid, false);
        }
    }
}
