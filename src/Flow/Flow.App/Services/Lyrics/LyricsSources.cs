using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Parsers;
using Lyricify.Lyrics.Searchers;

namespace Flow.Services.Lyrics;

/// <summary>What we know about the song we look lyrics up for.</summary>
internal sealed record SongQuery(string Key, string Title, string CleanTitle, string Artist, string MainArtist, string Album, double DurationMs, string? VideoId = null, bool Automatic = false)
{
    public Action<LyricsResult>? EarlyWordMatch { get; init; }
}

internal interface ILyricsSource
{
    LyricsSource Id { get; }

    /// <summary>Up to <paramref name="max"/> candidates with their lyrics already downloaded and parsed.</summary>
    Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct);
}

/// <summary>Turns the lyric library's parsed data into Flow's lines.</summary>
internal static partial class LyricsConvert
{
    // English phrases often survive verbatim on both sides. Compare Hangul
    // with competing scripts (especially Han and kana), ignoring ASCII lyrics.
    internal static bool IsKorean(string text)
    {
        int hangul = 0, other = 0;
        foreach (var ch in text)
        {
            if (ch is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3131' and <= '\u318E')
                hangul++;
            else if (ch > 127 && char.IsLetter(ch)) other++;
        }
        return hangul > 0 && hangul >= 2 * other;
    }

    public static List<LyricLine> FromData(LyricsData? data, double? songMs = null, bool timedEnds = false)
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
            {
                // TTML can have several translations. KRC's sole entry can be
                // labelled "zh" even when its actual text is Korean.
                tr = tdict.Count == 1 ? tdict.Values.First() :
                    tdict.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && IsKorean(ExternalText.Decode(v)));
            }
            var nextStart = i + 1 < src.Count ? src[i + 1].StartTime : null;
            var end = l.EndTime ?? nextStart ?? (songMs ?? t + 5000);
            var (side, bg) = DuetInfo(l);
            lines.Add(new LyricLine(t, end, l.Text.Trim(), words, tr, null, side, bg, timedEnds && l.EndTime > t));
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
        return MatchExtra(lines, extra, romanization);
    }

    internal static List<LyricLine> MatchExtra(List<LyricLine> lines, IEnumerable<ILineInfo> extra, bool romanization)
    {
        var available = extra.Where(e => e.StartTime >= 0 && !string.IsNullOrWhiteSpace(e.Text))
            .GroupBy(e => (double)e.StartTime!.Value).ToDictionary(g => g.Key, g => new Queue<ILineInfo>(g));
        var result = lines.ToList();
        var unmatched = new List<int>();
        void Take(int i, double time)
        {
            var group = available[time];
            var text = group.Dequeue().Text.Trim();
            if (group.Count == 0) available.Remove(time);
            var line = lines[i];
            if (text != line.Text) result[i] = romanization ? line with { Ro = text } : line with { Tr = text };
        }
        // Reserve exact timestamps first. An adjacent line must not steal or reuse a translation.
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].T;
            if (t < 0) continue;
            if (available.ContainsKey(t)) Take(i, t);
            else unmatched.Add(i);
        }
        foreach (var i in unmatched)
        {
            if (available.Count == 0) break;
            var t = lines[i].T;
            var nearest = available.Keys.MinBy(time => Math.Abs(time - t));
            if (Math.Abs(nearest - t) <= 350) Take(i, nearest);
        }
        return result;
    }

    public static bool IsSynced(IReadOnlyList<LyricLine> lines) => lines.Count > 0 && lines.All(l => l.T >= 0) &&
        (lines.Count == 1 || lines.Any(l => l.T != lines[0].T || l.Words is { Count: > 1 }));

    // A provider can split a single reference across two timed syllables.
    // Give the symbol to the first one and keep the following syllable's time.
    static IReadOnlyList<LyricWord>? DecodeWords(IReadOnlyList<LyricWord>? words)
    {
        if (words == null || !words.Any(w => w.Text.Contains('&'))) return words;
        var raw = string.Concat(words.Select(w => w.Text));
        var entity = ExternalText.Entity().Match(raw);
        if (!entity.Success) return words;
        var result = new List<LyricWord>(words.Count);
        int end = 0, pos = 0;
        foreach (var w in words)
        {
            var start = end;
            end += w.Text.Length;
            if (pos >= end) continue;
            if (pos == start && (!entity.Success || entity.Index >= end))
            {
                result.Add(w);
                pos = end;
                continue;
            }
            var text = new System.Text.StringBuilder();
            while (entity.Success && entity.Index < end)
            {
                text.Append(raw, pos, entity.Index - pos).Append(ExternalText.DecodeEntity(entity.Value));
                pos = entity.Index + entity.Length;
                entity = entity.NextMatch();
            }
            if (pos < end) text.Append(raw, pos, end - pos);
            pos = Math.Max(pos, end);
            if (text.Length > 0) result.Add(w with { Text = text.ToString() });
        }
        return result;
    }

    static LyricLine DecodeLine(LyricLine line)
    {
        var text = ExternalText.Decode(line.Text);
        var tr = ExternalText.Decode(line.Tr);
        var ro = ExternalText.Decode(line.Ro);
        var bg = ExternalText.Decode(line.Bg);
        var words = DecodeWords(line.Words);
        return text == line.Text && tr == line.Tr && ro == line.Ro && bg == line.Bg && words == line.Words ? line :
            line with { Text = text, Words = words, Tr = tr, Ro = ro, Bg = bg };
    }

    // Existing picks and disk cache entries predate text normalization.
    public static LyricsResult? FromDisk(LyricsResult? r) => r == null || r.TextDecoded ? r : r with
    {
        Title = ExternalText.Decode(r.Title), Artist = ExternalText.Decode(r.Artist),
        Lines = r.Lines.Select(DecodeLine).ToList(), TextDecoded = true,
    };

    public static LyricsResult Make(SongQuery q, LyricsSource src, string id, string title, string artist, double? durationMs, List<LyricLine> lines, string? album = null)
    {
        // YTM uses the media session's title and artist. AMLL decodes its index before matching.
        if (src is not (LyricsSource.YouTubeMusic or LyricsSource.Amll))
        {
            title = ExternalText.Decode(title);
            artist = ExternalText.Decode(artist);
            album = ExternalText.Decode(album);
        }
        for (int i = 0; i < lines.Count; i++) lines[i] = DecodeLine(lines[i]);
        var synced = IsSynced(lines);
        if (synced && lines.Zip(lines.Skip(1)).Any(p => p.First.T > p.Second.T))
            lines = lines.OrderBy(l => l.T).ToList();
        if (!synced) lines = lines.Select(l => l with { T = -1, Words = null }).ToList();
        var words = synced && lines.Count(l => l.Words is { Count: > 1 }) * 2 >= lines.Count;
        return new LyricsResult(q.Key, src, id, title, artist, durationMs, synced, words, lines, Score(q, title, artist, durationMs)) { TextDecoded = true, Album = album };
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
        public string? AlbumName { get; set; }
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
            list.Add(LyricsConvert.Make(q, Id, it.Id.ToString(CultureInfo.InvariantCulture), it.TrackName ?? "", it.ArtistName ?? "", it.Duration * 1000, lines, it.AlbumName));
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
        return await LibQuery.Download(q, found.OfType<QQMusicSearchResult>().Take(max), async r =>
        {
            var resp = await ProviderHelper.QQMusicApi.GetLyricsAsync(r.Id);
            if (string.IsNullOrWhiteSpace(resp?.Lyrics)) return null;
            // QRC lines look like "[1234,567]word(1234,100)…"; otherwise it is plain LRC.
            var isQrc = Regex.IsMatch(resp.Lyrics, @"^\[\d+,\d+\]", RegexOptions.Multiline);
            var data = isQrc ? QrcParser.Parse(resp.Lyrics) : LrcParser.Parse(resp.Lyrics);
            var lines = LyricsConvert.FromData(data, q.DurationMs, timedEnds: isQrc);
            if (lines.Count == 0) lines = LyricsConvert.FromData(LrcParser.Parse(resp.Lyrics), q.DurationMs);
            lines = LyricsConvert.Attach(lines, resp.Trans, romanization: false);
            return lines.Count == 0 ? null : LyricsConvert.Make(q, Id, r.Id, r.Title, string.Join(", ", r.Artists), r.DurationMs, lines, r.Album);
        }, ct);
    }
}

