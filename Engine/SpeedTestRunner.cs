using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDM.Engine;

public readonly record struct SpeedTestResult(bool Success, double DownloadMbps, double UploadMbps, string? Error);

/// <summary>
/// Strictly on-demand internet bandwidth test (never runs automatically in the background).
/// Uses Cloudflare's public speed test endpoints with bounded data transfer and timeouts.
/// </summary>
public static class SpeedTestRunner
{
    private const int DownloadBytesTarget = 10 * 1024 * 1024; // 10 MB burst (capped at 7s)
    private const int UploadBytesTarget = 2 * 1024 * 1024;    // 2 MB burst (capped at 7s)

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static async Task<SpeedTestResult> RunAsync(Action<string>? onStatus, CancellationToken ct)
    {
        try
        {
            onStatus?.Invoke("Testing download...");
            double downMbps = await MeasureDownloadMbpsAsync(ct).ConfigureAwait(false);

            onStatus?.Invoke($"↓ {downMbps:F1} Mbps  Testing upload...");
            double upMbps = await MeasureUploadMbpsAsync(ct).ConfigureAwait(false);

            return new SpeedTestResult(true, downMbps, upMbps, null);
        }
        catch (OperationCanceledException)
        {
            return new SpeedTestResult(false, 0, 0, "Cancelled");
        }
        catch (Exception ex)
        {
            FluxLogger.Warn("SpeedTest", "Speed test failed.", ex);
            return new SpeedTestResult(false, 0, 0, ex.Message);
        }
    }

    private static async Task<double> MeasureDownloadMbpsAsync(CancellationToken ct)
    {
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        phaseCts.CancelAfter(TimeSpan.FromSeconds(7));

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://speed.cloudflare.com/__down?bytes={DownloadBytesTarget}");
        req.Headers.TryAddWithoutValidation("User-Agent", FastEngine.DefaultUserAgent);

        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, phaseCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(phaseCts.Token).ConfigureAwait(false);
        byte[] buf = new byte[128 * 1024];
        long totalRead = 0;
        var sw = Stopwatch.StartNew();

        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf, phaseCts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                totalRead += n;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && totalRead > 64 * 1024)
        {
            // Phase timeout reached with enough bytes to calculate accurate throughput
        }

        sw.Stop();
        double seconds = Math.Max(0.05, sw.Elapsed.TotalSeconds);
        return (totalRead * 8.0) / (seconds * 1_000_000.0);
    }

    private static async Task<double> MeasureUploadMbpsAsync(CancellationToken ct)
    {
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        phaseCts.CancelAfter(TimeSpan.FromSeconds(7));

        byte[] payload = new byte[UploadBytesTarget];
        using var content = new ByteArrayContent(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://speed.cloudflare.com/__up")
        {
            Content = content
        };
        req.Headers.TryAddWithoutValidation("User-Agent", FastEngine.DefaultUserAgent);

        var sw = Stopwatch.StartNew();
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, phaseCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        sw.Stop();

        double seconds = Math.Max(0.05, sw.Elapsed.TotalSeconds);
        return (payload.Length * 8.0) / (seconds * 1_000_000.0);
    }
}
