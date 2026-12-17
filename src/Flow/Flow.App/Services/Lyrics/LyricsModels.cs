using System.Text.Json.Serialization;

namespace Flow.Services.Lyrics;

/// <summary>One word (or syllable) with its own timing, in ms from the start of the song.</summary>
internal sealed record LyricWord(double T, double D, string Text);

/// <summary>
/// One line. T/E in ms. Words are present when the source has word timing. Side: 0 = one singer, 1 = the
/// first voice of a duet, 2 = the second voice (shown on the other side). Bg: background vocals sung along
/// with the line ("(oh, oh)"), shown smaller under it. ExplicitEnd excludes guessed ends,
/// including older cache entries without end provenance.
/// </summary>
internal sealed record LyricLine(double T, double E, string Text, IReadOnlyList<LyricWord>? Words = null, string? Tr = null, string? Ro = null, int Side = 0, string? Bg = null, bool ExplicitEnd = false);

/// <summary>Where lyrics come from. The order and on/off state are user settings (설정 → 가사).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
// Keep the retired AppleMusic value readable in saved preferences and old numeric caches.
internal enum LyricsSource { LrcLib, QQ, Netease, Kugou, Amll, AppleMusic, Local, YouTubeMusic }

internal static class LyricsSourceInfo
{
    public static string Name(LyricsSource s) => s switch
    {
        LyricsSource.LrcLib => "LRCLIB",
        LyricsSource.YouTubeMusic => "YouTube Music",
        LyricsSource.QQ => "QQ뮤직",
        LyricsSource.Netease => "넷이즈",
        LyricsSource.Kugou => "쿠거우",
        LyricsSource.Amll => "AMLL TTML DB",
        LyricsSource.Local => "내 PC의 가사 파일",
        _ => s.ToString(),
    };

    public static string Description(LyricsSource s) => s switch
    {
        LyricsSource.LrcLib => "공개 가사 모음 · 대부분의 팝",
        LyricsSource.YouTubeMusic => "지금 듣는 곡의 공식 가사 · 원어 그대로",
        LyricsSource.QQ => "중국 · 한국 가요 노래방 싱크",
        LyricsSource.Netease => "아시아 곡 · 번역 포함",
        LyricsSource.Kugou => "중국 곡",
        LyricsSource.Amll => "글자 단위 정밀 싱크",
        LyricsSource.Local => "음악 폴더의 .lrc · .ttml",
        _ => "",
    };

    public static readonly LyricsSource[] DefaultOrder =
        [LyricsSource.YouTubeMusic, LyricsSource.LrcLib, LyricsSource.QQ, LyricsSource.Netease, LyricsSource.Kugou, LyricsSource.Amll, LyricsSource.Local];
}

// Stored alongside the raw timing so a manual adjustment always wins.
internal sealed record LyricTiming(int Lines, int? OffsetMs, int Penalty, Dictionary<int, int>? Changes, int? VideoIntroMs);

/// <summary>A found set of lyrics for one song.</summary>
internal sealed record LyricsResult(
    string Key,
    LyricsSource Source,
    string CandidateId,          // stable id inside the source (song id), used when the user picks it
    string Title,
    string Artist,
    double? DurationMs,
    bool Synced,
    bool WordSynced,
    IReadOnlyList<LyricLine> Lines,
    double Score)
{
    public string? Album { get; init; }
    public bool TextDecoded { get; init; }
    public string? MatchInfo { get; init; }
    public LyricTiming? Timing { get; init; }
    public int CacheVersion { get; init; }
    public string? CacheOrder { get; init; }
    [JsonIgnore] public bool HasTranslation => Lines.Any(l => !string.IsNullOrEmpty(l.Tr));
    [JsonIgnore] public string SyncLabel => WordSynced ? "글자 싱크" : Synced ? "줄 싱크" : "싱크 없음";
}

/// <summary>What the screens are told: the chosen lyrics (or none), plus the user's offset.</summary>
internal sealed record LyricsState(string Key, LyricsResult? Result, string Status)
{
    public static LyricsState Loading(string key) => new(key, null, "loading");
    public static LyricsState None(string key) => new(key, null, "none");
    public static LyricsState Hidden(string key) => new(key, null, "hidden");
}
