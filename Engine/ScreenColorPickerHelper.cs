using System;
using System.Runtime.InteropServices;

namespace RiftDM.Engine;

/// <summary>
/// Native AOT-compatible Windows screen color sampler for the Settings eyedropper.
/// Captures the virtual desktop into an in-memory GDI bitmap once so hover sampling
/// is microsecond-fast, multi-monitor safe, and 100% bit-exact without overlay tint.
/// </summary>
public static partial class ScreenColorPickerHelper
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CLR_INVALID = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT lpPoint);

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
