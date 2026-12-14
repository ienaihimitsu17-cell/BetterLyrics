using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Win32;

namespace Flow.Services;

/// <summary>Pear Desktop (the YouTube Music app Flow plays through): find it, start it hidden, show it.</summary>
internal static class PearProcess
{
    public static string ExecutablePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "youtube-music", "YouTube Music.exe");

    public static bool Installed => File.Exists(ExecutablePath);

    public static bool IsRunning()
    {
        var ps = Process.GetProcessesByName("YouTube Music");
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    /// <summary>Starts Pear in the background (our Pear build understands --hidden) if it isn't running.</summary>
    public static void EnsureRunning(bool hidden)
    {
        try
        {
            if (IsRunning() || !Installed) return;
            Process.Start(new ProcessStartInfo(ExecutablePath, hidden ? "--hidden" : "") { UseShellExecute = false })?.Dispose();
            Log.Write($"started Pear{(hidden ? " hidden" : "")}");
        }
        catch (Exception ex) { Log.Write($"could not start Pear: {ex.Message}"); }
    }

    /// <summary>Ends Pear when it didn't quit on request ("Flow와 같이 켜고 끄기").</summary>
    public static void Kill()
    {
        foreach (var p in Process.GetProcessesByName("YouTube Music"))
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            p.Dispose();
        }
        Log.Write("Pear did not quit on request; closed it");
    }

    /// <summary>Shows Pear's window (starting it again focuses the running one).</summary>
    public static void Show()
    {
        try
        {
            if (Installed) Process.Start(new ProcessStartInfo(ExecutablePath) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex) { Log.Write($"could not show Pear: {ex.Message}"); }
    }
}

/// <summary>"윈도우를 켜면 Flow 시작": a per-user Run entry that starts Flow quietly (widget only).</summary>
internal static class Startup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Flow";

    public static void Apply(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (enabled) k.SetValue(Name, $"\"{Environment.ProcessPath}\" --autostart");
            else if (k.GetValue(Name) != null) k.DeleteValue(Name);
        }
        catch (Exception ex) { Log.Write($"startup entry failed: {ex.Message}"); }
    }
}

/// <summary>Opens folders and web pages with the system.</summary>
internal static class Shell
{
    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Log.Write($"open {target} failed: {ex.Message}"); }
    }

    /// <summary>Puts today's and yesterday's logs in a zip on the desktop, for sending to whoever helps.</summary>
    public static string? ZipLogs()
    {
        try
        {
            var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"Flow-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip");
            using var zip = System.IO.Compression.ZipFile.Open(target, System.IO.Compression.ZipArchiveMode.Create);
            foreach (var f in Directory.EnumerateFiles(FlowPaths.Logs).OrderByDescending(File.GetLastWriteTimeUtc).Take(3))
                zip.CreateEntryFromFile(f, Path.GetFileName(f));
            return target;
        }
        catch (Exception ex) { Log.Write($"log zip failed: {ex.Message}"); return null; }
    }
}
