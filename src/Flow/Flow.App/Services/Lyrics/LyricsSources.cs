using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Parsers;
using Lyricify.Lyrics.Searchers;

namespace Flow.Services.Lyrics;

/// <summary>What we know about the song we look lyrics up for.</summary>
internal sealed record SongQuery(string Key, string Title, string CleanTitle, string Artist, string MainArtist, string Album, double DurationMs);

internal interface ILyricsSource
{
    LyricsSource Id { get; }

    /// <summary>Up to <paramref name="max"/> candidates with their lyrics already downloaded and parsed.</summary>
    Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct);
}

/// <summary>Turns the lyric library's parsed data into Flow's lines.</summary>
internal static partial class LyricsConvert
{
    public static List<LyricLine> FromData(LyricsData? data, double? songMs = null)
    {
        var src = data?.Lines?.Where(l => l != null && !string.IsNullOrWhiteSpace(l.Text)).ToList() ?? [];
        var lines = new List<LyricLine>(src.Count);
        for (var i = 0; i < src.Count; i++)
        {
            var l = src[i];
            var t = l.StartTime ?? -1;
            List<LyricWord>? words = null;
            if (l is SyllableLineInfo s && s.IsSyllable)
                words = s.Syllables.Where(x => x.Text.Length > 0).Select(x => new LyricWord(x.StartTime, Math.Max(0, x.EndTime - x.StartTime), x.Text)).ToList();
            string? tr = null;
            if (l is IFullLineInfo full && full.Translations is { Count: > 0 } tdict)
                tr = tdict.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            var nextStart = i + 1 < src.Count ? src[i + 1].StartTime : null;
            var end = l.EndTime ?? nextStart ?? (songMs ?? t + 5000);
            var (side, bg) = DuetInfo(l);
            lines.Add(new LyricLine(t, end, l.Text.Trim(), words, tr, null, side, bg));
        }
        return lines;
    }

    /// <summary>
    /// Duet side and background vocals, where the source has them (TTML from AMLL). Read by name, so an older
    /// lyrics library without them still works (no duet then).
    /// </summary>
    static (int Side, string? Bg) DuetInfo(object line)
    {
        try
        {
            var type = line.GetType();
            var side = type.GetProperty("LyricsAlignment")?.GetValue(line)?.ToString() switch { "Left" => 1, "Right" => 2, _ => 0 };
            var sub = type.GetProperty("SubLine")?.GetValue(line);
            var bg = sub?.GetType().GetProperty("Text")?.GetValue(sub) as string;
            bg = string.IsNullOrWhiteSpace(bg) ? null : bg.Trim().Trim('(', ')', '（', '）').Trim();
            return (side, string.IsNullOrEmpty(bg) ? null : bg);
        }
        catch (Exception) { return (0, null); }
    }

    /// <summary>Adds a translation/romanization from a second LRC, matched by start time.</summary>
    public static List<LyricLine> Attach(List<LyricLine> lines, string? lrc, bool romanization)
    {
        if (string.IsNullOrWhiteSpace(lrc) || lines.Count == 0) return lines;
        List<ILineInfo> extra;
        try { extra = LrcParser.Parse(lrc).Lines ?? []; }
        catch (Exception) { return lines; }
        var byTime = extra.Where(e => e.StartTime != null && !string.IsNullOrWhiteSpace(e.Text)).ToList();
        if (byTime.Count == 0) return lines;
        return lines.Select(l =>
        {
            var match = byTime.FirstOrDefault(e => Math.Abs(e.StartTime!.Value - l.T) <= 350);
            if (match == null || match.Text.Trim() == l.Text) return l;
            return romanization ? l with { Ro = match.Text.Trim() } : l with { Tr = match.Text.Trim() };
        }).ToList();
    }

    public static bool IsSynced(IReadOnlyList<LyricLine> lines) => lines.Count > 0 && lines.All(l => l.T >= 0) && lines.Select(l => l.T).Distinct().Count() > Math.Min(2, lines.Count - 1);

