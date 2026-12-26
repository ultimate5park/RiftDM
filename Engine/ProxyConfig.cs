using System;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;

namespace RiftDM.Engine;

/// <summary>
/// Centralized, thread-safe proxy configuration shared across FastEngine, NativeHlsEngine,
/// YtDlpRunner, SpeedTestRunner, and update checks.
/// Supports System Proxy, Direct (No Proxy), and Manual HTTP / HTTPS / SOCKS5 proxies with
/// DPAPI-encrypted optional credentials (100% Native AOT compatible).
/// </summary>
public static class ProxyConfig
{
    private sealed record Snapshot(
        string Mode,
        string Protocol,
        string Host,
        int Port,
        bool BypassLocal,
        bool UseAuth,
        string Username,
        string Password);

    private static readonly object LockObj = new();
    private static Snapshot _current = new("System", "HTTP", string.Empty, 8080, true, false, string.Empty, string.Empty);

    public static event Action? Changed;

    public static string CurrentMode
    {
        get { lock (LockObj) return _current.Mode; }
    }

    public static void Apply(AppSettingsData? settings)
    {
        if (settings == null) return;

        string mode = NormalizeMode(settings.ProxyMode);
        string proto = NormalizeProtocol(settings.ProxyProtocol);
        string host = CleanHost(settings.ProxyHost);
        int port = Math.Clamp(settings.ProxyPort <= 0 ? 8080 : settings.ProxyPort, 1, 65535);
        bool bypassLocal = settings.ProxyBypassLocal;
        bool useAuth = settings.ProxyUseAuth;
        string user = (settings.ProxyUsername ?? string.Empty).Trim();
        string pass = useAuth ? (CookieProtector.Unprotect(settings.ProxyPasswordEncrypted) ?? string.Empty) : string.Empty;

        var next = new Snapshot(mode, proto, host, port, bypassLocal, useAuth, user, pass);
        bool changed;
        lock (LockObj)
        {
            changed = !Equals(_current, next);
            _current = next;
        }

        if (changed)
        {
            RiftLogger.Info("Proxy", $"Applied proxy configuration: {BuildSanitizedSummary()}");
            Changed?.Invoke();
        }
    }

    public static string NormalizeMode(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "direct" or "none" or "off" => "Direct",
        "manual" or "custom" => "Manual",
        _ => "System"
    };

    public static string NormalizeProtocol(string? protocol) => (protocol ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "HTTPS" => "HTTPS",
        "SOCKS5" or "SOCKS5H" => "SOCKS5",
        _ => "HTTP"
    };

    private static string CleanHost(string? rawHost)
    {
        string h = (rawHost ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(h)) return string.Empty;

        // Strip accidental scheme if user pasted "http://127.0.0.1"
        int schemeIdx = h.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
            h = h[(schemeIdx + 3)..];

        int slashIdx = h.IndexOf('/');
        if (slashIdx >= 0)
            h = h[..slashIdx];

        return h.Trim();
    }

    public static void ApplyToHandler(SocketsHttpHandler handler)
    {
        Snapshot snap;
        lock (LockObj) { snap = _current; }

        if (snap.Mode == "Direct")
        {
            handler.UseProxy = false;
            handler.Proxy = null;
            return;
        }

        if (snap.Mode == "Manual" && TryBuildProxyUri(snap, includeCredentials: false, out Uri? proxyUri))
        {
            var wp = new WebProxy(proxyUri!)
            {
                BypassProxyOnLocal = snap.BypassLocal
            };

            if (snap.UseAuth && !string.IsNullOrEmpty(snap.Username))
            {
                wp.Credentials = new NetworkCredential(snap.Username, snap.Password);
            }

            handler.UseProxy = true;
            handler.Proxy = wp;
            return;
        }

        // System proxy (Windows OS proxy / HTTP_PROXY / HTTPS_PROXY environment variables)
        handler.UseProxy = true;
        handler.Proxy = null;
    }

    public static SocketsHttpHandler CreateDefaultHandler(int maxConnectionsPerServer = 32, TimeSpan? connectTimeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = maxConnectionsPerServer,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AllowAutoRedirect = true,
            UseCookies = false
        };
        ApplyToHandler(handler);
        return handler;
    }

    /// <summary>
    /// Returns whether to pass `--proxy <value>` to yt-dlp.
    /// - System: omit flag so yt-dlp uses system/environment proxy.
    /// - Direct: pass `--proxy ""` so yt-dlp bypasses any system/environment proxy.
    /// - Manual: pass `--proxy scheme://[user:pass@]host:port` with URL-encoded credentials.
    /// </summary>
    public static (bool ShouldPassFlag, string Value) GetYtDlpProxyArgument()
    {
        Snapshot snap;
        lock (LockObj) { snap = _current; }

        if (snap.Mode == "Direct")
            return (true, string.Empty);

        if (snap.Mode == "Manual" && TryBuildProxyUriString(snap, includeCredentials: true, out string uriStr))
            return (true, uriStr);

        return (false, string.Empty);
    }

    public static bool HasManualProxyCredentials()
    {
        Snapshot snap;
        lock (LockObj) { snap = _current; }
        return snap.Mode == "Manual" && snap.UseAuth && !string.IsNullOrWhiteSpace(snap.Host) && !string.IsNullOrEmpty(snap.Username);
    }

    public static void ApplyYtDlpProxyArgs(Collection<string> args)
    {
        var (shouldPass, value) = GetYtDlpProxyArgument();
        if (shouldPass)
        {
            args.Add("--proxy");
            args.Add(value);
        }
    }

    public static string BuildSanitizedSummary()
    {
        Snapshot snap;
        lock (LockObj) { snap = _current; }

        if (snap.Mode == "Direct") return "Direct (No Proxy)";
        if (snap.Mode == "Manual" && !string.IsNullOrWhiteSpace(snap.Host))
            return $"{snap.Protocol}://{snap.Host}:{snap.Port}" + (snap.UseAuth ? " (auth)" : string.Empty);
        return "System Proxy";
    }

    private static bool TryBuildProxyUri(Snapshot snap, bool includeCredentials, out Uri? uri)
    {
        uri = null;
        if (!TryBuildProxyUriString(snap, includeCredentials, out string raw))
            return false;
        return Uri.TryCreate(raw, UriKind.Absolute, out uri);
    }

    private static bool TryBuildProxyUriString(Snapshot snap, bool includeCredentials, out string uriString)
    {
        uriString = string.Empty;
        if (string.IsNullOrWhiteSpace(snap.Host)) return false;

        string scheme = snap.Protocol switch
        {
            "HTTPS" => "https",
            "SOCKS5" => "socks5",
            _ => "http"
        };

        // Bracket raw IPv6 literals (e.g. ::1)
        string hostPart = snap.Host.Contains(':') && !snap.Host.StartsWith('[')
            ? $"[{snap.Host}]"
            : snap.Host;

        if (includeCredentials && snap.UseAuth && !string.IsNullOrEmpty(snap.Username))
        {
            string u = Uri.EscapeDataString(snap.Username);
            string p = Uri.EscapeDataString(snap.Password ?? string.Empty);
            uriString = $"{scheme}://{u}:{p}@{hostPart}:{snap.Port}";
        }
        else
        {
            uriString = $"{scheme}://{hostPart}:{snap.Port}";
        }

        return true;
    }
}
