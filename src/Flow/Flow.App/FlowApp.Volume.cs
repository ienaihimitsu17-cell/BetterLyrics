using Flow.Services;

namespace Flow;

// Volume routing, polling and crossfade warnings for the volume controller.
internal sealed partial class FlowApp
{
    void ShowVolume(bool show)
    {
        var value = _volume.Level ?? -1;
        var muted = _volume.Muted;
        _lastVolumeMessage = new { type = "volume", value, muted };
        if (show && value >= 0) Broadcast(new { type = "volume", value, muted, show = true });
        else Broadcast(_lastVolumeMessage);
    }

    void StartVolumePolling()
    {
        _volumeTimer ??= UiThread.Every(TimeSpan.FromSeconds(4), () =>
        {
            if (!_quitting && Media.Current.IsPear && Live.Any(x => x.IsShown)) _ = _volume.RefreshAsync();
        });
    }

    static void SystemVolumeKey(byte key)
    {
        Native.keybd_event(key, 0, 0, 0);
        Native.keybd_event(key, 0, 2 /* KEYUP */, 0);
    }

    public Task ToggleMuteAsync()
    {
        if (Media.Current.IsPear) return _volume.ToggleAsync();
        SystemVolumeKey(0xAD);
        return Task.CompletedTask;
    }

    public async Task NudgeVolumeAsync(int step, bool flash = false)
    {
        if (!Media.Current.IsPear)
        {
            SystemVolumeKey(step > 0 ? (byte)0xAF : (byte)0xAE);
            return;
        }
        await _volume.NudgeAsync(step);
        if (flash && S.MediaFlyout && Media.Current.IsPear && _volume.Level is int v)
            Flash(new { type = "flash", kind = "volume", level = v, muted = _volume.Muted });
    }

    public Task SetVolumeAsync(int value, bool final) =>
        Media.Current.IsPear ? _volume.SetAsync(value, final) : Task.CompletedTask;

    bool _warnedCrossfade, _warningPending;

    void VolumeDiverged()
    {
        _volume.Crossfade = PearPlugins.IsEnabled("crossfade");
        if (!_warnedCrossfade && _volume.Crossfade) _warningPending = true;
        ShowVolumeWarning();
    }

    void ShowVolumeWarning()
    {
        if (!_warningPending || _quitting || S.HiddenAll || _touring) return;
        var screen = _applied == "B" ? WidgetScreen : Screens.Roles().Work;
        if (_fullscreen?.Device == screen.Device)
        {
            var free = Screens.All().FirstOrDefault(s => s.Device != screen.Device);
            if (free == null) return;
            screen = free;
        }
        _warningPending = false;
        if (!_volume.Crossfade) return;
        _warnedCrossfade = true;
        Toast?.Pop(screen, S.ToastPosition, warning: true);
    }
}