    // ---- matching ----

    [GeneratedRegex(@"\s*[\(\[【（].*?[\)\]】）]")] private static partial Regex Brackets();
    [GeneratedRegex(@"\s+(-|–|—)\s+.*$")] private static partial Regex DashTail();
    [GeneratedRegex(@"[\s\p{P}\p{S}]+")] private static partial Regex Junk();
    [GeneratedRegex(@"\s*(feat\.?|ft\.?|featuring|with)\s+.*$", RegexOptions.IgnoreCase)] private static partial Regex Feat();

    /// <summary>"Revolution (Stripped) [Official MV]" → "Revolution".</summary>
    public static string CleanTitle(string title)
    {
        var t = Brackets().Replace(title, "");
        t = DashTail().Replace(t, "");
        t = Feat().Replace(t, "");
        return string.IsNullOrWhiteSpace(t) ? title.Trim() : t.Trim();
    }

    public static string MainArtist(string artist) =>
        artist.Split([",", "&", " x ", " X ", "、", "/", " feat", " ft.", " · ", " 및 ", " and ", " 와 ", " 과 "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? artist;

    static string Norm(string s) => Junk().Replace(s.ToLowerInvariant().Normalize(NormalizationForm.FormKC), "");

    public static double TitleScore(string a, string b)
    {
        var x = Norm(CleanTitle(a)); var y = Norm(CleanTitle(b));
        if (x.Length == 0 || y.Length == 0) return 0;
        if (x == y) return 1;
        if (x.Contains(y) || y.Contains(x)) return .85;
        return Similarity(x, y);
    }

    public static double ArtistScore(string mine, string theirs)
    {
        var a = mine.Split([",", "&", " x ", "、", "/", "·", " feat", " ft.", " 및 ", " and "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(s => s.Length > 0).ToList();
        var b = theirs.Split([",", "&", " x ", "、", "/", "·", " feat", " ft.", " 및 ", " and "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(s => s.Length > 0).ToList();
        if (a.Count == 0 || b.Count == 0) return .4;
        var best = 0.0;
        foreach (var x in a)
            foreach (var y in b)
                best = Math.Max(best, x == y ? 1 : x.Contains(y) || y.Contains(x) ? .85 : Similarity(x, y));
        return best;
    }

    public static double DurationScore(double mineMs, double? theirsMs)
    {
        if (mineMs <= 0 || theirsMs is not > 0) return .5;
        var d = Math.Abs(mineMs - theirsMs.Value) / 1000;
        return d <= 2 ? 1 : d <= 4 ? .8 : d <= 8 ? .45 : d <= 15 ? .15 : 0;
    }

    public static double Score(SongQuery q, string title, string artist, double? durationMs) =>
        TitleScore(q.Title, title) * .45 + ArtistScore(q.Artist, artist) * .35 + DurationScore(q.DurationMs, durationMs) * .20;

    /// <summary>1 − normalized edit distance.</summary>
    static double Similarity(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return 1 - (double)d[a.Length, b.Length] / Math.Max(a.Length, b.Length);
    }

    public static LyricsResult Make(SongQuery q, LyricsSource src, string id, string title, string artist, double? durationMs, List<LyricLine> lines)
    {
        var synced = IsSynced(lines);
        if (!synced) lines = lines.Select(l => l with { T = -1, Words = null }).ToList();
        var words = synced && lines.Count(l => l.Words is { Count: > 1 }) >= lines.Count / 2;
        return new LyricsResult(q.Key, src, id, title, artist, durationMs, synced, words, lines, Score(q, title, artist, durationMs));
    }
}

// ---------------------------------------------------------------- LRCLIB (public, line sync)
internal sealed class LrcLibSource : ILyricsSource
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    public LyricsSource Id => LyricsSource.LrcLib;

    public LrcLibSource() => _http.DefaultRequestHeaders.UserAgent.ParseAdd("Flow/0.1 (personal desktop lyrics)");

    sealed class Item
    {
        public int Id { get; set; }
        public string? TrackName { get; set; }
        public string? ArtistName { get; set; }
        public double? Duration { get; set; } // some entries have none (null): that used to throw away every result
        public string? PlainLyrics { get; set; }
        public string? SyncedLyrics { get; set; }
    }

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var url = $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(q.CleanTitle)}&artist_name={Uri.EscapeDataString(q.MainArtist)}";
        var items = await Get(url, ct);
        if (items is not { Count: > 0 }) items = await Get($"https://lrclib.net/api/search?q={Uri.EscapeDataString(q.CleanTitle + " " + q.MainArtist)}", ct);
        var list = new List<LyricsResult>();
        foreach (var it in (items ?? []).OrderByDescending(i => !string.IsNullOrEmpty(i.SyncedLyrics)).ThenBy(i => i.Duration is double d ? Math.Abs(d * 1000 - q.DurationMs) : double.MaxValue).Take(max * 2))
        {
            var raw = it.SyncedLyrics ?? it.PlainLyrics;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var lines = string.IsNullOrEmpty(it.SyncedLyrics)
                ? raw.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).Select(s => new LyricLine(-1, -1, s)).ToList()
                : LyricsConvert.FromData(LrcParser.Parse(raw), q.DurationMs);
            if (lines.Count == 0) continue;
            list.Add(LyricsConvert.Make(q, Id, it.Id.ToString(CultureInfo.InvariantCulture), it.TrackName ?? "", it.ArtistName ?? "", it.Duration * 1000, lines));
            if (list.Count >= max) break;
        }
        return list;
    }

    async Task<List<Item>?> Get(string url, CancellationToken ct)
    {
        using var res = await _http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<List<Item>>(Json, ct);
    }
}

// ---------------------------------------------------------------- QQ Music (word sync via QRC)
internal sealed class QQSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.QQ;

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var found = await SearcherHelper.QQMusicSearcher.SearchForResults(LibQuery.Track(q));
        var list = new List<LyricsResult>();
        foreach (var r in found.OfType<QQMusicSearchResult>().Take(max))
        {
            ct.ThrowIfCancellationRequested();
            var resp = await ProviderHelper.QQMusicApi.GetLyricsAsync(r.Id);
            if (string.IsNullOrWhiteSpace(resp?.Lyrics)) continue;
            // QRC lines look like "[1234,567]word(1234,100)…"; otherwise it is plain LRC.
            var isQrc = Regex.IsMatch(resp.Lyrics, @"^\[\d+,\d+\]", RegexOptions.Multiline);
            var data = isQrc ? QrcParser.Parse(resp.Lyrics) : LrcParser.Parse(resp.Lyrics);
            var lines = LyricsConvert.FromData(data, q.DurationMs);
            if (lines.Count == 0) lines = LyricsConvert.FromData(LrcParser.Parse(resp.Lyrics), q.DurationMs);
            lines = LyricsConvert.Attach(lines, resp.Trans, romanization: false);
            if (lines.Count > 0) list.Add(LyricsConvert.Make(q, Id, r.Id, r.Title, string.Join(", ", r.Artists), r.DurationMs, lines));
        }
        return list;
    }
}

