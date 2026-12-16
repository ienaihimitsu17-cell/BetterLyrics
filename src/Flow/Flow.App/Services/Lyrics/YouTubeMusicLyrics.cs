using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Flow.Services.Lyrics;

/// <summary>
/// The lyrics YouTube Music itself shows for the song that is playing (licensed from LyricFind / Musixmatch).
/// Found by the playing video's id, not by searching a name, so they are always this exact recording, in the
/// song's own language. Timed lyrics come from the YouTube Music phone app's view of the same page
/// (the way ytmusicapi and Pear's own lyrics plugin get them); otherwise the plain text is used.
/// </summary>
internal sealed class YouTubeMusicSource : ILyricsSource
{
    public LyricsSource Id => LyricsSource.YouTubeMusic;

    /// <summary>Set by Flow: the lyrics page id ("MPLYt…") of a video, through Pear's signed-in YouTube Music.</summary>
    public static Func<string, Task<string?>>? LyricsPageId;
    /// <summary>Set by Flow: a YouTube Music page through Pear (the plain lyrics text, if timed ones can't be had).</summary>
    public static Func<string, Task<JsonElement?>>? BrowseThroughPear;

    const string Api = "https://music.youtube.com/youtubei/v1/";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    public async Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct)
    {
        // Bound to the recording before dispatch. A worker must never look up a later track.
        var videoId = q.VideoId;
        if (string.IsNullOrEmpty(videoId)) { Log.Write($"lyrics: YouTube Music: no matching video from Pear for {q.Title}"); return []; }

        var pageId = LyricsPageId != null ? await LyricsPageId(videoId) : null;
        pageId ??= await PageIdDirectAsync(videoId, ct);
        if (string.IsNullOrEmpty(pageId)) { Log.Write($"lyrics: YouTube Music has no lyrics page for {q.Title}"); return []; }

        // 1) timed lines, as YouTube Music's phone app gets them (the way ytmusicapi does)
        var lines = new List<LyricLine>();
        var visitor = await VisitorIdAsync(ct);
        foreach (var client in new object[]
        {
            new { clientName = "ANDROID_MUSIC", clientVersion = "7.21.50", hl = "ko", gl = "KR" },
            new { clientName = "26", clientVersion = "7.01.05", hl = "ko", gl = "KR" },
        })
        {
            if (await PostAsync("browse", new { browseId = pageId, context = new { client } }, visitor, ct) is not { } timed) continue;
            lines = TimedLines(timed);
            if (lines.Count == 0) lines = PlainLines(timed);
            if (lines.Count > 0) break;
        }
        // 2) the plain text, as the website shows it: through Pear (signed in), else directly
        if (lines.Count == 0 && BrowseThroughPear != null && await BrowseThroughPear(pageId) is { } viaPear) lines = PlainLines(viaPear);
        if (lines.Count == 0 && await PostAsync("browse", new { browseId = pageId, context = WebClient }, visitor, ct) is { } plain) lines = PlainLines(plain);
        if (lines.Count == 0) { Log.Write($"lyrics: YouTube Music lyrics page {pageId} gave no lines"); return []; }
        Log.Write($"lyrics: YouTube Music has {(lines[0].T >= 0 ? "timed" : "plain (no timing)")} lyrics, {lines.Count} lines, for {q.Title}");

        // the song's own name and length: this is the recording that is playing
        return [LyricsConvert.Make(q, Id, videoId, q.Title, q.Artist, q.DurationMs > 0 ? (double?)q.DurationMs : null, lines)];
    }

    static object WebClient => new { client = new { clientName = "WEB_REMIX", clientVersion = "1." + DateTime.UtcNow.AddDays(-2).ToString("yyyyMMdd") + ".01.00", hl = "ko", gl = "KR" } };

    static List<LyricLine> TimedLines(JsonElement root)
    {
        var lines = new List<LyricLine>();
        foreach (var t in FindArrays(root, "timedLyricsData"))
        {
            foreach (var l in t.EnumerateArray())
            {
                var text = Str(l, "lyricLine")?.Trim() ?? "";
                if (!l.TryGetProperty("cueRange", out var cue)) continue;
                if (!double.TryParse(Str(cue, "startTimeMilliseconds"), out var start)) continue;
                double.TryParse(Str(cue, "endTimeMilliseconds"), out var end);
                lines.Add(new LyricLine(start, end > start ? end : start + 3000, text == "♪" ? "" : text, ExplicitEnd: end > start));
            }
            if (lines.Count > 0) break;
        }
        return lines;
    }

    static string? _visitor;
    static DateTime _visitorAt;

    /// <summary>YouTube Music's visitor id (from its home page), which its API expects from apps that aren't signed in.</summary>
    static async Task<string?> VisitorIdAsync(CancellationToken ct)
    {
        if (_visitor != null && DateTime.UtcNow - _visitorAt < TimeSpan.FromHours(6)) return _visitor;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://music.youtube.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var r = await Http.SendAsync(req, ct);
            var html = await r.Content.ReadAsStringAsync(ct);
            var m = System.Text.RegularExpressions.Regex.Match(html, "\"VISITOR_DATA\"\\s*:\\s*\"([^\"]+)\"");
            if (m.Success) { _visitor = m.Groups[1].Value; _visitorAt = DateTime.UtcNow; }
            else Log.Write("lyrics: YouTube Music visitor id not found");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Write($"lyrics: YouTube Music home failed: {ex.Message}"); }
        return _visitor;
    }

    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:88.0) Gecko/20100101 Firefox/88.0";

    // Older Pear builds lack watch-next. Don't start a second visitor lookup
    // just for recommendations, or forward Pear's credentials.
    internal static Task<JsonElement?> RadioAsync(string videoId, string playlistId, CancellationToken ct) =>
        PostAsync("next", new { videoId, playlistId, context = WebClient }, _visitor, ct);

    /// <summary>Without Pear: the "lyrics" tab of the song's watch page.</summary>
    static async Task<string?> PageIdDirectAsync(string videoId, CancellationToken ct) =>
        await PostAsync("next", new { videoId, context = WebClient }, await VisitorIdAsync(ct), ct) is { } next ? LyricsTab(next) : null;

    /// <summary>The browse id of the lyrics tab in a "next" (watch page) answer.</summary>
    public static string? LyricsTab(JsonElement root)
    {
        foreach (var tab in FindObjects(root, "tabRenderer"))
        {
            if (!tab.TryGetProperty("endpoint", out var ep) || !ep.TryGetProperty("browseEndpoint", out var be)) continue;
            var id = Str(be, "browseId");
            var type = be.TryGetProperty("browseEndpointContextSupportedConfigs", out var c) && c.TryGetProperty("browseEndpointContextMusicConfig", out var m) ? Str(m, "pageType") : null;
            if (id != null && (type == "MUSIC_PAGE_TYPE_TRACK_LYRICS" || id.StartsWith("MPLY", StringComparison.Ordinal))) return id;
        }
        return null;
    }

    static List<LyricLine> PlainLines(JsonElement root)
    {
        foreach (var shelf in FindObjects(root, "musicDescriptionShelfRenderer"))
        {
            if (!shelf.TryGetProperty("description", out var d) || !d.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) continue;
            var text = string.Concat(runs.EnumerateArray().Select(r => Str(r, "text") ?? ""));
            var lines = text.Replace("\r", "").Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).Select(s => new LyricLine(-1, -1, s)).ToList();
            if (lines.Count > 0) return lines;
        }
        return [];
    }

    static async Task<JsonElement?> PostAsync(string path, object body, string? visitor, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Api + path + "?alt=json")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (!string.IsNullOrEmpty(visitor)) req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", visitor);
            using var r = await Http.SendAsync(req, ct);
            if (!r.IsSuccessStatusCode) { Log.Write($"lyrics: YouTube Music {path} answered {(int)r.StatusCode}"); return null; }
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Every object stored under <paramref name="name"/> anywhere in the tree.</summary>
    static IEnumerable<JsonElement> FindObjects(JsonElement e, string name)
    {
        var stack = new Stack<JsonElement>();
        stack.Push(e);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (x.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in x.EnumerateObject())
                {
                    if (p.NameEquals(name) && p.Value.ValueKind == JsonValueKind.Object) yield return p.Value;
                    if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) stack.Push(p.Value);
                }
            }
            else if (x.ValueKind == JsonValueKind.Array)
                foreach (var it in x.EnumerateArray()) if (it.ValueKind is JsonValueKind.Object or JsonValueKind.Array) stack.Push(it);
        }
    }

    static IEnumerable<JsonElement> FindArrays(JsonElement e, string name)
    {
        var stack = new Stack<JsonElement>();
        stack.Push(e);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (x.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in x.EnumerateObject())
                {
                    if (p.NameEquals(name) && p.Value.ValueKind == JsonValueKind.Array) yield return p.Value;
                    if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) stack.Push(p.Value);
                }
            }
            else if (x.ValueKind == JsonValueKind.Array)
                foreach (var it in x.EnumerateArray()) if (it.ValueKind is JsonValueKind.Object or JsonValueKind.Array) stack.Push(it);
        }
    }
}
