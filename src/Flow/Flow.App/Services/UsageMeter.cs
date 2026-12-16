using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Flow.Services;

internal sealed record UsageSample(double TotalMb, double CpuPercent, IReadOnlyList<(string Name, double Mb, double Cpu)> Parts)
{
    public static readonly UsageSample Empty = new(0, 0, []);
    public string Short => $"메모리 {TotalMb:0}MB · CPU {CpuPercent:0.0}%";
}

/// <summary>
/// Measures Flow the way Task Manager does (private working set + CPU), including the WebView2
/// helper processes that draw the screens. Logged once a minute to %LocalAppData%\Flow\logs.
/// </summary>
internal sealed partial class UsageMeter
{
    CoreWebView2Environment? _env;
    readonly Dictionary<int, TimeSpan> _lastCpu = [];
    DateTime _lastAt = DateTime.UtcNow;
    DateTime _lastLogged = DateTime.MinValue;

    public UsageSample Last { get; private set; } = UsageSample.Empty;

    public void Attach(CoreWebView2Environment env) => _env = env;

    bool _logGame;
    public void GameStarted() => _logGame = true;

    public UsageSample Sample(int controllers)
    {
        var parts = new List<(string, double, double)>();
        var now = DateTime.UtcNow;
        var wall = Math.Max(0.001, (now - _lastAt).TotalSeconds);
        _lastAt = now;

        int renderers = 0;
        var procs = new List<(int Pid, string Name)> { (Environment.ProcessId, "Flow 본체") };
        try
        {
            if (_env != null)
                foreach (var p in _env.GetProcessInfos())
                {
                    if (p.Kind == CoreWebView2ProcessKind.Renderer) renderers++;
                    procs.Add((p.ProcessId, p.Kind switch
                    {
                        CoreWebView2ProcessKind.Browser => "화면 엔진",
                        CoreWebView2ProcessKind.Renderer => "화면 그리기",
                        CoreWebView2ProcessKind.Gpu => "그래픽 프로세스(CPU)",
                        CoreWebView2ProcessKind.Utility => "보조",
                        _ => "기타",
                    }));
                }
        }
        catch { }

        double totalMb = 0, totalCpu = 0;
        var partsByPid = new Dictionary<int, double>();
        var seen = new HashSet<int>();
        foreach (var (pid, name) in procs)
        {
            if (!seen.Add(pid)) continue;
            try
            {
                using var p = Process.GetProcessById(pid);
                var mb = PrivateWorkingSet(p) / 1048576.0;
                var cpuTime = p.TotalProcessorTime;
                var cpu = _lastCpu.TryGetValue(pid, out var before) ? (cpuTime - before).TotalSeconds / wall / Environment.ProcessorCount * 100 : 0;
                _lastCpu[pid] = cpuTime;
                partsByPid[pid] = mb;
                totalMb += mb;
                totalCpu += cpu;
                parts.Add((name, mb, cpu));
            }
            catch { /* the process went away between listing and reading */ }
        }

        Last = new UsageSample(totalMb, Math.Max(0, totalCpu), parts);
        if ((now - _lastLogged).TotalSeconds >= (_logGame ? 10 : 60))
        {
            _lastLogged = now;
            _logGame = false;
            if (OperatingSystem.IsWindows()) _ = Task.Run(() => LogPearAsync(seen));
            if (_env != null) LogRenderers(_env, partsByPid);
            Log.Write($"usage {Last.Short} | controllers={controllers} renderers={renderers} | " + string.Join(", ", parts.Select(x => $"{x.Item1} {x.Item2:0}MB {x.Item3:0.0}%")));
        }
        return Last;
    }

    // Renderers can host several pages. Log one line per PID and never log
    // arbitrary frame URLs (queries may contain private data).
    static async void LogRenderers(CoreWebView2Environment env, Dictionary<int, double> memory)
    {
        try
        {
            foreach (var info in await env.GetProcessExtendedInfosAsync())
            {
                if (info.ProcessInfo.Kind != CoreWebView2ProcessKind.Renderer) continue;
                var id = info.ProcessInfo.ProcessId;
                var pages = info.AssociatedFrameInfos.Select(f => f.Source)
                    .Where(s => Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Host == "flow.ui")
                    .Select(s => Path.GetFileName(new Uri(s).AbsolutePath)).Distinct();
                Log.Trace($"renderer: pid={id} {memory.GetValueOrDefault(id):0}MB pages={string.Join(",", pages)}");
            }
        }
        catch (Exception ex) { Log.Trace($"renderer: mapping unavailable ({ex.GetType().Name})"); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage,
            PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessMemoryInfo(nint process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint cb);

    /// <summary>The "Memory" column in Task Manager. Falls back to the working set on old Windows.</summary>
    static double PrivateWorkingSet(Process p)
    {
        var c = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
        return GetProcessMemoryInfo(p.Handle, ref c, c.cb) && c.PrivateWorkingSetSize > 0 ? c.PrivateWorkingSetSize : p.WorkingSet64;
    }
}
