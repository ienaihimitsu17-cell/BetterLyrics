using Flow.Services;

namespace Flow;

// Which speaker or headset the music plays on (music panel and Settings › 일반 › 소리).
internal sealed partial class FlowApp
{
    List<OutputDevice> _outputs = [];
    bool _outputBusy;
    string? _outputNote;
    bool _outputRestart;
    int _outputAppliedPid;
    bool _outputWasMissing;
    bool _outputPendingClear;
    int _outputGeneration;

    void StartOutputs()
    {
        Audio.OutputDevicesChanged += OutputsChanged;
        Audio.WatchOutputDevices();
        _outputs = Audio.OutputDevices();
        _outputWasMissing = S.MusicOutput != null && _outputs.All(d => d.Id != S.MusicOutput);
        Audio.MusicDevice = _outputWasMissing ? null : S.MusicOutput;
    }

    static int PearPid()
    {
        using var p = PearProcess.FindRunning();
        return p?.Id ?? 0;
    }

    static List<int> PearPids()
    {
        try { return Audio.PearProcessIds().Take(16).ToList(); }
        catch (Exception) { return []; }
    }

    object OutputState()
    {
        var chosen = S.MusicOutput;
        var present = chosen == null || _outputs.Any(d => d.Id == chosen);
        return new
        {
            type = "outputs",
            devices = _outputs.Select(d => new { id = d.Id, name = d.Name, kind = d.Kind, isDefault = d.IsDefault }).ToArray(),
            selected = chosen,
            selectedName = chosen == null ? null : _outputs.FirstOrDefault(d => d.Id == chosen)?.Name ?? S.MusicOutputName,
            missing = !present,
            defaultName = _outputs.FirstOrDefault(d => d.IsDefault)?.Name,
            busy = _outputBusy,
            note = _outputNote,
            restart = _outputRestart,
        };
    }

    void PushOutputs()
    {
        var state = OutputState();
        if (_panel is { Presented: true }) _panel.Post(state);
        if (_settings is { Presented: true }) _settings.Post(state);
    }

    /// <summary>A screen with the picker became visible: refresh the list. When the picker itself opens
    /// (<paramref name="readWindows"/>), also pick up a device chosen in Windows' own settings.</summary>
    async Task RefreshOutputsAsync(bool readWindows)
    {
        _outputs = await Task.Run(Audio.OutputDevices);
        PushOutputs();
        if (!readWindows || _outputBusy || _outputPendingClear || !PearProcess.IsRunning()) return;
        var generation = _outputGeneration;
        var current = await Audio.RouteAsync(PearPids().Take(1).ToList(), null, read: true);
        if (current == null || _outputBusy || generation != _outputGeneration) return;
        var windows = current.Length == 0 ? null : current;
        if (windows == S.MusicOutput || (windows != null && _outputs.All(d => d.Id != windows))) return;
        S.MusicOutput = windows;
        S.MusicOutputName = windows == null ? null : _outputs.FirstOrDefault(d => d.Id == windows)?.Name;
        Audio.MusicDevice = windows;
        FlowSettings.Save();
        Log.Write($"output: picked up from Windows settings ({(windows == null ? "default" : S.MusicOutputName)})");
        PushOutputs();
    }

    async Task SetOutputAsync(string? id)
    {
        if (_outputBusy) return;
        if (id != null && _outputs.All(d => d.Id != id)) _outputs = await Task.Run(Audio.OutputDevices);
        var device = id == null ? null : _outputs.FirstOrDefault(d => d.Id == id);
        if (id != null && device == null) { PushOutputs(); return; }
        _outputGeneration++;
        var previous = (S.MusicOutput, S.MusicOutputName);
        S.MusicOutput = id;
        S.MusicOutputName = device?.Name;
        _outputNote = null;
        _outputRestart = false;
        _outputWasMissing = false;
        FlowSettings.Save();
        if (!PearProcess.IsRunning())
        {
            // Applied when Pear starts (see OutputPearReady). Windows keeps the old per-app device
            // after Pear exits, so "follow Windows" must be written then as well.
            Audio.MusicDevice = id;
            _outputAppliedPid = 0;
            _outputPendingClear = id == null;
            PushOutputs();
            return;
        }
        _outputBusy = true;
        PushOutputs();
        try
        {
            var pids = PearPids();
            var result = await Audio.RouteAsync(pids, id, read: false, timeoutMs: 10000);
            if (_quitting) return;
            if (result is null or Audio.RouteTimedOut)
            {
                (S.MusicOutput, S.MusicOutputName) = previous;
                FlowSettings.Save();
                _outputNote = result == Audio.RouteTimedOut
                    ? "PC가 바빠서 바꾸지 못했어요. 잠시 후 다시 골라 주세요."
                    : "이 PC에서는 Flow가 바꾸지 못했어요. Windows 소리 설정 › 볼륨 믹서에서 바꿀 수 있어요.";
                Log.Write("output: change refused");
                return;
            }
            _outputPendingClear = false;
            Audio.MusicDevice = id;
            _outputAppliedPid = PearPid();
            Log.Write($"output: music -> {device?.Name ?? "Windows default"} ({result})");
            RestartMix();
            await VerifyOutputAsync(id);
        }
        finally
        {
            _outputBusy = false;
            if (!_quitting) PushOutputs();
        }
    }

