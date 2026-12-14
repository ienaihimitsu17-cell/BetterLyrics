using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flow.Services;

internal sealed record LyricLine(double T, string Text);

/// <summary>Timed lines for one song. Synced = false means plain text with no timing.</summary>
internal sealed record Lyrics(string Key, bool Synced, IReadOnlyList<LyricLine> Lines, string Source)
{
    public static Lyrics None(string key) => new(key, false, [], "");
}

/// <summary>
/// Stage 1 lyrics: LRCLIB (free, synced LRC) with a disk cache. Stage 2 swaps in the full
/// multi-source engine (QQ, Kugou, Netease, Apple Music, local files) behind the same call.
/// </summary>
internal sealed partial class LyricsService
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };

    public LyricsService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Flow/0.1 (personal desktop lyrics)");
    }

    public async Task<Lyrics> GetAsync(NowPlaying song, CancellationToken ct)
    {
        var key = song.Key;
        if (string.IsNullOrWhiteSpace(song.Title)) return Lyrics.None(key);

        var cacheFile = Path.Combine(FlowPaths.LyricsCache, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20] + ".json");
        try
        {
            if (File.Exists(cacheFile))
            {
                var cached = JsonSerializer.Deserialize<Lyrics>(await File.ReadAllTextAsync(cacheFile, ct));
                if (cached != null) return cached;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }

        var found = await FetchAsync(song, ct);
        if (found.Lines.Count > 0)
        {
            try { await File.WriteAllTextAsync(cacheFile, JsonSerializer.Serialize(found), ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return found;
    }

    async Task<Lyrics> FetchAsync(NowPlaying song, CancellationToken ct)
    {
        var title = CleanTitle(song.Title);
        var artist = song.Artist.Split([" & ", ", ", " · ", " x ", " feat"], StringSplitOptions.TrimEntries)[0];
        try
        {
            // 1) exact match by title + artist (+ duration when we know it)
            var url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
            if (song.DurationMs > 0) url += $"&duration={(int)Math.Round(song.DurationMs / 1000)}";
            var exact = await TryGetAsync<LrcLibItem>(url, ct);
            if (exact?.SyncedLyrics is { Length: > 0 }) return Parse(song.Key, exact.SyncedLyrics, "LRCLIB");

            // 2) search, prefer synced results whose length is close to the song
            var list = await TryGetAsync<List<LrcLibItem>>($"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}", ct)
                       ?? await TryGetAsync<List<LrcLibItem>>($"https://lrclib.net/api/search?q={Uri.EscapeDataString(title + " " + artist)}", ct);
            var best = list?
                .Where(i => i.SyncedLyrics is { Length: > 0 })
                .OrderBy(i => song.DurationMs > 0 ? Math.Abs(i.Duration - song.DurationMs / 1000) : 0)
                .FirstOrDefault(i => song.DurationMs <= 0 || Math.Abs(i.Duration - song.DurationMs / 1000) < 6);
            if (best != null) return Parse(song.Key, best.SyncedLyrics!, "LRCLIB");

            var plain = exact?.PlainLyrics ?? list?.FirstOrDefault(i => i.PlainLyrics is { Length: > 0 })?.PlainLyrics;
            if (plain is { Length: > 0 })
                return new Lyrics(song.Key, false, plain.Split('\n').Select(l => new LyricLine(0, l.Trim())).Where(l => l.Text.Length > 0).ToList(), "LRCLIB");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write($"lyrics lookup failed: {ex.Message}");
        }
        return Lyrics.None(song.Key);
    }

    async Task<T?> TryGetAsync<T>(string url, CancellationToken ct) where T : class
    {
        using var res = await _http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<T>(LrcJson, ct);
    }

    static readonly JsonSerializerOptions LrcJson = new() { PropertyNameCaseInsensitive = true };

    sealed class LrcLibItem
    {
        public double Duration { get; set; }
        public string? PlainLyrics { get; set; }
        public string? SyncedLyrics { get; set; }
    }

    [GeneratedRegex(@"\[(\d+):(\d+(?:[.:]\d+)?)\]")] private static partial Regex TimeTag();
    [GeneratedRegex(@"\s*[\(\[](official|lyric|lyrics|mv|m/v|audio|video|visualizer|가사|음원)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)] private static partial Regex Noise();

    static string CleanTitle(string t) => Noise().Replace(t, "").Trim();

    static Lyrics Parse(string key, string lrc, string source)
    {
        var lines = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            var tags = TimeTag().Matches(raw);
            if (tags.Count == 0) continue;
            var text = TimeTag().Replace(raw, "").Trim();
            foreach (Match m in tags)
            {
                var min = int.Parse(m.Groups[1].Value);
                var sec = double.Parse(m.Groups[2].Value.Replace(':', '.'), System.Globalization.CultureInfo.InvariantCulture);
                lines.Add(new LyricLine(min * 60000 + sec * 1000, text));
            }
        }
        lines.Sort((a, b) => a.T.CompareTo(b.T));
        return new Lyrics(key, true, lines, source);
    }
}
