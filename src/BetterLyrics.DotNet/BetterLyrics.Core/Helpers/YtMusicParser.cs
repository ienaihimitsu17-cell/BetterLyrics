using BetterLyrics.Core.Models.Music;
using System.Text.Json;

namespace BetterLyrics.Core.Helpers;

/// <summary>
/// Turns raw YouTube Music (InnerTube) responses returned by Pear's API server into simple lists.
/// It walks the response looking for the few renderer types that hold items, so small layout
/// changes on YouTube's side don't break it.
/// </summary>
public static class YtMusicParser
{
    public static List<MusicShelf> ParseShelves(JsonElement root)
    {
        var shelves = new List<MusicShelf>();
        Walk(root, null, shelves, 0);
        shelves.RemoveAll(s => s.Items.Count == 0);
        return shelves;
    }

    public static List<MusicItem> ParseQueue(JsonElement root)
    {
        var result = new List<MusicItem>();
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return result;

        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            var renderer = Get(item, "playlistPanelVideoRenderer")
                ?? Get(item, "playlistPanelVideoWrapperRenderer", "primaryRenderer", "playlistPanelVideoRenderer");
            if (renderer is not { } r) { index++; continue; }

            result.Add(new MusicItem
            {
                Title = Text(Get(r, "title")),
                Subtitle = JoinNonEmpty(" · ", Text(Get(r, "shortBylineText")), Text(Get(r, "lengthText"))),
                ThumbnailUrl = Thumbnail(Get(r, "thumbnail")),
                VideoId = Str(Get(r, "videoId")),
                Kind = MusicItemKind.Song,
                QueueIndex = index,
                IsCurrent = Get(r, "selected") is { ValueKind: JsonValueKind.True },
            });
            index++;
        }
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
                case "musicShelfRenderer":
                case "musicPlaylistShelfRenderer":
                {
                    var title = Text(Get(property.Value, "title"));
                    var newShelf = NewShelf(shelves, string.IsNullOrEmpty(title) ? shelf?.Title ?? string.Empty : title);
                    if (property.Value.TryGetProperty("contents", out var contents)) Walk(contents, newShelf, shelves, depth + 1);
                    break;
                }
                case "musicCarouselShelfRenderer":
                {
                    var title = Text(Get(property.Value, "header", "musicCarouselShelfBasicHeaderRenderer", "title"));
                    var newShelf = NewShelf(shelves, title);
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
                    var newShelf = NewShelf(shelves, "상위 결과");
                    if (ParseCard(property.Value) is { } card) newShelf.Items.Add(card);
                    if (property.Value.TryGetProperty("contents", out var contents)) Walk(contents, newShelf, shelves, depth + 1);
                    break;
                }
                case "musicResponsiveListItemRenderer":
                    if (ParseListItem(property.Value) is { } listItem) (shelf ?? NewShelf(shelves, string.Empty)).Items.Add(listItem);
                    break;
                case "musicTwoRowItemRenderer":
                    if (ParseTwoRowItem(property.Value) is { } twoRow) (shelf ?? NewShelf(shelves, string.Empty)).Items.Add(twoRow);
                    break;
                default:
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        Walk(property.Value, shelf, shelves, depth + 1);
                    break;
            }
        }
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

        var texts = columns.EnumerateArray()
            .Select(c => Text(Get(c, "musicResponsiveListItemFlexColumnRenderer", "text")))
            .ToList();
        if (texts.Count == 0 || string.IsNullOrWhiteSpace(texts[0])) return null;

        var videoId = Str(Get(r, "playlistItemData", "videoId"))
            ?? Str(FindFirst(Get(r, "overlay"), "videoId"))
            ?? Str(FindFirst(columns[0], "videoId"));
        var browseId = Str(Get(r, "navigationEndpoint", "browseEndpoint", "browseId"));
        var playlistId = Str(FindFirst(Get(r, "overlay"), "playlistId"));

        return Build(texts[0], string.Join(" · ", texts.Skip(1).Where(t => !string.IsNullOrWhiteSpace(t))),
            Thumbnail(Get(r, "thumbnail")), videoId, playlistId, browseId);
    }

    private static MusicItem? ParseTwoRowItem(JsonElement r)
    {
        var title = Text(Get(r, "title"));
        if (string.IsNullOrWhiteSpace(title)) return null;

        var nav = Get(r, "navigationEndpoint");
        var videoId = Str(Get(nav, "watchEndpoint", "videoId"));
        var playlistId = Str(Get(nav, "watchEndpoint", "playlistId"))
            ?? Str(FindFirst(Get(r, "thumbnailOverlay"), "playlistId"));
        var browseId = Str(Get(nav, "browseEndpoint", "browseId"));

        return Build(title, Text(Get(r, "subtitle")), Thumbnail(Get(r, "thumbnailRenderer")), videoId, playlistId, browseId);
    }

    private static MusicItem? ParseCard(JsonElement r)
    {
        var title = Text(Get(r, "title"));
        if (string.IsNullOrWhiteSpace(title)) return null;

        var titleNav = Get(r, "title", "runs", 0, "navigationEndpoint");
        var videoId = Str(Get(titleNav, "watchEndpoint", "videoId")) ?? Str(FindFirst(Get(r, "thumbnailOverlay"), "videoId"));
        var browseId = Str(Get(titleNav, "browseEndpoint", "browseId"));
        var playlistId = Str(FindFirst(Get(r, "thumbnailOverlay"), "playlistId"));

        return Build(title, Text(Get(r, "subtitle")), Thumbnail(Get(r, "thumbnail")), videoId, playlistId, browseId);
    }

    private static MusicItem Build(string title, string subtitle, string? thumbnail, string? videoId, string? playlistId, string? browseId)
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
            Kind = kind,
        };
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
        if (element is not { } e || depth > 12) return null;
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

    private static string? Str(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.String } e && !string.IsNullOrEmpty(e.GetString()) ? e.GetString() : null;

    private static string Text(JsonElement? element)
    {
        if (element is not { } e || e.ValueKind != JsonValueKind.Object) return string.Empty;
        if (e.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String) return simple.GetString() ?? string.Empty;
        if (!e.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return string.Empty;
        return string.Concat(runs.EnumerateArray().Select(run => run.TryGetProperty("text", out var t) ? t.GetString() : null));
    }

    private static string? Thumbnail(JsonElement? element)
    {
        var thumbnails = FindFirst(element, "thumbnails");
        if (thumbnails is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() == 0) return null;

        // Prefer a small-but-sharp image (~120-226px) for list rows.
        string? best = null;
        foreach (var t in list.EnumerateArray())
        {
            var url = Str(Get(t, "url"));
            if (url == null) continue;
            best = url;
            if (Get(t, "width") is { ValueKind: JsonValueKind.Number } w && w.GetInt32() >= 120) break;
        }
        return best?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + best : best;
    }

    private static string JoinNonEmpty(string separator, params string[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
}
