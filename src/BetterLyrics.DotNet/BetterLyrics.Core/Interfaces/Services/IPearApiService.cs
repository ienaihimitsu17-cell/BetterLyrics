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
}
