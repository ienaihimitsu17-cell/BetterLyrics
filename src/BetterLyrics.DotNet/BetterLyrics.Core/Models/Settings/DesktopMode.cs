using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterLyrics.Core.Models.Settings;

/// <summary>
/// A named set of lyrics windows (from <see cref="AppSettings.WindowBoundsRecords"/>) that are
/// opened together, e.g. "A 감상형" or "D 숨김". Applying a mode closes every other lyrics window.
/// </summary>
public partial class DesktopMode : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty] public partial string Code { get; set; } = string.Empty;

    [ObservableProperty] public partial string Name { get; set; } = string.Empty;

    [ObservableProperty] public partial string Description { get; set; } = string.Empty;

    /// <summary>Ids of the <see cref="LyricsWindowStatus"/> records this mode opens.</summary>
    public List<Guid> WindowIds { get; set; } = [];
}
