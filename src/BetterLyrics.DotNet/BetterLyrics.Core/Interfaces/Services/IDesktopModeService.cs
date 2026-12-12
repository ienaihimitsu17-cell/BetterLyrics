using BetterLyrics.Core.Models.Settings;

namespace BetterLyrics.Core.Interfaces.Services;

public interface IDesktopModeService
{
    event EventHandler? StateChanged;

    IReadOnlyList<DesktopMode> Modes { get; }

    DesktopMode? ActiveMode { get; }

    /// <summary>True when every open lyrics window is locked (and at least one is open).</summary>
    bool AreWindowsLocked { get; }

    void ApplyMode(string code);

    /// <summary>Stores the lyrics windows that are open right now as the given mode.</summary>
    void SaveOpenWindowsAsMode(string code);

    void SetWindowsLocked(bool locked);
}
