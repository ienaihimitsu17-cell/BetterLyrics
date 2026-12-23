using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// C 게임 자막: its size and where it sits, set in 설정 or by moving it on the game monitor.
internal sealed partial class FlowApp
{
    CaptionEditSurface? _capEdit;

    /// <summary>The monitor the caption is on now, or would go to.</summary>
    Screen CaptionHome => (_captionScreen is { } on ? Screens.ByDevice(on.Id) : null) ?? Picked("C") ?? Screens.Roles().Game;

    bool EditingCaption => _capEdit is { IsShown: true };

    /// <summary>"화면에서 옮기기": the caption on its monitor, to drag and resize.</summary>
    public void EditCaption()
    {
        if (_quitting || Screens.All().Count == 0) return;
        var screen = CaptionHome;
        var edit = Surface(ref _capEdit, () => new CaptionEditSurface(this));
        if (edit == null) return;
        Log.Write($"caption: editing on {screen.Device}");
        edit.Open(screen);
        ArrangeCaption(); // the real caption steps aside meanwhile
    }

    /// <summary>The editor closed: saved (place) or cancelled (null).</summary>
    public void CaptionEdited(CaptionPlace? place)
    {
        if (place is { } p && double.IsFinite(p.X) && double.IsFinite(p.Y))
        {
            S.CaptionX = Math.Clamp(p.X, 0, 1);
            S.CaptionY = Math.Clamp(p.Y, 0, 1);
            if (p.Size is { } size) S.CaptionSize = Math.Clamp(size, FlowSettings.CaptionMinSize, FlowSettings.CaptionMaxSize);
            FlowSettings.Save();
            Log.Write($"caption: placed at x={S.CaptionX:F3} y={S.CaptionY:F3} size={S.CaptionSize?.ToString() ?? "auto"}");
        }
        if (_quitting) return;
        // Also reached from a display refresh: let it finish before the caption comes back.
        UiThread.Run(() => { if (!_quitting) CaptionChanged(); });
    }

    /// <summary>Size or position changed in settings: the caption and an open editor follow.</summary>
    void CaptionSettingChanged()
    {
        _caption?.Refresh();
        _capEdit?.Refresh();
    }

    void CaptionChanged()
    {
        ArrangeCaption();
        _caption?.Refresh();
        if (_settings is { IsShown: true } settings) PushSettings(settings, withPearStatus: false);
    }

    object CaptionSettings()
    {
        var screen = CaptionHome;
        return new
        {
            x = S.CaptionX, y = S.CaptionY, size = CaptionSurface.Size(screen), auto = S.CaptionSize == null,
            w = screen.Bounds.Width, h = screen.Bounds.Height, scale = screen.Scale,
            min = FlowSettings.CaptionMinSize, max = FlowSettings.CaptionMaxSize,
        };
    }
}
