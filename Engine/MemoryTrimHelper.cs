using System;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

/// <summary>
/// Throttled, non-blocking memory compaction and background working-set trim helper.
/// Uses GCCollectionMode.Aggressive so ArrayPool buckets and LOH segments actually shrink,
/// and optionally trims the Windows process working set only when RiftDM is hidden in the
/// system tray with zero active transfers.
/// </summary>
public static partial class MemoryTrimHelper
{
    private const long MinIntervalMs = 2500;
    private static int _pending;
    private static int _workingSetRequested;
    private static long _lastTrimTick;
    private static Func<bool>? _workingSetGuard;
    private static readonly object DeferredLock = new();
    private static CancellationTokenSource? _deferredCts;

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);

    public static void RequestTrim(int delayMs = 400, bool trimWorkingSet = false, Func<bool>? shouldTrimWorkingSet = null)
    {
        if (trimWorkingSet)
        {
            Volatile.Write(ref _workingSetGuard, shouldTrimWorkingSet);
            Interlocked.Exchange(ref _workingSetRequested, 1);
        }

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

                for (int pass = 0; pass < 2; pass++)
                {
                    bool doWorkingSet = Interlocked.Exchange(ref _workingSetRequested, 0) != 0;
                    var guard = doWorkingSet ? Volatile.Read(ref _workingSetGuard) : null;
                    if (doWorkingSet && guard != null && !SafeCheck(guard))
                        doWorkingSet = false;

                    Volatile.Write(ref _lastTrimTick, Environment.TickCount64);

                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                    if (doWorkingSet && (guard == null || SafeCheck(guard)))
                    {
                        GC.WaitForPendingFinalizers();
                        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                        if (guard == null || SafeCheck(guard))
                            TryTrimProcessWorkingSet();
                    }

                    // If a tray working-set trim arrived while a soft trim was mid-flight, drain it cleanly
                    if (Volatile.Read(ref _workingSetRequested) == 0)
                        break;
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pending, 0);
            }
        });
    }

    /// <summary>
    /// Schedules a single cancellable deferred trim (e.g., 35 seconds after hiding to tray so
    /// SocketsHttpHandler's 30-second idle TLS pool has closed). Aborts immediately if cancelled
    /// or if <paramref name="canStillTrim"/> returns false (e.g., a download started or window reopened).
    /// </summary>
    public static void ScheduleDeferredIdleTrim(TimeSpan delay, Func<bool> canStillTrim, Action? onTrimExecutedForTests = null)
    {
        if (canStillTrim == null) return;

        CancellationTokenSource cts;
        lock (DeferredLock)
        {
            try { _deferredCts?.Cancel(); } catch { }
            try { _deferredCts?.Dispose(); } catch { }
            cts = new CancellationTokenSource();
            _deferredCts = cts;
        }

        CancellationToken token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, token).ConfigureAwait(false);

                if (token.IsCancellationRequested || !SafeCheck(canStillTrim))
                    return;

                onTrimExecutedForTests?.Invoke();
                RequestTrim(delayMs: 0, trimWorkingSet: true, shouldTrimWorkingSet: canStillTrim);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                lock (DeferredLock)
                {
                    if (ReferenceEquals(_deferredCts, cts))
                        _deferredCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
        });
    }

    public static void CancelDeferredIdleTrim()
    {
        CancellationTokenSource? prev;
        lock (DeferredLock)
        {
            prev = _deferredCts;
            _deferredCts = null;
        }
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        Interlocked.Exchange(ref _workingSetRequested, 0);
    }

    private static bool SafeCheck(Func<bool> predicate)
    {
        try { return predicate(); }
        catch { return false; }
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
