using System.Text;
using System.Text.RegularExpressions;

namespace Flow.Services.Lyrics;

internal sealed partial class LyricsService
{
    // Read these before CleanTitle removes parentheses. A translated album
    // name alone is not a version marker.
    [GeneratedRegex(@"(?<![a-z])(?:(?<zh>chinese|mandarin|chn?|cn|zh)|(?<ja>japanese|jpn?|ja)|(?<ko>korean|kor?|kr)|(?<en>english|eng?))\.?[ _-]*ver(?:sion)?(?![a-z])|(?<zh>(?:中文|国语|國語|普通话|普通話|汉语|漢語)版|중국어\s*버전)|(?<ja>日本語\s*(?:版|ver(?:sion)?)|日语版|日語版|일본어\s*버전)|(?<ko>韩语版|韓語版|한국어\s*버전)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionLabel();

    static string? VersionOf(string title, string? album)
    {
        var label = VersionLabel().Match((title + "\n" + album).Normalize(NormalizationForm.FormKC));
        if (!label.Success) return null;
        return label.Groups["zh"].Success ? "zh" : label.Groups["ja"].Success ? "ja" :
            label.Groups["ko"].Success ? "ko" : "en";
    }

    // Only the main vocal text votes. Deduplicate refrains so an English
    // hook shared across releases cannot drown out the different verses.
    sealed class VocalText
    {
        readonly HashSet<string> _lines = [], _tokens = [];
        readonly HashSet<long> _grams = [];
        readonly int _hangul, _han, _kana, _letters;
        public bool Korean => _hangul >= 4 && _hangul > _han + _kana;
        public bool Chinese => _han >= 4 && _han >= 3 * (_hangul + _kana) && _kana < 3;
        bool Japanese => _kana >= 3 && _kana > _hangul;
        public bool Empty => _lines.Count == 0;

        public VocalText(LyricsResult song)
        {
            long gram = 0;
            for (var i = 0; i < song.Lines.Count && _letters < 20000; i++)
            {
                var text = song.Lines[i].Text;
                if (Credit().IsMatch(text) || ((i < 5 || i >= song.Lines.Count - 5) && IsTitleLine(text, song, null))) continue;
                var normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
                var key = new string(normalized.Where(char.IsLetterOrDigit).ToArray());
                if (key.Length == 0 || !_lines.Add(key)) continue;
                foreach (var token in normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    var word = new string(token.Where(char.IsLetterOrDigit).ToArray());
                    if (word.Length >= 2) _tokens.Add(word);
                }
                foreach (var c in key)
                {
                    if (c is >= '가' and <= '힣') _hangul++;
                    else if (c is >= '\u3040' and <= '\u30ff') _kana++;
                    else if (c is >= '\u3400' and <= '\u9fff') _han++;
                    // Trigrams survive changes in wrapping, spacing and punctuation.
                    gram = (gram << 16 | c) & 0xffffffffffffL;
                    if (++_letters >= 3) _grams.Add(gram);
                }
            }
        }

        static double Overlap<T>(HashSet<T> a, HashSet<T> b) =>
            a.Count + b.Count == 0 ? 0 : 2.0 * a.Count(b.Contains) / (a.Count + b.Count);

        public double Similarity(VocalText other)
        {
            if (Empty || other.Empty) return 0;
            if ((Korean && (other.Chinese || other.Japanese)) || (other.Korean && (Chinese || Japanese)) ||
                (Japanese && other.Chinese) || (Chinese && other.Japanese)) return 0;
            // With a shared English chorus, compare the script of the verses
            // even if the chorus accounts for more than half of all letters.
            if ((Chinese && _han * 4 >= _letters && other._han == 0) ||
                (other.Chinese && other._han * 4 >= other._letters && _han == 0)) return 0;
            if (Math.Abs((double)(_han + _kana + _hangul) / _letters -
                         (double)(other._han + other._kana + other._hangul) / other._letters) > .55) return 0;
            var lines = Overlap(_lines, other._lines);
            var words = Overlap(_tokens, other._tokens);
            var grams = Overlap(_grams, other._grams);
            return Math.Max(grams, .5 * lines + .25 * words + .25 * grams);
        }
    }
}
