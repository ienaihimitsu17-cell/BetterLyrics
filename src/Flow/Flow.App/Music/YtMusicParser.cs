using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flow.Music;

/// <summary>
/// Turns raw YouTube Music (InnerTube) responses returned by Pear's API server into simple lists.
/// It walks the response looking for the few renderer types that hold items, so small layout
/// changes on YouTube's side don't break it.
/// </summary>
internal static partial class YtMusicParser
{
    private static readonly HashSet<string> TypeWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "노래", "동영상", "앨범", "싱글", "EP", "재생목록", "아티스트", "에피소드", "팟캐스트", "프로필",
        "Song", "Video", "Album", "Single", "Playlist", "Artist", "Episode", "Podcast", "Profile",
    };

    [GeneratedRegex(@"^\d{1,2}:\d{2}(:\d{2})?$")]
    private static partial Regex DurationRegex();

    /// <summary>"287만회 재생", "1.2M plays", "구독자 12만명", "좋아요 3천개" — counts, not names.</summary>
    [GeneratedRegex(@"\d.*(회|재생|명|개|views|plays|subscribers|likes)|(재생|조회수|구독자|views|plays|subscribers)\s*\d", RegexOptions.IgnoreCase)]
    private static partial Regex CountRegex();

    public static List<MusicShelf> ParseShelves(JsonElement root) => ParsePage(root).Shelves;

    /// <summary>Header, filter chips and shelves of a browse or search response.</summary>
    public static MusicPage ParsePage(JsonElement root, bool home = false)
    {
        var shelves = new List<MusicShelf>();
        Walk(root, null, shelves, 0);
        shelves.RemoveAll(s => s.Items.Count == 0);
        return new MusicPage { Header = ParseHeader(root), Chips = ParseChips(root), Shelves = shelves, Continuation = home ? HomeContinuation(root) : ParseContinuation(root) };
    }

    // A home carousel can contain its own playlist token. Only the outer
    // section list continues the home feed.
    static string? HomeContinuation(JsonElement root)
    {
        var section = FindFirst(root, "sectionListRenderer");
        if (Str(FindFirst(Get(section, "continuations"), "continuation")) is { Length: > 0 } token) return token;
        if (Get(section, "contents") is { ValueKind: JsonValueKind.Array } rows)
            foreach (var row in rows.EnumerateArray())
                if (Str(Get(row, "continuationItemRenderer", "continuationEndpoint", "continuationCommand", "token")) is { Length: > 0 } next) return next;
        return null;
    }

    /// <summary>"Load more" token of a sectioned page (home feed, moods).</summary>
    public static string? ParseContinuation(JsonElement root)
    {
        var section = FindFirst(root, "musicPlaylistShelfContinuation") ?? FindFirst(root, "musicPlaylistShelfRenderer")
            ?? FindFirst(root, "musicShelfContinuation") ?? FindFirst(root, "appendContinuationItemsAction")
            ?? FindFirst(root, "sectionListContinuation") ?? FindFirst(root, "sectionListRenderer");
        return Str(FindFirst(Get(section, "continuations"), "continuation"))
            ?? Str(Get(FindFirst(section, "continuationCommand"), "token"));
    }

    /// <summary>Filter chips at the top of a page: moods on the home feed, filters on search.</summary>
    public static List<MusicChip> ParseChips(JsonElement root)
    {
        var result = new List<MusicChip>();
        var cloud = Get(FindFirst(root, "sectionListRenderer"), "header", "chipCloudRenderer", "chips")
            ?? Get(FindFirst(root, "chipCloudRenderer"), "chips");
        if (cloud is not { ValueKind: JsonValueKind.Array } chips) return result;

        foreach (var c in chips.EnumerateArray())
        {
            if (Get(c, "chipCloudChipRenderer") is not { } chip) continue;
            var text = Text(Get(chip, "text"));
            if (string.IsNullOrWhiteSpace(text)) continue;
            var nav = Get(chip, "navigationEndpoint");
            var browseId = Str(Get(nav, "browseEndpoint", "browseId"));
            var param = Str(Get(nav, "browseEndpoint", "params")) ?? Str(Get(nav, "searchEndpoint", "params"));
            var selected = Get(chip, "isSelected") is { ValueKind: JsonValueKind.True };
            result.Add(new MusicChip(text, browseId, param, selected));
        }
        return result;
    }

    /// <summary>Header of a playlist, album or artist page.</summary>
    public static MusicHeader? ParseHeader(JsonElement root)
    {
        var h = FindFirst(root, "musicResponsiveHeaderRenderer")
            ?? FindFirst(root, "musicDetailHeaderRenderer")
            ?? FindFirst(root, "musicImmersiveHeaderRenderer")
            ?? FindFirst(root, "musicVisualHeaderRenderer");
        if (h is not { } header) return null;

        var title = Text(Get(header, "title"));
        if (string.IsNullOrWhiteSpace(title)) return null;

        MusicAction? play = null, shuffle = null, radio = null;

        // Responsive header: big play button + menu items with icons.
        if (FindFirst(Get(header, "buttons"), "musicPlayButtonRenderer") is { } playButton)
            play = Action("재생", Get(playButton, "playNavigationEndpoint"));
        foreach (var item in FindAll(header, "menuNavigationItemRenderer"))
        {
            var icon = Str(Get(item, "icon", "iconType"));
            var action = Action(Text(Get(item, "text")), Get(item, "navigationEndpoint"));
            if (action == null) continue;
            if (icon == "MUSIC_SHUFFLE") shuffle ??= action;
            else if (icon == "MIX") radio ??= action;
        }
        // Artist header.
        if (Get(header, "playButton", "buttonRenderer") is { } artistPlay)
            shuffle ??= Action(Text(Get(artistPlay, "text")), Get(artistPlay, "navigationEndpoint"));
        if (Get(header, "startRadioButton", "buttonRenderer") is { } artistRadio)
            radio ??= Action(Text(Get(artistRadio, "text")), Get(artistRadio, "navigationEndpoint"));

        return new MusicHeader
        {
            Title = title,
            Subtitle = Text(Get(header, "subtitle")),
            SecondSubtitle = Text(Get(header, "secondSubtitle")),
            ThumbnailUrl = Thumbnail(Get(header, "thumbnail") ?? Get(header, "foregroundThumbnail"), large: true),
            Play = play,
            Shuffle = shuffle,
            Radio = radio,
        };
    }

    /// <summary>From a "next" (watch) response: the related tab and the playing song's artist page.</summary>
    public static (string? RelatedBrowseId, string? ArtistBrowseId) ParseWatchNext(JsonElement root)
    {
        string? related = null;
        foreach (var tab in FindAll(root, "tabRenderer"))
        {
            var endpoint = Get(tab, "endpoint", "browseEndpoint");
            var id = Str(Get(endpoint, "browseId"));
            var pageType = Str(Get(endpoint, "browseEndpointContextSupportedConfigs", "browseEndpointContextMusicConfig", "pageType"));
            if (id != null && (pageType == "MUSIC_PAGE_TYPE_TRACK_RELATED" || id.StartsWith("MPTR", StringComparison.Ordinal)))
            {
                related = id;
                break;
            }
        }

        string? artist = null;
        var videos = FindAll(root, "playlistPanelVideoRenderer").ToList();
        var current = videos.FirstOrDefault(v => Get(v, "selected") is { ValueKind: JsonValueKind.True });
        if (current.ValueKind == JsonValueKind.Undefined && videos.Count > 0) current = videos[0];
        if (current.ValueKind != JsonValueKind.Undefined)
            artist = ArtistRuns(Get(current, "longBylineText")).BrowseId;

        return (related, artist);
    }

    public static List<MusicItem> ParseQueue(JsonElement root, string? videoId = null)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array) throw new JsonException("Missing queue items");

        return QueueRows(items, videoId);
    }

    // Only an automix preview identifies the radio. Other playlist ids in
    // watch-next may be the user's playlist, an album or a menu action.
    public static string? AutomixId(JsonElement root)
    {
        foreach (var preview in FindAll(root, "automixPreviewVideoRenderer"))
        {
            var endpoint = Get(preview, "content", "automixPlaylistVideoRenderer", "navigationEndpoint");
            var id = Str(Get(endpoint, "watchPlaylistEndpoint", "playlistId"))
                ?? Str(Get(endpoint, "watchEndpoint", "playlistId"));
            if (id != null) return id;
        }
        return null;
    }

    public static List<MusicItem> RadioRows(JsonElement root)
    {
        // Never collect unrelated playlist renderers from menus or other tabs.
        if (Get(FindFirst(root, "playlistPanelRenderer"), "contents") is not { ValueKind: JsonValueKind.Array } rows)
            return [];
        return QueueRows(rows, null, strict: false);
    }

    public static List<MusicItem> QueueRows(JsonElement items, string? videoId, bool strict = true)
    {
        var result = new List<MusicItem>();
        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            var renderer = Get(item, "playlistPanelVideoRenderer")
                ?? Get(item, "playlistPanelVideoWrapperRenderer", "primaryRenderer", "playlistPanelVideoRenderer");
            if (renderer is not { } r) { index++; continue; }

            var (artistNames, artistId) = ArtistRuns(Get(r, "longBylineText"));
            var shortByline = Text(Get(r, "shortBylineText"));
            var duration = Text(Get(r, "lengthText"));
            result.Add(new MusicItem
            {
                Title = Text(Get(r, "title")),
                Subtitle = JoinNonEmpty(" · ", shortByline, duration),
                Artist = string.IsNullOrWhiteSpace(shortByline) ? artistNames : shortByline,
                ArtistBrowseId = artistId,
                Duration = duration,
                ThumbnailUrl = Thumbnail(Get(r, "thumbnail")),
                VideoId = Str(Get(r, "videoId")),
                Kind = MusicItemKind.Song,
                QueueIndex = index,
                IsCurrent = Get(r, "selected") is { ValueKind: JsonValueKind.True },
            });
            index++;
        }
        // A missing selected flag is ambiguous for repeated songs.
        if (!string.IsNullOrEmpty(videoId) && !result.Any(i => i.IsCurrent))
        {
            var matches = result.Where(i => i.VideoId == videoId).Take(2).ToArray();
            if (matches.Length == 1) matches[0].IsCurrent = true;
        }
        if (strict && index > 0 && result.Count == 0) throw new JsonException("Unknown queue renderer");
        return result;
    }

    private static void Walk(JsonElement element, MusicShelf? shelf, List<MusicShelf> shelves, int depth)
    {
        if (depth > 40) return;

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) Walk(child, shelf, shelves, depth + 1);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;

        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                // Headers are read separately; their buttons are not list items.
                case "musicResponsiveHeaderRenderer":
                case "musicDetailHeaderRenderer":
                case "musicImmersiveHeaderRenderer":
                case "musicVisualHeaderRenderer":
                case "chipCloudRenderer":
                    break;
                case "musicShelfRenderer":
                case "musicPlaylistShelfRenderer":
                {
                    var title = Text(Get(property.Value, "title"));
                    var newShelf = NewShelf(shelves, string.IsNullOrEmpty(title) ? shelf?.Title ?? string.Empty : title);
                    if (property.Value.TryGetProperty("contents", out var contents)) Walk(contents, newShelf, shelves, depth + 1);
                    break;
                }
                case "musicCarouselShelfRenderer":
                case "musicImmersiveCarouselShelfRenderer":
                {
                    var header = Get(property.Value, "header", "musicCarouselShelfBasicHeaderRenderer")
                        ?? Get(property.Value, "header", "musicImmersiveCarouselShelfBasicHeaderRenderer");
                    var newShelf = NewShelf(shelves, Text(Get(header, "title")));
                    var more = Get(header, "moreContentButton", "buttonRenderer", "navigationEndpoint");
                    if (Get(more, "watchPlaylistEndpoint") != null || Get(more, "watchEndpoint") != null)
                        newShelf.PlayAll = Action(Text(Get(header, "moreContentButton", "buttonRenderer", "text")), more);
                    newShelf.MoreBrowseId = Str(Get(more, "browseEndpoint", "browseId"));
                    newShelf.MoreBrowseParams = Str(Get(more, "browseEndpoint", "params"));
                    if (property.Value.TryGetProperty("contents", out var contents)) Walk(contents, newShelf, shelves, depth + 1);
                    break;
                }
                case "gridRenderer":
                {
                    var title = Text(Get(property.Value, "header", "gridHeaderRenderer", "title"));
                    var newShelf = NewShelf(shelves, string.IsNullOrEmpty(title) ? shelf?.Title ?? string.Empty : title);
                    if (property.Value.TryGetProperty("items", out var items)) Walk(items, newShelf, shelves, depth + 1);
                    break;
                }
                case "musicCardShelfRenderer":
                {
                    var newShelf = NewShelf(shelves, Text(Get(property.Value, "header", "musicCardShelfHeaderBasicRenderer", "title")));
                    if (ParseCard(property.Value) is { } card) newShelf.Items.Add(card);
                    if (property.Value.TryGetProperty("contents", out var contents)) Walk(contents, newShelf, shelves, depth + 1);
                    break;
                }
                case "musicResponsiveListItemRenderer":
                    if (ParseListItem(property.Value) is { } listItem) Add(shelf ?? NewShelf(shelves, string.Empty), listItem, MusicShelfLayout.List);
                    break;
                case "musicNavigationButtonRenderer":
                {
                    // Genre / mood buttons of "분위기 및 장르".
                    var title = Text(Get(property.Value, "buttonText"));
                    var endpoint = Get(property.Value, "clickCommand", "browseEndpoint");
                    var id = Str(Get(endpoint, "browseId"));
                    if (!string.IsNullOrWhiteSpace(title) && id != null)
                        Add(shelf ?? NewShelf(shelves, string.Empty), new MusicItem
                        {
                            Title = title,
                            BrowseId = id,
                            BrowseParams = Str(Get(endpoint, "params")),
                            Kind = MusicItemKind.Other,
                        }, MusicShelfLayout.Cards);
                    break;
                }
                case "musicTwoRowItemRenderer":
                    if (ParseTwoRowItem(property.Value) is { } twoRow) Add(shelf ?? NewShelf(shelves, string.Empty), twoRow, MusicShelfLayout.Cards);
                    break;
                default:
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        Walk(property.Value, shelf, shelves, depth + 1);
                    break;
            }
        }
    }

    private static void Add(MusicShelf shelf, MusicItem item, MusicShelfLayout layout)
    {
        if (shelf.Items.Count == 0) shelf.Layout = layout;
        shelf.Items.Add(item);
    }

    private static MusicShelf NewShelf(List<MusicShelf> shelves, string title)
    {
        var shelf = new MusicShelf { Title = title };
        shelves.Add(shelf);
        return shelf;
    }

    private static MusicItem? ParseListItem(JsonElement r)
    {
        if (!r.TryGetProperty("flexColumns", out var columns) || columns.ValueKind != JsonValueKind.Array) return null;

        var cells = columns.EnumerateArray()
            .Select(c => Get(c, "musicResponsiveListItemFlexColumnRenderer", "text"))
            .ToList();
        var texts = cells.Select(Text).ToList();
        if (texts.Count == 0 || string.IsNullOrWhiteSpace(texts[0])) return null;

        var videoId = Str(Get(r, "playlistItemData", "videoId"))
            ?? Str(FindFirst(Get(r, "overlay"), "videoId"))
            ?? Str(FindFirst(columns[0], "videoId"));
        var browseId = Str(Get(r, "navigationEndpoint", "browseEndpoint", "browseId"));
        var playlistId = Str(FindFirst(Get(r, "overlay"), "playlistId"));

        // Second line: "노래 • Mira Sol • Album • 3:18" (search) or just the artists (playlists).
        var segments = texts.Skip(1)
            .SelectMany(t => t.Split(" • ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        var duration = Text(Get(r, "fixedColumns", 0, "musicResponsiveListItemFixedColumnRenderer", "text"));
        if (string.IsNullOrWhiteSpace(duration)) duration = segments.FirstOrDefault(s => DurationRegex().IsMatch(s)) ?? string.Empty;

        var (artist, artistId) = cells.Count > 1 ? ArtistRuns(cells[1]) : (string.Empty, null);
        if (string.IsNullOrWhiteSpace(artist))
            artist = segments.FirstOrDefault(s => !TypeWords.Contains(s) && !DurationRegex().IsMatch(s) && !CountRegex().IsMatch(s)) ?? string.Empty;

        var subtitle = string.Join(" · ", segments.Where(s => !TypeWords.Contains(s)));
        var item = Build(texts[0], subtitle, Thumbnail(Get(r, "thumbnail")), videoId, playlistId, browseId, null);
        return Copy(item, artist, artistId, duration);
    }

    private static MusicItem? ParseTwoRowItem(JsonElement r)
    {
        var title = Text(Get(r, "title"));
        if (string.IsNullOrWhiteSpace(title)) return null;

        var nav = Get(r, "navigationEndpoint");
        var videoId = Str(Get(nav, "watchEndpoint", "videoId"));
        var playlistId = Str(Get(nav, "watchEndpoint", "playlistId"))
            ?? Str(Get(nav, "watchPlaylistEndpoint", "playlistId"))
            ?? Str(FindFirst(Get(r, "thumbnailOverlay"), "playlistId"));
        var browseId = Str(Get(nav, "browseEndpoint", "browseId"));
        var browseParams = Str(Get(nav, "browseEndpoint", "params"));

        var subtitle = Text(Get(r, "subtitle")).Replace(" • ", " · ");
        var (artist, artistId) = ArtistRuns(Get(r, "subtitle"));
        var item = Build(title, subtitle, Thumbnail(Get(r, "thumbnailRenderer")), videoId, playlistId, browseId, browseParams);
        return Copy(item, artist, artistId, string.Empty);
    }

    private static MusicItem? ParseCard(JsonElement r)
    {
        var title = Text(Get(r, "title"));
        if (string.IsNullOrWhiteSpace(title)) return null;

        var titleNav = Get(r, "title", "runs", 0, "navigationEndpoint");
        var videoId = Str(Get(titleNav, "watchEndpoint", "videoId")) ?? Str(FindFirst(Get(r, "thumbnailOverlay"), "videoId"));
        var browseId = Str(Get(titleNav, "browseEndpoint", "browseId"));
        var playlistId = Str(FindFirst(Get(r, "thumbnailOverlay"), "playlistId"));

        var actions = new List<MusicAction>();
        if (Get(r, "buttons") is { ValueKind: JsonValueKind.Array } buttons)
        {
            foreach (var b in buttons.EnumerateArray())
            {
                if (Get(b, "buttonRenderer") is not { } button) continue;
                var endpoint = Get(button, "command") ?? Get(button, "navigationEndpoint");
                if (Action(Text(Get(button, "text")), endpoint) is { } action) actions.Add(action);
            }
        }

        var segments = Text(Get(r, "subtitle")).Split(" • ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (artist, artistId) = ArtistRuns(Get(r, "subtitle"));
        var item = Build(title, string.Join(" · ", segments.Where(s => !TypeWords.Contains(s))), Thumbnail(Get(r, "thumbnail"), large: true),
            videoId, playlistId, browseId, null);
        var duration = segments.FirstOrDefault(s => DurationRegex().IsMatch(s)) ?? string.Empty;
        return new MusicItem
        {
            Title = item.Title, Subtitle = item.Subtitle, Artist = artist, ArtistBrowseId = artistId, Duration = duration,
            ThumbnailUrl = item.ThumbnailUrl, VideoId = item.VideoId, PlaylistId = item.PlaylistId, BrowseId = item.BrowseId,
            Kind = item.Kind, Actions = actions,
        };
    }

    private static MusicItem Copy(MusicItem item, string artist, string? artistId, string duration) => new()
    {
        Title = item.Title,
        Subtitle = item.Subtitle,
        Artist = item.Kind == MusicItemKind.Artist ? string.Empty : artist,
        ArtistBrowseId = artistId,
        Duration = duration,
        ThumbnailUrl = item.ThumbnailUrl,
        VideoId = item.VideoId,
        PlaylistId = item.PlaylistId,
        BrowseId = item.BrowseId,
        BrowseParams = item.BrowseParams,
        Kind = item.Kind,
    };

    private static MusicItem Build(string title, string subtitle, string? thumbnail, string? videoId, string? playlistId, string? browseId, string? browseParams)
    {
        var kind = videoId != null ? MusicItemKind.Song
            : browseId?.StartsWith("MPRE", StringComparison.Ordinal) == true ? MusicItemKind.Album
            : browseId?.StartsWith("VL", StringComparison.Ordinal) == true || playlistId != null ? MusicItemKind.Playlist
            : browseId?.StartsWith("UC", StringComparison.Ordinal) == true ? MusicItemKind.Artist
            : MusicItemKind.Other;

        // A playlist card's browse id is "VL" + playlist id; use that when no play id was given.
        if (kind == MusicItemKind.Playlist && playlistId == null && browseId?.StartsWith("VL", StringComparison.Ordinal) == true)
            playlistId = browseId[2..];

        return new MusicItem
        {
            Title = title,
            Subtitle = subtitle,
            ThumbnailUrl = thumbnail,
            VideoId = videoId,
            PlaylistId = playlistId,
            BrowseId = browseId,
            BrowseParams = browseParams,
            Kind = kind,
        };
    }

    /// <summary>Artist names (runs that link to an artist page) and the first artist's page id.</summary>
    private static (string Names, string? BrowseId) ArtistRuns(JsonElement? text)
    {
        if (Get(text, "runs") is not { ValueKind: JsonValueKind.Array } runs) return (string.Empty, null);
        var names = new List<string>();
        string? first = null;
        foreach (var run in runs.EnumerateArray())
        {
            var endpoint = Get(run, "navigationEndpoint", "browseEndpoint");
            var id = Str(Get(endpoint, "browseId"));
            var pageType = Str(Get(endpoint, "browseEndpointContextSupportedConfigs", "browseEndpointContextMusicConfig", "pageType"));
            var isArtist = pageType is "MUSIC_PAGE_TYPE_ARTIST" or "MUSIC_PAGE_TYPE_USER_CHANNEL"
                || (pageType == null && id?.StartsWith("UC", StringComparison.Ordinal) == true);
            if (!isArtist) continue;
            var name = Str(Get(run, "text"));
            if (name == null) continue;
            names.Add(ExternalText.Decode(name));
            first ??= id;
        }
        return (string.Join(", ", names), first);
    }

    private static MusicAction? Action(string text, JsonElement? endpoint)
    {
        if (endpoint is not { } e) return null;
        var watch = Get(e, "watchPlaylistEndpoint") ?? Get(e, "watchEndpoint");
        if (watch is not { } w) return null;
        var action = new MusicAction(text, Str(Get(w, "videoId")), Str(Get(w, "playlistId")), Str(Get(w, "params")));
        return action.CanRun ? action : null;
    }

    private static JsonElement? Get(JsonElement? element, params object[] path)
    {
        var current = element;
        foreach (var step in path)
        {
            if (current is not { } e) return null;
            if (step is string name)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var next)) return null;
                current = next;
            }
            else if (step is int index)
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() <= index) return null;
                current = e[index];
            }
        }
        return current;
    }

    private static JsonElement? FindFirst(JsonElement? element, string name, int depth = 0)
    {
        if (element is not { } e || depth > 24) return null;
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty(name, out var found)) return found;
            foreach (var p in e.EnumerateObject())
                if (FindFirst(p.Value, name, depth + 1) is { } hit) return hit;
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in e.EnumerateArray())
                if (FindFirst(child, name, depth + 1) is { } hit) return hit;
        }
        return null;
    }

    private static IEnumerable<JsonElement> FindAll(JsonElement? element, string name, int depth = 0)
    {
        if (element is not { } e || depth > 30) yield break;
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name == name) yield return p.Value;
                foreach (var hit in FindAll(p.Value, name, depth + 1)) yield return hit;
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in e.EnumerateArray())
                foreach (var hit in FindAll(child, name, depth + 1)) yield return hit;
        }
    }

    private static string? Str(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.String } e && !string.IsNullOrEmpty(e.GetString()) ? e.GetString() : null;

    internal static string FieldText(JsonElement item, string field) => Text(Get(item, field));

    private static string Text(JsonElement? element)
    {
        if (element is not { } e || e.ValueKind != JsonValueKind.Object) return string.Empty;
        if (e.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String) return ExternalText.Decode(simple.GetString()) ?? string.Empty;
        if (!e.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return string.Empty;
        return ExternalText.Decode(string.Concat(runs.EnumerateArray().Select(run => run.TryGetProperty("text", out var t) ? t.GetString() : null)));
    }

    internal static string? Thumbnail(JsonElement? element, bool large = false)
    {
        var thumbnails = FindFirst(element, "thumbnails");
        if (thumbnails is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() == 0) return null;

        // Rows: a small-but-sharp image (~120-226px). Headers: the largest one.
        string? best = null;
        foreach (var t in list.EnumerateArray())
        {
            var url = Str(Get(t, "url"));
            if (url == null) continue;
            best = url;
            if (!large && Get(t, "width") is { ValueKind: JsonValueKind.Number } w && w.GetInt32() >= 120) break;
        }
        return best?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + best : best;
    }

    private static string JoinNonEmpty(string separator, params string[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
}
