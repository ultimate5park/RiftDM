using System;
using System.Runtime.InteropServices;
using System.Text;

namespace RiftDM.Engine;

/// <summary>
/// Manages per-user Windows auto-start via HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// using direct Win32 advapi32.dll P/Invoke (zero external NuGet packages, 100% Native AOT safe, no admin required).
/// </summary>
internal static partial class StartupHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RiftDM";

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_READ = 0x20019;
    private const uint KEY_SET_VALUE = 0x0002;
    private const uint REG_SZ = 1;

    [LibraryImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyEx(
        IntPtr hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        IntPtr lpSecurityAttributes,
        out IntPtr phkResult,
        out uint lpdwDisposition);

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueEx(
        IntPtr hKey,
        string lpValueName,
        uint reserved,
        uint dwType,
        byte[] lpData,
        uint cbData);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteValue(
        IntPtr hKey,
        string lpValueName);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        IntPtr lpData,
        ref uint lpcbData);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(IntPtr hKey);

    public static bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (RegOpenKeyEx(HKEY_CURRENT_USER, RunKeyPath, 0, KEY_READ, out IntPtr hKey) != 0)
                return false;
            try
            {
                uint size = 0;
                int rc = RegQueryValueEx(hKey, ValueName, IntPtr.Zero, out _, IntPtr.Zero, ref size);
                return rc == 0 && size > 0;
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows() || AppSettings.IsStoreBuild) return false;

        try
        {
            if (enabled)
            {
                string? exePath = NativeHostRegistrar.GetStableHostExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath)) return false;

                if (RegCreateKeyEx(HKEY_CURRENT_USER, RunKeyPath, 0, null, 0, KEY_SET_VALUE, IntPtr.Zero, out IntPtr hKey, out _) != 0)
                    return false;
                try
                {
                    string cmd = $"\"{exePath}\" --minimized";
                    byte[] bytes = Encoding.Unicode.GetBytes(cmd + "\0");
                    return RegSetValueEx(hKey, ValueName, 0, REG_SZ, bytes, (uint)bytes.Length) == 0;
                }
                finally
                {
                    RegCloseKey(hKey);
                }
            }
            else
            {
                if (RegOpenKeyEx(HKEY_CURRENT_USER, RunKeyPath, 0, KEY_SET_VALUE, out IntPtr hKey) != 0)
                    return true;
                try
                {
                    int rc = RegDeleteValue(hKey, ValueName);
                    return rc == 0 || rc == 2; // 2 = ERROR_FILE_NOT_FOUND
                }
                finally
                {
                    RegCloseKey(hKey);
                }
            }
        }
        catch
        {
            return false;
        }
    }

    public static void SyncPathIfEnabled(bool settingEnabled)
    {
        if (!OperatingSystem.IsWindows() || AppSettings.IsStoreBuild) return;
        if (settingEnabled)
        {
            SetEnabled(true);
        }
    }
}
