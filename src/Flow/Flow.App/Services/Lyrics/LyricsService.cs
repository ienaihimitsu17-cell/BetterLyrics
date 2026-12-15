using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flow.Services.Lyrics;

/// <summary>
/// Finds lyrics for the playing song: asks the enabled sources in the user's order and takes the first good
/// match (word-synced beats line-synced at the same source). Remembers per song: the user's timing offset,
/// a source the user picked by hand, or "no lyrics". Found lyrics are cached on disk if the setting is on.
/// </summary>
internal sealed partial class LyricsService
{
    readonly Dictionary<LyricsSource, ILyricsSource> _sources;
    readonly ConcurrentDictionary<string, List<LyricsResult>> _candidates = new();
    Prefs _prefs;

    /// <summary>Per-song choices the user made in "가사 고치기".</summary>
    sealed class Prefs
    {
        public Dictionary<string, double> Offsets { get; set; } = [];
        public Dictionary<string, string> Picks { get; set; } = []; // key → "Source|CandidateId" or "none"
    }

    static string PrefsPath => Path.Combine(FlowPaths.Root, "lyrics-prefs.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public LyricsService()
    {
        var netease = new NeteaseSource();
        _sources = new()
        {
            [LyricsSource.LrcLib] = new LrcLibSource(),
            [LyricsSource.QQ] = new QQSource(),
            [LyricsSource.Netease] = netease,
            [LyricsSource.Kugou] = new KugouSource(),
            [LyricsSource.Amll] = new AmllSource(),
            [LyricsSource.Local] = new LocalSource(),
        };
        try { _prefs = File.Exists(PrefsPath) ? JsonSerializer.Deserialize<Prefs>(File.ReadAllText(PrefsPath)) ?? new() : new(); }
        catch (Exception) { _prefs = new(); }
    }

    void SavePrefs()
    {
        try { File.WriteAllText(PrefsPath, JsonSerializer.Serialize(_prefs, Json)); }
        catch (Exception ex) { Log.Write($"lyrics prefs save failed: {ex.Message}"); }
    }

    public double OffsetFor(string key) => _prefs.Offsets.TryGetValue(key, out var v) ? v : 0;

    public double ChangeOffset(string key, double deltaMs)
    {
        var v = Math.Round((OffsetFor(key) + deltaMs) / 100) * 100;
        if (Math.Abs(v) < 1) _prefs.Offsets.Remove(key); else _prefs.Offsets[key] = v;
        SavePrefs();
        return v;
    }

    public static SongQuery Query(NowPlaying s)
    {
        var clean = LyricsConvert.CleanTitle(s.Title);
        return new SongQuery(s.Key, s.Title, clean, s.Artist, LyricsConvert.MainArtist(s.Artist), s.Album, s.DurationMs);
    }

    // ---------------------------------------------------------------- automatic search

    public async Task<LyricsState> GetAsync(NowPlaying song, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(song.Title)) return LyricsState.None(song.Key);
        var q = Query(song);

        if (_prefs.Picks.TryGetValue(q.Key, out var pick))
        {
            if (pick == "none") return LyricsState.Hidden(q.Key);
            var picked = await FromPickAsync(q, pick, ct);
            if (picked != null) return new LyricsState(q.Key, Clean(picked), "ok");
        }

        var settings = FlowSettings.Current;
        if (settings.LyricsCache && ReadCache(q.Key) is { } cached) return new LyricsState(q.Key, Clean(cached), "ok");

        LyricsResult? plainFallback = null;
        foreach (var src in EnabledSources())
        {
            ct.ThrowIfCancellationRequested();
            List<LyricsResult> found;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(9));
                found = await _sources[src].SearchAsync(q, 2, timeout.Token).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Log.Write($"lyrics: {src} timed out"); continue; }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log.Write($"lyrics: {src} failed: {ex.Message}"); continue; }

            var good = found.Where(r => r.Score >= .62).OrderByDescending(r => r.Synced).ThenByDescending(r => r.WordSynced).ThenByDescending(r => r.Score).FirstOrDefault();
            if (good == null) continue;
            if (!good.Synced) { plainFallback ??= good; continue; } // keep looking for timed lyrics
            Log.Write($"lyrics: {src} ({good.SyncLabel}, match {good.Score:0.00}) for {q.Title}");
            if (settings.LyricsCache) WriteCache(good);
            return new LyricsState(q.Key, Clean(good), "ok");
        }
        if (plainFallback != null)
        {
            if (settings.LyricsCache) WriteCache(plainFallback);
            return new LyricsState(q.Key, Clean(plainFallback), "ok");
        }
        return LyricsState.None(q.Key);
    }

    IEnumerable<LyricsSource> EnabledSources()
    {
        var s = FlowSettings.Current;
        return s.LyricsOrder.Where(x => s.LyricsEnabled.Contains(x) && _sources.ContainsKey(x));
    }

    // ---------------------------------------------------------------- "가사 고치기": all candidates, pick one

    /// <summary>Asks every enabled source at once for this song, best matches first.</summary>
    public async Task<List<LyricsResult>> CandidatesAsync(NowPlaying song, CancellationToken ct)
    {
        var q = Query(song);
        var tasks = EnabledSources().Select(async src =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                return await _sources[src].SearchAsync(q, 3, timeout.Token).WaitAsync(timeout.Token);
            }
            catch (Exception ex) { Log.Write($"lyrics candidates: {src} failed: {ex.Message}"); return []; }
        });
        var all = (await Task.WhenAll(tasks)).SelectMany(x => x)
            .Where(r => r.Score >= .45)
            .OrderByDescending(r => r.Score >= .62).ThenByDescending(r => r.Synced).ThenByDescending(r => r.WordSynced).ThenByDescending(r => r.Score)
            .ToList();
        _candidates[q.Key] = all;
        return all;
    }

    public LyricsState Pick(NowPlaying song, string source, string candidateId)
    {
        var key = song.Key;
        if (source == "none")
        {
            _prefs.Picks[key] = "none";
            SavePrefs();
            return LyricsState.Hidden(key);
        }
        var chosen = _candidates.TryGetValue(key, out var list) ? list.FirstOrDefault(r => r.Source.ToString() == source && r.CandidateId == candidateId) : null;
        if (chosen == null) return LyricsState.None(key);
        _prefs.Picks[key] = $"{source}|{candidateId}";
        SavePrefs();
        WritePick(chosen);
        return new LyricsState(key, Clean(chosen), "ok");
    }

    /// <summary>Forget a hand pick or "no lyrics" for this song and search again.</summary>
    public void ClearPick(string key)
    {
        if (_prefs.Picks.Remove(key)) SavePrefs();
        try { File.Delete(CacheFile(key)); } catch (Exception) { }
    }

    async Task<LyricsResult?> FromPickAsync(SongQuery q, string pick, CancellationToken ct)
    {
        var path = PickFile(q.Key);
        if (File.Exists(path))
        {
            try { return JsonSerializer.Deserialize<LyricsResult>(await File.ReadAllTextAsync(path, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return null;
    }

    // ---------------------------------------------------------------- clean-up of lines

    [GeneratedRegex(@"^\s*(作词|作詞|作曲|编曲|編曲|词|詞|曲|制作人|製作人|监制|監製|混音|母带|和声|吉他|贝斯|鼓|录音|出品|发行|OP|SP|Lyricist|Lyrics by|Written by|Composer|Composed by|Music by|Arranger|Arranged by|Producer|Produced by|작사|작곡|편곡|프로듀서)\s*[:：]\s*\S", RegexOptions.IgnoreCase)]
    private static partial Regex Credit();

    /// <summary>
    /// Drops credit lines ("작사 : …") when the setting says so, and Chinese translations of songs that aren't
    /// Chinese (Chinese lyric sites add them to Korean, Japanese and English songs; they only get in the way).
    /// </summary>
    static LyricsResult Clean(LyricsResult r)
    {
        var lines = r.Lines;
        if (FlowSettings.Current.LyricsHideCredits)
        {
            var kept = lines.Where(l => !Credit().IsMatch(l.Text)).ToList();
            if (kept.Count > 0) lines = kept;
        }
        if (!IsChinese(lines.Select(l => l.Text)))
            lines = lines.Select(l => l.Tr != null && IsChinese([l.Tr]) ? l with { Tr = null } : l).ToList();
        return ReferenceEquals(lines, r.Lines) ? r : r with { Lines = lines };
    }

    /// <summary>Mostly Chinese characters, with no Korean or Japanese kana.</summary>
    internal static bool IsChinese(IEnumerable<string> texts)
    {
        int han = 0, other = 0;
        foreach (var t in texts)
            foreach (var ch in t)
            {
                if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF') han++;
                else if (ch is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3040' and <= '\u30FF') other += 3; // Hangul, kana
                else if (char.IsLetter(ch)) other++;
            }
        return han > 0 && han >= other;
    }

    // ---------------------------------------------------------------- disk cache

    public static string CacheFolder => Directory.CreateDirectory(Path.Combine(FlowPaths.Root, "lyrics")).FullName;
    static string Hash(string key) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    static string CacheFile(string key) => Path.Combine(CacheFolder, Hash(key) + ".json");
    static string PickFile(string key) => Path.Combine(CacheFolder, Hash(key) + ".pick.json");

    static LyricsResult? ReadCache(string key)
    {
        try { return File.Exists(CacheFile(key)) ? JsonSerializer.Deserialize<LyricsResult>(File.ReadAllText(CacheFile(key))) : null; }
        catch (Exception) { return null; }
    }

    static void WriteCache(LyricsResult r)
    {
        try { File.WriteAllText(CacheFile(r.Key), JsonSerializer.Serialize(r, Json)); } catch (Exception) { }
    }

    static void WritePick(LyricsResult r)
    {
        try { File.WriteAllText(PickFile(r.Key), JsonSerializer.Serialize(r, Json)); } catch (Exception) { }
    }

    public static int CachedCount()
    {
        try { return Directory.EnumerateFiles(CacheFolder, "*.json").Count(f => !f.EndsWith(".pick.json")); }
        catch (Exception) { return 0; }
    }

    public static void ClearCache()
    {
        try { foreach (var f in Directory.EnumerateFiles(CacheFolder, "*.json")) if (!f.EndsWith(".pick.json")) File.Delete(f); }
        catch (Exception ex) { Log.Write($"cache clear failed: {ex.Message}"); }
    }
}
