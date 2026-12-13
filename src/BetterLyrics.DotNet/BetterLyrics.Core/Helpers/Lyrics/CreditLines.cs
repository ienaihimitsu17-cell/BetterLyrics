using System.Text.RegularExpressions;

namespace BetterLyrics.Core.Helpers.Lyrics;

/// <summary>
/// Credit lines some lyric sources put before the lyrics ("作词 : …", "作曲 : …", "Composer: …", "작사 : …").
/// They are not lyrics, so they are always removed (the optional info-line filter goes further).
/// </summary>
public static partial class CreditLines
{
    [GeneratedRegex(
        @"^\s*(作词|作詞|作曲|编曲|編曲|词|詞|曲|制作人|製作人|监制|監製|混音|母带|和声|吉他|贝斯|鼓|录音|出品|发行|OP|SP|" +
        @"Lyricist|Lyrics|Lyrics by|Written by|Composer|Composed by|Music by|Arranger|Arranged by|Producer|Produced by|" +
        @"작사|작곡|편곡|프로듀서)\s*[:：]\s*\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsCreditLine(string? text) => !string.IsNullOrWhiteSpace(text) && Pattern().IsMatch(text);
}
