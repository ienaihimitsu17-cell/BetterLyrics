namespace Flow.Music;

// Both windows show the same six rows. Keep only recent identities in memory,
// not entire browse responses, thumbnails or old continuation tokens.
internal sealed class HomeRecommendations
{
    const int RowLimit = 6, CardLimit = 14, HistoryLimit = 6 * RowLimit * CardLimit;
    readonly Dictionary<string, int> _seen = [];
    int _order, _next;

    static string Id(MusicItem item) => item.VideoId != null ? "v:" + item.VideoId :
        item.PlaylistId != null ? "p:" + item.PlaylistId : "b:" + item.BrowseId;

    static IEnumerable<MusicItem> Items(MusicShelf shelf) =>
        shelf.Items.Where(i => i.CanPlay || i.BrowseId != null);

    static IEnumerable<MusicShelf> Rows(MusicPage page) =>
        page.Shelves.Where(s => !string.IsNullOrWhiteSpace(s.Title) && Items(s).Any());

    public static bool HasRows(MusicPage page) => Rows(page).Any();

    // Let previously hidden cards from the first response surface before
    // spending a second request. Only use options offered by this home page.
    public (string? Params, string? Token)? Alternative(MusicPage page)
    {
        if (!HasRows(page) || Rows(page).SelectMany(Items).Any(i => !_seen.ContainsKey(Id(i)))) return null;
        var chips = page.Chips.Where(c => !c.Selected && c.BrowseId == "FEmusic_home" &&
            !string.IsNullOrWhiteSpace(c.Params)).Select(c => c.Params).Distinct().ToList();
        var count = chips.Count + (string.IsNullOrWhiteSpace(page.Continuation) ? 0 : 1);
        if (count == 0) return null;
        var index = _next % count;
        return index < chips.Count ? (chips[index], null) : (null, page.Continuation);
    }

    public MusicPage Select(MusicPage home, MusicPage? extra, bool triedAlternative)
    {
        if (triedAlternative) _next++;
        int Age(MusicItem i) => _seen.GetValueOrDefault(Id(i));
        var rows = Rows(home);
        if (extra != null) rows = rows.Concat(Rows(extra));

        // Retain the original headings and actions. Never put a mood pick
        // into a listening-history row, even when filling out a short shelf.
        var shelves = new List<MusicShelf>();
        foreach (var group in rows.GroupBy(s => s.Title))
        {
            var shelf = new MusicShelf { Title = group.Key };
            shelf.Items.AddRange(group.SelectMany(Items).DistinctBy(Id).OrderBy(Age).Take(CardLimit));
            shelves.Add(shelf);
        }
        var visible = new MusicPage { Shelves = shelves.OrderBy(s => Age(s.Items[0])).Take(RowLimit).ToList() };
        // Stable rotation when YTM has nothing new: move the leading cards to
        // the back. Singleton rows rotate too. Replays never advance history.
        foreach (var shelf in Rotate(visible.Shelves))
            foreach (var item in Rotate(shelf.Items)) _seen[Id(item)] = ++_order;
        if (_seen.Count > HistoryLimit)
            foreach (var id in _seen.Where(x => x.Value <= _order - HistoryLimit).Select(x => x.Key).ToArray())
                _seen.Remove(id);
        return visible;
    }

    static IEnumerable<T> Rotate<T>(List<T> list)
    {
        var n = list.Count <= 6 ? 1 : list.Count % 4 == 0 ? 3 : 4;
        return list.Skip(n).Concat(list.Take(n));
    }

    public static bool Same(MusicPage a, MusicPage b) => a.Shelves.Count == b.Shelves.Count &&
        a.Shelves.Zip(b.Shelves).All(p => p.First.Items.Select(Id).SequenceEqual(p.Second.Items.Select(Id)));
}
