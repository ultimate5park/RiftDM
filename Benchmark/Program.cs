using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FluxBench;

/// <summary>
/// Local HTTP/1.1 Range benchmark server for comparing FluxDM vs IDM under controlled conditions:
/// - Per-connection bandwidth cap (--kbps-per-conn)
/// - First-byte response latency (--latency-ms)
/// - Simulated slow/stalled connections (--stall-every)
/// Usage:
///   dotnet run -- --port 8787 --size-mb 256 --kbps-per-conn 400 --latency-ms 40 --stall-every 6
/// Then test http://127.0.0.1:8787/testfile.bin in both FluxDM and IDM (median of 5 runs).
/// </summary>
internal static class Program
{
    private static int _port = 8787;
    private static long _fileSize = 256L * 1024 * 1024;
    private static int _kbpsPerConn = 0; // 0 = unlimited (measures disk/direct-write finish time)
    private static int _latencyMs = 20;
    private static int _stallEvery = 0;  // 0 = disabled; N = every Nth request throttles to 15 KB/s
    private static int _requestCounter;

    public static async Task Main(string[] args)
    {
        ParseArgs(args);

        var listener = new TcpListener(IPAddress.Loopback, _port);
        listener.Start(128);

        Console.WriteLine("=======================================================");
        Console.WriteLine(" FluxDM Local Benchmark Server");
        Console.WriteLine("=======================================================");
        Console.WriteLine($" URL             : http://127.0.0.1:{_port}/testfile.bin");
        Console.WriteLine($" Virtual Size    : {_fileSize / (1024 * 1024)} MB ({_fileSize:N0} bytes)");
        Console.WriteLine($" Per-Conn Cap    : {(_kbpsPerConn > 0 ? $"{_kbpsPerConn} KB/s" : "Unlimited")}");
        Console.WriteLine($" Response Delay  : {_latencyMs} ms");
        Console.WriteLine($" Stall Simulation: {(_stallEvery > 0 ? $"Every {_stallEvery}th connection throttled to 15 KB/s" : "Off")}");
        Console.WriteLine(" Press Ctrl+C to stop.");
        Console.WriteLine("=======================================================");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            listener.Stop();
        };