// ---------------------------------------------------------------- Netease (word sync via YRC, translations)
internal sealed class NeteaseSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.Netease;

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var found = await SearcherHelper.NeteaseSearcher.SearchForResults(LibQuery.Track(q));
        return await LibQuery.Download(q, found.OfType<NeteaseSearchResult>().Take(max),
            r => Fetch(q, r.Id, r.Title, string.Join(", ", r.Artists), r.DurationMs, r.Album), ct);
    }

    public async Task<LyricsResult?> Fetch(SongQuery q, string id, string title, string artist, double? durationMs, string? album = null)
    {
        Lyricify.Lyrics.Providers.Web.Netease.LyricResult? resp = null;
        try { resp = await ProviderHelper.NeteaseApi.GetLyricNew(id); } catch (Exception) { }
        if (string.IsNullOrWhiteSpace(resp?.Yrc?.Lyric) && string.IsNullOrWhiteSpace(resp?.Lrc?.Lyric))
            resp = await ProviderHelper.NeteaseApi.GetLyric(id);
        if (resp == null) return null;

        List<LyricLine> lines = [];
        if (!string.IsNullOrWhiteSpace(resp.Yrc?.Lyric))
        {
            try { lines = LyricsConvert.FromData(YrcParser.Parse(resp.Yrc.Lyric), q.DurationMs, timedEnds: true); } catch (Exception) { }
        }
        if (lines.Count == 0 && !string.IsNullOrWhiteSpace(resp.Lrc?.Lyric))
            lines = LyricsConvert.FromData(LrcParser.Parse(resp.Lrc.Lyric), q.DurationMs);
        if (lines.Count == 0) return null;
        lines = LyricsConvert.Attach(lines, resp.Ytlrc?.Lyric ?? resp.Tlyric?.Lyric, romanization: false);
        lines = LyricsConvert.Attach(lines, resp.Yromalrc?.Lyric ?? resp.Romalrc?.Lyric, romanization: true);
        return LyricsConvert.Make(q, Id, id, title, artist, durationMs, lines, album);
    }
}