    // Chromium usually follows the new device at once; if the stream stays put, say a restart applies it.
    async Task VerifyOutputAsync(string? id)
    {
        if (!Media.Current.IsPear || !Media.Current.Playing) return;
        await Task.Delay(1500);
        if (_quitting || S.MusicOutput != id) return;
        var target = id ?? _outputs.FirstOrDefault(d => d.IsDefault)?.Id;
        if (target == null) return;
        List<IPearSession> sessions = [];
        try
        {
            sessions = await Task.Run(Audio.PearSessions);
            var active = sessions.Where(s => s.Active).ToList();
            if (active.Count == 0 || active.Any(s => s.Device == target)) return;
            _outputRestart = true;
            _outputNote = "음악 앱을 다시 시작하면 바뀌어요.";
            Log.Write("output: Pear stream stayed on the old device");
        }
        catch (Exception) { }
        finally { foreach (var s in sessions) s.Dispose(); }
    }

    async Task RestartPearForOutputAsync()
    {
        if (_outputBusy) return;
        _outputBusy = true;
        _outputNote = null;
        _outputRestart = false;
        PushOutputs();
        try
        {
            _volume.Reset(starting: true);
            var ok = await PearPlugins.RestartAsync(Pear);
            if (_quitting) return;
            Pear.Connection.RefreshProcess(true);
            if (!ok) _outputNote = "음악 앱을 다시 켜지 못했어요. 직접 다시 켜 주세요.";
            _ = _volume.RefreshAsync(12);
        }
        finally
        {
            _outputBusy = false;
            if (!_quitting) PushOutputs();
        }
    }

    /// <summary>Pear (re)connected: make sure a new Pear process plays on the chosen device.</summary>
    void OutputPearReady()
    {
        if (_outputBusy || (S.MusicOutput == null && !_outputPendingClear)) return;
        var pid = PearPid();
        if (pid == 0 || pid == _outputAppliedPid) return;
        _outputAppliedPid = pid;
        if (S.MusicOutput == null) { _ = ClearPendingAsync(); return; }
        if (_outputs.All(d => d.Id != S.MusicOutput)) return;
        _ = Audio.RouteAsync(PearPids(), S.MusicOutput, read: false, timeoutMs: 10000);
    }

    async Task ClearPendingAsync()
    {
        var result = await Audio.RouteAsync(PearPids(), null, read: false, timeoutMs: 10000);
        if (result is not (null or Audio.RouteTimedOut) && S.MusicOutput == null) _outputPendingClear = false;
        else _outputAppliedPid = 0; // try again on the next connection
    }

    void OutputsChanged()
    {
        if (_quitting) return;
        _ = OutputsChangedAsync();
    }

    async Task OutputsChangedAsync()
    {
        _outputs = await Task.Run(Audio.OutputDevices);
        if (_quitting) return;
        var chosen = S.MusicOutput;
        if (chosen != null)
        {
            var missing = _outputs.All(d => d.Id != chosen);
            if (missing && !_outputWasMissing)
            {
                _outputWasMissing = true;
                Audio.MusicDevice = null;
                var name = S.MusicOutputName ?? "선택한 장치";
                if (S.MusicOutputFallback)
                    Notify($"{name} 연결이 끊겨 {_outputs.FirstOrDefault(d => d.IsDefault)?.Name ?? "기본 장치"}로 바꿨어요");
                else
                {
                    if (Media.Current.IsPear && Media.Current.Playing) await Media.PauseAsync();
                    Notify($"{name} 연결이 끊겨 음악을 멈췄어요");
                }
                Log.Write("output: chosen device disconnected");
                RestartMix();
            }
            else if (!missing && _outputWasMissing)
            {
                _outputWasMissing = false;
                Audio.MusicDevice = chosen;
                if (PearProcess.IsRunning()) _ = Audio.RouteAsync(PearPids(), chosen, read: false, timeoutMs: 10000);
                Log.Write("output: chosen device is back");
                RestartMix();
            }
        }
        PushOutputs();
    }

    // The loopback reader follows the music's device; start it again on the new one.
    void RestartMix()
    {
        if (_monitor == null) return;
        _monitor.Dispose();
        _monitor = null;
        WatchMix();
    }

    void Notify(string text)
    {
        if (Screens.Available) Toast?.Pop(Screens.Roles().Work, S.ToastPosition, text);
    }
}
