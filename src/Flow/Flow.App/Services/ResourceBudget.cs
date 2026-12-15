using System.Runtime.InteropServices;

namespace Flow.Services;

// This changes how long unused pages stay warm. Never change a user's visual preferences.
internal sealed class ResourceBudget
{
    const ulong MiB = 1024 * 1024;
    bool _pressure;
    int _busy, _comfortable;
    public bool Constrained { get; private set; }

    public void Sample()
    {
        MemoryStatus m = new() { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (OperatingSystem.IsWindows()) GlobalMemoryStatusEx(ref m);
        Observe(Environment.ProcessorCount, m.Total, m.Available, m.Load);
    }

    // At two seconds per sample require 6 seconds of pressure, 20 seconds of relief.
    internal void Observe(int processors, ulong total, ulong available, uint load)
    {
        if (total > 0)
        {
            _busy = load >= 85 || available <= 512 * MiB ? Math.Min(3, _busy + 1) : 0;
            _comfortable = load <= 75 && available >= 1024 * MiB ? Math.Min(10, _comfortable + 1) : 0;
            if (_busy == 3) _pressure = true;
            if (_comfortable == 10) _pressure = false;
        }
        var constrained = processors <= 2 || total is > 0 and <= 4096 * MiB || _pressure;
        if (constrained == Constrained) return;
        Constrained = constrained;
        Log.Trace($"memory: constrained={constrained} CPUs={processors} RAM={total / MiB}MiB load={load}%");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Size, Load;
        public ulong Total, Available, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
