namespace BetterLyrics.Core.Models.Music;

public enum MusicItemKind
{
    Song,
    Album,
    Playlist,
    Artist,
    Other,
}

/// <summary>One row of a YouTube Music list (search result, home feed card, queue entry, ...).</summary>
public sealed class MusicItem
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string? ThumbnailUrl { get; init; }
    public string? VideoId { get; init; }
    public string? PlaylistId { get; init; }
    public string? BrowseId { get; init; }
    public MusicItemKind Kind { get; init; }

    /// <summary>Queue only: position in the queue and whether it is playing.</summary>
    public int QueueIndex { get; init; } = -1;
    public bool IsCurrent { get; init; }

    public bool CanPlay => VideoId != null || PlaylistId != null;
    public bool CanOpen => Kind is MusicItemKind.Album or MusicItemKind.Playlist or MusicItemKind.Artist && BrowseId != null;
}

public sealed class MusicShelf
{
    public string Title { get; init; } = string.Empty;
    public List<MusicItem> Items { get; } = [];
}
