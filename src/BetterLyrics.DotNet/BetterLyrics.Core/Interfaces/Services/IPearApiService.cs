using BetterLyrics.Core.Models.Music;

namespace BetterLyrics.Core.Interfaces.Services;

/// <summary>
/// Talks to the "API Server" plugin of Pear Desktop (YouTube Music app) on this PC, so the player's
/// own volume, like state and controls can be used instead of the Windows mixer volume.
/// </summary>
public interface IPearApiService
{
    /// <summary>True when the playback source id belongs to Pear Desktop.</summary>
    bool IsPearProvider(string? provider);

    /// <summary>Player volume 0-100, or null when Pear's API server is not reachable.</summary>
    Task<int?> GetVolumeAsync(CancellationToken cancellationToken = default);

    Task<bool> SetVolumeAsync(int volume, CancellationToken cancellationToken = default);

    Task<bool> LikeAsync(CancellationToken cancellationToken = default);

    /// <summary>Search YouTube Music. Null when Pear is not reachable.</summary>
    Task<List<MusicShelf>?> SearchAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Browse a YouTube Music page with the signed-in session: "FEmusic_home" (home feed),
    /// "VLLM" (liked songs), "FEmusic_liked_playlists" (library playlists), "VL&lt;id&gt;" / album ids.
    /// Needs the personal Pear build; null when unsupported or not reachable.
    /// </summary>
    Task<List<MusicShelf>?> BrowseAsync(string browseId, CancellationToken cancellationToken = default);

    Task<List<MusicItem>?> GetQueueAsync(CancellationToken cancellationToken = default);

    /// <summary>Start a song (with its radio) or an album/playlist, like clicking it in YouTube Music.</summary>
    Task<bool> PlayItemAsync(MusicItem item, CancellationToken cancellationToken = default);

    Task<bool> AddToQueueAsync(string videoId, bool playNext, CancellationToken cancellationToken = default);

    Task<bool> PlayQueueIndexAsync(int index, CancellationToken cancellationToken = default);

    /// <summary>Search with header chips and the top-result buttons; <paramref name="filterParams"/> narrows to songs, albums ...</summary>
    Task<MusicPage?> SearchPageAsync(string query, string? filterParams = null, CancellationToken cancellationToken = default);

    /// <summary>A browse page with its header (playlist/album/artist) and filter chips (home moods).</summary>
    Task<MusicPage?> BrowsePageAsync(string browseId, string? browseParams = null, CancellationToken cancellationToken = default);

    /// <summary>The next part of a page started with <see cref="BrowsePageAsync"/>.</summary>
    Task<MusicPage?> BrowseContinuationAsync(string continuation, CancellationToken cancellationToken = default);

    /// <summary>Related-tab page id and the artist page id for a song (personal Pear build).</summary>
    Task<(string? RelatedBrowseId, string? ArtistBrowseId)?> WatchNextAsync(string videoId, CancellationToken cancellationToken = default);

    /// <summary>Start a song, playlist, shuffle or radio.</summary>
    Task<bool> RunAsync(MusicAction action, CancellationToken cancellationToken = default);

    Task<bool> MoveInQueueAsync(int fromIndex, int toIndex, CancellationToken cancellationToken = default);

    /// <summary>True while YouTube Music keeps adding songs (autoplay); null when unknown.</summary>
    Task<bool?> GetAutoPlayingAsync(CancellationToken cancellationToken = default);

    Task<List<QueueChip>?> GetQueueChipsAsync(CancellationToken cancellationToken = default);

    Task<bool> SelectQueueChipAsync(int index, CancellationToken cancellationToken = default);

    Task<bool> PreviousAsync(CancellationToken cancellationToken = default);

    Task<bool> NextAsync(CancellationToken cancellationToken = default);

    Task<bool> TogglePlayAsync(CancellationToken cancellationToken = default);

    Task<bool> SeekAsync(double seconds, CancellationToken cancellationToken = default);

    Task<bool> ShuffleAsync(CancellationToken cancellationToken = default);

    /// <summary>"LIKE", "DISLIKE", "INDIFFERENT", or null when unknown.</summary>
    Task<string?> GetLikeStateAsync(CancellationToken cancellationToken = default);

    /// <summary>The playing song's YouTube video id, from Pear.</summary>
    Task<string?> GetCurrentVideoIdAsync(CancellationToken cancellationToken = default);

    /// <summary>Asks Pear to quit (personal build).</summary>
    Task<bool> QuitAsync(CancellationToken cancellationToken = default);
}
