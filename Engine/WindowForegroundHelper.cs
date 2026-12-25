using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace RiftDM.Engine;

/// <summary>
/// Reliably brings a RiftDM dialog or window in front of the active browser (Chrome/Edge/Brave)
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

    /// <summary>
    /// Restores a previously saved window position, clamping it cleanly within the nearest active
    /// monitor's WorkingArea so disconnecting a secondary display never hides a dialog off-screen.
    /// </summary>
    public static bool TryRestoreWindowPosition(Window window, int? savedX, int? savedY, int cascadeOffsetPx = 0)
    {
        if (window == null || !savedX.HasValue || !savedY.HasValue)
            return false;

        try
        {
            var screens = window.Screens?.All;
            if (screens == null || screens.Count == 0)
                return false;

            int rawX = savedX.Value + Math.Max(0, cascadeOffsetPx);
            int rawY = savedY.Value + Math.Max(0, cascadeOffsetPx);

            // Prefer the screen whose WorkingArea contains the saved top-left point; otherwise fall back to primary
            var targetScreen = window.Screens?.Primary ?? screens[0];
            foreach (var scr in screens)
            {
                if (scr.WorkingArea.Contains(new PixelPoint(savedX.Value, savedY.Value)))
                {
                    targetScreen = scr;
                    break;
                }
            }

            var wa = targetScreen.WorkingArea;
            double scale = targetScreen.Scaling > 0 ? targetScreen.Scaling : 1.0;
            int winW = Math.Max(200, (int)Math.Round((double.IsNaN(window.Width) || window.Width <= 0 ? 540 : window.Width) * scale));
            int winH = Math.Max(160, (int)Math.Round((double.IsNaN(window.Height) || window.Height <= 0 ? 360 : window.Height) * scale));

            int maxX = Math.Max(wa.X, wa.Right - Math.Min(winW, wa.Width));
            int maxY = Math.Max(wa.Y, wa.Bottom - Math.Min(winH, wa.Height));

            int clampedX = Math.Clamp(rawX, wa.X, maxX);
            int clampedY = Math.Clamp(rawY, wa.Y, maxY);

            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = new PixelPoint(clampedX, clampedY);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Captures a window's current top-left PixelPoint when in Normal state so it can be persisted.
    /// </summary>
    public static bool TryCaptureWindowPosition(Window window, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (window == null || window.WindowState != WindowState.Normal)
            return false;

        try
        {
            var pos = window.Position;
            if (pos.X < -16000 || pos.Y < -16000 || pos.X > 32000 || pos.Y > 32000)
                return false;
            x = pos.X;
            y = pos.Y;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
