using System;
using System.IO;
using System.Runtime.InteropServices;

namespace RiftDM.Engine;

/// <summary>
/// Safe Windows shell file deletion helper (100% Native AOT compatible, zero VisualBasic dependency).
/// Defaults user-requested deletions to the Windows Recycle Bin via SHFileOperationW.
/// </summary>
public static partial class ShellFileHelper
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    public static bool TryDeleteFile(string? path, bool permanent = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { return false; }

        if (!File.Exists(fullPath)) return true;

        if (permanent || !OperatingSystem.IsWindows())
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    File.Delete(fullPath);
                    return true;
                }
                catch
                {
                    System.Threading.Thread.Sleep(80);
                }
            }
            return false;
        }

        // Double-null-terminated UTF-16 string required by SHFileOperationW
        IntPtr fromPtr = IntPtr.Zero;
        try
        {
            fromPtr = Marshal.StringToHGlobalUni(fullPath + "\0");
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                pFrom = fromPtr,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
            };
            int res = SHFileOperationW(ref op);
            return res == 0 && op.fAnyOperationsAborted == 0;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("ShellFileHelper", $"Recycle Bin delete failed for '{fullPath}'.", ex);
            return false;
        }
        finally
        {
            if (fromPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(fromPtr);
        }
    }
}
