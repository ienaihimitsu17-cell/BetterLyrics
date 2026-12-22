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

    /// <summary>Pear is being reinstalled (an update): nothing may start it until the installer is done.
    /// Kept in a marker file too, so a Flow started meanwhile (after a quit or a Flow update) waits as well;
    /// a marker older than the installer's time limit is ignored (a crash must not block Pear forever).</summary>
    public static bool Updating
    {
        get
        {
            if (_updating) return true;
            try { return File.Exists(UpdatingMarker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(UpdatingMarker) < TimeSpan.FromMinutes(6); }
            catch (Exception) { return false; }
        }
        set
        {
            _updating = value;
            try
            {
                if (value) { Directory.CreateDirectory(Path.GetDirectoryName(UpdatingMarker)!); File.WriteAllText(UpdatingMarker, Environment.ProcessId.ToString()); }
                else File.Delete(UpdatingMarker);
            }
            catch (Exception) { }
        }
    }

    static volatile bool _updating;
    static string UpdatingMarker => Path.Combine(FlowPaths.Root, "updates", "pear", "installing");

    public static bool IsRunning()
    {
        foreach (var name in Audio.PearNames)
        {
            var ps = Process.GetProcessesByName(name);
            foreach (var p in ps) p.Dispose();
            if (ps.Length > 0) return true;
        }
        return false;
    }

    // Keep the oldest live Pear process as a lifetime handle. Electron's renderers
    // can be replaced while playback continues.
    public static Process? FindRunning(bool installedOnly = false)
    {
        Process? oldest = null;
        try
        {
            foreach (var name in Audio.PearNames)
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = Audio.Image(p.Id);
                    if (path == null || p.HasExited || (oldest != null && p.StartTime >= oldest.StartTime)) continue;
                    if (installedOnly ? !string.Equals(path, ExecutablePath, StringComparison.OrdinalIgnoreCase)
                        : !Audio.IsPear(p.Id, ExecutablePath, _ => path, _ => 0)) continue;
                    oldest?.Dispose();
                    oldest = p;
                }
                catch (Exception) { } // a helper may already have exited
                finally { if (p != oldest) p.Dispose(); }
            }
        }
        catch (Exception ex) { Log.Write($"Pear process lookup failed ({ex.GetType().Name})"); }
        return oldest;
    }

    /// <summary>Starts Pear in the background (our Pear build understands --hidden) if it isn't running.</summary>
    public static void EnsureRunning(bool hidden)
    {
        try
        {
            if (!Installed) return;
            if (Updating) { Log.Write("Pear is being updated; start skipped"); return; }
            if (IsRunning()) { Log.Write("Pear already running; leaving resumeOnStart unchanged"); return; }
            PearPlugins.DisableResume();
            Process.Start(new ProcessStartInfo(ExecutablePath, hidden ? "--hidden" : "") { UseShellExecute = false })?.Dispose();
            Log.Write($"started Pear{(hidden ? " hidden" : "")}");
        }
        catch (Exception ex) { Log.Write($"could not start Pear: {ex.Message}"); }
    }

    /// <summary>Ends Pear when it didn't quit on request ("Flow와 같이 켜고 끄기").</summary>
    public static void Kill()
    {
        using var process = FindRunning(installedOnly: true);
        if (process == null) { Log.Write("Pear shutdown skipped: installation not verified"); return; }
        try
        {
            process.Kill(entireProcessTree: true);
            Log.Write("Pear did not quit on request; sent termination to the verified installation");
        }
        catch (Exception ex) { Log.Write($"Pear shutdown failed ({ex.GetType().Name})"); }
    }

    /// <summary>Shows Pear's window (starting it again focuses the running one).</summary>
    public static void Show()
    {
        try
        {
            if (!Installed || Updating) return;
            if (!IsRunning()) EnsureRunning(hidden: false);
            else Process.Start(new ProcessStartInfo(ExecutablePath) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex) { Log.Write($"could not show Pear: {ex.Message}"); }
    }
}

