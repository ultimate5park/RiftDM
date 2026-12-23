using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace RiftDM.Engine;

/// <summary>
/// Automatically writes %APPDATA%\RiftDM\com.riftdm.host.json and registers per-user HKCU
/// NativeMessagingHosts keys for Chrome, Microsoft Edge, Brave, and Chromium (no admin required, 100% Native AOT safe).
/// </summary>
public static partial class NativeHostRegistrar
{
    public const string HostName = "com.riftdm.host";
    public const string DefaultExtensionId = "dnmbdiljmelkbohlemefliegngobllim";

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_SET_VALUE = 0x0002;
    private const uint REG_SZ = 1;

    private static readonly string[] BrowserRegistryPaths =
    {
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
        @"Software\Chromium\NativeMessagingHosts\" + HostName,
        @"Software\Vivaldi\NativeMessagingHosts\" + HostName,
        @"Software\Opera Software\NativeMessagingHosts\" + HostName
    };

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

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueEx(
        IntPtr hKey,
        string lpValueName,
        uint reserved,
        uint dwType,
        byte[] lpData,
        uint cbData);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteKeyW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteKey(IntPtr hKey, string lpSubKey);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(IntPtr hKey);

    public static string ManifestPath => Path.Combine(AppSettings.AppDataRoot, HostName + ".json");

    public static string BundledExtensionFolderPath => Path.Combine(AppContext.BaseDirectory, "Extension");

    public static string StoreAccessibleExtensionFolderPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RiftDM", "Extension");

    public static string ExtensionFolderPath =>
        AppSettings.IsStoreBuild && Directory.Exists(StoreAccessibleExtensionFolderPath)
            ? StoreAccessibleExtensionFolderPath
            : BundledExtensionFolderPath;

    /// <summary>
    /// Returns the stable AppExecutionAlias path (%LOCALAPPDATA%\Microsoft\WindowsApps\RiftDM.exe)
    /// when running as a Microsoft Store MSIX package so Chromium Native Messaging and Windows Startup
    /// never break across versioned WindowsApps folder upgrades.
    /// </summary>
    public static string? GetStableHostExecutablePath()
    {
        if (OperatingSystem.IsWindows() && AppSettings.IsStoreBuild)
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    string aliasPath = Path.Combine(localAppData, "Microsoft", "WindowsApps", "RiftDM.exe");
                    if (File.Exists(aliasPath))
                        return aliasPath;
                }
            }
            catch { }
        }

        return Environment.ProcessPath;
    }

    /// <summary>
    /// In Microsoft Store MSIX installs, the WindowsApps install folder is hidden/protected.
    /// Mirrors the bundled Extension folder into a normal user-accessible folder (%LOCALAPPDATA%\RiftDM\Extension)
    /// so users can open/drag it into Chrome, Edge, or Brave if needed.
    /// </summary>
    public static string EnsureAccessibleExtensionFolder(string? sourceDirOverride = null, string? targetDirOverride = null)
    {
        string srcDir = string.IsNullOrWhiteSpace(sourceDirOverride) ? BundledExtensionFolderPath : sourceDirOverride;
        if (!AppSettings.IsStoreBuild && string.IsNullOrWhiteSpace(targetDirOverride))
            return srcDir;

        string dstDir = string.IsNullOrWhiteSpace(targetDirOverride) ? StoreAccessibleExtensionFolderPath : targetDirOverride;
        if (!Directory.Exists(srcDir))
            return Directory.Exists(dstDir) ? dstDir : srcDir;

        try
        {
            string stampPath = Path.Combine(dstDir, ".rift-ext-version");
            string currentVer = AppVersionInfo.GetRuntimeVersion();
            if (File.Exists(stampPath) &&
                File.Exists(Path.Combine(dstDir, "manifest.json")) &&
                string.Equals(File.ReadAllText(stampPath).Trim(), currentVer, StringComparison.OrdinalIgnoreCase))
            {
                return dstDir;
            }

            CopyDirectoryRecursive(srcDir, dstDir);
            File.WriteAllText(stampPath, currentVer);
            return dstDir;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("NativeHost", "Could not mirror Extension folder for Store install.", ex);
            return srcDir;
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
        foreach (string sub in Directory.GetDirectories(sourceDir))
        {
            string name = Path.GetFileName(sub);
            CopyDirectoryRecursive(sub, Path.Combine(destDir, name));
        }
    }

    public static bool RegisterForCurrentUser(string? extraExtensionId = null)
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            string? exePath = GetStableHostExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            Directory.CreateDirectory(AppSettings.AppDataRoot);

            var origins = new List<string>
            {
                $"chrome-extension://{DefaultExtensionId}/"
            };

            if (!string.IsNullOrWhiteSpace(extraExtensionId))
            {
                string cleaned = extraExtensionId.Trim()
                    .Replace("chrome-extension://", "", StringComparison.OrdinalIgnoreCase)
                    .Trim('/');
                if (cleaned.Length == 32 && !string.Equals(cleaned, DefaultExtensionId, StringComparison.OrdinalIgnoreCase))
                {
                    origins.Add($"chrome-extension://{cleaned}/");
                }
            }

            var manifest = new NativeHostManifest
            {
                Name = HostName,
                Description = "RiftDM Native Messaging Host",
                Path = exePath,
                Type = "stdio",
                AllowedOrigins = origins
            };

            string json = JsonSerializer.Serialize(manifest, RiftJsonContext.Default.NativeHostManifest);
            string manifestPath = ManifestPath;
            string tmp = manifestPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, manifestPath, overwrite: true);

            byte[] regBytes = Encoding.Unicode.GetBytes(manifestPath + "\0");
            bool anyOk = false;

            foreach (string keyPath in BrowserRegistryPaths)
            {
                if (RegCreateKeyEx(HKEY_CURRENT_USER, keyPath, 0, null, 0, KEY_SET_VALUE, IntPtr.Zero, out IntPtr hKey, out _) == 0)
                {
                    try
                    {
                        if (RegSetValueEx(hKey, string.Empty, 0, REG_SZ, regBytes, (uint)regBytes.Length) == 0)
                            anyOk = true;
                    }
                    finally
                    {
                        RegCloseKey(hKey);
                    }
                }
            }

            return anyOk;
        }
        catch
        {
            return false;
        }
    }

    public static bool UnregisterForCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            foreach (string keyPath in BrowserRegistryPaths)
            {
                try { RegDeleteKey(HKEY_CURRENT_USER, keyPath); } catch { }
            }

            try
            {
                string manifestPath = ManifestPath;
                if (File.Exists(manifestPath))
                    File.Delete(manifestPath);
            }
            catch { }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
