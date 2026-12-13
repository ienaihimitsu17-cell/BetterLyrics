namespace BetterLyrics.Core.Models.Music;

public enum MusicItemKind
{
    Song,
    Album,
    Playlist,
    Artist,
    Other,
}

/// <summary>Something that can be started in YouTube Music: a song, a playlist, or a playlist with params (shuffle, radio).</summary>
public sealed record MusicAction(string Text, string? VideoId, string? PlaylistId, string? Params)
{
    public bool CanRun => VideoId != null || PlaylistId != null;
}

/// <summary>One row of a YouTube Music list (search result, home feed card, queue entry, ...).</summary>
public sealed class MusicItem
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;

    /// <summary>Artist names only (no type, album or duration), when known.</summary>
    public string Artist { get; init; } = string.Empty;
    public string? ArtistBrowseId { get; init; }

    /// <summary>"3:42", when known.</summary>
    public string Duration { get; init; } = string.Empty;

    public string? ThumbnailUrl { get; init; }
    public string? VideoId { get; init; }
    public string? PlaylistId { get; init; }
    public string? BrowseId { get; init; }
    public string? BrowseParams { get; init; }
    public MusicItemKind Kind { get; init; }

    /// <summary>Buttons YouTube Music shows on a top search result (shuffle, radio, play ...).</summary>
    public List<MusicAction> Actions { get; init; } = [];

    /// <summary>Queue only: position in the queue and whether it is playing.</summary>
    public int QueueIndex { get; init; } = -1;
    public bool IsCurrent { get; init; }

    public bool CanPlay => VideoId != null || PlaylistId != null;
    public bool CanOpen => Kind is MusicItemKind.Album or MusicItemKind.Playlist or MusicItemKind.Artist && BrowseId != null;

    /// <summary>The second line under the title: the artist when known, otherwise the subtitle.</summary>
    public string Byline => string.IsNullOrWhiteSpace(Artist) ? Subtitle : Artist;
}

public enum MusicShelfLayout
{
    /// <summary>Rows (songs): quick picks, search songs, playlist tracks.</summary>
    List,

    /// <summary>Square cards (mixes, albums, playlists).</summary>
    Cards,
}

public sealed class MusicShelf
{
    public string Title { get; init; } = string.Empty;
    public MusicShelfLayout Layout { get; set; } = MusicShelfLayout.List;
    public List<MusicItem> Items { get; } = [];

    /// <summary>"Play all" of a shelf header (quick picks), when YouTube Music offers one.</summary>
    public MusicAction? PlayAll { get; set; }

    /// <summary>"More" of a shelf header: a page with the whole shelf.</summary>
    public string? MoreBrowseId { get; set; }
    public string? MoreBrowseParams { get; set; }
}

/// <summary>A filter chip: home moods, search filters.</summary>
public sealed record MusicChip(string Text, string? BrowseId, string? Params, bool Selected);

/// <summary>Header of a playlist, album or artist page.</summary>
public sealed class MusicHeader
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string SecondSubtitle { get; init; } = string.Empty;

    /// <summary>Largest available picture.</summary>
    public string? ThumbnailUrl { get; init; }
    public MusicAction? Play { get; init; }
    public MusicAction? Shuffle { get; init; }
    public MusicAction? Radio { get; init; }
}

/// <summary>A parsed browse or search response.</summary>
public sealed class MusicPage
{
    public MusicHeader? Header { get; init; }
    public List<MusicChip> Chips { get; init; } = [];
    public List<MusicShelf> Shelves { get; init; } = [];

    /// <summary>Token for the next part of a long page (the home feed loads in parts).</summary>
    public string? Continuation { get; init; }
}

/// <summary>Filter chip above the up-next list (All / Familiar / Discover ...).</summary>
public sealed record QueueChip(string Text, bool Selected);