// ---------------------------------------------------------------- Kugou (word sync via KRC)
internal sealed class KugouSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.Kugou;

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        var start = Environment.TickCount64;
        var found = await SearcherHelper.KugouSearcher.SearchForResults(LibQuery.Track(q));
        ct.ThrowIfCancellationRequested();
        var searched = Environment.TickCount64;
        Log.Write($"lyrics Kugou: search={searched - start}ms");
        return await LibQuery.Download(q, found.OfType<KugouSearchResult>().Take(max), async r =>
        {
            var search = await ProviderHelper.KugouApi.GetSearchLyrics(hash: r.Hash);
            var lookup = Environment.TickCount64;
            var c = search?.Candidates?.FirstOrDefault();
            if (c == null) return null;
            ct.ThrowIfCancellationRequested();
            var krc = await Lyricify.Lyrics.Decrypter.Krc.Helper.GetLyricsAsync(c.Id, c.AccessKey);
            ct.ThrowIfCancellationRequested();
            Log.Write($"lyrics Kugou: lookup={lookup - searched}ms krc={Environment.TickCount64 - lookup}ms");
            if (string.IsNullOrWhiteSpace(krc)) return null;
            // KrcParser already attaches type 1 by original line index, before empty rows are removed.
            var lines = LyricsConvert.FromData(KrcParser.Parse(krc), q.DurationMs, timedEnds: true);
            return lines.Count == 0 ? null : LyricsConvert.Make(q, Id, r.Hash, r.Title, string.Join(", ", r.Artists), r.DurationMs, lines, r.Album);
        }, ct);
    }
}

