using Flow.Services;

namespace Flow;

// Volume routing, polling and crossfade warnings for the volume controller.
internal sealed partial class FlowApp
{
    bool _showingFade;

    void ShowVolume(bool show)
    {
        var value = _volume.Output;
        var muted = _volume.Muted;
        var pending = _volume.Pending;
        var fading = _volume.Fading;
        _lastVolumeMessage = new { type = "volume", value, muted, pending, fading };
        Broadcast(_lastVolumeMessage);
        if (fading && !_showingFade) FlashPearVolume();
        _showingFade = fading;
    }

    void FlashPearVolume()
    {
        if (S.MediaFlyout && Media.Current.IsPear)
            Flash(new { type = "flash", kind = "volume", source = "pear", level = _volume.Output,
                muted = _volume.Muted, pending = _volume.Pending, fading = _volume.Fading, ms = _volume.Fading ? 8000 : 2300 });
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
        if (Media.Current.IsPear)
        {
            var write = _volume.ToggleAsync();
            FlashPearVolume();
            return write;
        }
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
        if (flash) FlashPearVolume();
    }

    public Task SetVolumeAsync(int value, bool final)
    {
        if (!Media.Current.IsPear) return Task.CompletedTask;
        var write = _volume.SetAsync(value, final);
        if (final) FlashPearVolume();
        return write;
    }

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
