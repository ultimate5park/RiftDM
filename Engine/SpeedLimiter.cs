using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDM.Engine;

/// <summary>
/// Thread-safe, zero-idle-CPU token-bucket bandwidth limiter shared across worker streams.
/// Changing the limit takes effect immediately without restarting active connections.
/// </summary>
public sealed class SpeedLimiter
{
    public static SpeedLimiter Global { get; } = new();

    private readonly object _lk = new();
    private long _limitBytesPerSec; // 0 = unlimited
    private double _tokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    public long LimitBytesPerSec => Interlocked.Read(ref _limitBytesPerSec);

    public int LimitKBps => (int)(LimitBytesPerSec / 1024);

    public bool IsLimited => LimitBytesPerSec > 0;

    public void SetLimitKBps(int kbps)
    {
        long bytes = kbps <= 0 ? 0 : (long)kbps * 1024L;
        lock (_lk)
        {
            _limitBytesPerSec = bytes;
            _lastTimestamp = Stopwatch.GetTimestamp();
            _tokens = bytes > 0 ? Math.Min(bytes * 0.25, 64 * 1024) : 0;
        }
    }

    public async Task ThrottleAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0) return;

        long limit = Interlocked.Read(ref _limitBytesPerSec);
        if (limit <= 0) return;

        int waitMs;
        lock (_lk)
        {
            limit = _limitBytesPerSec;
            if (limit <= 0) return;

            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (double)(now - _lastTimestamp) / Stopwatch.Frequency;
            _lastTimestamp = now;

            double maxBurst = Math.Max(64 * 1024.0, limit * 0.25);
            _tokens = Math.Min(maxBurst, _tokens + elapsedSec * limit);
            _tokens -= byteCount;

            if (_tokens >= 0)
            {
                return;
            }

            // Cap individual sleep slice so toggling the limiter off responds immediately
            double deficitSec = (-_tokens) / limit;
            waitMs = (int)Math.Clamp(Math.Ceiling(deficitSec * 1000.0), 1, 500);
        }

        if (waitMs > 0)
        {
            await Task.Delay(waitMs, ct).ConfigureAwait(false);
        }
    }
}
