using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Thread-safe token-bucket bandwidth limiter that strictly enforces an aggregate ceiling
/// across all concurrent workers without over-granting tokens or bursting on wake.
/// </summary>
public sealed class SpeedLimiter
{
    public static SpeedLimiter Global { get; } = new();

    private const int ReservationSliceBytes = 32 * 1024;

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
            // Small initial burst (max 15% of 1-second rate, capped 16–64 KB) for immediate start without overshoot
            _tokens = bytes > 0 ? Math.Clamp(bytes * 0.15, 4 * 1024.0, 64 * 1024.0) : 0;
        }
    }

    public async Task ThrottleAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0) return;

        int remaining = byteCount;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();

            long limit = Interlocked.Read(ref _limitBytesPerSec);
            if (limit <= 0) return;

            int slice = Math.Min(remaining, ReservationSliceBytes);
            int waitMs;

            lock (_lk)
            {
                limit = _limitBytesPerSec;
                if (limit <= 0) return;

                long now = Stopwatch.GetTimestamp();
                double elapsedSec = Math.Max(0, (double)(now - _lastTimestamp) / Stopwatch.Frequency);
                _lastTimestamp = now;

                double maxBurst = Math.Clamp(limit * 0.15, Math.Min(slice, 16 * 1024.0), 128 * 1024.0);
                _tokens = Math.Min(maxBurst, _tokens + elapsedSec * limit);

                // Ensure slice never exceeds maxBurst so low limits (e.g. 10 KB/s) never stall indefinitely
                int grantableSlice = (int)Math.Min(slice, Math.Max(1024, Math.Floor(maxBurst)));

                if (_tokens >= grantableSlice)
                {
                    _tokens -= grantableSlice;
                    remaining -= grantableSlice;
                    continue;
                }

                double deficit = grantableSlice - _tokens;
                double waitSec = deficit / limit;
                // Cap individual sleep at 100ms so cancellation or raising the limit reacts immediately
                waitMs = (int)Math.Clamp(Math.Ceiling(waitSec * 1000.0), 1, 100);
            }

            if (waitMs > 0)
            {
                await Task.Delay(waitMs, ct).ConfigureAwait(false);
            }
        }
    }
}
