using System.Buffers;
using System.Text.Json;

namespace Flow.Services.Lyrics;

/// <summary>Immutable after loading. Each normalized title (including aliases) is scored once per query.</summary>
internal sealed class AmllIndex
{
    internal sealed record Entry(string File, string Title, string Artist, string[][] Artists, string? Album = null);
    readonly List<Entry> _entries = [];
    readonly Dictionary<string, List<int>> _titles = new(StringComparer.Ordinal);
    public int Count => _entries.Count;

    public static AmllIndex Load(string path, CancellationToken ct)
    {
        var index = new AmllIndex();
        foreach (var line in File.ReadLines(path))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("rawLyricFile", out var f) || !root.TryGetProperty("metadata", out var meta)) continue;
                var file = f.GetString();
                if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".ttml", StringComparison.OrdinalIgnoreCase)) continue;
                string[] titles = [], artists = [];
                string? album = null;
                foreach (var m in meta.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (m.GetArrayLength() != 2) continue;
                    var field = m[0].GetString();
                    if (field is not ("musicName" or "artists" or "album")) continue;
                    var values = m[1].EnumerateArray().Select(v => ExternalText.Decode(v.GetString()) ?? "").Where(v => v.Length > 0).ToArray();
                    if (field == "musicName") titles = values;
                    else if (field == "artists") artists = values;
                    else album = values.FirstOrDefault();
                }
                if (titles.Length == 0) continue;
                var keys = titles.Select(LyricsConvert.NormalizeTitle).Distinct(StringComparer.Ordinal).ToArray();
                var entry = new Entry(file, titles[0], string.Join(", ", artists), artists.Select(LyricsConvert.NormalizeArtists).ToArray(), album);
                var id = index.Count;
                index._entries.Add(entry);
                foreach (var key in keys)
                {
                    ct.ThrowIfCancellationRequested();
                    if (key.Length == 0) continue;
                    if (!index._titles.TryGetValue(key, out var ids)) index._titles[key] = ids = [];
                    ids.Add(id);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                // One malformed record must not discard the rest of the database.
            }
        }
        return index;
    }

    public List<(Entry Entry, double Score)> Find(string title, string artist, int max, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = LyricsConvert.NormalizeTitle(title);
        if (key.Length == 0 || max <= 0) return [];
        var artists = LyricsConvert.NormalizeArtists(artist);
        var hits = new List<(int Id, double Score)>();
        void Score(int id, double titleScore)
        {
            var names = _entries[id].Artists;
            var best = names.Length == 0 ? .2 : 0;
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                best = Math.Max(best, LyricsConvert.MatchArtists(artists, name, .25, ct));
                if (best == 1) break;
            }
            var score = titleScore * .6 + best * .4;
            if (score >= .7) hits.Add((id, score));
        }

        // File order breaks ties. Only a full set of perfect matches can skip the fuzzy scan.
        var scores = new Dictionary<int, double>();
        if (_titles.TryGetValue(key, out var exact))
        {
            foreach (var id in exact)
            {
                ct.ThrowIfCancellationRequested();
                scores[id] = 1;
                Score(id, 1);
            }
            if (hits.Count(h => h.Score == 1) >= max) return Winners();
        }

        // .6 × title + .4 × artist >= .7 requires title >= .5 and artist >= .25.
        // No shared character implies zero similarity, even for a substring match.
        var chars = SearchValues.Create(key.AsSpan());
        foreach (var (name, ids) in _titles)
        {
            ct.ThrowIfCancellationRequested();
            if (name == key || !name.AsSpan().ContainsAny(chars)) continue;
            var score = LyricsConvert.Match(key, name, .5, ct);
            if (score < .5) continue;
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                if (score > scores.GetValueOrDefault(id)) scores[id] = score;
            }
        }
        foreach (var (id, score) in scores)
        {
            ct.ThrowIfCancellationRequested();
            if (score < 1) Score(id, score);
        }
        return Winners();

        List<(Entry, double)> Winners() => hits.OrderByDescending(h => h.Score).ThenBy(h => h.Id)
            .Take(max).Select(h => (_entries[h.Id], h.Score)).ToList();
    }
}
