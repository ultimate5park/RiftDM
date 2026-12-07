using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FluxDM.Engine;

internal static partial class SparseFileHelper
{
    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    /// <summary>
    /// Marks an open file as an NTFS sparse file so SetLength() + random-offset block writes
    /// never trigger synchronous NTFS zero-fill stalls on Windows.
    /// Safe no-op on non-Windows or filesystems that do not support sparse files (e.g., exFAT/FAT32).
    /// </summary>
    public static bool TrySetSparse(FileStream fs)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            return DeviceIoControl(
                fs.SafeFileHandle,
                FSCTL_SET_SPARSE,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }
}