// ---------------------------------------------------------------- Netease (word sync via YRC, translations)
internal sealed class NeteaseSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.Netease;

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var found = await SearcherHelper.NeteaseSearcher.SearchForResults(LibQuery.Track(q));
        var list = new List<LyricsResult>();
        foreach (var r in found.OfType<NeteaseSearchResult>().Take(max))
        {
            ct.ThrowIfCancellationRequested();
            var res = await Fetch(q, r.Id, r.Title, string.Join(", ", r.Artists), r.DurationMs);
            if (res != null) list.Add(res);
        }
        return list;
    }

    public async Task<LyricsResult?> Fetch(SongQuery q, string id, string title, string artist, double? durationMs)
    {
        Lyricify.Lyrics.Providers.Web.Netease.LyricResult? resp = null;
        try { resp = await ProviderHelper.NeteaseApi.GetLyricNew(id); } catch (Exception) { }
        if (string.IsNullOrWhiteSpace(resp?.Yrc?.Lyric) && string.IsNullOrWhiteSpace(resp?.Lrc?.Lyric))
            resp = await ProviderHelper.NeteaseApi.GetLyric(id);
        if (resp == null) return null;

        List<LyricLine> lines = [];
        if (!string.IsNullOrWhiteSpace(resp.Yrc?.Lyric))
        {
            try { lines = LyricsConvert.FromData(YrcParser.Parse(resp.Yrc.Lyric), q.DurationMs); } catch (Exception) { }
        }
        if (lines.Count == 0 && !string.IsNullOrWhiteSpace(resp.Lrc?.Lyric))
            lines = LyricsConvert.FromData(LrcParser.Parse(resp.Lrc.Lyric), q.DurationMs);
        if (lines.Count == 0) return null;
        lines = LyricsConvert.Attach(lines, resp.Ytlrc?.Lyric ?? resp.Tlyric?.Lyric, romanization: false);
        lines = LyricsConvert.Attach(lines, resp.Yromalrc?.Lyric ?? resp.Romalrc?.Lyric, romanization: true);
        return LyricsConvert.Make(q, Id, id, title, artist, durationMs, lines);
    }
}

