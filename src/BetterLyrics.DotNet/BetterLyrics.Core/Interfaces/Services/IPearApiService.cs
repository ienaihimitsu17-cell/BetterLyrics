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

    /// <summary>Asks Pear to quit (personal build).</summary>
    Task<bool> QuitAsync(CancellationToken cancellationToken = default);
}
