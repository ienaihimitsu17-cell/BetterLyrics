using System.Runtime.InteropServices;

namespace Flow.Surfaces;

/// <summary>
/// DirectComposition: lets the browser engine draw straight into a window with real transparency
/// (no white or grey background behind the page, unlike a XAML-hosted WebView2).
/// </summary>
internal static class Composition
{
    [ComImport, Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDCompositionDevice
    {
        [PreserveSig] int Commit();
        [PreserveSig] int WaitForCommitCompletion();
        [PreserveSig] int GetFrameStatistics(nint statistics);
        [PreserveSig] int CreateTargetForHwnd(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IDCompositionTarget target);
        [PreserveSig] int CreateVisual(out IDCompositionVisual visual);
    }

    [ComImport, Guid("eacdd04c-117e-4e17-88f4-d1b12b0e3d89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDCompositionTarget
    {
        [PreserveSig] int SetRoot(IDCompositionVisual visual);
    }

    [ComImport, Guid("4d93059d-097b-4651-9a60-f0f25116e2f3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDCompositionVisual { }

    [DllImport("dcomp.dll")]
    static extern int DCompositionCreateDevice2(nint renderingDevice, ref Guid iid, out nint device);

    static IDCompositionDevice? _device;

    /// <summary>One composition device shared by all Flow windows.</summary>
    public static IDCompositionDevice Device
    {
        get
        {
            if (_device != null) return _device;
            var iid = typeof(IDCompositionDevice).GUID;
            Marshal.ThrowExceptionForHR(DCompositionCreateDevice2(0, ref iid, out var ptr));
            try { _device = (IDCompositionDevice)Marshal.GetObjectForIUnknown(ptr); }
            finally { Marshal.Release(ptr); }
            return _device;
        }
    }

    /// <summary>A root visual bound to <paramref name="hwnd"/>; the browser renders into it.</summary>
    public static (IDCompositionTarget Target, IDCompositionVisual Visual) AttachTo(nint hwnd)
    {
        Marshal.ThrowExceptionForHR(Device.CreateTargetForHwnd(hwnd, true, out var target));
        Marshal.ThrowExceptionForHR(Device.CreateVisual(out var visual));
        Marshal.ThrowExceptionForHR(target.SetRoot(visual));
        Commit();
        return (target, visual);
    }

    public static void Commit() => _device?.Commit();
}
