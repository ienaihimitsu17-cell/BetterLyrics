using Flow.Services;

namespace Flow;

// Sleep timer, end-of-song fade and pause confirmation.
internal sealed partial class FlowApp
{
    // After the chosen time (or at the end of this song) the music fades out over a few seconds and pauses;
    // the volume is then put back, so the next play starts as loud as before.
    string? _pauseSource, _sleepSource;
    const double SleepFadeSeconds = 8;

    /// <summary>minutes &gt; 0: after that long; -1: when this song ends; 0: off.</summary>
    public void SetSleep(int minutes)
    {
        _volume.EndFade(cancelWait: true);
        _sleepEndOfSong = minutes < 0;
        _sleepAt = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes) : null;
        _sleepSource = Media.Current.Source;
        _sleepPlayback = _track.Playback;
        Log.Write(minutes == 0 ? "sleep timer off" : minutes < 0 ? "sleep timer: end of this song" : $"sleep timer: {minutes} min");
        PushSleep();
        if (minutes != 0) Broadcast(new { type = "toast", text = minutes < 0 ? "이 곡이 끝나면 멈춰요" : $"{minutes}분 뒤에 멈춰요" });
    }

    object SleepMessage() => new
    {
        type = "sleep",
        on = _sleepAt != null || _sleepEndOfSong,
        endsAt = _sleepAt is { } at ? (double?)new DateTimeOffset(at, TimeSpan.Zero).ToUnixTimeMilliseconds() : null,
        endOfSong = _sleepEndOfSong,
    };

    void PushSleep() => Broadcast(SleepMessage());

    int SleepMinutesLeft => _sleepAt is { } at ? (int)Math.Ceiling((at - DateTime.UtcNow).TotalMinutes) : 0;

    /// <summary>Once a second (from ModeTick).</summary>
    void SleepTick()
    {
        if (_volume.AwaitingPause && _pauseSource != Media.Current.Source) _volume.EndFade(cancelWait: true);
        if ((_volume.AwaitingPause || (_volume.IsPear && _volume.Recovery != null)) && _volume.PauseTick(Media.IsPaused))
            _ = Media.PauseAsync();
        if (_sleepAt == null && !_sleepEndOfSong) return;
        var now = Media.Current;
        double left;
        if (_sleepEndOfSong)
        {
            if (now.Source.Length == 0) return; // transient session gap
            if (now.Source != _sleepSource)
            {
                SetSleep(0);
                return;
            }
            if (_track.Playback != _sleepPlayback) left = 0; // the next song already began: stop right away
            else left = now.DurationMs > 0 ? (now.DurationMs - Media.PositionNow()) / 1000 / now.Rate : double.MaxValue;
        }
        else left = (_sleepAt!.Value - DateTime.UtcNow).TotalSeconds;

        // A backward seek or manual pause interrupts the fade, not the end-of-song timer.
        if (left > SleepFadeSeconds)
        {
            _volume.EndFade();
            return;
        }
        _testCancel?.Cancel();
        if (left > 0.9)
        {
            if (now.IsPear && now.Playing) _ = _volume.FadeAsync((left - 0.9) / (SleepFadeSeconds - 0.9));
            return;
        }
        _sleepAt = null;
        _sleepEndOfSong = false;
        _pauseSource = now.Source;
        _volume.WaitForPause();
        _ = Media.PauseAsync();
        PushSleep();
    }
}
