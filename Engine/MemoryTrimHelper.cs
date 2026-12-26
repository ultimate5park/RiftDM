using System;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Throttled, non-blocking memory compaction helper invoked after heavy dialogs close
/// or active download bursts return to idle so Gen2/LOH segments return to Windows cleanly.
/// </summary>
public static class MemoryTrimHelper
{
    private const long MinIntervalMs = 3000;
    private static int _pending;
    private static long _lastTrimTick;

    public static void RequestTrim(int delayMs = 400)
    {
        long now = Environment.TickCount64;
        long last = Volatile.Read(ref _lastTrimTick);
        if (last != 0 && (now - last) < MinIntervalMs)
            return;

        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs).ConfigureAwait(false);

                Volatile.Write(ref _lastTrimTick, Environment.TickCount64);
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pending, 0);
            }
        });
    }
}
