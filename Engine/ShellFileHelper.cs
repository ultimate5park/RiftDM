using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace RiftDM.Engine;

/// <summary>
/// Safe Windows shell file, directory, and "Open with..." helper (100% Native AOT compatible, zero VisualBasic dependency).
/// Defaults user-requested file/folder deletions to the Windows Recycle Bin via SHFileOperationW and invokes
/// Windows' documented SHOpenWithDialog API for "Open with..." actions.
/// </summary>
public static partial class ShellFileHelper
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    private const uint OAIF_ALLOW_REGISTRATION = 0x00000001;
    private const uint OAIF_EXEC = 0x00000004;
    private const int HResultCancelled = unchecked((int)0x800704C7);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct OPENASINFO
    {
        public IntPtr pcszFile;
        public IntPtr pcszClass;
        public uint oaifInFlags;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    [LibraryImport("shell32.dll", EntryPoint = "SHOpenWithDialog")]
    private static partial int SHOpenWithDialog(IntPtr hwndParent, ref OPENASINFO poainfo);

    public static bool TryShowOpenWithDialog(string? path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return false;

        string fullPath;
        try { fullPath = Path.GetFullPath(path.Trim()); }
        catch { return false; }

        if (!File.Exists(fullPath))
            return false;

        try
        {
            // SHOpenWithDialog requires an STA thread and blocks until the user selects an app or cancels.
            // Running on a dedicated STA background thread keeps Avalonia's UI thread completely responsive.
            var staThread = new Thread(() =>
            {
                IntPtr filePtr = IntPtr.Zero;
                try
                {
                    filePtr = Marshal.StringToHGlobalUni(fullPath);
                    var info = new OPENASINFO
                    {
                        pcszFile = filePtr,
                        pcszClass = IntPtr.Zero,
                        oaifInFlags = OAIF_ALLOW_REGISTRATION | OAIF_EXEC
                    };
                    int hr = SHOpenWithDialog(IntPtr.Zero, ref info);
                    if (hr != 0 && hr != HResultCancelled)
                    {
                        RiftLogger.Warn("ShellFileHelper", $"SHOpenWithDialog returned HRESULT 0x{unchecked((uint)hr):X8} for '{fullPath}'.");
                    }
                }
                catch (Exception ex)
                {
                    RiftLogger.Warn("ShellFileHelper", $"SHOpenWithDialog failed for '{fullPath}'.", ex);
                }
                finally
                {
                    if (filePtr != IntPtr.Zero)
                        Marshal.FreeHGlobal(filePtr);
                }
            })
            {
                IsBackground = true,
                Name = "RiftDM-OpenWith"
            };
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("ShellFileHelper", $"Failed to launch Open With thread for '{fullPath}'.", ex);
            return false;
        }
    }

    public static bool IsProtectedSystemOrProfileDirectory(string? path, string? defaultSaveDir = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(path.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(normalized)) return true;

        // Protect drive roots (e.g., C:\, D:\) and UNC roots
        string? root = Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(root) || string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
            return true;

        static string Norm(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return string.Empty;
            try { return Path.GetFullPath(p.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return string.Empty; }
        }

        static bool IsSameOrAncestor(string candidate, string protectedPath)
        {
            if (string.IsNullOrEmpty(protectedPath)) return false;
            if (string.Equals(candidate, protectedPath, StringComparison.OrdinalIgnoreCase))
                return true;
            string prefix = candidate + Path.DirectorySeparatorChar;
            return protectedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        Environment.SpecialFolder[] protectedSpecials =
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyMusic,
            Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData
        };

        foreach (var sf in protectedSpecials)
        {
            string sp = Norm(Environment.GetFolderPath(sf));
            if (string.IsNullOrEmpty(sp)) continue;
            if (string.Equals(normalized, sp, StringComparison.OrdinalIgnoreCase))
                return true;
            // Never allow deleting an ancestor of Windows, ProgramFiles, or AppData
            if (sf is Environment.SpecialFolder.Windows or Environment.SpecialFolder.System
                or Environment.SpecialFolder.ProgramFiles or Environment.SpecialFolder.ProgramFilesX86
                or Environment.SpecialFolder.ApplicationData or Environment.SpecialFolder.LocalApplicationData)
            {
                if (IsSameOrAncestor(normalized, sp))
                    return true;
            }
        }

        string downloadsDir = Norm(AppSettings.DefaultDownloadsFolder);
        if (!string.IsNullOrEmpty(downloadsDir) && string.Equals(normalized, downloadsDir, StringComparison.OrdinalIgnoreCase))
            return true;

        string appDataRoot = Norm(AppSettings.AppDataRoot);
        if (IsSameOrAncestor(normalized, appDataRoot))
            return true;

        string configuredDefault = Norm(defaultSaveDir);
        if (IsSameOrAncestor(normalized, configuredDefault))
            return true;

        return false;
    }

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
                    Thread.Sleep(80);
                }
            }
            return false;
        }

        return TrySendPathToRecycleBin(fullPath);
    }

    public static bool TryDeleteDirectory(string? path, bool permanent = false, string? defaultSaveDir = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(fullPath)) return true;
        if (IsProtectedSystemOrProfileDirectory(fullPath, defaultSaveDir))
        {
            RiftLogger.Warn("ShellFileHelper", $"Refused to delete protected directory '{fullPath}'.");
            return false;
        }

        if (permanent || !OperatingSystem.IsWindows())
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (Directory.Exists(fullPath))
                        Directory.Delete(fullPath, recursive: true);
                    return true;
                }
                catch
                {
                    Thread.Sleep(100);
                }
            }
            return false;
        }

        return TrySendPathToRecycleBin(fullPath);
    }

    private static bool TrySendPathToRecycleBin(string fullPath)
    {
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
