using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace RiftDM.Engine;

public enum BrowserKind
{
    Chrome,
    Edge,
    Brave,
    Vivaldi,
    Opera
}

public sealed record DetectedBrowser(
    BrowserKind Kind,
    string DisplayName,
    string ExecutablePath,
    string ExtensionsPageUrl,
    bool IsDefault);

public sealed record BrowserInstallResult(
    bool Success,
    List<string> OpenedBrowsers,
    bool ClipboardCopied,
    bool UsedStoreAutoInstall,
    string ExtensionFolderPath,
    string Summary,
    string ExtensionsPageUrl = "chrome://extensions");

/// <summary>
/// Detects installed Chromium browsers on Windows, identifies the user's default browser,
/// supports future Chrome Web Store / Microsoft Edge Add-ons auto-install registry keys,
/// and provides a 1-click smart guided setup flow (100% Native AOT compatible).
/// </summary>
public static partial class BrowserExtensionHelper
{
    // Populate these IDs if/when RiftDM is published to Chrome Web Store or Microsoft Edge Add-ons
    // to automatically trigger native browser "Enable Extension" prompts via External Extensions registry keys.
    internal const string ChromeWebStoreExtensionId = "";
    internal const string EdgeAddonsExtensionId = "";

    private const string ChromeStoreUpdateUrl = "https://clients2.google.com/service/update2/crx";
    private const string EdgeStoreUpdateUrl = "https://edge.microsoft.com/extensionwebstorebase/v1/crx";

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_READ = 0x20019;
    private const uint KEY_SET_VALUE = 0x0002;
    private const uint REG_SZ = 1;
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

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

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        byte[]? lpData,
        ref uint lpcbData);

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

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr hWndNewOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    private const int SW_RESTORE = 9;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    private static string GetBrowserProcessName(BrowserKind kind) => kind switch
    {
        BrowserKind.Edge => "msedge",
        BrowserKind.Brave => "brave",
        BrowserKind.Vivaldi => "vivaldi",
        BrowserKind.Opera => "opera",
        _ => "chrome"
    };

    private static bool TryBringBrowserToFront(BrowserKind kind)
    {
        if (!OperatingSystem.IsWindows()) return false;
        string procName = GetBrowserProcessName(kind);
        Process[] procs;
        try { procs = Process.GetProcessesByName(procName); }
        catch { return false; }

        bool brought = false;
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (brought) continue;
                    IntPtr hWnd = p.MainWindowHandle;
                    if (hWnd == IntPtr.Zero) continue;

                    if (IsIconic(hWnd))
                        ShowWindow(hWnd, SW_RESTORE);
                    SetForegroundWindow(hWnd);
                    brought = true;
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }
        return brought;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalLock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalFree(IntPtr hMem);

    public static string ResolveExtensionsPageUrl(BrowserKind kind) => kind switch
    {
        BrowserKind.Edge => "edge://extensions/",
        BrowserKind.Brave => "brave://extensions/",
        BrowserKind.Vivaldi => "vivaldi://extensions/",
        BrowserKind.Opera => "opera://extensions/",
        _ => "chrome://extensions/"
    };

    public static BrowserKind? ParseDefaultBrowserKindFromProgId(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId)) return null;
        string p = progId.Trim();
        if (p.StartsWith("MSEdge", StringComparison.OrdinalIgnoreCase)) return BrowserKind.Edge;
        if (p.StartsWith("ChromeHTML", StringComparison.OrdinalIgnoreCase) || p.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return BrowserKind.Chrome;
        if (p.StartsWith("BraveHTML", StringComparison.OrdinalIgnoreCase) || p.Contains("Brave", StringComparison.OrdinalIgnoreCase)) return BrowserKind.Brave;
        if (p.StartsWith("Vivaldi", StringComparison.OrdinalIgnoreCase)) return BrowserKind.Vivaldi;
        if (p.StartsWith("Opera", StringComparison.OrdinalIgnoreCase)) return BrowserKind.Opera;
        return null;
    }

    public static BrowserKind? GetDefaultChromiumBrowserKind()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string? progId = TryReadHkcuString(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice", "ProgId")
            ?? TryReadHkcuString(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice", "ProgId");
        return ParseDefaultBrowserKindFromProgId(progId);
    }

    public static List<DetectedBrowser> DetectInstalledBrowsers()
    {
        var result = new List<DetectedBrowser>();
        if (!OperatingSystem.IsWindows()) return result;

        BrowserKind? defaultKind = GetDefaultChromiumBrowserKind();

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var specs = new (BrowserKind Kind, string Name, string[] RelativePaths)[]
        {
            (BrowserKind.Edge, "Microsoft Edge", new[]
            {
                Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(local, "Microsoft", "Edge", "Application", "msedge.exe")
            }),
            (BrowserKind.Chrome, "Google Chrome", new[]
            {
                Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe")
            }),
            (BrowserKind.Brave, "Brave", new[]
            {
                Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(pf86, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe")
            }),
            (BrowserKind.Vivaldi, "Vivaldi", new[]
            {
                Path.Combine(local, "Vivaldi", "Application", "vivaldi.exe"),
                Path.Combine(pf, "Vivaldi", "Application", "vivaldi.exe")
            }),
            (BrowserKind.Opera, "Opera", new[]
            {
                Path.Combine(local, "Programs", "Opera", "opera.exe"),
                Path.Combine(local, "Programs", "Opera GX", "opera.exe"),
                Path.Combine(pf, "Opera", "opera.exe")
            })
        };

        foreach (var (kind, name, paths) in specs)
        {
            string? found = paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
            if (found != null)
            {
                result.Add(new DetectedBrowser(
                    kind,
                    name,
                    found,
                    ResolveExtensionsPageUrl(kind),
                    defaultKind == kind));
            }
        }

        // Put the user's default browser first
        result.Sort((a, b) =>
        {
            if (a.IsDefault != b.IsDefault) return a.IsDefault ? -1 : 1;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        return result;
    }

    /// <summary>
    /// Runs RiftDM's smart browser extension setup:
    /// 1. Ensures Native Messaging host registration is active for Chrome/Edge/Brave/Chromium.
    /// 2. If official Store extension IDs are configured, opens the 1-click store listing URL.
    /// 3. Otherwise (manual/unpacked), avoids spawning broken chrome://extensions CLI windows;
    ///    copies the browser's extensions page URL to clipboard and highlights the Extension folder in Explorer.
    /// </summary>
    public static BrowserInstallResult InstallExtension(string? target = "default", string? extraExtensionId = null)
    {
        NativeHostRegistrar.RegisterForCurrentUser(extraExtensionId);

        string extDir = NativeHostRegistrar.ExtensionFolderPath;
        if (!Directory.Exists(extDir))
            extDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var detected = DetectInstalledBrowsers();
        var targets = SelectTargetBrowsers(detected, target);
        var primary = targets.FirstOrDefault();
        string extPageUrl = (primary != null ? ResolveExtensionsPageUrl(primary.Kind) : "chrome://extensions/").TrimEnd('/');

        bool usedStoreAuto = TryRegisterStoreExternalExtensions(targets);
        var opened = new List<string>();

        if (usedStoreAuto && primary != null)
        {
            string? storeUrl = primary.Kind == BrowserKind.Edge && !string.IsNullOrWhiteSpace(EdgeAddonsExtensionId)
                ? $"https://microsoftedge.microsoft.com/addons/detail/{EdgeAddonsExtensionId}"
                : (!string.IsNullOrWhiteSpace(ChromeWebStoreExtensionId)
                    ? $"https://chromewebstore.google.com/detail/{ChromeWebStoreExtensionId}"
                    : null);

            if (!string.IsNullOrWhiteSpace(storeUrl))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(storeUrl) { UseShellExecute = true });
                    opened.Add(primary.DisplayName);
                }
                catch (Exception ex)
                {
                    RiftLogger.Warn("BrowserExt", $"Failed to open store page for {primary.DisplayName}.", ex);
                }
            }

            return new BrowserInstallResult(
                Success: opened.Count > 0 || usedStoreAuto,
                OpenedBrowsers: opened,
                ClipboardCopied: false,
                UsedStoreAutoInstall: true,
                ExtensionFolderPath: extDir,
                Summary: opened.Count > 0
                    ? $"Opened extension store listing for {string.Join(", ", opened)} — click Add/Enable in your browser."
                    : "Registered store extension — restart your browser and click Enable when prompted.",
                ExtensionsPageUrl: extPageUrl);
        }

        // Copy Extension folder path to clipboard.
        // If the browser is already running, bring its existing window to the front (no new tab/window);
        // otherwise launch it with the extensions page URL. Never opens File Explorer.
        bool copied = TryCopyTextToClipboard(extDir);
        bool broughtExisting = false;

        if (primary != null)
        {
            broughtExisting = TryBringBrowserToFront(primary.Kind);
            if (broughtExisting)
            {
                opened.Add(primary.DisplayName);
            }
            else
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = primary.ExecutablePath,
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add(primary.ExtensionsPageUrl);
                    Process.Start(psi);
                    opened.Add(primary.DisplayName);
                }
                catch (Exception ex)
                {
                    RiftLogger.Warn("BrowserExt", $"Failed to launch {primary.DisplayName}.", ex);
                }
            }
        }

        string summary;
        if (broughtExisting && primary != null)
        {
            summary = copied
                ? $"Extension path copied & brought {primary.DisplayName} to front. Open {extPageUrl} → Developer mode → Load unpacked → Ctrl+V."
                : $"Brought {primary.DisplayName} to front. Open {extPageUrl} → Developer mode → Load unpacked.";
        }
        else if (opened.Count > 0)
        {
            summary = copied
                ? $"Extension path copied & opened {string.Join(", ", opened)}. Go to {extPageUrl} → Developer mode → Load unpacked → Ctrl+V."
                : $"Opened {string.Join(", ", opened)}. Go to {extPageUrl} → Developer mode → Load unpacked.";
        }
        else
        {
            summary = copied
                ? $"Extension path copied. Open {extPageUrl}, enable Developer mode, and paste (Ctrl+V) in Load unpacked."
                : $"Open {extPageUrl}, enable Developer mode, and select: {extDir}";
        }

        return new BrowserInstallResult(
            Success: opened.Count > 0 || Directory.Exists(extDir),
            OpenedBrowsers: opened,
            ClipboardCopied: copied,
            UsedStoreAutoInstall: false,
            ExtensionFolderPath: extDir,
            Summary: summary,
            ExtensionsPageUrl: extPageUrl);
    }

    private static List<DetectedBrowser> SelectTargetBrowsers(List<DetectedBrowser> detected, string? target)
    {
        if (detected.Count == 0) return new List<DetectedBrowser>();

        string t = (target ?? "default").Trim();
        if (t.Equals("all", StringComparison.OrdinalIgnoreCase))
            return detected;

        if (t.Equals("default", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(t))
        {
            var def = detected.FirstOrDefault(b => b.IsDefault) ?? detected[0];
            return new List<DetectedBrowser> { def };
        }

        var exact = detected.FirstOrDefault(b =>
            b.Kind.ToString().Equals(t, StringComparison.OrdinalIgnoreCase) ||
            b.DisplayName.Equals(t, StringComparison.OrdinalIgnoreCase));

        return exact != null ? new List<DetectedBrowser> { exact } : new List<DetectedBrowser> { detected[0] };
    }

    private static bool TryRegisterStoreExternalExtensions(List<DetectedBrowser> targets)
    {
        if (!OperatingSystem.IsWindows()) return false;
        bool registeredAny = false;

        foreach (var b in targets)
        {
            if (b.Kind == BrowserKind.Edge && !string.IsNullOrWhiteSpace(EdgeAddonsExtensionId))
            {
                if (TryWriteHkcuString($@"Software\Microsoft\Edge\Extensions\{EdgeAddonsExtensionId}", "update_url", EdgeStoreUpdateUrl))
                    registeredAny = true;
            }
            else if (b.Kind is BrowserKind.Chrome or BrowserKind.Brave && !string.IsNullOrWhiteSpace(ChromeWebStoreExtensionId))
            {
                string keyPath = b.Kind == BrowserKind.Brave
                    ? $@"Software\BraveSoftware\Brave-Browser\Extensions\{ChromeWebStoreExtensionId}"
                    : $@"Software\Google\Chrome\Extensions\{ChromeWebStoreExtensionId}";
                if (TryWriteHkcuString(keyPath, "update_url", ChromeStoreUpdateUrl))
                    registeredAny = true;
            }
        }

        return registeredAny;
    }

    public static void UnregisterStoreExternalExtensions()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(EdgeAddonsExtensionId))
            {
                try { RegDeleteKey(HKEY_CURRENT_USER, $@"Software\Microsoft\Edge\Extensions\{EdgeAddonsExtensionId}"); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(ChromeWebStoreExtensionId))
            {
                try { RegDeleteKey(HKEY_CURRENT_USER, $@"Software\Google\Chrome\Extensions\{ChromeWebStoreExtensionId}"); } catch { }
                try { RegDeleteKey(HKEY_CURRENT_USER, $@"Software\BraveSoftware\Brave-Browser\Extensions\{ChromeWebStoreExtensionId}"); } catch { }
            }
        }
        catch { }
    }

    public static bool TryCopyTextToClipboard(string text)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(text))
            return false;

        try
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(text + "\0");
            if (!OpenClipboard(IntPtr.Zero))
                return false;

            try
            {
                EmptyClipboard();
                IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)utf16.Length);
                if (hMem == IntPtr.Zero)
                    return false;

                IntPtr ptr = GlobalLock(hMem);
                if (ptr == IntPtr.Zero)
                {
                    GlobalFree(hMem);
                    return false;
                }

                try
                {
                    Marshal.Copy(utf16, 0, ptr, utf16.Length);
                }
                finally
                {
                    GlobalUnlock(hMem);
                }

                if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
                {
                    GlobalFree(hMem);
                    return false;
                }

                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        catch
        {
            return false;
        }
    }

    private static string? TryReadHkcuString(string subKey, string valueName)
    {
        try
        {
            if (RegOpenKeyEx(HKEY_CURRENT_USER, subKey, 0, KEY_READ, out IntPtr hKey) != 0)
                return null;
            try
            {
                uint size = 0;
                if (RegQueryValueEx(hKey, valueName, IntPtr.Zero, out uint type, null, ref size) != 0 || size == 0 || type != REG_SZ)
                    return null;

                byte[] buf = new byte[size];
                if (RegQueryValueEx(hKey, valueName, IntPtr.Zero, out _, buf, ref size) != 0)
                    return null;

                return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool TryWriteHkcuString(string subKey, string valueName, string value)
    {
        try
        {
            if (RegCreateKeyEx(HKEY_CURRENT_USER, subKey, 0, null, 0, KEY_SET_VALUE, IntPtr.Zero, out IntPtr hKey, out _) != 0)
                return false;
            try
            {
                byte[] bytes = Encoding.Unicode.GetBytes(value + "\0");
                return RegSetValueEx(hKey, valueName, 0, REG_SZ, bytes, (uint)bytes.Length) == 0;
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
}
