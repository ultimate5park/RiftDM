using System;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Throttled, non-blocking memory compaction and background working-set trim helper.
/// Uses GCCollectionMode.Aggressive so ArrayPool buckets and LOH segments actually shrink,
/// and optionally trims the Windows process working set when RiftDM hides to the system tray idle.
/// </summary>
public static partial class MemoryTrimHelper
{
    private const long MinIntervalMs = 2500;
    private static int _pending;
    private static int _workingSetRequested;
    private static long _lastTrimTick;

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);

    public static void RequestTrim(int delayMs = 400, bool trimWorkingSet = false)
    {
        if (trimWorkingSet)
            Interlocked.Exchange(ref _workingSetRequested, 1);

        long now = Environment.TickCount64;
        long last = Volatile.Read(ref _lastTrimTick);
        // Never suppress an explicit background/tray working-set trim due to an earlier soft trim
        if (!trimWorkingSet && last != 0 && (now - last) < MinIntervalMs)
            return;

        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs).ConfigureAwait(false);

                bool doWorkingSet = Interlocked.Exchange(ref _workingSetRequested, 0) != 0;
                Volatile.Write(ref _lastTrimTick, Environment.TickCount64);

                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                if (doWorkingSet)
                {
                    GC.WaitForPendingFinalizers();
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    TryTrimProcessWorkingSet();
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pending, 0);
            }
        });
    }

    internal static bool TryTrimProcessWorkingSet()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            return SetProcessWorkingSetSizeEx(
                GetCurrentProcess(),
                new IntPtr(-1),
                new IntPtr(-1),
                0);
        }
        catch
        {
            return false;
        }
    }
}
