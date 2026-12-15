using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RiftDM.Engine;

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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref byte lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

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

    /// <summary>
    /// Clears the NTFS sparse attribute on a completed file once all byte ranges have been written,
    /// avoiding quirks in third-party backup or sync tools that treat sparse files specially.
    /// </summary>
    public static bool TryClearSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows() || handle.IsClosed || handle.IsInvalid)
            return false;

        try
        {
            byte setSparseFlag = 0; // FILE_SET_SPARSE_BUFFER { BOOLEAN SetSparse = FALSE }
            return DeviceIoControl(
                handle,
                FSCTL_SET_SPARSE,
                ref setSparseFlag,
                1,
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