/// <summary>"윈도우를 켜면 Flow 시작": a per-user Run entry that starts Flow quietly (widget only).</summary>
internal static class Startup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Flow";

    /// <summary>Where the installer puts Flow (per user, no admin).</summary>
    public static string InstalledExe { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Flow", "Flow.exe");

    /// <summary>The exe Windows should start: once Flow is installed, the installed app owns the entry, so
    /// testing a git pull or a portable copy never steals it.</summary>
    internal static string? Target(string? current, bool installedExists) =>
        installedExists ? InstalledExe : current;

    /// <summary>The "start with Windows" checkbox from the installer, or null if Flow was not installed with it.</summary>
    public static bool? InstallerChoice()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Flow");
            return k?.GetValue("InstallerAutostart") is int v ? v != 0 : null;
        }
        catch (Exception) { return null; }
    }

    public static void Apply(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            var exe = Target(Environment.ProcessPath, File.Exists(InstalledExe));
            if (enabled && exe != null) k.SetValue(Name, $"\"{exe}\" --autostart");
            else if (!enabled && k.GetValue(Name) != null) k.DeleteValue(Name);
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

/// <summary>
/// Pear's own plugins that Flow can switch on for you (Discord에 듣는 곡 표시, 크로스페이드). Pear keeps them in
/// its settings file and reads it only when it starts, so Pear is closed, the file changed, and Pear started
/// again (the music stops for a moment).
/// </summary>
internal static class PearPlugins
{
    static string ConfigPath
    {
        get
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (var name in new[] { "YouTube Music", "Pear Desktop", "pear-desktop", "youtube-music" })
            {
                var p = Path.Combine(roaming, name, "config.json");
                if (File.Exists(p)) return p;
            }
            return Path.Combine(roaming, "YouTube Music", "config.json");
        }
    }

    /// <summary>For the log: Pear's plugins that change the volume, and where its settings are.</summary>
    public static string VolumeReport()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return $"Pear settings not found ({ConfigPath})";
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ConfigPath));
            string On(string id) => root?["plugins"]?[id]?["enabled"]?.GetValue<bool>() == true ? "on" : "off";
            string Flag(System.Text.Json.Nodes.JsonNode? value) => value?.GetValue<bool>() switch
            {
                true => "on", false => "off", null => "default"
            };
            Log.Write($"Pear rendering config: visualizer={Flag(root?["plugins"]?["visualizer"]?["enabled"])} " +
                $"performance={Flag(root?["plugins"]?["performance-improvement"]?["enabled"])} " +
                $"videoToggle={Flag(root?["plugins"]?["video-toggle"]?["enabled"])} hideVideo={Flag(root?["plugins"]?["video-toggle"]?["hideVideo"])} " +
                $"disableAcceleration={Flag(root?["options"]?["disableHardwareAcceleration"])}");
            var saved = root?["plugins"]?["precise-volume"]?["savedVolume"]?.ToJsonString() ?? "-";
            return $"Pear volume plugins: precise-volume {On("precise-volume")} (saved {saved}), exponential-volume {On("exponential-volume")}, crossfade {On("crossfade")} · {ConfigPath}";
        }
        catch (Exception ex) { return $"Pear settings unreadable: {ex.Message}"; }
    }

    // A saved /watch URL starts playing as soon as Pear navigates to it. Flow keeps
    // its own continue card and never needs to clear the saved URL or pause another instance.
    internal static void DisableResume()
    {
        try
        {
            var path = ConfigPath;
            var root = File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject() : new();
            var options = (root["options"] ??= new System.Text.Json.Nodes.JsonObject()).AsObject();
            if (options["resumeOnStart"]?.GetValue<bool>() != false)
            {
                options["resumeOnStart"] = false;
                Save(path, root);
            }
            Log.Write("Pear launch: options.resumeOnStart=false");
        }
        catch (Exception ex) { Log.Write($"Pear launch: could not disable resumeOnStart ({ex.GetType().Name})"); }
    }

    static void Save(string path, System.Text.Json.Nodes.JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".flow-tmp";
        File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    // Pear can advance to the next song well before the timeline reaches zero.
    // Its advanced settings use seconds for that lead but milliseconds for fades.
    public static (double LeadMs, double FadeMs) CrossfadeWindow()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var fade = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ConfigPath))?["plugins"]?["crossfade"];
                var lead = Math.Max(0, fade?["secondsBeforeEnd"]?.GetValue<double>() ?? 10);
                var duration = Math.Max(fade?["fadeInDuration"]?.GetValue<double>() ?? 1500,
                    fade?["fadeOutDuration"]?.GetValue<double>() ?? 5000);
                return (lead * 1000, Math.Max(6000, duration));
            }
        }
        catch (Exception) { }
        return (10000, 6000);
    }

    // The personal Pear build defaults to enabled. Absence isn't proof either way.
    public static bool? ApiEnabled()
    {
        try
        {
            var path = ConfigPath;
            if (!File.Exists(path)) return null;
            return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))?["plugins"]?["api-server"]?["enabled"]?.GetValue<bool>();
        }
        catch (Exception) { return null; }
    }

    internal static void EnableLocalApi(string path)
    {
        // Keep all unrelated options and credentials intact. Never enable a LAN listener.
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var api = root["plugins"]!["api-server"]!.AsObject();
        api["hostname"] = "127.0.0.1";
        api["enabled"] = true;
        Save(path, root);
    }

    public static async Task<bool> EnableApiAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (ApiEnabled() != false || !PearProcess.Installed) return false;
            var path = ConfigPath;
            // The disabled server can't handle /quit. Only touch the verified
            // installation, never every process with the same executable name.
            using var process = PearProcess.FindRunning(installedOnly: true);
            if (process == null) return false;
            try
            {
                if (process.CloseMainWindow())
                    await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(1500));
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (PearProcess.IsRunning()) return false;
                EnableLocalApi(path);
                return ApiEnabled() == true;
            }
            finally { if (process.HasExited) PearProcess.EnsureRunning(hidden: true); }
        }
        catch (Exception ex) { Log.Write($"Pear API change failed ({ex.GetType().Name})"); return false; }
        finally { Gate.Release(); }
    }

    public static bool IsEnabled(string id) => ReadEnabled(id) == true;

    // A failed read is not evidence that a request to disable the plugin succeeded.
    static bool? ReadEnabled(string id)
    {
        try
        {
            if (!File.Exists(ConfigPath)) return false;
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ConfigPath));
            return root?["plugins"]?[id]?["enabled"]?.GetValue<bool>() == true;
        }
        catch (Exception) { return null; }
    }

    static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Turns a Pear plugin on or off; restarts Pear if it is running. Returns false if it could not.</summary>
    public static async Task<bool> SetAsync(string id, bool on, PearClient pear)
    {
        await Gate.WaitAsync(); // one change (and one Pear restart) at a time
        try { return await SetCoreAsync(id, on, pear); }
        finally { Gate.Release(); }
    }

    /// <summary>Closes Pear, runs <paramref name="install"/>, and starts Pear again (hidden) if it was running,
    /// unless Flow is quitting (<paramref name="stopping"/>). Nothing else can start or reconfigure Pear meanwhile.
    /// Returns null when Pear could not be closed (nothing was installed).</summary>
    public static async Task<bool?> UpdateAsync(PearClient pear, Func<Task<bool>> install, Func<bool> stopping)
    {
        await Gate.WaitAsync();
        var wasRunning = false;
        try
        {
            // Only the installed Pear counts: another app of the same name must not be closed or waited for.
            static bool Running() { using var p = PearProcess.FindRunning(installedOnly: true); return p != null; }
            wasRunning = Running();
            if (wasRunning)
            {
                await pear.QuitAsync();
                for (var i = 0; i < 40 && Running(); i++) await Task.Delay(150);
                if (Running()) PearProcess.Kill();
                for (var i = 0; i < 20 && Running(); i++) await Task.Delay(150);
                if (Running()) { Log.Write("pear update: Pear did not close, update postponed"); return null; }
            }
            if (stopping()) return null;
            PearProcess.Updating = true;
            try { return await install(); }
            finally { PearProcess.Updating = false; }
        }
        catch (Exception ex) { Log.Write($"pear update failed: {ex.Message}"); return false; }
        finally
        {
            // Back as it was, also when the install failed (the old Pear is still there then), but quietly:
            // the user is away, no window should pop up. Not when Flow is quitting.
            try { if (wasRunning && !stopping() && !PearProcess.IsRunning()) PearProcess.EnsureRunning(hidden: true); }
            catch (Exception) { }
            Gate.Release();
        }
    }

    /// <summary>Quits Pear and starts it again (hidden, no autoplay), e.g. so a new output device takes effect.</summary>

    public static async Task<bool> RestartAsync(PearClient pear)
    {
        await Gate.WaitAsync();
        try
        {
            if (PearProcess.IsRunning())
            {
                await pear.QuitAsync();
                for (var i = 0; i < 40 && PearProcess.IsRunning(); i++) await Task.Delay(150);
                if (PearProcess.IsRunning()) PearProcess.Kill();
                await Task.Delay(300);
                if (PearProcess.IsRunning()) return false;
            }
            PearProcess.EnsureRunning(FlowSettings.Current.PearHidden);
            for (var i = 0; i < 40 && !PearProcess.IsRunning(); i++) await Task.Delay(150);
            return PearProcess.IsRunning();
        }
        catch (Exception ex) { Log.Write($"Pear restart failed: {ex.Message}"); return false; }
        finally { Gate.Release(); }
    }

    static async Task<bool> SetCoreAsync(string id, bool on, PearClient pear)
    {
        if (ReadEnabled(id) is not bool previous) return false;
        if (previous == on) return true;
        var wasRunning = PearProcess.IsRunning();
        if (wasRunning)
        {
            await pear.QuitAsync();
            for (var i = 0; i < 40 && PearProcess.IsRunning(); i++) await Task.Delay(150);
            if (PearProcess.IsRunning()) PearProcess.Kill();
            await Task.Delay(300);
            if (PearProcess.IsRunning()) return false;
        }
        var ok = false;
        try
        {
            var path = ConfigPath;
            var root = File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject() : new();
            var plugins = root["plugins"] as System.Text.Json.Nodes.JsonObject ?? [];
            root["plugins"] = plugins;
            var plugin = plugins[id] as System.Text.Json.Nodes.JsonObject ?? [];
            plugins[id] = plugin;
            plugin["enabled"] = on;
            Save(path, root);
            ok = true;
            Log.Write($"Pear plugin {id}: {(on ? "on" : "off")} ({path})");
        }
        catch (Exception ex) { Log.Write($"Pear plugin {id} change failed: {ex.Message}"); }
        if (wasRunning) PearProcess.EnsureRunning(FlowSettings.Current.PearHidden);
        if (ok)
        {
            if (wasRunning)
            {
                await Task.Delay(6000); // did Pear keep it after starting?
                if (!PearProcess.IsRunning())
                {
                    // Keep any other edits (including the startup autoplay preference).
                    var path = ConfigPath;
                    var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                    if (root["plugins"]?[id] is System.Text.Json.Nodes.JsonObject plugin &&
                        plugin["enabled"]?.GetValue<bool>() == on)
                    {
                        plugin["enabled"] = previous;
                        Save(path, root);
                    }
                    Log.Write("Pear restart failed");
                    return false;
                }
            }
            if (ReadEnabled(id) != on) { Log.Write($"Pear plugin {id}: Pear changed it back"); ok = false; }
        }
        return ok;
    }
}
