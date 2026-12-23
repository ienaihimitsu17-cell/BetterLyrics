using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Flow.Services;

/// <summary>
/// Updates the installed Flow from this repository's GitHub releases (tag "flow-v0.1.N", asset FlowSetup.exe,
/// published by the dev build). The installer is downloaded in the background, checked against the SHA-256
/// GitHub reports for it, and run silently the next time Flow starts (or at once with "지금 업데이트").
/// Builds started from "Flow 실행.cmd" never update themselves.
/// </summary>
internal static class Updater
{
    const string Repo = "ienaihimitsu17-cell/BetterLyrics";
    const string TagPrefix = "flow-v";
    const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";

    // Declared before Http: static fields initialize in order, and the client's User-Agent uses it.
    public static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 1, 0));

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Flow", Current.ToString()));
        return http;
    }

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Only the installed copy updates itself, and not one installed from local code by
    /// "Flow 설치.cmd" (it leaves a local-build marker; the real installer removes it).</summary>
    public static bool Enabled =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), Path.GetFullPath(Startup.InstalledExe), StringComparison.OrdinalIgnoreCase)
        && !File.Exists(Path.Combine(Path.GetDirectoryName(Startup.InstalledExe) ?? "", "local-build"));

    static string Folder => Directory.CreateDirectory(Path.Combine(FlowPaths.Root, "updates")).FullName;
    static string PendingFile => Path.Combine(Folder, "pending.json");
    static string SkipFile => Path.Combine(Folder, "skip.txt");
    public static string InstallLog => Path.Combine(Folder, "install.log");

    /// <summary>A version whose installer failed twice: automatic checks leave it alone (a manual check retries).</summary>
    public static Version? Skipped
    {
        get { try { return File.Exists(SkipFile) && Version.TryParse(File.ReadAllText(SkipFile).Trim(), out var v) ? v : null; } catch (Exception) { return null; } }
    }

    public static void Unskip() => TryDelete(SkipFile);

    /// <summary>Automatic updates turned off: forget a downloaded one too.</summary>
    public static void Discard()
    {
        if (ReadPending() is { } p) Clear(p);
        else TryDelete(PendingFile);
    }

    /// <summary>Leftover installers and half downloads (an installer can't delete itself while it runs).</summary>
    public static void Cleanup()
    {
        try
        {
            var keep = ReadPending()?.Path;
            foreach (var f in Directory.GetFiles(Folder, "FlowSetup-*"))
                if (!string.Equals(f, keep, StringComparison.OrdinalIgnoreCase)) TryDelete(f);
        }
        catch (Exception) { }
    }

    public sealed record Release(Version Version, string Url, long Size, string? Sha256, string[]? Notes = null);

    sealed record Pending(string Version, string Path, string Sha256, int Attempts, string[]? Notes = null);

    /// <summary>What changed, for people: the "- " lines of the release text (release-notes.txt), at most 3.</summary>
    internal static string[] NotesOf(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return [];
        return body.Replace("\r", "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("- ", StringComparison.Ordinal) && l.Length > 2)
            .Select(l => l[2..].Trim())
            .Select(l => l.Length > 60 ? l[..(char.IsHighSurrogate(l[58]) ? 58 : 59)] + "…" : l)
            .Take(3).ToArray();
    }

    /// <summary>The change notes of the downloaded update, if any.</summary>
    public static string[] ReadyNotes() => Ready() != null ? ReadPending()?.Notes ?? [] : [];

    internal static Version? ParseTag(string? tag)
    {
        if (tag == null || !tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        return Version.TryParse(tag[TagPrefix.Length..], out var v) ? Normalize(v) : null;
    }

    /// <summary>The newest published Flow release, or null when none could be read.</summary>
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

    internal static Release? Pick(JsonElement releases)
    {
        Release? best = null;
        if (releases.ValueKind != JsonValueKind.Array) return null;
        foreach (var r in releases.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            if (r.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var version = ParseTag(r.TryGetProperty("tag_name", out var t) ? t.GetString() : null);
            if (version == null || (best != null && version <= best.Version)) continue;
            if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (name != "FlowSetup.exe" || url == null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var len) ? len : 0;
                var digest = a.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String ? dg.GetString() : null;
                var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
                best = new Release(version, url, size, sha, NotesOf(r.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() : null));
                break;
            }
        }
        return best;
    }

    /// <summary>Downloads and checks the installer; afterwards it waits in the updates folder for the next start.</summary>
    public static async Task<bool> DownloadAsync(Release release, IProgress<double>? progress, CancellationToken ct)
    {
        var path = Path.Combine(Folder, $"FlowSetup-{release.Version}.exe");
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
                int read;
                // A stalled connection would otherwise wait forever (the client timeout ends at the headers).
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    stall.CancelAfter(TimeSpan.FromSeconds(45));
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
            var sha = await HashAsync(tmp, ct);
            if (release.Sha256 != null && sha != release.Sha256) throw new InvalidDataException("SHA-256 mismatch");
            File.Move(tmp, path, overwrite: true);
            FlowPaths.WriteAtomic(PendingFile, JsonSerializer.Serialize(new Pending(release.Version.ToString(), path, sha, 0, release.Notes)));
            foreach (var old in Directory.GetFiles(Folder, "FlowSetup-*.exe"))
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
            Log.Write($"update: {release.Version} downloaded ({size / 1048576.0:N1} MB, sha256 {(release.Sha256 != null ? "verified" : "not published")})");
            return true;
        }
        catch (OperationCanceledException) { TryDelete(tmp); throw; }
        catch (Exception ex)
        {
            TryDelete(tmp);
            Log.Write($"update: download failed: {ex.Message}");
            return false;
        }
    }

    static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var f = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch (Exception) { } }

    /// <summary>A downloaded update newer than this Flow (checked file), or null.</summary>
    public static Version? Ready()
    {
        var p = ReadPending();
        return p != null && Version.TryParse(p.Version, out var v) && v > Current && File.Exists(p.Path) ? v : null;
    }

    static Pending? ReadPending()
    {
        try { return File.Exists(PendingFile) ? JsonSerializer.Deserialize<Pending>(File.ReadAllText(PendingFile)) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Called first thing at startup: when an update is waiting, run its installer silently and let this
    /// process end (the installer starts Flow again). Gives up on a version after two tries.
    /// </summary>
    /// <param name="open">Flow was started by the user (not at sign-in): open it once the update is in.</param>
    public static bool TryApplyPending(bool open)
    {
        if (!Enabled) return false;
        var p = ReadPending();
        if (p == null) return false;
        try
        {
            if (!Version.TryParse(p.Version, out var v) || v <= Current || !File.Exists(p.Path) || p.Attempts >= 2)
            {
                if (v != null && v <= Current) Log.Write($"update: {v} is installed");
                else if (v != null && p.Attempts >= 2)
                {
                    // Two silent installs of this version did not finish: stop retrying it automatically.
                    Log.Write($"update: {v} failed to install twice, skipping it (see updates\\install.log)");
                    try { File.WriteAllText(SkipFile, v.ToString()); } catch (Exception) { }
                }
                Clear(p);
                return false;
            }
            using (var f = File.OpenRead(p.Path))
                if (Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant() != p.Sha256) { Clear(p); return false; }
            FlowPaths.WriteAtomic(PendingFile, JsonSerializer.Serialize(p with { Attempts = p.Attempts + 1 }));
            Log.Write($"update: installing {v} (try {p.Attempts + 1})");
            Log.Flush();
            Start(p.Path, open);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write($"update: could not start the installer: {ex.Message}");
            return false;
        }
    }

    /// <summary>"지금 업데이트": start the waiting installer; the caller then quits Flow (Pear keeps playing).</summary>
    public static bool StartNow()
    {
        var p = ReadPending();
        if (!Enabled || p == null || !File.Exists(p.Path)) return false;
        try
        {
            FlowPaths.WriteAtomic(PendingFile, JsonSerializer.Serialize(p with { Attempts = p.Attempts + 1 }));
            Start(p.Path, open: false);
            return true;
        }
        catch (Exception ex) { Log.Write($"update: could not start the installer: {ex.Message}"); return false; }
    }

    // /FLOWRUN tells the installer to start Flow again afterwards, whether the install worked or not
    // (a failed update must never leave the user without Flow).
    static void Start(string path, bool open) =>
        Process.Start(new ProcessStartInfo(path,
            $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /FLOWRUN={(open ? "open" : "autostart")} /LOG=\"{InstallLog}\"") { UseShellExecute = false })?.Dispose();

    static void Clear(Pending p)
    {
        TryDelete(PendingFile);
        TryDelete(p.Path);
    }
}
