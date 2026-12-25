using System;
using System.Runtime.InteropServices;

namespace RiftDM.Engine;

/// <summary>
/// Minimal, Native AOT-compatible Windows taskbar progress indicator using raw COM vtable calls
/// to CLSID_TaskbarList / ITaskbarList3 (zero reflection or COM interop runtime required).
/// </summary>
public static unsafe partial class TaskbarProgressHelper
{
    public const int TBPF_NOPROGRESS = 0x0;
    public const int TBPF_INDETERMINATE = 0x1;
    public const int TBPF_NORMAL = 0x2;
    public const int TBPF_ERROR = 0x4;
    public const int TBPF_PAUSED = 0x8;

    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11D0-958A-006097C9A090");
    private static readonly Guid IidITaskbarList3 = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");

    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const int VtableSlotRelease = 2;
    private const int VtableSlotHrInit = 3;
    private const int VtableSlotSetProgressValue = 9;
    private const int VtableSlotSetProgressState = 10;

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    private static IntPtr _taskbarPtr;
    private static bool _initAttempted;
    private static readonly object InitLock = new();

    private static IntPtr GetInstance()
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
        lock (InitLock)
        {
            if (_initAttempted) return _taskbarPtr;
            _initAttempted = true;
            try
            {
                int hr = CoCreateInstance(ClsidTaskbarList, IntPtr.Zero, CLSCTX_INPROC_SERVER, IidITaskbarList3, out IntPtr ptr);
                if (hr == 0 && ptr != IntPtr.Zero)
                {
                    void** vtbl = *(void***)ptr;
                    var hrInit = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[VtableSlotHrInit];
                    if (hrInit(ptr) == 0)
                    {
                        _taskbarPtr = ptr;
                    }
                    else
                    {
                        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[VtableSlotRelease];
                        release(ptr);
                    }
                }
            }
            catch { }
            return _taskbarPtr;
        }
    }

    public static void SetProgress(IntPtr hwnd, ulong completed, ulong total, int state = TBPF_NORMAL)
    {
        if (hwnd == IntPtr.Zero) return;
        IntPtr ptr = GetInstance();
        if (ptr == IntPtr.Zero) return;
        try
        {
            void** vtbl = *(void***)ptr;
            var setState = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int>)vtbl[VtableSlotSetProgressState];
            setState(ptr, hwnd, state);
            if (state != TBPF_NOPROGRESS && total > 0)
            {
                var setValue = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, ulong, int>)vtbl[VtableSlotSetProgressValue];
                setValue(ptr, hwnd, Math.Min(completed, total), total);
            }
        }
        catch { }
    }

    public static void Clear(IntPtr hwnd) => SetProgress(hwnd, 0, 0, TBPF_NOPROGRESS);
}
