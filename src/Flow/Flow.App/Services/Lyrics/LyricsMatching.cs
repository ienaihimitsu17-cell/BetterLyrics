using System.Text;
using System.Text.RegularExpressions;

namespace Flow.Services.Lyrics;

internal static partial class LyricsConvert
{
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

    public static string NormalizeTitle(string title) => Norm(CleanTitle(title));

    public static string[] NormalizeArtists(string artist) =>
        artist.Split([",", "&", " x ", "、", "/", "·", " feat", " ft.", " 및 ", " and "],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Norm).Where(s => s.Length > 0).ToArray();

    public static double TitleScore(string a, string b) => Match(NormalizeTitle(a), NormalizeTitle(b));

    public static double ArtistScore(string mine, string theirs) => MatchArtists(NormalizeArtists(mine), NormalizeArtists(theirs));

    public static double MatchArtists(string[] a, string[] b, double minimum = 0, CancellationToken ct = default)
    {
        if (a.Length == 0 || b.Length == 0) return .4;
        var best = 0.0;
        foreach (var x in a)
            foreach (var y in b)
            {
                ct.ThrowIfCancellationRequested();
                best = Math.Max(best, Match(x, y, minimum, ct));
                if (best == 1) return best;
            }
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

    /// <summary>Compare normalized strings. Below the caller's minimum a zero is sufficient.</summary>
    public static double Match(string a, string b, double minimum = 0, CancellationToken ct = default)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        if (a.Length < b.Length) (a, b) = (b, a);
        // Even a very short substring scores .85. Test this before rejecting by length.
        if (a.Contains(b)) return .85;
        int n = a.Length, m = b.Length;
        var limit = (int)(n * (1 - minimum));
        if (n - m > limit) return 0;

        // A path with at most 'limit' edits cannot leave this diagonal band.
        Span<int> prev = m <= 256 ? stackalloc int[m + 1] : new int[m + 1];
        Span<int> row = m <= 256 ? stackalloc int[m + 1] : new int[m + 1];
        for (var j = 0; j <= m; j++) prev[j] = j;
        for (var i = 1; i <= n; i++)
        {
            ct.ThrowIfCancellationRequested();
            int first = Math.Max(1, i - limit), last = Math.Min(m, i + limit);
            row[first - 1] = first == 1 ? i : limit + 1;
            if (last < m) row[last + 1] = limit + 1;
            var best = limit + 1;
            for (var j = first; j <= last; j++)
            {
                row[j] = Math.Min(Math.Min(prev[j], row[j - 1]) + 1, prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                best = Math.Min(best, row[j]);
            }
            if (best > limit) return 0;
            var swap = prev;
            prev = row;
            row = swap;
        }
        return prev[m] <= limit ? 1 - (double)prev[m] / n : 0;
    }
}
