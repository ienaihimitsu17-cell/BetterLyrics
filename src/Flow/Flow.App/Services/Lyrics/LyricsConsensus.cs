namespace Flow.Services.Lyrics;

// Compare actual vocal starts, never the length of a music video's intro or
// credits. One vote per provider, including when Kugou published a preview.
internal static class LyricsConsensus
{
    sealed class Sheet
    {
        public readonly LyricsResult Song;
        public readonly Dictionary<string, int[]> Rows, Joined;
        public readonly int Count;

        public Sheet(LyricsResult song)
        {
            Song = song;
            var lines = song.Lines;
            var keys = lines.Select(l => new string(l.Text.Normalize(System.Text.NormalizationForm.FormKC)
                .ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray())).ToArray();
            // Separate providers often break a sentence into two timed lines.
            // Only the beginning of the sentence is a comparable timestamp.
            var single = Enumerable.Range(0, lines.Count).Where(i => keys[i].Length >= 3 && Solo(i)).ToArray();
            Count = single.Length;
            Rows = single.GroupBy(i => keys[i]).ToDictionary(g => g.Key, g => g.ToArray());
            Joined = single.Where(i => i + 1 < lines.Count && keys[i + 1].Length >= 2 && Solo(i + 1) &&
                    lines[i + 1].T - lines[i].T is > 0 and <= 7000)
                .GroupBy(i => keys[i] + keys[i + 1]).ToDictionary(g => g.Key, g => g.ToArray());

            bool Solo(int i) => lines[i].T >= 0 && (i == 0 || lines[i - 1].T != lines[i].T) &&
                (i + 1 == lines.Count || lines[i + 1].T != lines[i].T);
        }
    }

    static int Median(List<int> values)
    {
        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }

    // Require equal refrain counts. Never infer the time of a repeated
    // fragment from a join, or let one crossed pair disqualify a whole song.
    static List<(int Index, int Delta)> Match(Sheet target, Sheet other, bool video)
    {
        var pairs = new List<(int Index, int Peer, string Text)>();
        var left = new HashSet<int>();
        var right = new HashSet<int>();
        Align(target.Rows, other.Rows, false);
        Align(target.Rows, other.Joined, true);
        Align(target.Joined, other.Rows, true);

        void Align(Dictionary<string, int[]> a, Dictionary<string, int[]> b, bool joined)
        {
            foreach (var (text, indices) in a)
            {
                if (!b.TryGetValue(text, out var matches) || matches.Length != indices.Length) continue;
                if (joined && (matches.Length != 1 || (target.Rows.ContainsKey(text) && other.Rows.ContainsKey(text)))) continue;
                for (int n = 0; n < indices.Length; n++)
                {
                    int i = indices[n], j = matches[n];
                    if (left.Contains(i) || right.Contains(j)) continue;
                    if (Math.Abs(other.Song.Lines[j].T - target.Song.Lines[i].T) > (video ? 30000 : 3000)) continue;
                    pairs.Add((i, j, text));
                    left.Add(i);
                    right.Add(j);
                }
            }
        }

        pairs.Sort((a, b) => a.Index.CompareTo(b.Index));
        var ordered = new List<(int Index, int Delta)>();
        var anchors = new HashSet<string>();
        int last = -1;
        for (int n = 0; n < pairs.Count; n++)
        {
            var (i, j, text) = pairs[n];
            var crossed = j <= last || (n + 1 < pairs.Count && j >= pairs[n + 1].Peer);
            last = Math.Max(last, j);
            if (crossed) continue;
            ordered.Add((i, (int)Math.Round(other.Song.Lines[j].T - target.Song.Lines[i].T)));
            anchors.Add(text);
        }
        return anchors.Count >= 3 && ordered.Count >= 5 && ordered.Count * 3 >= target.Count ? ordered : [];
    }

    // An inferred LRC end often equals the following line's start. Only
    // protect actual syllable boundaries and explicit ends against overlap.
    static double VocalEnd(LyricLine line) => line.Words is { Count: > 0 } words ?
        words.Max(w => w.T + w.D) : line.ExplicitEnd ? line.E : line.T;

    internal static Dictionary<LyricsSource, LyricTiming> Compare(IEnumerable<LyricsResult> candidates,
        bool video, CancellationToken ct, Dictionary<LyricsSource, string>? diagnostics = null)
    {
        var sheets = candidates.Where(r => r.Synced && r.Score >= (video ? .8 : .84) && r.Lines.Count is >= 5 and <= 1000)
            .DistinctBy(r => r.Source).Select(r => new Sheet(r)).ToList();
        Dictionary<LyricsSource, LyricTiming> result = [];
        var sources = string.Join(",", sheets.Select(s => s.Song.Source));
        foreach (var target in sheets)
        {
            ct.ThrowIfCancellationRequested();
            var r = target.Song;
            if (r.Source == LyricsSource.Local) continue;
            Dictionary<int, List<int>> votes = [];
            List<int> videoOffsets = [];
            int aligned = 0;
            foreach (var peer in sheets)
            {
                if (peer == target) continue;
                var match = Match(target, peer, video);
                if (match.Count == 0) continue;
                aligned++;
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
            bool enough = deltas.Count >= 5 && deltas.Count * 3 >= target.Count;
            if (diagnostics != null)
            {
                int overlap = votes.Values.Count(v => v.Count >= 2);
                var reason = enough ? "ok" : sheets.Count < 3 ? "sources" : aligned < 2 ? "alignment" :
                    overlap < 5 || overlap * 3 < target.Count ? "coverage" : "dispersion";
                diagnostics[r.Source] = $"timed={sources} alignedPeers={aligned} overlap={overlap} tight={deltas.Count} consensus={reason}";
            }
            if (!enough)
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
