using Flow.Services;

namespace Flow;

// Volume routing, polling and player feedback.
internal sealed partial class FlowApp
{
    bool _showingFade;
    SessionVolume _sessions = null!;
    Audio.MixHistory _mix = new();
    long _mixUntil;
    Audio.Loopback? _monitor;
    CancellationTokenSource? _testCancel;
    Task? _testRun;
    int? _testLevel;

    void WatchMix()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (ProbeEnabled) UpdateProbe();
        var measuring = Media.Current.Playing && (_testCancel != null || Environment.TickCount64 < _mixUntil);
        if (_quitting || _gameActive || (_meter == null && !measuring && _probe == null))
        {
            _monitor?.Dispose();
            _monitor = null;
            return;
        }
        // One endpoint reader for the stage and diagnostics. The first input
        // after idle has no pre-roll; report that honestly instead of recording all day.
        if (_monitor == null || _monitor.Failed)
        {
            if (_monitor?.Failed == true) _testCancel?.Cancel();
            _monitor?.Dispose();
            _mix = new();
            _monitor = new Audio.Loopback(null, _mix);
        }
        Action<float[], int, int>? consume = _meter == null ? null : _meter.Add;
        if (_probe != null) consume += _probe.Add;
        _monitor.OnSamples = consume;
    }

    string MixAt(long at)
    {
        if (!_gameActive && at < Environment.TickCount64 - 500)
        {
            _mixUntil = Environment.TickCount64 + 4000;
            if (_monitor == null) WatchMix();
        }
        var db = _mix.At(at);
        var v = Audio.SpeakerVolume();
        return $"output={_mix.Device?.GetHashCode():x8} systemMix={(db == null ? "unavailable" : $"{db:F1}dBFS")} defaultEndpoint={v?.Level} endpointMuted={v?.Muted}";
    }

    void DiagnoseVolume()
    {
        if (_gameActive)
        {
            if (_settings is { Rendering: true }) _settings.Post(new { type = "toast", text = "게임이 끝난 뒤에 음량을 진단할 수 있어요" });
            return;
        }
        if (_testRun is { IsCompleted: false }) return;
        _testRun = DiagnoseAsync();
    }

    async Task DiagnoseAsync()
    {
        void Notify(string text)
        {
            Log.Write($"volume test verdict: {text}");
            if (!_quitting && Screens.Available) Toast?.Pop(Screens.Roles().Work, S.ToastPosition, text);
        }

        bool CanTest() => Media.Current.IsPear && Media.Current.Playing && _volume.Output != null && !_volume.Muted &&
            !_volume.Fading && _volume.Recovery == null && !_volume.AwaitingPause && !_volume.Pending;
        if (!CanTest())
        {
            Notify("Pear 재생 중에 다시 시도해 주세요");
            return;
        }
        using var cancel = _testCancel = new();
        try
        {
            WatchMix();
            for (var i = 0; i < 40 && _monitor is { Failed: false } && _mix.Device == null; i++)
                await Task.Delay(25, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (_monitor is not { Failed: false } || _mix.Device == null || !CanTest())
            {
                Notify("음량을 측정하지 못했어요");
                return;
            }
            Log.Write($"volume test started displayed={_volume.Output} playing=true crossfade={_volume.Crossfade} {_sessions.Diagnostics}");
            var result = await _sessions.TestAsync(_mix, Audio.SpeakerVolume,
                level => { _testLevel = level; ShowVolume(false); }, cancel.Token);
            Notify(result);
        }
        catch (OperationCanceledException) { Notify("음량 진단을 중단했어요"); }
        catch (Exception ex) { Log.Write($"volume test failed ({ex.GetType().Name})"); Notify("음량을 측정하지 못했어요"); }
        finally
        {
            _testCancel = null;
            WatchMix();
            _testLevel = null;
            if (!_quitting) { ShowVolume(false); _ = _volume.RefreshAsync(); }
        }
    }

    void ShowVolume(bool show)
    {
        var value = _testLevel ?? _volume.Output;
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
        if (S.MediaFlyout && _volume.IsPear)
            Flash(new { type = "flash", kind = "volume", source = "pear", level = _volume.Output,
                muted = _volume.Muted, pending = _volume.Pending, fading = _volume.Fading, ms = _volume.Fading ? 8000 : 2300 });
    }

    System.Diagnostics.Process? _volumeProcess;

    bool SamePearProcess()
    {
        try { return _volumeProcess is { HasExited: false }; }
        catch (Exception) { return false; }
    }

    void UpdateVolumePlayer(NowPlaying now, bool changed = false, bool publish = true)
    {
        var wasPear = _volume.IsPear;
        var lost = _volumeProcess != null && !SamePearProcess();
        if (lost)
        {
            // Even a quick restart must not inherit an unapplied slider request.
            _volume.Player(false, false, false);
            Pear.Connection.RefreshProcess();
            _volumeProcess!.Dispose();
            _volumeProcess = null;
        }
        // With PearOnly, Source can be empty even while another app is playing.
        var eligible = now.IsPear || (now.Source.Length == 0 && _sessions?.SessionLevel != null);
        if (eligible) _volumeProcess ??= PearProcess.FindRunning();
        _volume.Player(eligible && SamePearProcess(), now.Playing, changed);
        if (publish && (lost || wasPear != _volume.IsPear || _lastSongMessage == null)) SendSong();
    }

    void StartVolumePolling()
    {
        // Pick up replacement sessions while playing, even with every surface hidden.
        int tick = 0, audioTick = 0;
        _volumeTimer ??= UiThread.Every(TimeSpan.FromSeconds(1), () =>
        {
            if (_quitting) return;
            Pear.Connection.Tick();
            ProbePearWhileWaiting();
            if (++audioTick % 3 == 0)
            {
                if (_monitor != null) WatchMix();
                if (!_captionOnly && S.MediaFlyout && _monitor == null) _ = Audio.CheckSpeakersAsync();
            }
            if (_volumeProcess != null && !SamePearProcess()) UpdateVolumePlayer(Media.Current);
            if (_volume.WaitingForSession) return; // the pending write owns its retry schedule
            if (_volume.IsPear && (Media.Current.Playing || (++tick % 4 == 0 && Live.Any(x => x.IsShown))))
                _ = _volume.RefreshAsync();
        });
    }

    static void SystemVolumeKey(byte key)
    {
        Native.keybd_event(key, 0, 0, 0);
        Native.keybd_event(key, 0, 2 /* KEYUP */, 0);
    }

    long _systemInput;
    async void SystemInput(string source, string request)
    {
        var at = Environment.TickCount64;
        var id = ++_systemInput;
        Log.Write($"volume system #{id} issued source={source} request={request} playing={Media.Current.Playing} -1s {MixAt(at - 1000)}");
        await Task.Delay(1500);
        if (!_quitting) Log.Write($"volume system #{id} +1.5s latest=#{_systemInput} {MixAt(at + 1500)}");
    }

    void VolumeInput(string source, string request)
    {
        _testCancel?.Cancel();
        UpdateVolumePlayer(Media.Current);
        if (!_volume.IsPear) SystemInput(source, request);
        else Log.Write($"volume input source={source} request={request} route=pear displayed={_testLevel ?? _volume.Output}");
    }

    public Task ToggleMuteAsync(string source = "keys")
    {
        VolumeInput(source, "mute");
        if (_volume.IsPear)
        {
            var write = _volume.ToggleAsync(source);
            FlashPearVolume();
            return write;
        }
        SystemVolumeKey(0xAD);
        return Task.CompletedTask;
    }

    public async Task NudgeVolumeAsync(int step, bool flash = false, string source = "keys")
    {
        var testLevel = _testLevel;
        VolumeInput(source, $"step {step}");
        if (testLevel is int current && _volume.IsPear)
        {
            _testLevel = null;
            await _volume.SetAsync(Math.Clamp(current + step, 0, 100), true, show: true, source: source);
            if (flash) FlashPearVolume();
            return;
        }
        if (!_volume.IsPear)
        {
            SystemVolumeKey(step > 0 ? (byte)0xAF : (byte)0xAE);
            return;
        }
        if (await _volume.NudgeAsync(step, source) && flash) FlashPearVolume();
    }

    public Task SetVolumeAsync(int value, bool final, string source = "bar")
    {
        VolumeInput(source, $"{value} final={final}");
        _testLevel = null;
        if (!_volume.IsPear) return Task.CompletedTask;
        var write = _volume.SetAsync(value, final, source: source);
        if (final) FlashPearVolume();
        return write;
    }
}