        while (!cts.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cts.Token);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, cts.Token));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (cts.IsCancellationRequested) break;
            }
        }
    }

    private static async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (NetworkStream net = client.GetStream())
        {
            byte[] headerBuf = new byte[8192];
            byte[] payload = new byte[64 * 1024];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i & 0xFF);

            while (!ct.IsCancellationRequested)
            {
                string? requestText = await ReadHttpHeaderAsync(net, headerBuf, ct);
                if (string.IsNullOrEmpty(requestText))
                    return;

                string[] lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                string[] reqParts = lines[0].Split(' ');
                string method = reqParts.Length > 0 ? reqParts[0].ToUpperInvariant() : "GET";

                long rangeStart = 0;
                long rangeEnd = _fileSize - 1;
                bool hasRange = false;
                bool closeRequested = false;

                foreach (string line in lines)
                {
                    if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = line["Range:".Length..].Trim();
                        if (val.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                        {
                            string spec = val["bytes=".Length..];
                            int dash = spec.IndexOf('-');
                            if (dash >= 0)
                            {
                                string sPart = spec[..dash].Trim();
                                string ePart = spec[(dash + 1)..].Trim();
                                if (long.TryParse(sPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long rs))
                                {
                                    rangeStart = rs;
                                    rangeEnd = (!string.IsNullOrEmpty(ePart) && long.TryParse(ePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long re))
                                        ? Math.Min(re, _fileSize - 1)
                                        : _fileSize - 1;
                                    hasRange = true;
                                }
                            }
                        }
                    }
                    else if (line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) &&
                             line.Contains("close", StringComparison.OrdinalIgnoreCase))
                    {
                        closeRequested = true;
                    }
                }

                if (_latencyMs > 0)
                {
                    await Task.Delay(_latencyMs, ct);
                }

                int reqNum = Interlocked.Increment(ref _requestCounter);
                bool isStalled = _stallEvery > 0 && (reqNum % _stallEvery == 0);
                int effectiveKbps = isStalled ? 15 : _kbpsPerConn;

                if (rangeStart < 0 || rangeStart >= _fileSize || rangeEnd < rangeStart)
                {
                    string err =
                        "HTTP/1.1 416 Range Not Satisfiable\r\n" +
                        $"Content-Range: bytes */{_fileSize}\r\n" +
                        "Content-Length: 0\r\n" +
                        "Connection: close\r\n\r\n";
                    await net.WriteAsync(Encoding.ASCII.GetBytes(err), ct);
                    return;
                }

                long contentLength = rangeEnd - rangeStart + 1;
                var sb = new StringBuilder();
                if (hasRange)
                {
                    sb.Append("HTTP/1.1 206 Partial Content\r\n");
                    sb.Append($"Content-Range: bytes {rangeStart}-{rangeEnd}/{_fileSize}\r\n");
                }
                else
                {
                    sb.Append("HTTP/1.1 200 OK\r\n");
                }

                sb.Append("Accept-Ranges: bytes\r\n");
                sb.Append("Content-Type: application/octet-stream\r\n");
                sb.Append("Content-Disposition: attachment; filename=\"testfile.bin\"\r\n");
                sb.Append($"Content-Length: {contentLength}\r\n");
                sb.Append(closeRequested ? "Connection: close\r\n\r\n" : "Connection: keep-alive\r\n\r\n");

                await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);

                if (method != "HEAD")
                {
                    long remaining = contentLength;
                    var sw = Stopwatch.StartNew();
                    long sentSincePace = 0;

                    while (remaining > 0 && !ct.IsCancellationRequested)
                    {
                        int chunk = (int)Math.Min(payload.Length, remaining);
                        await net.WriteAsync(payload.AsMemory(0, chunk), ct);
                        remaining -= chunk;
                        sentSincePace += chunk;

                        if (effectiveKbps > 0)
                        {
                            double expectedMs = (sentSincePace / 1024.0) / effectiveKbps * 1000.0;
                            double elapsedMs = sw.Elapsed.TotalMilliseconds;
                            if (expectedMs > elapsedMs)
                            {
                                int sleepMs = (int)(expectedMs - elapsedMs);
                                if (sleepMs > 0)
                                    await Task.Delay(sleepMs, ct);
                            }
                            if (sw.ElapsedMilliseconds >= 1000)
                            {
                                sw.Restart();
                                sentSincePace = 0;
                            }
                        }
                    }
                }

                await net.FlushAsync(ct);
                if (closeRequested) return;
            }
        }
    }

    private static async Task<string?> ReadHttpHeaderAsync(NetworkStream net, byte[] buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await net.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
            if (n <= 0) return null;
            total += n;

            for (int i = 3; i < total; i++)
            {
                if (buf[i - 3] == '\r' && buf[i - 2] == '\n' && buf[i - 1] == '\r' && buf[i] == '\n')
                {
                    return Encoding.ASCII.GetString(buf, 0, i + 1);
                }
            }
        }
        return null;
    }

    private static void ParseArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out int p))
                _port = p;
            else if (args[i] == "--size-mb" && i + 1 < args.Length && long.TryParse(args[++i], out long mb))
                _fileSize = Math.Max(1, mb) * 1024 * 1024;
            else if (args[i] == "--kbps-per-conn" && i + 1 < args.Length && int.TryParse(args[++i], out int kbps))
                _kbpsPerConn = Math.Max(0, kbps);
            else if (args[i] == "--latency-ms" && i + 1 < args.Length && int.TryParse(args[++i], out int lat))
                _latencyMs = Math.Max(0, lat);
            else if (args[i] == "--stall-every" && i + 1 < args.Length && int.TryParse(args[++i], out int st))
                _stallEvery = Math.Max(0, st);
        }
    }
}
