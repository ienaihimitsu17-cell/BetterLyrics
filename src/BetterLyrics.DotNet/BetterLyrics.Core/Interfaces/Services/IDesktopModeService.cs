using BetterLyrics.Core.Models.Settings;

namespace BetterLyrics.Core.Interfaces.Services;

public interface IDesktopModeService
{
    event EventHandler? StateChanged;

    IReadOnlyList<DesktopMode> Modes { get; }

    DesktopMode? ActiveMode { get; }

    /// <summary>True when every open lyrics window is locked (and at least one is open).</summary>
    bool AreWindowsLocked { get; }

    /// <summary>Applies a mode picked by hand (this also stops the automatic mode switching).</summary>
    void ApplyMode(string code);

    /// <summary>Applies a mode chosen by the automatic switcher (keeps it running).</summary>
    void ApplyModeAutomatically(string code);

    /// <summary>Stores the lyrics windows that are open right now as the given mode.</summary>
    void SaveOpenWindowsAsMode(string code);

    void SetWindowsLocked(bool locked);

    /// <summary>Menu label for a mode, e.g. "B   작업형 · 창 2개" or "A   감상형 · 비어 있음".</summary>
    string GetMenuText(string code);

    /// <summary>Names of the lyrics windows saved in a mode (missing records are skipped).</summary>
    IReadOnlyList<string> GetWindowNames(string code);

    void ClearMode(string code);

    void RenameMode(string code, string name);

    /// <summary>Discards a mode's saved windows and applies its default layout.</summary>
    void ResetModeToDefault(string code);
}