// ---------------------------------------------------------------- Kugou (word sync via KRC)
internal sealed class KugouSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.Kugou;

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var found = await SearcherHelper.KugouSearcher.SearchForResults(LibQuery.Track(q));
        var list = new List<LyricsResult>();
        foreach (var r in found.OfType<KugouSearchResult>().Take(max))
        {
            ct.ThrowIfCancellationRequested();
            var search = await ProviderHelper.KugouApi.GetSearchLyrics(hash: r.Hash);
            var c = search?.Candidates?.FirstOrDefault();
            if (c == null) continue;
            var krc = await Lyricify.Lyrics.Decrypter.Krc.Helper.GetLyricsAsync(c.Id, c.AccessKey);
            if (string.IsNullOrWhiteSpace(krc)) continue;
            var lines = LyricsConvert.FromData(KrcParser.Parse(krc), q.DurationMs);
            try
            {
                var tr = KrcTranslationParser.GetTranslationFromKrc(krc);
                if (tr != null && tr.Count == lines.Count)
                    lines = lines.Select((l, i) => string.IsNullOrWhiteSpace(tr[i]) ? l : l with { Tr = tr[i] }).ToList();
            }
            catch (Exception) { }
            if (lines.Count > 0) list.Add(LyricsConvert.Make(q, Id, r.Hash, r.Title, string.Join(", ", r.Artists), r.DurationMs, lines));
        }
        return list;
    }
}

// ---------------------------------------------------------------- AMLL TTML DB (hand-made word sync, from GitHub)
internal sealed class AmllSource : ILyricsSource
{
    const string Base = "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/refs/heads/main";
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly SemaphoreSlim _indexLock = new(1, 1);
    List<(string[] Titles, string[] Artists, string File)>? _index;
    public LyricsSource Id => LyricsSource.Amll;

    string IndexPath => Path.Combine(FlowPaths.Root, "amll-index.jsonl");

