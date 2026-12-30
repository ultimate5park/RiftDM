using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Pure C#, 100% Native AOT-compatible FTP and FTPS/FTPES downloader built directly on TcpClient + SslStream
/// (avoids deprecated FtpWebRequest). Supports anonymous and authenticated logins, EPSV/PASV passive mode,
/// binary SIZE/REST resume detection, SpeedLimiter throttling, pause/resume, and Mark-of-the-Web tagging.
/// </summary>
public sealed partial class FtpDownloadEngine
{
    private const int NetBufSize = 64 * 1024;
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DataReadTimeout = TimeSpan.FromSeconds(30);

    [GeneratedRegex(@"\((\d+),(\d+),(\d+),(\d+),(\d+),(\d+)\)")]
    private static partial Regex PasvRegex();

    [GeneratedRegex(@"\(\|\|\|(\d+)\|\)")]
    private static partial Regex EpsvRegex();

    internal static bool AllowUntrustedTlsForTests { get; set; }

    public static bool IsFtpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return IsFtpScheme(uri.Scheme);
    }

    public static bool IsFtpScheme(string? scheme) =>
        string.Equals(scheme, "ftp", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scheme, "ftps", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scheme, "ftpes", StringComparison.OrdinalIgnoreCase);

    public static bool IsSecureFtpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, "ftps", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Scheme, "ftpes", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct ParsedFtpTarget(
        string Host,
        int Port,
        string RemotePath,
        string FileName,
        string Username,
        string Password,
        bool ImplicitTls,
        bool ExplicitTls);

    private static ParsedFtpTarget ParseTarget(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || !IsFtpScheme(uri.Scheme))
            throw new ArgumentException("Invalid FTP/FTPS URL.", nameof(url));

        bool isFtps = string.Equals(uri.Scheme, "ftps", StringComparison.OrdinalIgnoreCase);
        bool isFtpes = string.Equals(uri.Scheme, "ftpes", StringComparison.OrdinalIgnoreCase);
        int port = uri.IsDefaultPort
            ? (isFtps ? 990 : 21)
            : uri.Port;
        bool implicitTls = isFtps && (uri.IsDefaultPort || port == 990);
        bool explicitTls = isFtpes || (isFtps && !implicitTls);

        string user = "anonymous";
        string pass = "riftdm@local";
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            int colon = uri.UserInfo.IndexOf(':');
            if (colon >= 0)
            {
                string u = Uri.UnescapeDataString(uri.UserInfo[..colon]);
                string p = Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
                if (!string.IsNullOrEmpty(u)) user = u;
                pass = p;
            }
            else
            {
                string u = Uri.UnescapeDataString(uri.UserInfo);
                if (!string.IsNullOrEmpty(u)) user = u;
                pass = string.Empty;
            }
        }

        string remotePath = Uri.UnescapeDataString(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(remotePath)) remotePath = "/";

        string rawName = Path.GetFileName(remotePath.TrimEnd('/'));
        string safeName = string.IsNullOrWhiteSpace(rawName)
            ? "download.bin"
            : FastEngine.SanitizeFileName(rawName);

        return new ParsedFtpTarget(uri.Host, port, remotePath, safeName, user, pass, implicitTls, explicitTls);
    }

    public static async Task<FileProbeInfo> ProbeAsync(string url, CancellationToken ct = default)
    {
        var target = ParseTarget(url);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ControlTimeout);

        await using var session = await FtpControlSession.ConnectAndLoginAsync(target, timeoutCts.Token).ConfigureAwait(false);
        await session.SendExpectAsync("TYPE I", 200, 299, timeoutCts.Token).ConfigureAwait(false);

        long total = -1;
        var sizeResp = await session.SendCommandAsync($"SIZE {target.RemotePath}", timeoutCts.Token).ConfigureAwait(false);
        if (sizeResp.Code == 213 && long.TryParse(sizeResp.Message.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSize) && parsedSize >= 0)
        {
            total = parsedSize;
        }

        bool supportsResume = false;
        var restResp = await session.SendCommandAsync("REST 0", timeoutCts.Token).ConfigureAwait(false);
        if (restResp.Code == 350)
        {
            supportsResume = true;
        }

        await session.TryQuitAsync().ConfigureAwait(false);
        return new FileProbeInfo(total, supportsResume && total > 0, target.FileName);
    }

    private readonly string _url;
    private readonly string _destPath;
    private readonly string _runId;
    private readonly string _partPath;
    private readonly bool _overwriteExisting;
    private readonly SpeedLimiter _localLimiter = new();
    private readonly object _lk = new();

    private long _total;
    private bool _ranges;
    private long _done;
    private volatile int _active;
    private volatile int _state = (int)EngineState.Idle;
    private CancellationTokenSource? _cts;

    public volatile bool Cancel;
    public volatile bool Paused;
    public volatile string? Error;

    public event Action<EngineState>? StateChanged;

    public EngineState State
    {
        get => (EngineState)_state;
        private set
        {
            int prev = Interlocked.Exchange(ref _state, (int)value);
            if (prev != (int)value)
                StateChanged?.Invoke(value);
        }
    }

    public string? FinalPath { get; private set; }
    public string PartFilePath => _partPath;
    public long Done => Interlocked.Read(ref _done);
    public long Total => Interlocked.Read(ref _total);
    public int Active => _active;
    public bool RangesSupported => _ranges;
    public bool IsSecure { get; }

    public void SetSpeedLimitKBps(int kbps) => _localLimiter.SetLimitKBps(kbps);

    public FtpDownloadEngine(
        string url,
        string destPath,
        long total,
        bool ranges,
        string? existingRunId = null,
        string? existingPartPath = null,
        bool overwriteExisting = false,
        int speedLimitKBps = 0)
    {
        _url = url;
        _destPath = destPath;
        _total = total;
        _ranges = ranges;
        _overwriteExisting = overwriteExisting;
        IsSecure = IsSecureFtpUrl(url);
        _localLimiter.SetLimitKBps(speedLimitKBps);
        _runId = string.IsNullOrWhiteSpace(existingRunId)
            ? Guid.NewGuid().ToString("N")[..12]
            : existingRunId;
        _partPath = string.IsNullOrWhiteSpace(existingPartPath)
            ? $"{_destPath}.{_runId}.rdpart"
            : existingPartPath;
    }

    public void StartFresh() => StartFromOffset(0);

    public void StartFromOffset(long resumeOffset)
    {
        Cancel = false;
        Paused = false;
        Error = null;

        long startOffset = (_ranges && resumeOffset > 0 && File.Exists(_partPath)) ? resumeOffset : 0;
        if (startOffset > 0)
        {
            try
            {
                long existingLen = new FileInfo(_partPath).Length;
                if (existingLen < startOffset) startOffset = existingLen;
            }
            catch
            {
                startOffset = 0;
            }
        }

        Interlocked.Exchange(ref _done, startOffset);

        CancellationToken token;
        lock (_lk)
        {
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            token = _cts.Token;
        }

        _active = 1;
        State = EngineState.Downloading;
        _ = Task.Run(() => RunTransferAsync(startOffset, token));
    }

    public void Pause()
    {
        if (!_ranges) return;
        if (State is EngineState.Paused or EngineState.Completed or EngineState.Cancelled)
            return;

        Paused = true;
        State = EngineState.Pausing;
        CancelToken();
        if (_active == 0)
            State = EngineState.Paused;
    }

    public void Stop()
    {
        Cancel = true;
        Paused = false;
        CancelToken();
        if (_active == 0 && State is EngineState.Paused or EngineState.Idle)
        {
            DeletePartFile();
            State = EngineState.Cancelled;
        }
    }

    public void DeletePartFile()
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (File.Exists(_partPath)) File.Delete(_partPath);
                return;
            }
            catch
            {
                Thread.Sleep(80);
            }
        }
    }

    private void CancelToken()
    {
        CancellationTokenSource? cts;
        lock (_lk) { cts = _cts; }
        try { cts?.Cancel(); } catch { }
    }

    private async Task RunTransferAsync(long startOffset, CancellationToken ct)
    {
        try
        {
            var target = ParseTarget(_url);

            string? destDir = Path.GetDirectoryName(_destPath);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
                long knownTotal = Interlocked.Read(ref _total);
                if (knownTotal > 0)
                    FastEngine.EnsureSufficientDiskSpace(destDir, Math.Max(0, knownTotal - startOffset), "destination");
            }

            string? partDir = Path.GetDirectoryName(_partPath);
            if (!string.IsNullOrEmpty(partDir))
                Directory.CreateDirectory(partDir);

            await using var session = await FtpControlSession.ConnectAndLoginAsync(target, ct).ConfigureAwait(false);
            await session.SendExpectAsync("TYPE I", 200, 299, ct).ConfigureAwait(false);

            if (Interlocked.Read(ref _total) <= 0)
            {
                var sizeResp = await session.SendCommandAsync($"SIZE {target.RemotePath}", ct).ConfigureAwait(false);
                if (sizeResp.Code == 213 && long.TryParse(sizeResp.Message.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sz) && sz >= 0)
                {
                    Interlocked.Exchange(ref _total, sz);
                }
            }

            if (session.IsTls)
            {
                await session.SendCommandAsync("PBSZ 0", ct).ConfigureAwait(false);
                await session.SendCommandAsync("PROT P", ct).ConfigureAwait(false);
            }

            if (startOffset > 0)
            {
                var restResp = await session.SendCommandAsync($"REST {startOffset}", ct).ConfigureAwait(false);
                if (restResp.Code != 350)
                {
                    // Server refused REST — restart from 0 cleanly
                    startOffset = 0;
                    _ranges = false;
                    Interlocked.Exchange(ref _done, 0);
                }
            }

            (string dataHost, int dataPort) = await session.OpenPassiveEndpointAsync(target.Host, ct).ConfigureAwait(false);

            using var dataClient = new TcpClient();
            using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connCts.CancelAfter(ControlTimeout);
                await dataClient.ConnectAsync(dataHost, dataPort, connCts.Token).ConfigureAwait(false);
            }

            var retrResp = await session.SendCommandAsync($"RETR {target.RemotePath}", ct).ConfigureAwait(false);
            if (retrResp.Code is < 100 or >= 200)
            {
                throw new IOException($"FTP RETR failed ({retrResp.Code} {retrResp.Message}).");
            }

            Stream dataStream = dataClient.GetStream();
            SslStream? tlsData = null;
            if (session.IsTls)
            {
                tlsData = new SslStream(dataStream, leaveInnerStreamOpen: false, (_, _, _, errs) =>
                    AllowUntrustedTlsForTests || errs == SslPolicyErrors.None);
                await tlsData.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = target.Host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, ct).ConfigureAwait(false);
                dataStream = tlsData;
            }

            await using (tlsData)
            await using (var fs = new FileStream(
                _partPath,
                startOffset > 0 ? FileMode.OpenOrCreate : FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                128 * 1024,
                useAsync: true))
            {
                if (startOffset > 0)
                {
                    fs.SetLength(startOffset);
                    fs.Position = startOffset;
                }

                byte[] buf = new byte[NetBufSize];
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                while (!Cancel && !Paused && !ct.IsCancellationRequested)
                {
                    int n;
                    readCts.CancelAfter(DataReadTimeout);
                    try
                    {
                        n = await dataStream.ReadAsync(buf, readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!Cancel && !Paused && !ct.IsCancellationRequested)
                    {
                        throw new IOException($"FTP data connection stalled for {DataReadTimeout.TotalSeconds:F0}s.");
                    }
                    readCts.CancelAfter(Timeout.Infinite);

                    if (n <= 0) break;

                    await _localLimiter.ThrottleAsync(n, ct).ConfigureAwait(false);
                    await SpeedLimiter.Global.ThrottleAsync(n, ct).ConfigureAwait(false);
                    await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    Interlocked.Add(ref _done, n);
                }

                await fs.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            try { dataClient.Close(); } catch { }

            if (Cancel)
            {
                DeletePartFile();
                State = EngineState.Cancelled;
                return;
            }

            if (Paused)
            {
                State = EngineState.Paused;
                return;
            }

            // Read transfer-complete reply on control channel (typically 226)
            try
            {
                using var finCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var finResp = await session.ReadResponseAsync(finCts.Token).ConfigureAwait(false);
                if (finResp.Code >= 400)
                    throw new IOException($"FTP transfer error ({finResp.Code} {finResp.Message}).");
            }
            catch (IOException) { throw; }
            catch { }

            await session.TryQuitAsync().ConfigureAwait(false);

            long expected = Interlocked.Read(ref _total);
            long received = Interlocked.Read(ref _done);
            if (expected > 0 && received != expected)
            {
                throw new IOException($"FTP file size mismatch ({received:N0} of {expected:N0} bytes received).");
            }

            State = EngineState.Finalizing;
            string finalTarget = _overwriteExisting ? _destPath : FastEngine.GetUniquePath(_destPath);
            File.Move(_partPath, finalTarget, overwrite: _overwriteExisting);
            MarkOfTheWebHelper.TryApply(finalTarget, RiftLogger.SanitizeUrl(_url));
            FinalPath = finalTarget;
            if (expected <= 0) Interlocked.Exchange(ref _total, received);
            State = EngineState.Completed;
        }
        catch (OperationCanceledException)
        {
            if (Cancel)
            {
                DeletePartFile();
                State = EngineState.Cancelled;
            }
            else if (Paused)
            {
                State = EngineState.Paused;
            }
            else
            {
                DeletePartFile();
                State = EngineState.Cancelled;
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            if (!_ranges) DeletePartFile();
            State = EngineState.Failed;
        }
        finally
        {
            _active = 0;
        }
    }

    private sealed class FtpControlSession : IAsyncDisposable
    {
        private readonly TcpClient _client;
        private Stream _stream;
        private StreamReader _reader;
        private StreamWriter _writer;
        public bool IsTls { get; private set; }

        private FtpControlSession(TcpClient client, Stream stream, bool isTls)
        {
            _client = client;
            _stream = stream;
            IsTls = isTls;
            _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(_stream, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { NewLine = "\r\n" };
        }

        public static async Task<FtpControlSession> ConnectAndLoginAsync(ParsedFtpTarget target, CancellationToken ct)
        {
            var client = new TcpClient();
            try
            {
                using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connCts.CancelAfter(ControlTimeout);
                    await client.ConnectAsync(target.Host, target.Port, connCts.Token).ConfigureAwait(false);
                }

                Stream stream = client.GetStream();
                bool isTls = false;

                if (target.ImplicitTls)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, errs) =>
                        AllowUntrustedTlsForTests || errs == SslPolicyErrors.None);
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = target.Host,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, ct).ConfigureAwait(false);
                    stream = ssl;
                    isTls = true;
                }

                var session = new FtpControlSession(client, stream, isTls);
                var greeting = await session.ReadResponseAsync(ct).ConfigureAwait(false);
                if (greeting.Code is < 200 or >= 300)
                    throw new IOException($"FTP server rejected connection ({greeting.Code} {greeting.Message}).");

                if (target.ExplicitTls && !session.IsTls)
                {
                    var authResp = await session.SendCommandAsync("AUTH TLS", ct).ConfigureAwait(false);
                    if (authResp.Code != 234)
                        throw new IOException($"FTPS AUTH TLS rejected ({authResp.Code} {authResp.Message}).");
                    await session.UpgradeToTlsAsync(target.Host, ct).ConfigureAwait(false);
                }

                var userResp = await session.SendCommandAsync($"USER {SanitizeFtpArg(target.Username)}", ct).ConfigureAwait(false);
                if (userResp.Code == 331)
                {
                    var passResp = await session.SendCommandAsync($"PASS {SanitizeFtpArg(target.Password)}", ct).ConfigureAwait(false);
                    if (passResp.Code is < 200 or >= 300)
                        throw new IOException($"FTP login failed ({passResp.Code} {passResp.Message}).");
                }
                else if (userResp.Code is < 200 or >= 300)
                {
                    throw new IOException($"FTP USER rejected ({userResp.Code} {userResp.Message}).");
                }

                return session;
            }
            catch
            {
                try { client.Dispose(); } catch { }
                throw;
            }
        }

        private static string SanitizeFtpArg(string val) =>
            (val ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);

        private async Task UpgradeToTlsAsync(string targetHost, CancellationToken ct)
        {
            var ssl = new SslStream(_stream, leaveInnerStreamOpen: false, (_, _, _, errs) =>
                AllowUntrustedTlsForTests || errs == SslPolicyErrors.None);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, ct).ConfigureAwait(false);

            _reader.Dispose();
            _writer.Dispose();
            _stream = ssl;
            IsTls = true;
            _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(_stream, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { NewLine = "\r\n" };
        }

        public async Task<(int Code, string Message)> SendCommandAsync(string command, CancellationToken ct)
        {
            await _writer.WriteLineAsync(command.AsMemory(), ct).ConfigureAwait(false);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
            return await ReadResponseAsync(ct).ConfigureAwait(false);
        }

        public async Task SendExpectAsync(string command, int minCode, int maxCode, CancellationToken ct)
        {
            var resp = await SendCommandAsync(command, ct).ConfigureAwait(false);
            if (resp.Code < minCode || resp.Code > maxCode)
                throw new IOException($"FTP command '{command.Split(' ')[0]}' failed ({resp.Code} {resp.Message}).");
        }

        public async Task<(string Host, int Port)> OpenPassiveEndpointAsync(string controlHost, CancellationToken ct)
        {
            var epsv = await SendCommandAsync("EPSV", ct).ConfigureAwait(false);
            if (epsv.Code == 229)
            {
                var m = EpsvRegex().Match(epsv.Message);
                if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ePort) && ePort is > 0 and <= 65535)
                    return (controlHost, ePort);
            }

            var pasv = await SendCommandAsync("PASV", ct).ConfigureAwait(false);
            if (pasv.Code == 227)
            {
                var m = PasvRegex().Match(pasv.Message);
                if (m.Success)
                {
                    int p1 = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
                    int p2 = int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture);
                    int port = (p1 << 8) | p2;
                    string ip = $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}.{m.Groups[4].Value}";
                    // If server reports private/0.0.0.0 PASV IP for a non-loopback host, connect to controlHost
                    string targetHost = (ip == "0.0.0.0") ? controlHost : ip;
                    if (port is > 0 and <= 65535)
                        return (targetHost, port);
                }
            }

            throw new IOException($"FTP passive mode failed (EPSV={epsv.Code}, PASV={pasv.Code}).");
        }

        public async Task<(int Code, string Message)> ReadResponseAsync(CancellationToken ct)
        {
            string? firstLine = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (firstLine == null)
                throw new EndOfStreamException("FTP server closed control connection unexpectedly.");

            if (firstLine.Length < 3 || !int.TryParse(firstLine.AsSpan(0, 3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                throw new IOException($"Unexpected FTP response: {firstLine}");

            if (firstLine.Length >= 4 && firstLine[3] == '-')
            {
                var sb = new StringBuilder(firstLine.Length > 4 ? firstLine[4..] : string.Empty);
                string endPrefix = firstLine[..3] + " ";
                while (true)
                {
                    string? next = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (next == null) break;
                    if (next.StartsWith(endPrefix, StringComparison.Ordinal))
                    {
                        if (next.Length > 4) sb.Append(' ').Append(next[4..]);
                        break;
                    }
                    sb.Append(' ').Append(next.Trim());
                }
                return (code, sb.ToString().Trim());
            }

            return (code, firstLine.Length > 4 ? firstLine[4..].Trim() : string.Empty);
        }

        public async Task TryQuitAsync()
        {
            try
            {
                using var qCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await SendCommandAsync("QUIT", qCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            try { _reader.Dispose(); } catch { }
            try { _writer.Dispose(); } catch { }
            try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { }
            try { _client.Dispose(); } catch { }
        }
    }
}
