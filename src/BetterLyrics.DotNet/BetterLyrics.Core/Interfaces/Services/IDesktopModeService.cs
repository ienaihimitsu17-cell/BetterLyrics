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

    /// <summary>Menu label for a mode, e.g. "B   작업형 · 창 2개" or "A   감상형 · 비어 있음".</summary>
    string GetMenuText(string code);
}