    async Task<List<(string[] Titles, string[] Artists, string File)>> IndexAsync(CancellationToken ct)
    {
        if (_index != null) return _index;
        await _indexLock.WaitAsync(ct);
        try
        {
            if (_index != null) return _index;
            var fresh = File.Exists(IndexPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(IndexPath) < TimeSpan.FromDays(2);
            if (!fresh)
            {
                try
                {
                    var text = await _http.GetStringAsync($"{Base}/metadata/raw-lyrics-index.jsonl", ct);
                    await File.WriteAllTextAsync(IndexPath, text, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { Log.Write($"AMLL index download failed: {ex.Message}"); }
            }
            var list = new List<(string[], string[], string)>();
            if (File.Exists(IndexPath))
                foreach (var line in await File.ReadAllLinesAsync(IndexPath, ct))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("rawLyricFile", out var f) || !root.TryGetProperty("metadata", out var meta)) continue;
                        string[] titles = [], artists = [];
                        foreach (var m in meta.EnumerateArray())
                        {
                            if (m.GetArrayLength() != 2) continue;
                            var k = m[0].GetString();
                            var vals = m[1].EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0).ToArray();
                            if (k == "musicName") titles = vals;
                            else if (k == "artists") artists = vals;
                        }
                        if (titles.Length > 0) list.Add((titles, artists, f.GetString() ?? ""));
                    }
                    catch (JsonException) { }
                }
            return _index = list;
        }
        finally { _indexLock.Release(); }
    }

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var index = await IndexAsync(ct);
        var best = index
            .Select(e => (e, s: e.Titles.Max(t => LyricsConvert.TitleScore(q.Title, t)) * .6 + (e.Artists.Length == 0 ? .2 : e.Artists.Max(a => LyricsConvert.ArtistScore(q.Artist, a))) * .4))
            .Where(x => x.s >= .7)
            .OrderByDescending(x => x.s)
            .Take(max)
            .ToList();
        var list = new List<LyricsResult>();
        foreach (var (e, _) in best)
        {
            var ttml = await _http.GetStringAsync($"{Base}/raw-lyrics/{e.File}", ct);
            var lines = LyricsConvert.FromData(TtmlParser.Parse(ttml), q.DurationMs);
            if (lines.Count == 0) continue;
            var r = LyricsConvert.Make(q, Id, e.File, e.Titles[0], string.Join(", ", e.Artists), null, lines);
            // No duration in the index: judge on title and artist only.
            list.Add(r with { Score = LyricsConvert.TitleScore(q.Title, e.Titles[0]) * .6 + LyricsConvert.ArtistScore(q.Artist, string.Join(", ", e.Artists)) * .4 });
        }
        return list;
    }
}

// ---------------------------------------------------------------- .lrc / .ttml files in the Music folder
internal sealed class LocalSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.Local;

    public static string Folder => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

    public Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct) => Task.Run(() =>
    {
        var list = new List<LyricsResult>();
        if (!Directory.Exists(Folder)) return list;
        var files = new List<string>();
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
            files.AddRange(Directory.EnumerateFiles(Folder, "*.lrc", opts).Take(20000));
            files.AddRange(Directory.EnumerateFiles(Folder, "*.ttml", opts).Take(20000));
        }
        catch (Exception) { return list; }
        var scored = files.Select(f => (f, s: LyricsConvert.TitleScore(q.Title, Path.GetFileNameWithoutExtension(f).Split(" - ").Last()) * .7
                                              + (Path.GetFileNameWithoutExtension(f).Contains(q.MainArtist, StringComparison.OrdinalIgnoreCase) ? .3 : 0)))
            .Where(x => x.s >= .6).OrderByDescending(x => x.s).Take(max);
        foreach (var (f, s) in scored)
        {
            ct.ThrowIfCancellationRequested();
            var text = File.ReadAllText(f);
            var data = f.EndsWith(".ttml", StringComparison.OrdinalIgnoreCase) ? TtmlParser.Parse(text) : LrcParser.Parse(text);
            var lines = LyricsConvert.FromData(data, q.DurationMs);
            if (lines.Count == 0) continue;
            list.Add(LyricsConvert.Make(q, Id, f, Path.GetFileNameWithoutExtension(f), "", null, lines) with { Score = s });
        }
        return list;
    }, ct);
}

internal static class LibQuery
{
    public static TrackMultiArtistMetadata Track(SongQuery q) => new()
    {
        Title = q.CleanTitle,
        Artist = q.MainArtist,
        Album = q.Album,
        DurationMs = q.DurationMs > 0 ? (int)q.DurationMs : null,
    };
}