// ---------------------------------------------------------------- .lrc / .ttml files in the Music folder
internal sealed class LocalSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.Local;

    public static string Folder => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

    readonly SemaphoreSlim _gate = new(1, 1);
    List<(string Path, string Name, string Title)> _files = [];
    DateTime _expires;
    string? _folder;

    int _revision, _listed;
    public void Invalidate() => Interlocked.Increment(ref _revision);

    // Publish only complete listings. A cancelled scan must not leave half a directory cached.
    List<(string Path, string Name, string Title)> Files(string folder, CancellationToken ct)
    {
        _gate.Wait(ct);
        try
        {
            var revision = Volatile.Read(ref _revision);
            if (_listed == revision && _folder == folder && DateTime.UtcNow < _expires) return _files;
            var files = new List<(string, string, string)>();
            var ttml = new List<(string, string, string)>();
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
            // Visit the tree once, checking cancellation even in folders with no lyrics.
            foreach (var path in Directory.EnumerateFiles(folder, "*", opts))
            {
                ct.ThrowIfCancellationRequested();
                var dest = path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase) ? files :
                    path.EndsWith(".ttml", StringComparison.OrdinalIgnoreCase) ? ttml : null;
                if (dest == null || dest.Count >= 20000) continue;
                var name = Path.GetFileNameWithoutExtension(path);
                dest.Add((path, name, LyricsConvert.NormalizeTitle(name.Split(" - ")[^1])));
                if (files.Count == 20000 && ttml.Count == 20000) break;
            }
            ct.ThrowIfCancellationRequested();
            files.AddRange(ttml); // keep LRC first on equal scores
            _listed = revision;
            _folder = folder;
            _expires = DateTime.UtcNow.AddMinutes(1);
            return _files = files;
        }
        finally { _gate.Release(); }
    }

    public Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct) => Task.Run(() =>
    {
        var list = new List<LyricsResult>();
        var folder = Folder;
        if (!Directory.Exists(folder)) return list;
        var title = LyricsConvert.NormalizeTitle(q.Title);
        var matches = new List<(string File, double Score)>();
        foreach (var file in Files(folder, ct))
        {
            ct.ThrowIfCancellationRequested();
            var artist = file.Name.Contains(q.MainArtist, StringComparison.OrdinalIgnoreCase);
            // Conservative lower bounds for reaching .6 with and without the artist bonus.
            var score = LyricsConvert.Match(title, file.Title, artist ? .25 : .75, ct) * .7 + (artist ? .3 : 0);
            if (score >= .6) matches.Add((file.Path, score));
        }
        var scored = matches.OrderByDescending(x => x.Score).Take(max);
        foreach (var (f, s) in scored)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try { text = File.ReadAllText(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; } // removed since listing
            ct.ThrowIfCancellationRequested();
            var ttml = f.EndsWith(".ttml", StringComparison.OrdinalIgnoreCase);
            var data = ttml ? TtmlParser.Parse(text) : LrcParser.Parse(text);
            var lines = LyricsConvert.FromData(data, q.DurationMs, timedEnds: ttml);
            if (lines.Count == 0) continue;
            list.Add(LyricsConvert.Make(q, Id, f, Path.GetFileNameWithoutExtension(f), "", null, lines) with { Score = s });
        }
        return list;
    }, ct);
}

internal static class LibQuery
{
    // At most three hits. A failed second or third download mustn't discard a good first match.
    public static async Task<List<LyricsResult>> Download<T>(SongQuery q, IEnumerable<T> hits, Func<T, Task<LyricsResult?>> fetch, CancellationToken ct)
    {
        var requests = hits.Select(async hit =>
        {
            ct.ThrowIfCancellationRequested();
            try { return await fetch(hit).WaitAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Write($"lyrics candidate: {typeof(T).Name} failed: {ex.Message}");
                return null;
            }
        }).ToArray();
        // Don't lose a perfect KRC/YRC/QRC to a stalled alternate cut. Manual searches
        // still collect the full list in provider order.
        if (q.Automatic)
        {
            var waiting = requests.ToList();
            while (waiting.Count > 1)
            {
                var completed = await Task.WhenAny(waiting);
                waiting.Remove(completed);
                if (await completed is not { WordSynced: true, Score: >= .94 } hit || LyricsService.Fit(hit, q) != "맞음"
                    || LyricsService.IsRomanized(hit, q) || LyricsService.ScriptBonus(hit, q) < 0) continue;
                if (hit.Score >= .999) return [hit];
                q.EarlyWordMatch?.Invoke(hit);
            }
        }
        return (await Task.WhenAll(requests)).OfType<LyricsResult>().ToList();
    }

    public static TrackMultiArtistMetadata Track(SongQuery q) => new()
    {
        Title = q.CleanTitle,
        Artist = q.MainArtist,
        Album = q.Album,
        DurationMs = q.DurationMs > 0 ? (int)q.DurationMs : null,
    };
}
