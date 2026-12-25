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
    int _outputGeneration;
    int _outputScan;
    bool _outputConfirmed; // Windows has (or was just given) the saved device for the running Pear
    readonly SemaphoreSlim _routeLock = new(1, 1);

    bool _outputPendingClear
    {
        get => S.MusicOutputPendingClear;
        set { if (S.MusicOutputPendingClear != value) { S.MusicOutputPendingClear = value; FlowSettings.Save(); } }
    }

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
        using var p = PearProcess.FindRunning(installedOnly: true); // the same Pear PearPids() routes
        return p?.Id ?? 0;
    }

    // Pear's processes to route: those of Pear's own exe (the name list alone also takes in children of a
    // reused parent id), else those whose exe is named like Pear, plus the processes that own Pear's audio
    // streams (checked by the same rules the volume uses). Those are what Windows actually routes.
    List<int> PearPids()
    {
        List<int> exact = [], named = [], audio = [];
        try
        {
            var exe = PearProcess.ExecutablePath;
            var all = Audio.PearProcessIds();
            foreach (var pid in all)
            {
                var image = Audio.Image(pid);
                if (string.IsNullOrEmpty(image)) continue;
                if (string.Equals(image, exe, StringComparison.OrdinalIgnoreCase)) exact.Add(pid);
                else if (Audio.PearNames.Contains(Path.GetFileNameWithoutExtension(image), StringComparer.OrdinalIgnoreCase))
                {
                    named.Add(pid);
                    if (!_pearPathLogged) { _pearPathLogged = true; Log.Write($"output: Pear runs from another folder ({Path.GetFileName(Path.GetDirectoryName(image))}, expected {Path.GetFileName(Path.GetDirectoryName(exe))})"); }
                }
            }
        }
        catch (Exception ex) { Log.Write($"output: Pear processes unreadable: {ex.Message}"); }
        try
        {
            var sessions = Audio.PearSessions();
            audio = sessions.Select(s => s.Pid).Where(p => p > 0).Distinct().ToList();
            foreach (var s in sessions) s.Dispose();
        }
        catch (Exception) { }
        var pids = (exact.Count > 0 ? exact : named).Union(audio).Take(24).ToList();
        Log.Write($"output: Pear processes exe={exact.Count} named={named.Count} audio={audio.Count} -> {pids.Count}");
        return pids;
    }

    bool _pearPathLogged;

    /// <summary>Reads the device list; false when a newer scan started meanwhile (that one decides).</summary>
    async Task<bool> RescanOutputsAsync()
    {
        var scan = ++_outputScan;
        var list = await Task.Run(Audio.OutputDevices);
        if (scan != _outputScan) return false;
        _outputs = list;
        return true;
    }

    /// <summary>All helper runs go one at a time; a background write is skipped once the user chose again.</summary>
    async Task<string?> RouteAsync(List<int> pids, string? id, bool read, int timeoutMs, int? generation = null)
    {
        await _routeLock.WaitAsync();
        try
        {
            if (_quitting || (generation != null && generation != _outputGeneration)) return null;
            var result = await Audio.RouteAsync(pids, id, read, timeoutMs);
            // A write that timed out may still have happened: read it back before calling it failed.
            if (!read && result == Audio.RouteTimedOut && !_quitting)
            {
                var now = await Audio.RouteAsync(pids.Take(1).ToList(), null, read: true, timeoutMs: 5000);
                if (now != null && now != Audio.RouteTimedOut && (now.Length == 0 ? null : now) == id) return "ok (late)";
            }
            return result;
        }
        finally { _routeLock.Release(); }
    }

    static bool RouteOk(string? result) => result is not (null or Audio.RouteTimedOut);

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
        if (_stage is { IsShown: true, IsReady: true }) _stage.Post(state);
        _remote?.Broadcast(state);
    }

    /// <summary>A screen with the picker became visible: refresh the list. When the picker itself opens
    /// (<paramref name="readWindows"/>), also pick up a device chosen in Windows' own settings.</summary>
    async Task RefreshOutputsAsync(bool readWindows)
    {
        if (!await RescanOutputsAsync()) return;
        if (readWindows && !_outputBusy && !_outputRestart) _outputNote = null; // an old "try again" note
        PushOutputs();
        if (!readWindows || _outputBusy || _outputPendingClear || !PearProcess.IsRunning()) return;
        var generation = _outputGeneration;
        var current = await RouteAsync(PearPids().Take(1).ToList(), null, read: true, timeoutMs: 5000, generation);
        if (!RouteOk(current) || _outputBusy || generation != _outputGeneration) return;
        var windows = current!.Length == 0 ? null : current;
        if (windows == S.MusicOutput || (windows != null && _outputs.All(d => d.Id != windows))) { if (windows == S.MusicOutput) _outputConfirmed = true; return; }
        // Windows says "default" but the saved device was never confirmed for this Pear: it was not applied
        // (helper failed earlier), so apply it now instead of forgetting the user's choice.
        if (windows == null && S.MusicOutput != null && !_outputConfirmed)
        {
            if (_outputs.Any(d => d.Id == S.MusicOutput)) { _outputAppliedPid = 0; OutputPearReady(); }
            return;
        }
        S.MusicOutput = windows;
        S.MusicOutputName = windows == null ? null : _outputs.FirstOrDefault(d => d.Id == windows)?.Name;
        Audio.MusicDevice = windows;
        _outputConfirmed = true;
        _outputWasMissing = false;
        FlowSettings.Save();
        Log.Write($"output: picked up from Windows settings ({(windows == null ? "default" : S.MusicOutputName)})");
        PushOutputs();
    }

    async Task SetOutputAsync(string? id)
    {
        if (_outputBusy) return;
        if (id != null && _outputs.All(d => d.Id != id)) await RescanOutputsAsync();
        if (_outputBusy) return;
        var device = id == null ? null : _outputs.FirstOrDefault(d => d.Id == id);
        if (id != null && device == null) { PushOutputs(); return; }
        _outputGeneration++;
        var previous = (S.MusicOutput, S.MusicOutputName, _outputWasMissing, Audio.MusicDevice, _outputConfirmed);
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
            _outputConfirmed = false;
            _outputPendingClear = id == null;
            PushOutputs();
            return;
        }
        _outputBusy = true;
        PushOutputs();
        try
        {
            var pids = PearPids();
            if (pids.Count == 0)
            {
                (S.MusicOutput, S.MusicOutputName, _outputWasMissing, Audio.MusicDevice, _outputConfirmed) = previous;
                FlowSettings.Save();
                _outputNote = "음악 앱을 찾지 못했어요. 음악을 튼 상태에서 다시 골라 주세요.";
                Log.Write("output: no Pear process to route");
                return;
            }
            var result = await RouteAsync(pids, id, read: false, timeoutMs: 10000);
            if (_quitting) return;
            if (!RouteOk(result))
            {
                (S.MusicOutput, S.MusicOutputName, _outputWasMissing, Audio.MusicDevice, _outputConfirmed) = previous;
                FlowSettings.Save();
                _outputNote = result == Audio.RouteTimedOut
                    ? "PC가 바빠서 바꾸지 못했어요. 잠시 후 다시 골라 주세요."
                    : "이 PC에서는 Flow가 바꾸지 못했어요. Windows 소리 설정 › 볼륨 믹서에서 바꿀 수 있어요.";
                Log.Write($"output: change refused ({(result == Audio.RouteTimedOut ? "timed out" : "helper failed")})");
                return;
            }
            _outputPendingClear = false;
            _outputConfirmed = true;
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
        var pid = PearPid();
        if (pid != 0 && pid != _outputAppliedPid && _outputRestart)
        {
            // A new Pear process plays on the chosen device: the "restart to apply" note is done.
            _outputRestart = false;
            _outputNote = null;
            PushOutputs();
        }
        if (_outputBusy || (S.MusicOutput == null && !_outputPendingClear)) return;
        if (pid == 0 || pid == _outputAppliedPid) return;
        _outputAppliedPid = pid;
        _outputConfirmed = false;
        if (S.MusicOutput == null) { _ = ApplyOnStartAsync(pid, null); return; }
        if (_outputs.All(d => d.Id != S.MusicOutput)) return;
        _ = ApplyOnStartAsync(pid, S.MusicOutput);
    }

    /// <summary>The saved choice for a newly started Pear. A failure is retried at the next connection
    /// or when the picker opens; the choice itself is never dropped.</summary>
    async Task ApplyOnStartAsync(int pid, string? id)
    {
        var generation = _outputGeneration;
        var result = await RouteAsync(PearPids(), id, read: false, timeoutMs: 10000, generation);
        if (_quitting || generation != _outputGeneration || S.MusicOutput != id) return;
        if (RouteOk(result))
        {
            _outputConfirmed = true;
            if (id == null) _outputPendingClear = false;
            Log.Write($"output: applied to the new Pear ({(id == null ? "Windows default" : S.MusicOutputName)})");
        }
        else if (_outputAppliedPid == pid)
        {
            _outputAppliedPid = 0; // try again
            Log.Write("output: could not apply to the new Pear, will retry");
        }
    }

    void OutputsChanged()
    {
        if (_quitting) return;
        _ = OutputsChangedAsync();
    }

    async Task OutputsChangedAsync()
    {
        if (!await RescanOutputsAsync() || _quitting) return;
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
                if (PearProcess.IsRunning()) _ = RouteAsync(PearPids(), chosen, read: false, timeoutMs: 10000, _outputGeneration);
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
