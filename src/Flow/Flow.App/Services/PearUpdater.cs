using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flow.Services;

/// <summary>
/// Keeps the personal Pear (the YouTube Music app Flow plays through) up to date from the fork's GitHub
/// releases (tag "personal-3.12.1-N", asset Pear-Personal-Setup.exe). The installed build is read from the
/// exe's file version (3.12.1.N, set by the fork's CI); builds from before that read as N = 0.
/// The installer is downloaded in the background, checked against GitHub's SHA-256, and run silently
/// only while Pear is not in use (FlowApp.PearUpdate decides when).
/// </summary>
internal static partial class PearUpdater
{
    const string Repo = "ienaihimitsu17-cell/pear-desktop";
    const string AssetName = "Pear-Personal-Setup.exe";
    const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";

    [GeneratedRegex(@"^personal-(\d+)\.(\d+)\.(\d+)-(\d+)$")]
    private static partial Regex TagPattern();

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Flow", Updater.Current.ToString()));
        return http;
    }

    static string Folder => Directory.CreateDirectory(Path.Combine(FlowPaths.Root, "updates", "pear")).FullName;
    static string PendingFile => Path.Combine(Folder, "pending.json");
    static string SkipFile => Path.Combine(Folder, "skip.txt");

    public sealed record Release(Version Version, string Url, long Size, string Sha256);

    sealed record Pending(string Version, string Path, string Sha256, int Attempts);

    /// <summary>The installed Pear's build (3.12.1.N), or null when Pear is not installed or unreadable.</summary>
    public static Version? Installed()
    {
        try
        {
            if (!PearProcess.Installed) return null;
            var info = FileVersionInfo.GetVersionInfo(PearProcess.ExecutablePath);
            return new Version(Math.Max(0, info.FileMajorPart), Math.Max(0, info.FileMinorPart),
                Math.Max(0, info.FileBuildPart), Math.Max(0, info.FilePrivatePart));
        }
        catch (Exception) { return null; } // e.g. while the exe is being replaced
    }

    /// <summary>"3.12.1 (11)" for people; build 0 means "from before Flow tracked builds".</summary>
    public static string Describe(Version v) => v.Revision > 0 ? $"{v.Major}.{v.Minor}.{v.Build} ({v.Revision})" : $"{v.Major}.{v.Minor}.{v.Build}";

    internal static Version? ParseTag(string? tag)
    {
        var m = TagPattern().Match(tag ?? "");
        if (!m.Success) return null;
        try { return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value)); }
        catch (Exception) { return null; }
    }

    public static async Task<Release?> LatestAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases?per_page=20");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await Http.SendAsync(req, cts.Token);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
        return Pick(doc.RootElement);
    }

    /// <summary>The newest published personal build that has a checkable installer (SHA-256 is required).</summary>
    internal static Release? Pick(JsonElement releases)
    {
        Release? best = null;
        if (releases.ValueKind != JsonValueKind.Array) return null;
        foreach (var r in releases.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
            if (r.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) continue;
            var version = ParseTag(r.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null);
            if (version == null || (best != null && version <= best.Version)) continue;
            if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (name != AssetName || url == null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var len) ? len : 0;
                var digest = a.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String ? dg.GetString() : null;
                if (digest == null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || digest.Length != 71) break;
                best = new Release(version, url, size, digest[7..].ToLowerInvariant());
                break;
            }
        }
        return best;
    }

    /// <summary>A downloaded, checked installer newer than the installed Pear, or null. With no Pear installed
    /// only when our own earlier try was cut short (never reinstalls a Pear the user removed).</summary>
    public static Version? Ready()
    {
        var p = ReadPending();
        if (p == null || !Version.TryParse(p.Version, out var v) || !File.Exists(p.Path)) return null;
        var installed = Installed();
        return installed == null ? (p.Attempts > 0 ? v : null) : v > installed ? v : null;
    }

    public static Version? Skipped
    {
        get { try { return File.Exists(SkipFile) && Version.TryParse(File.ReadAllText(SkipFile).Trim(), out var v) ? v : null; } catch (Exception) { return null; } }
    }

    public static void Unskip() => TryDelete(SkipFile);

    public static void Discard()
    {
        if (ReadPending() is { } p) TryDelete(p.Path);
        TryDelete(PendingFile);
    }

    /// <summary>Leftovers: an installed or replaced installer, half downloads.</summary>
    public static void Cleanup()
    {
        if (PearProcess.Updating) return; // an installer (maybe of a Flow that quit) is still running
        try
        {
            var p = ReadPending();
            if (p != null && Ready() == null) { Discard(); p = null; } // already installed (or Pear gone)
            foreach (var f in Directory.GetFiles(Folder, "Pear-*"))
                if (!string.Equals(f, p?.Path, StringComparison.OrdinalIgnoreCase)) TryDelete(f);
        }
        catch (Exception) { }
    }

    public static async Task<bool> DownloadAsync(Release release, IProgress<double>? progress, CancellationToken ct)
    {
        var path = Path.Combine(Folder, $"Pear-{release.Version}.exe");
        var tmp = path + ".part";
        try
        {
            using (var res = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? release.Size;
                await using var src = await res.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(tmp);
                var buffer = new byte[81920];
                long done = 0;
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    stall.CancelAfter(TimeSpan.FromSeconds(45));
                    int read;
                    try { read = await src.ReadAsync(buffer, stall.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("download stalled"); }
                    if (read <= 0) break;
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0) progress?.Report((double)done / total);
                }
            }
            var size = new FileInfo(tmp).Length;
            if (release.Size > 0 && size != release.Size) throw new InvalidDataException($"size {size} != {release.Size}");
            if (await HashAsync(tmp, ct) != release.Sha256) throw new InvalidDataException("SHA-256 mismatch");
            File.Move(tmp, path, overwrite: true);
            FlowPaths.WriteAtomic(PendingFile, JsonSerializer.Serialize(new Pending(release.Version.ToString(), path, release.Sha256, 0)));
            foreach (var old in Directory.GetFiles(Folder, "Pear-*.exe"))
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
            Log.Write($"pear update: {Describe(release.Version)} downloaded ({size / 1048576.0:N1} MB, sha256 verified)");
            return true;
        }
        catch (OperationCanceledException) { TryDelete(tmp); throw; }
        catch (Exception ex)
        {
            TryDelete(tmp);
            Log.Write($"pear update: download failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Runs the waiting installer silently (Pear must already be closed) and reports whether the new build
    /// is now installed. The file is checked again right before it runs. Gives up on a build after two tries.
    /// </summary>
    public static async Task<bool> InstallPendingAsync()
    {
        var p = ReadPending();
        if (p == null || !Version.TryParse(p.Version, out var version)) return false;
        if (p.Attempts >= 2)
        {
            Log.Write($"pear update: {Describe(version)} failed to install twice, skipping it");
            try { File.WriteAllText(SkipFile, version.ToString()); } catch (Exception) { }
            Discard();
            return false;
        }
        try
        {
            await using (var f = File.OpenRead(p.Path))
                if (Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant() != p.Sha256) { Log.Write("pear update: installer changed on disk, dropped"); Discard(); return false; }
            FlowPaths.WriteAtomic(PendingFile, JsonSerializer.Serialize(p with { Attempts = p.Attempts + 1 }));
            using var process = Process.Start(new ProcessStartInfo(p.Path, "/S") { UseShellExecute = false });
            if (process == null) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try { await process.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                Log.Write("pear update: installer did not finish in 5 minutes");
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return false;
            }
            // The exe can take a moment to appear after the installer exits.
            Version? now = null;
            for (var i = 0; i < 20 && (now = Installed()) is null; i++) await Task.Delay(250);
            var ok = now != null && now >= version;
            Log.Write(ok ? $"pear update: {Describe(version)} installed" : $"pear update: installer exited ({process.ExitCode}) but Pear is {(now == null ? "missing" : Describe(now))}");
            if (ok) Discard();
            return ok;
        }
        catch (Exception ex)
        {
            Log.Write($"pear update: could not run the installer: {ex.Message}");
            return false;
        }
    }

    /// <summary>True when one of Pear's windows is on screen (the user is using Pear itself: don't close it).</summary>
    public static bool WindowShown()
    {
        HashSet<int> pids;
        try { pids = Audio.PearProcessIds(); } catch (Exception) { return false; }
        if (pids.Count == 0) return false;
        var shown = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pids.Contains((int)pid) && GetWindowTextLength(hwnd) > 0) { shown = true; return false; }
            return true;
        }, 0);
        return shown;
    }

    static Pending? ReadPending()
    {
        try { return File.Exists(PendingFile) ? JsonSerializer.Deserialize<Pending>(File.ReadAllText(PendingFile)) : null; }
        catch (Exception) { return null; }
    }

    static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var f = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch (Exception) { } }

    delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(nint hwnd);
}
