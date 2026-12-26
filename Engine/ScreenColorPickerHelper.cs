using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Native AOT-compatible Windows screen color sampler and lightweight native Win32 click-catcher
/// for the Settings eyedropper. Avoids fullscreen Direct3D11/ANGLE overlay swapchains (~50 MB)
/// by using a single 1-alpha Win32 layered HWND (~16 KB) paired with a tiny floating preview badge.
/// </summary>
public static unsafe partial class ScreenColorPickerHelper
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CLR_INVALID = 0xFFFFFFFF;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;
    private const int BLACK_BRUSH = 4;
    private const int IDC_CROSS = 32515;
    private const int VK_ESCAPE = 0x1B;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    private const string CatcherClassName = "RiftDM_NativeEyedropperCatcher_v1";
    private static int _activeCatcherConfirmed;
    private static IntPtr _crossCursor;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetModuleHandleW(IntPtr lpModuleName);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr CreateWindowExW(
        uint dwExStyle,
        IntPtr lpClassName,
        IntPtr lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetFocus(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int nExitCode);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(ref MSG lpMsg);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DispatchMessageW(ref MSG lpMsg);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetCursor(IntPtr hCursor);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr GetStockObject(int i);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(
        IntPtr hdc, int x, int y, int cx, int cy,
        IntPtr hdcSrc, int x1, int y1, uint rop);

    [LibraryImport("gdi32.dll")]
    private static partial uint GetPixel(IntPtr hdc, int x, int y);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr ho);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(IntPtr hdc);

    public static (byte R, byte G, byte B) ColorRefToRgb(uint colorRef) =>
        ((byte)(colorRef & 0xFF), (byte)((colorRef >> 8) & 0xFF), (byte)((colorRef >> 16) & 0xFF));

    public static string FormatRgbHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr CatcherWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_SETCURSOR:
                if (_crossCursor != IntPtr.Zero)
                    SetCursor(_crossCursor);
                return new IntPtr(1);

            case WM_LBUTTONDOWN:
                Volatile.Write(ref _activeCatcherConfirmed, 1);
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_RBUTTONDOWN:
                Volatile.Write(ref _activeCatcherConfirmed, 0);
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_KEYDOWN:
                if (wParam == new IntPtr(VK_ESCAPE))
                {
                    Volatile.Write(ref _activeCatcherConfirmed, 0);
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                }
                break;

            case WM_CLOSE:
                Volatile.Write(ref _activeCatcherConfirmed, 0);
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Runs a lightweight native Win32 1-alpha layered click-catcher across the virtual desktop
    /// (zero Direct3D11/ANGLE swapchain allocation) until the user left-clicks (returns true),
    /// right-clicks / presses Esc / cancels (returns false).
    /// </summary>
    public static Task<bool> RunNativeClickCatcherAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IntPtr catcherHwnd = IntPtr.Zero;
        CancellationTokenRegistration reg = default;

        var thread = new Thread(() =>
        {
            bool confirmed = false;
            try
            {
                Volatile.Write(ref _activeCatcherConfirmed, 0);
                int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
                if (vw <= 0 || vh <= 0)
                {
                    tcs.TrySetResult(false);
                    return;
                }

                IntPtr hInst = GetModuleHandleW(IntPtr.Zero);
                _crossCursor = LoadCursorW(IntPtr.Zero, new IntPtr(IDC_CROSS));

                fixed (char* clsPtr = CatcherClassName)
                {
                    var wc = new WNDCLASSEXW
                    {
                        cbSize = (uint)sizeof(WNDCLASSEXW),
                        lpfnWndProc = &CatcherWndProc,
                        hInstance = hInst,
                        hCursor = _crossCursor,
                        hbrBackground = GetStockObject(BLACK_BRUSH),
                        lpszClassName = (IntPtr)clsPtr
                    };

                    ushort atom = RegisterClassExW(ref wc);
                    if (atom == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    IntPtr hwnd = CreateWindowExW(
                        WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED,
                        (IntPtr)clsPtr,
                        IntPtr.Zero,
                        WS_POPUP | WS_VISIBLE,
                        vx, vy, vw, vh,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        hInst,
                        IntPtr.Zero);

                    if (hwnd == IntPtr.Zero)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    Volatile.Write(ref catcherHwnd, hwnd);
                    SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);
                    SetForegroundWindow(hwnd);
                    SetFocus(hwnd);

                    if (ct.IsCancellationRequested)
                    {
                        PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                    else
                    {
                        reg = ct.Register(() =>
                        {
                            IntPtr h = Volatile.Read(ref catcherHwnd);
                            if (h != IntPtr.Zero)
                                PostMessageW(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        });
                    }

                    while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref msg);
                        DispatchMessageW(ref msg);
                    }

                    confirmed = Volatile.Read(ref _activeCatcherConfirmed) != 0;
                }
            }
            catch
            {
                confirmed = false;
            }
            finally
            {
                Volatile.Write(ref catcherHwnd, IntPtr.Zero);
                try { reg.Dispose(); } catch { }
                tcs.TrySetResult(confirmed);
            }
        })
        {
            IsBackground = true,
            Name = "RiftDM-Eyedropper"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return tcs.Task;
    }

    public sealed class ScreenSnapshot : IDisposable
    {
        private IntPtr _memDc;
        private IntPtr _bitmap;
        private IntPtr _oldBitmap;
        private readonly int _vx;
        private readonly int _vy;
        private readonly int _vw;
        private readonly int _vh;
        private bool _disposed;

        private ScreenSnapshot(IntPtr memDc, IntPtr bitmap, IntPtr oldBitmap, int vx, int vy, int vw, int vh)
        {
            _memDc = memDc;
            _bitmap = bitmap;
            _oldBitmap = oldBitmap;
            _vx = vx;
            _vy = vy;
            _vw = vw;
            _vh = vh;
        }

        public static ScreenSnapshot? Capture()
        {
            if (!OperatingSystem.IsWindows()) return null;

            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (vw <= 0 || vh <= 0) return null;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;

            IntPtr memDc = IntPtr.Zero;
            IntPtr bmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;

                bmp = CreateCompatibleBitmap(screenDc, vw, vh);
                if (bmp == IntPtr.Zero)
                {
                    DeleteDC(memDc);
                    return null;
                }

                oldBmp = SelectObject(memDc, bmp);
                if (!BitBlt(memDc, 0, 0, vw, vh, screenDc, vx, vy, SRCCOPY))
                {
                    SelectObject(memDc, oldBmp);
                    DeleteObject(bmp);
                    DeleteDC(memDc);
                    return null;
                }

                return new ScreenSnapshot(memDc, bmp, oldBmp, vx, vy, vw, vh);
            }
            catch
            {
                if (oldBmp != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBmp);
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                return null;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public bool TrySampleAtCursor(out byte r, out byte g, out byte b, out int screenX, out int screenY)
        {
            r = g = b = 0;
            screenX = screenY = 0;
            if (_disposed || _memDc == IntPtr.Zero || !GetCursorPos(out POINT pt))
                return false;

            screenX = pt.X;
            screenY = pt.Y;
            int localX = Math.Clamp(pt.X - _vx, 0, _vw - 1);
            int localY = Math.Clamp(pt.Y - _vy, 0, _vh - 1);
            uint cr = GetPixel(_memDc, localX, localY);
            if (cr == CLR_INVALID) return false;

            (r, g, b) = ColorRefToRgb(cr);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBitmap != IntPtr.Zero)
                    SelectObject(_memDc, _oldBitmap);
                if (_bitmap != IntPtr.Zero)
                    DeleteObject(_bitmap);
                DeleteDC(_memDc);
            }
            _memDc = IntPtr.Zero;
            _bitmap = IntPtr.Zero;
            _oldBitmap = IntPtr.Zero;
        }
    }
}
