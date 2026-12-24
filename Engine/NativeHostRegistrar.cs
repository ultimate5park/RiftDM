using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Manages Chromium Native Messaging host registration for Chrome, Microsoft Edge, Brave,
/// Chromium, Vivaldi, and Opera (100% Native AOT safe, no admin required).
/// - Standard installer/portable builds write %APPDATA%\RiftDM\com.riftdm.host.json and HKCU keys directly.
/// - Microsoft Store MSIX builds (without unvirtualizedResources) stage visible browser bridge files
///   under %USERPROFILE%\.riftdm\ and provide explicit user-triggered Connect / Clean Up .reg helpers.
/// </summary>
public static partial class NativeHostRegistrar
{
    public const string HostName = "com.riftdm.host";
    public const string DefaultExtensionId = "dnmbdiljmelkbohlemefliegngobllim";

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_READ = 0x20019;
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

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteKeyW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteKey(IntPtr hKey, string lpSubKey);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(IntPtr hKey);

    /// <summary>
    /// Non-virtualized per-user folder (%USERPROFILE%\.riftdm) used by Microsoft Store MSIX builds
    /// so external browsers, Registry Editor, and File Explorer can read the Native Messaging manifest,
    /// unpacked Extension folder, and Connect/Disconnect .reg files without unvirtualizedResources.
    /// </summary>
    public static string StoreBridgeRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".riftdm");

    public static string ConnectBrowserRegPath => Path.Combine(StoreBridgeRoot, "Connect-RiftDM-Browsers.reg");

    public static string DisconnectBrowserRegPath => Path.Combine(StoreBridgeRoot, "Disconnect-RiftDM-Browsers.reg");

    public static string ManifestPath => AppSettings.IsStoreBuild
        ? Path.Combine(StoreBridgeRoot, HostName + ".json")
        : Path.Combine(AppSettings.AppDataRoot, HostName + ".json");

    public static string BundledExtensionFolderPath => Path.Combine(AppContext.BaseDirectory, "Extension");

    public static string StoreAccessibleExtensionFolderPath => Path.Combine(StoreBridgeRoot, "Extension");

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
    /// Checks whether at least one Chromium browser NativeMessagingHosts key is registered in HKCU.
    /// In MSIX Store builds (where RiftDM never writes HKCU directly), this reflects whether the user
    /// has imported Connect-RiftDM-Browsers.reg into the real user registry.
    /// </summary>
    public static bool IsNativeHostRegisteredInRegistry()
    {
        if (!OperatingSystem.IsWindows()) return false;

        foreach (string keyPath in BrowserRegistryPaths)
        {
            try
            {
                if (RegOpenKeyEx(HKEY_CURRENT_USER, keyPath, 0, KEY_READ, out IntPtr hKey) == 0)
                {
                    RegCloseKey(hKey);
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    /// <summary>
    /// In Microsoft Store MSIX installs, the WindowsApps install folder is hidden/protected.
    /// Mirrors the bundled Extension folder into a normal user-accessible folder (%USERPROFILE%\.riftdm\Extension)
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

    internal static string BuildConnectBrowsersRegContent(string manifestPath)
    {
        string escaped = manifestPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();
        sb.AppendLine("; Connects Chrome, Microsoft Edge, Brave, Chromium, Vivaldi & Opera to RiftDM");
        foreach (string keyPath in BrowserRegistryPaths)
        {
            sb.AppendLine();
            sb.Append("[HKEY_CURRENT_USER\\").Append(keyPath).AppendLine("]");
            sb.Append("@=\"").Append(escaped).AppendLine("\"");
        }
        return sb.ToString();
    }

    internal static string BuildDisconnectBrowsersRegContent()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();
        sb.AppendLine("; Removes RiftDM Native Messaging entries from Chrome, Edge, Brave, Chromium, Vivaldi & Opera");
        foreach (string keyPath in BrowserRegistryPaths)
        {
            sb.AppendLine();
            sb.Append("[-HKEY_CURRENT_USER\\").Append(keyPath).AppendLine("]");
        }
        return sb.ToString();
    }

    private static void WriteRegFileUtf16(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        // UTF-16 LE with BOM is the native Registry Editor v5.00 encoding (supports Unicode user profile paths)
        File.WriteAllText(path, content, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
    }

    private static bool WriteManifestFile(string manifestPath, string exePath, string? extraExtensionId)
    {
        string? dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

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
        string tmp = manifestPath + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, manifestPath, overwrite: true);
        return true;
    }

    public static bool PrepareStoreBrowserBridgeFiles(string? extraExtensionId = null)
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            string? exePath = GetStableHostExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            Directory.CreateDirectory(StoreBridgeRoot);
            string manifestPath = Path.Combine(StoreBridgeRoot, HostName + ".json");
            WriteManifestFile(manifestPath, exePath, extraExtensionId);
            WriteRegFileUtf16(ConnectBrowserRegPath, BuildConnectBrowsersRegContent(manifestPath));
            WriteRegFileUtf16(DisconnectBrowserRegPath, BuildDisconnectBrowsersRegContent());
            return true;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("NativeHost", "Could not stage Store browser bridge files.", ex);
            return false;
        }
    }

    /// <summary>
    /// Store-edition explicit user action: stages %USERPROFILE%\.riftdm\ bridge files and opens
    /// Connect-RiftDM-Browsers.reg directly so Windows prompts the user (Yes/No). If blocked or
    /// cancelled, falls back to highlighting the .reg file in File Explorer.
    /// </summary>
    public static (bool Prompted, bool OpenedExplorerFallback, string FilePath, string Message) LaunchStoreBrowserConnect(string? extraExtensionId = null)
    {
        EnsureAccessibleExtensionFolder();
        string regPath = ConnectBrowserRegPath;
        if (!PrepareStoreBrowserBridgeFiles(extraExtensionId) || !File.Exists(regPath))
        {
            return (false, false, regPath, "Could not prepare browser connection file in your user folder.");
        }

        try
        {
            var proc = Process.Start(new ProcessStartInfo(regPath)
            {
                UseShellExecute = true,
                WorkingDirectory = StoreBridgeRoot
            });
            if (proc != null)
            {
                return (true, false, regPath, "Click Yes on the Windows prompt to connect Chrome, Edge & Brave.");
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Info("NativeHost", $"Direct .reg launch did not complete ({ex.Message}); falling back to Explorer.");
        }

        bool explorerOpened = TryHighlightInExplorer(regPath);
        string fallbackMsg = explorerOpened
            ? "Opened Connect-RiftDM-Browsers.reg in Explorer — double-click it and choose Yes to connect."
            : $"Open {regPath} and choose Yes to connect Chrome, Edge & Brave.";
        return (false, explorerOpened, regPath, fallbackMsg);
    }

    /// <summary>
    /// Store-edition explicit user action before uninstalling: removes %USERPROFILE%\.riftdm\
    /// bridge files and opens Disconnect-RiftDM-Browsers.reg directly (with Explorer fallback)
    /// to cleanly delete Chromium NativeMessagingHosts keys.
    /// </summary>
    public static (bool Prompted, bool OpenedExplorerFallback, string Message) LaunchStoreBrowserCleanup()
    {
        string regPath = DisconnectBrowserRegPath;
        try
        {
            Directory.CreateDirectory(StoreBridgeRoot);
            WriteRegFileUtf16(regPath, BuildDisconnectBrowsersRegContent());

            // Remove manifest, connect script, and mirrored Extension folder immediately
            TryDeleteFileQuietly(Path.Combine(StoreBridgeRoot, HostName + ".json"));
            TryDeleteFileQuietly(ConnectBrowserRegPath);
            TryDeleteDirectoryQuietly(StoreAccessibleExtensionFolderPath);
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("NativeHost", "Failed to prepare Store browser cleanup.", ex);
            return (false, false, "Could not prepare browser cleanup file.");
        }

        try
        {
            var proc = Process.Start(new ProcessStartInfo(regPath)
            {
                UseShellExecute = true,
                WorkingDirectory = StoreBridgeRoot
            });
            if (proc != null)
            {
                // Once Registry Editor closes, clean up the remaining .reg file and empty .riftdm folder
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (proc.WaitForExit(120_000))
                        {
                            TryDeleteFileQuietly(regPath);
                            TryDeleteDirectoryQuietly(StoreBridgeRoot);
                        }
                    }
                    catch { }
                    finally
                    {
                        try { proc.Dispose(); } catch { }
                    }
                });

                return (true, false, "Click Yes on the Windows prompt to remove browser entries and finish cleanup.");
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Info("NativeHost", $"Direct cleanup .reg launch did not complete ({ex.Message}); falling back to Explorer.");
        }

        bool explorerOpened = TryHighlightInExplorer(regPath);
        string fallbackMsg = explorerOpened
            ? "Cleaned local files & opened Disconnect-RiftDM-Browsers.reg — double-click it to remove browser keys, then delete the folder."
            : $"Local files cleaned. Double-click {regPath} to remove browser keys.";
        return (false, explorerOpened, fallbackMsg);
    }

    private static bool TryHighlightInExplorer(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"/select,\"{filePath}\"")
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    public static bool RegisterForCurrentUser(string? extraExtensionId = null)
    {
        if (!OperatingSystem.IsWindows()) return false;

        // In Microsoft Store MSIX builds (without unvirtualizedResources), only stage visible
        // non-virtualized files silently — never write virtualized HKCU keys or pop UAC at startup.
        if (AppSettings.IsStoreBuild)
        {
            return PrepareStoreBrowserBridgeFiles(extraExtensionId);
        }

        try
        {
            string? exePath = GetStableHostExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            string manifestPath = ManifestPath;
            WriteManifestFile(manifestPath, exePath, extraExtensionId);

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
            if (!AppSettings.IsStoreBuild)
            {
                foreach (string keyPath in BrowserRegistryPaths)
                {
                    try { RegDeleteKey(HKEY_CURRENT_USER, keyPath); } catch { }
                }
            }

            TryDeleteFileQuietly(ManifestPath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
