using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flow.Services;

// One short sample per usage log, off the UI thread. Never include the player's
// processes in Flow's tray totals. GPU counters are optional (driver/permissions).
internal sealed partial class UsageMeter
{
    static async Task LogPearAsync(HashSet<int> flow)
    {
        nint query = 0, counter = 0;
        try
        {
            var pear = Audio.PearProcessIds();
            var baseline = new Dictionary<int, (DateTime Started, TimeSpan Cpu)>();
            foreach (var pid in pear)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    baseline[pid] = (p.StartTime, p.TotalProcessorTime);
                }
                catch { } // A renderer can exit at either reading.
            }

            var start = Stopwatch.GetTimestamp();
            try
            {
                if (PdhOpenQueryW(null, 0, out query) != 0 ||
                    PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out counter) != 0 ||
                    PdhCollectQueryData(query) != 0) counter = 0;
            }
            catch { counter = 0; }
            await Task.Delay(1000).ConfigureAwait(false);
            var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            double memory = 0, cpu = 0;
            var live = new HashSet<int>();
            foreach (var (pid, before) in baseline)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.StartTime != before.Started) continue;
                    var mb = PrivateWorkingSet(p) / 1048576.0;
                    cpu += (p.TotalProcessorTime - before.Cpu).TotalSeconds;
                    memory += mb;
                    live.Add(pid);
                }
                catch { }
            }
            string flowGpu = "n/a", pearGpu = "n/a";
            try
            {
                if (counter != 0 && PdhCollectQueryData(query) == 0)
                {
                    var engines = ReadEngines(counter);
                    flowGpu = Busiest(engines, flow);
                    pearGpu = Busiest(engines, live);
                }
            }
            catch { } // Missing counters are not zero usage.
            var usage = live.Count == 0 ? "n/a" : $"{memory:F0}MB CPU={100 * cpu / seconds / Environment.ProcessorCount:F1}%";
            Log.Write($"usage sample {seconds:F1}s | Pear tree={live.Count}/{pear.Count} {usage} GPU(max engine)={pearGpu} | Flow GPU(max engine)={flowGpu}");
        }
        catch (Exception ex) { Log.Trace($"usage: Pear counters unavailable ({ex.GetType().Name})"); }
        finally { if (query != 0) PdhCloseQuery(query); }
    }

    // Group PID instances on the same adapter and physical engine, never add
    // percentages across copy, video decode and 3D engines or different GPUs.
    internal static string Busiest(List<(string Name, double Value)> samples, HashSet<int> ids)
    {
        var totals = new Dictionary<string, double>();
        foreach (var (name, value) in samples)
        {
            var end = name.IndexOf('_', 4);
            if (end < 5 || !int.TryParse(name.AsSpan(4, end - 4), out int pid) || !ids.Contains(pid)) continue;
            var engine = name[(end + 1)..];
            totals[engine] = totals.GetValueOrDefault(engine) + value;
        }
        if (totals.Count == 0) return "n/a";
        var (key, percent) = totals.MaxBy(x => x.Value);
        return $"{percent:F1}%/{key.Split("_engtype_")[^1]}";
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Item { public nint Name; public uint Status; public double Value; }

    static unsafe List<(string, double)> ReadEngines(nint counter)
    {
        const uint more = 0x800007D2, format = 0x200; // PDH_MORE_DATA, PDH_FMT_DOUBLE
        List<(string, double)> result = [];
        uint bytes = 0;
        if (PdhGetFormattedCounterArrayW(counter, format, ref bytes, out _, 0) != more || bytes > 16 * 1024 * 1024)
            return result;
        var buffer = new byte[bytes];
        fixed (byte* ptr = buffer)
        {
            if (PdhGetFormattedCounterArrayW(counter, format, ref bytes, out var count, (nint)ptr) != 0 ||
                count > buffer.Length / sizeof(Item)) return result;
            foreach (var item in new ReadOnlySpan<Item>(ptr, (int)count))
                if (item.Status <= 1 && Marshal.PtrToStringUni(item.Name) is { } name && name.StartsWith("pid_", StringComparison.Ordinal))
                    result.Add((name, item.Value));
        }
        return result;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint PdhOpenQueryW(string? source, nint data, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint PdhAddEnglishCounterW(nint query, string path, nint data, out nint counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bytes, out uint count, nint buffer);
}
