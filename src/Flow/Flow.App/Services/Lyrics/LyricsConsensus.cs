namespace Flow.Services.Lyrics;

// Compare actual vocal starts, never the length of a music video's intro or
// credits. One vote per provider, including when Kugou published a preview.
internal static class LyricsConsensus
{
    sealed class Sheet(LyricsResult song)
    {
        public readonly LyricsResult Song = song;
        public readonly Dictionary<string, int[]> Rows = song.Lines
            .Select((l, i) => (Text: Key(l.Text), Index: i))
            .Where(x => x.Text.Length >= 3)
            .GroupBy(x => x.Text).ToDictionary(g => g.Key, g => g.Select(x => x.Index).ToArray());
        static string Key(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    static int Median(List<int> values)
    {
        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }

    // Match repeated refrains only when their occurrence counts agree. Reject
    // crossed alignments and versions with little text in common.
    static List<(int Index, int Delta)> Match(Sheet target, Sheet other, bool video)
    {
        var pairs = new List<(int Index, int Delta)>();
        var rows = target.Song.Lines;
        int last = -1, anchors = 0;
        foreach (var (text, indices) in target.Rows)
        {
            if (!other.Rows.TryGetValue(text, out var matches) || matches.Length != indices.Length) continue;
            var count = pairs.Count;
            for (int n = 0; n < indices.Length; n++)
            {
                var i = indices[n];
                var t = rows[i].T;
                if (t < 0 || (i > 0 && rows[i - 1].T == t) || (i + 1 < rows.Count && rows[i + 1].T == t)) continue;
                var j = matches[n];
                var lines = other.Song.Lines;
                var peer = lines[j].T;
                if ((j > 0 && lines[j - 1].T == peer) || (j + 1 < lines.Count && lines[j + 1].T == peer)) continue;
                if (peer < 0 || Math.Abs(peer - t) > (video ? 30000 : 3000)) continue;
                pairs.Add((i, (int)Math.Round(peer - t)));
            }
            if (pairs.Count > count) anchors++;
        }
        if (anchors < 3 || pairs.Count < 5 || pairs.Count * 3 < rows.Count) return [];
        pairs.Sort((a, b) => a.Index.CompareTo(b.Index));
        foreach (var (i, delta) in pairs)
        {
            var peer = (int)rows[i].T + delta;
            if (peer <= last) return [];
            last = peer;
        }
        return pairs;
    }

    // An inferred LRC end often equals the following line's start. Only
    // protect actual syllable boundaries and explicit ends against overlap.
    static double VocalEnd(LyricLine line) => line.Words is { Count: > 0 } words ?
        words.Max(w => w.T + w.D) : line.ExplicitEnd ? line.E : line.T;

    internal static Dictionary<LyricsSource, LyricTiming> Compare(IEnumerable<LyricsResult> candidates,
        bool video, CancellationToken ct)
    {
        var sheets = candidates.Where(r => r.Synced && r.Score >= (video ? .8 : .84) && r.Lines.Count is >= 5 and <= 1000)
            .DistinctBy(r => r.Source).Select(r => new Sheet(r)).ToList();
        Dictionary<LyricsSource, LyricTiming> result = [];
        foreach (var target in sheets)
        {
            ct.ThrowIfCancellationRequested();
            var r = target.Song;
            if (r.Source == LyricsSource.Local) continue;
            Dictionary<int, List<int>> votes = [];
            List<int> videoOffsets = [];
            foreach (var peer in sheets)
            {
                if (peer == target) continue;
                var match = Match(target, peer, video);
                if (match.Count == 0) continue;
                foreach (var (i, delta) in match)
                {
                    if (!votes.TryGetValue(i, out var list)) votes[i] = list = [];
                    list.Add(delta);
                }
                if (video && r.Source == LyricsSource.YouTubeMusic)
                {
                    var median = Median(match.Select(p => p.Delta).ToList());
                    if (match.Count(p => Math.Abs(p.Delta - median) <= 180) >= .8 * match.Count)
                        videoOffsets.Add(-median);
                }
            }

            // Require two *other* providers to agree within 160 ms and a
            // strict majority including the target. Never stretch syllables.
            Dictionary<int, int> deltas = [];
            foreach (var (index, list) in votes)
            {
                if (list.Count < 2) continue;
                list.Sort();
                List<int>? group = null;
                for (int i = 0; i < list.Count; ++i)
                {
                    var cluster = list.Skip(i).TakeWhile(v => v - list[i] <= 160).ToList();
                    if (cluster.Count > (group?.Count ?? 0)) group = cluster;
                }
                if (group!.Count * 2 > list.Count + 1) deltas[index] = Median(group);
            }
            int? intro = videoOffsets.Count > 0 && videoOffsets.Max() - videoOffsets.Min() <= 360
                ? Median(videoOffsets) : null;
            if (deltas.Count < 5 || deltas.Count * 3 < r.Lines.Count)
            {
                if (intro != null) result[r.Source] = new(0, null, 0, null, intro);
                continue;
            }
            int shift = Median(deltas.Values.ToList());
            var stable = deltas.Values.Count(x => Math.Abs(x - shift) <= 180) >= deltas.Count * .75;
            var bad = deltas.Values.Count(x => Math.Abs(x) >= 400);
            var trusted = r.Source == LyricsSource.YouTubeMusic || video;
            var penalty = !trusted && bad * 2 >= deltas.Count ? 24 : 0;
            // A uniform difference is a diagnostic candidate. Only repair
            // isolated outliers where this recording otherwise agrees.
            Dictionary<int, int>? changes = null;
            if (!trusted && Math.Abs(shift) <= 160 && bad * 2 < deltas.Count)
            {
                foreach (var (i, delta) in deltas)
                {
                    if (Math.Abs(delta) is < 300 or > 1200) continue;
                    var line = r.Lines[i];
                    var start = line.T + delta;
                    if (start < 0 || line.Words?.Any(w => w.T + delta < 0) == true) continue;
                    // Leave a margin even if the adjacent row is corrected too.
                    if (i > 0)
                    {
                        var previous = r.Lines[i - 1];
                        var margin = Math.Max(0, deltas.GetValueOrDefault(i - 1));
                        if (start <= previous.T + margin || start < VocalEnd(previous) + margin) continue;
                    }
                    if (i + 1 < r.Lines.Count)
                    {
                        var next = r.Lines[i + 1].T + Math.Min(0, deltas.GetValueOrDefault(i + 1));
                        if (start >= next || VocalEnd(line) + delta > next) continue;
                    }
                    (changes ??= [])[i] = delta;
                }
            }
            result[r.Source] = new(deltas.Count, stable ? -shift : null, penalty, changes, intro);
        }
        return result;
    }

    public static LyricsResult Apply(LyricsResult raw)
    {
        if (raw.Timing?.Changes is not { Count: > 0 } moves) return raw;
        var lines = raw.Lines.Select((l, i) => moves.TryGetValue(i, out var d) ? l with
        {
            T = l.T + d, E = l.E + d,
            Words = l.Words?.Select(w => w with { T = w.T + d }).ToArray()
        } : l).ToArray();
        return raw with { Lines = lines };
    }
}
