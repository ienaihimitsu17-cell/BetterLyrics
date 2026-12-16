namespace Flow.Services;

// A later mixer scan may start before the caller resumes after a read.
internal readonly record struct VolumeRead((int? Level, bool Muted)? Value, bool MissingSession = false);

internal interface IVolumeTransport
{
    Task<VolumeRead> ReadVolumeAsync(bool refresh = false);
    Task<bool> SetVolumeAsync(int volume);
    Task<bool> SetMutedAsync(bool muted);
    string Diagnostics => "";
    (int? Level, bool Muted)? SessionLevel => null;
    bool MissingSession => false;
    void Probe(long id, string phase) { }
    void Writing(long id) { }
    void Reset() { }
    void Playback(bool playing, bool changed) { }
}

// A failed mixer write can still have changed some streams. Its readback is
// authoritative even when it equals the requested value on just one stream.
internal sealed class MixerWriteException((int? Level, bool Muted)? actual, Exception cause)
    : InvalidOperationException("Mixer write failed", cause)
{
    public (int? Level, bool Muted)? Actual => actual;
}

// Only restore if Pear is still at our exact temporary output.
internal sealed record FadeRecovery(int From, int Output);

/// <summary>
/// Runs on the UI thread. Writes share a single queue with room for the newest intent. Readbacks
/// can take their time without holding up the next key or slider movement.
/// </summary>
internal sealed class VolumeController(IVolumeTransport pear, int? saved, bool crossfade, FadeRecovery? recovery = null)
{
    enum Kind { Level, Mute, Preview, Fade, Restore }

    sealed class Operation(long id, int generation, Kind kind, int? level, bool muted, string source)
    {
        public readonly long Id = id;
        public readonly int Generation = generation;
        public Kind Kind = kind;
        public readonly int? Level = level;
        public readonly bool Muted = muted;
        public readonly string Source = source;
        public readonly long Started = Environment.TickCount64;
        public int? Before, EarlyLevel;
        public int RetryLoop;
        public bool Retry, LevelSent, SawChange, RequirePause, Waiting;
        public string Early = "-", Settled = "-";
    }

    public bool IsPear { get; private set; }
    public int? Level { get; private set; }
    public bool Muted { get; private set; }
    public int? LastConfirmed { get; private set; } = saved;
    public (int? Level, bool Muted)? Observed { get; private set; }
    public DateTime ObservedAt { get; private set; }
    public int Generation { get; private set; }
    public DateTime? PendingUntil { get; private set; }
    public bool WaitingForSession => _pending?.Waiting == true;
    internal TimeProvider SessionClock { get; init; } = TimeProvider.System;
    public bool Pending => _pending != null && _pending.Kind != Kind.Fade;
    // A successful POST without a usable readback is still only a request.
    public int? Output => Fading ? _fadeOutput : _unconfirmed && !Pending ? null : Level;
    bool _unconfirmed;
    int? _fadeOutput;
    bool _shownPending, _shownFade;
    int? _shownOutput;
    public int Divergences { get; private set; }
    public bool Crossfade { get; set; } = crossfade;
    public Func<long, string>? MixAt { get; init; }
    public event Action<bool>? Changed;
    public event Action<int>? Confirmed;
    public event Action? Diverged;

    Operation? _pending;
    long _id, _read, _poll = -1;
    bool _writing, _sentMute, _everReported, _playing;
    DateTime _startupUntil, _trackChanged;
    DateTime _firstZero;
    bool _fadeCancelled, _fadeReading;
    int _pauseTicks, _pausedSamples;
    public event Action<FadeRecovery?>? RecoveryChanged;
    public FadeRecovery? Recovery { get; private set; } = recovery is { From: > 0 and <= 100, Output: >= 0 } && recovery.Output < recovery.From ? recovery : null;
    public bool Fading { get; private set; }
    public Func<bool>? SameProcess { get; init; }
    public Func<bool>? StillPaused { get; init; }
    public bool AwaitingPause { get; private set; }

    public void Player(bool isPear, bool playing, bool trackChanged)
    {
        if (playing || trackChanged) _pausedSamples = 0;
        _playing = playing;
        if (trackChanged)
        {
            _trackChanged = DateTime.UtcNow;
            Log.Write($"volume: track changed pear={isPear} playing={playing} lastOp=#{_id}");
        }
        pear.Playback(isPear && playing, trackChanged);
        if (isPear == IsPear) return;
        IsPear = isPear;
        Reset();
    }

    // Responses from the previous player or Pear process must never confirm a new request.
    public void Reset(bool starting = false)
    {
        // A reconnect to the same player can precede its very first audio stream.
        var waiting = IsPear && WaitingForSession ? _pending : null;
        Generation++;
        pear.Reset();
        _read++;
        Finish("reset");
        Observed = null;
        ObservedAt = default;
        _unconfirmed = false;
        _fadeOutput = null;
        // Retain the temporary output across player switches and Pear restarts. A
        // matching, paused Pear can recover it later without raising a playing track.
        Fading = AwaitingPause = _fadeCancelled = false;
        _pauseTicks = _pausedSamples = 0;
        _firstZero = default;
        if (starting) _startupUntil = DateTime.UtcNow.AddSeconds(6);
        var mixer = IsPear ? pear.SessionLevel : null;
        _sentMute = mixer?.Muted ?? false;
        if (waiting != null)
            _ = RequestAsync(waiting.Kind, waiting.Level, waiting.Muted, source: waiting.Source);
        else Display(mixer?.Level, _sentMute);
    }

    void Display(int? level, bool muted, bool show = false)
    {
        // Confirmation and temporary output can change without changing the user's level.
        if (Level == level && Muted == muted && !show && _shownPending == Pending &&
            _shownFade == Fading && _shownOutput == Output) return;
        Level = level;
        Muted = muted;
        _shownPending = Pending;
        _shownFade = Fading;
        _shownOutput = Output;
        Changed?.Invoke(show);
    }

    async Task<VolumeRead> ReadAsync(bool refresh = false)
    {
        try { return await pear.ReadVolumeAsync(refresh); }
        catch (Exception ex) { Log.Write($"volume read failed: {ex.GetType().Name}"); return default; }
    }

    bool Valid((int? Level, bool Muted)? reading)
    {
        if (reading is not { } r || (r.Level == null && !r.Muted)) { _firstZero = default; return false; }
        _everReported = true;
        // The placeholder can outlive the process startup delay. A second stable
        // sample distinguishes it from a single zero at the end of that delay.
        if (r.Level == 0 && !r.Muted && pear.SessionLevel == null && _startupUntil != default)
        {
            var now = DateTime.UtcNow;
            if (now < _startupUntil) return false;
            if (_firstZero == default) _firstZero = now;
            if ((now - _firstZero).TotalSeconds < 1) return false;
        }
        _startupUntil = default;
        return true;
    }

    void Observe((int? Level, bool Muted) report)
    {
        // A reconnect can reach two paused ticks before the first usable sample.
        if (Observed == null && Recovery != null && _pausedSamples == 2) _pausedSamples = 0;
        _unconfirmed = false;
        Observed = report;
        ObservedAt = DateTime.UtcNow;
        _sentMute = report.Muted;
        if (Recovery != null && report.Level is int actual && actual != Recovery.Output)
        {
            Recovery = null;
            RecoveryChanged?.Invoke(null);
        }
        Display(report.Muted && Recovery != null ? Recovery.From : report.Level, report.Muted);
    }

    public async Task RefreshAsync(int retries = 0)
    {
        if (IsPear && _pending is { Waiting: true } waiting)
        {
            // Playback can start just before the stream appears. Supersede even
            // a two-second sleep and restart the fast probes from this notification.
            _ = WaitForSessionAsync(waiting);
            await WriteAsync();
            return;
        }
        if (!IsPear || _pending != null || Fading || _fadeReading || _stepRead == _read) return;
        var generation = Generation;
        for (var i = 0; ; i++)
        {
            // Dropping an overlapping poll must not invalidate the only real sample.
            if (_poll == _read) return;
            var read = _poll = ++_read;
            var r = (await ReadAsync(refresh: Recovery == null && !AwaitingPause)).Value;
            if (_poll == read) _poll = -1;
            if (read != _read || generation != Generation) return;
            if (r is { } report && Valid(report))
            {
                var first = Observed == null;
                Observe(report);
                if (first) Log.Write($"volume startup displayed={Format(Output, Muted)} LastVolume={LastConfirmed} {Context()}");
                return;
            }
            // An empty report is not permission to write an old saved level.
            if (i >= retries) return;
            await Task.Delay(5000);
            if (generation != Generation || _pending != null || Fading || _fadeReading || _stepRead == _read || Level != null) return;
        }
    }

    long _stepRead = -1;
    int _steps;

    public async Task<bool> NudgeAsync(int step, string source = "keys")
    {
        if (!IsPear) return false;
        // One fresh sample for a burst of relative commands. An absolute command
        // invalidates the whole burst by advancing _read, just like a player switch.
        if (_stepRead == _read)
        {
            _steps += step;
            return false;
        }
        var generation = Generation;
        var id = _id;
        var level = Level;
        if (Recovery != null) level = Math.Min(Recovery.Output, level ?? Recovery.Output);
        if (step < 0 && _pending?.EarlyLevel is int early) level = Math.Min(early, level ?? early);
        var pending = _pending != null;
        var stale = Fading || level == null || DateTime.UtcNow - ObservedAt > TimeSpan.FromSeconds(3);
        if (!WaitingForSession && (step < 0 || (!pending && stale)))
        {
            var read = _stepRead = ++_read;
            _steps = step;
            var (r, missing) = await ReadAsync();
            if (_stepRead != read) return false;
            _stepRead = -1;
            step = _steps;
            if (step == 0 || generation != Generation || id != _id || read != _read) return false;
            // With no stream, step the displayed mixer level without confirming it.
            if (r != null || !missing)
            {
                if (!Valid(r) || r is not { Level: int current } report) return false;
                if (Fading || pending) level = Math.Min(current, level ?? current);
                else { Observe(report); level = current; }
                if (report.Muted && step < 0) return false;
            }
        }
        if (level is not int value || (Muted && step < 0)) return false;
        await SetAsync(Math.Clamp(value + step, 0, 100), true, show: true, source: source);
        return true;
    }

    public Task SetAsync(int value, bool final, bool show = false, string source = "bar")
    {
        if (!IsPear) return Task.CompletedTask;
        CancelRestore();
        Recovery = null;
        // A click or a stationary release often ends on the very same live value.
        if (final && !show && _pending is { Kind: Kind.Preview, Muted: false } drag && drag.Level == value)
        {
            drag.Kind = Kind.Level;
            Trace(drag, "released");
            return Task.CompletedTask;
        }
        return RequestAsync(final ? Kind.Level : Kind.Preview, Math.Clamp(value, 0, 100), !final && Muted, show || !final, source: source);
    }

    public Task ToggleAsync(string source = "mute")
    {
        if (!IsPear) return Task.CompletedTask;
        // Muting a fade must silence it immediately. Keep its original level for
        // explicit unmute; writing a higher level now could itself unmute Pear.
        var level = _pending?.Kind is Kind.Level or Kind.Preview or Kind.Mute ? _pending.Level : null;
        CancelRestore();
        if (Muted && Recovery != null) level = Recovery.From;
        return RequestAsync(Kind.Mute, level, !Muted, source: source);
    }

    void CancelRestore()
    {
        if (Fading || _fadeReading || AwaitingPause) _fadeCancelled = true;
        Fading = AwaitingPause = false;
        _pauseTicks = _pausedSamples = 0;
    }

    // Only eight ticks per sleep. Sample even when all windows are hidden, and
    // never send an upward step if the user or another fader lowered the output.
    public async Task FadeAsync(double fraction)
    {
        if (!IsPear || _fadeCancelled || AwaitingPause || _pending != null || _fadeReading || _stepRead == _read) return;
        var read = ++_read;
        _fadeReading = true;
        var r = (await ReadAsync()).Value;
        _fadeReading = false;
        if (read != _read || !Valid(r) || r is not { } report) return;
        if (Fading && Recovery != null && (report.Muted || report.Level < Recovery.Output))
        {
            CancelRestore();
            Observe(report);
            return;
        }
        if (!Fading) Observe(report);
        if (report.Muted || report.Level is not int current || current == 0 || (!Fading && Recovery != null)) return;
        var from = Recovery?.From ?? current;
        var limit = Math.Min(current, Recovery?.Output ?? current);
        var target = Math.Min(limit, (int)Math.Round(from * Math.Clamp(fraction, 0, 1)));
        if (target >= limit) return;
        Fading = true;
        Recovery = new(from, target);
        RecoveryChanged?.Invoke(Recovery);
        await RequestAsync(Kind.Fade, target, false);
    }

    public void WaitForPause()
    {
        if (_fadeReading) _read++;
        AwaitingPause = true;
        _pauseTicks = _pausedSamples = 0;
    }

    // Called once per second, never from media change notifications (which arrive in bursts).
    public bool PauseTick(bool paused)
    {
        if (paused && _pausedSamples == 2) return false;
        _pausedSamples = paused ? _pausedSamples + 1 : 0;
        if (_pausedSamples == 2)
        {
            AwaitingPause = Fading = false;
            // The serialized writer can queue this behind the final fade POST.
            if (IsPear && Recovery != null && !Muted && (_pending == null || _pending.Kind == Kind.Fade))
                _ = RequestAsync(Kind.Restore, Recovery.From, false, requirePause: true);
            return false;
        }
        if (!AwaitingPause) return false;
        if (++_pauseTicks >= 8)
        {
            Log.Write("sleep timer: pause unconfirmed; leaving output unchanged");
            CancelRestore();
            if (Recovery != null) Display(Recovery.Output, Muted);
            return false;
        }
        return !paused && _pauseTicks % 2 == 0;
    }

    public void EndFade(bool cancelWait = false)
    {
        if (_fadeReading) _read++;
        if (AwaitingPause)
        {
            if (!cancelWait) return;
            CancelRestore();
            if (Recovery != null) Display(Recovery.Output, Muted);
        }
        _fadeCancelled = false;
        if (!Fading || Recovery == null) return;
        Fading = false;
        _ = RequestAsync(Kind.Restore, Recovery.From, false);
    }

    Task RequestAsync(Kind kind, int? level, bool muted, bool show = false, bool requirePause = false, string source = "sleep")
    {
        _read++;
        // A following mute inherits the level for confirmation, even if its POST is still in flight.
        var sent = kind == Kind.Mute && level != null && _pending is { LevelSent: true, Waiting: false } prior
            && prior.Level == level;
        var before = _pending == null ? Observed?.Level : null;
        Finish("superseded");
        _pending = new Operation(++_id, Generation, kind, level, muted, source) {
            LevelSent = sent, RequirePause = requirePause, Before = before
        };
        Trace(_pending, "issued");
        pear.Probe(_id, "before");
        if (MixAt != null) _ = AfterAsync(_pending);
        if (kind == Kind.Restore) Display(Level, Muted);
        else if (kind != Kind.Fade) Display(level ?? Level, muted, show);
        return WriteAsync();
    }

    async Task<bool> ApplyMuteAsync(Operation op)
    {
        // Pear only has a toggle. Even if superseded mid-flight, remember a completed
        // toggle so the next request can decide whether another one is needed.
        if (op.Retry || op.Muted == _sentMute) return true;
        var ok = await pear.SetMutedAsync(op.Muted);
        if (ok && op.Generation == Generation) _sentMute = op.Muted;
        return ok;
    }

    async Task WriteAsync()
    {
        if (_writing) return;
        _writing = true;
        try
        {
            while (_pending is { } op)
            {
                if (SameProcess?.Invoke() == false)
                {
                    Log.Write($"volume #{op.Id} dropped: Pear exited");
                    Player(false, false, false);
                    break;
                }
                pear.Writing(op.Id);
                bool ok = true;
                try
                {
                    if (op.Kind == Kind.Restore || (op.Kind == Kind.Mute && !op.Muted && Recovery != null))
                    {
                        // A reset, seek or mute may be followed by an outside volume change.
                        var r = (await ReadAsync()).Value;
                        if (op != _pending) continue;
                        if (!Valid(r) || r is not { } actual || Recovery == null || actual.Level != Recovery.Output ||
                            actual.Muted != (op.Kind == Kind.Mute) ||
                            (op.RequirePause && (_pausedSamples < 2 || StillPaused?.Invoke() == false)))
                        {
                            if (r is { } seen && _startupUntil == default) Observe(seen);
                            else Display(Recovery?.Output, _sentMute);
                            Finish("restore skipped");
                            continue;
                        }
                        _sentMute = actual.Muted;
                    }
                    if (!op.LevelSent && op.Level is int target)
                    {
                        ok = await pear.SetVolumeAsync(target);
                        op.LevelSent = ok;
                        // A queued mute can reuse a completed write, never a pending or failed one.
                        if (ok && _pending is { Kind: Kind.Mute } next && next.Generation == op.Generation && next.Level == target)
                            next.LevelSent = true;
                    }
                    // A lower target must reach Pear before an unmute. Never toggle
                    // after a failed level write, or after a newer request took over.
                    if (op == _pending && (ok || op.Muted)) ok &= await ApplyMuteAsync(op);
                    if (op == _pending && ok && op.Kind == Kind.Restore) Display(op.Level, false);
                }
                catch (MixerWriteException ex)
                {
                    if (op != _pending) continue;
                    if (op.Kind == Kind.Fade) CancelRestore();
                    if (ex.Actual is { } actual) Observe(actual);
                    else Display(null, _sentMute);
                    Finish("mixer write failed");
                    break;
                }
                catch (Exception ex) { Log.Write($"volume write failed: {ex.GetType().Name}"); ok = false; }
                if (op != _pending) continue;
                if (!ok && pear.MissingSession && op.Kind is Kind.Preview or Kind.Level or Kind.Mute)
                {
                    // Keep the latest user intent in this same queue. No confirmation,
                    // timeout or saved setting until there is a mixer to write to.
                    op.LevelSent = false;
                    if (!op.Waiting)
                    {
                        op.Waiting = true;
                        Trace(op, "waiting for session");
                        _ = WaitForSessionAsync(op);
                    }
                    break;
                }
                if (op.Waiting) Trace(op, ok ? "session applied" : "session unavailable");
                op.Waiting = false;
                if (op.Kind == Kind.Fade)
                {
                    _fadeOutput = ok ? op.Level : null;
                    Finish("fade");
                }
                else
                {
                    PendingUntil = DateTime.UtcNow.AddMilliseconds(1500);
                    _ = CheckAsync(op, ok);
                }
                break;
            }
        }
        finally { _writing = false; }
    }

    async Task WaitForSessionAsync(Operation op)
    {
        // Pear can stay idle for hours after a drag. Play and track notifications
        // still call RefreshAsync immediately, even during the longest delay.
        var loop = ++op.RetryLoop;
        var start = SessionClock.GetTimestamp();
        while (_pending == op && op.Waiting && op.RetryLoop == loop)
        {
            var elapsed = SessionClock.GetElapsedTime(start).TotalMilliseconds;
            var interval = elapsed < 3000 ? 50 : elapsed < 30000 ? 500 : 2000;
            await Task.Delay(TimeSpan.FromMilliseconds(interval), SessionClock);
            if (_pending != op || !op.Waiting || op.RetryLoop != loop) return;
            await WriteAsync();
        }
    }

    static string Format(int? level, bool muted) => (level?.ToString() ?? "?") + (muted ? " muted" : "");

    async Task<(int? Level, bool Muted)?> SampleAsync(Operation op, int delay)
    {
        var retry = op.Retry;
        await Task.Delay(delay);
        if (op != _pending || retry != op.Retry) return null;
        var r = (await ReadAsync()).Value;
        if (op != _pending || retry != op.Retry) return null;
        var text = r is { } value ? Format(value.Level, value.Muted) : "unavailable";
        if (delay == 300)
        {
            op.EarlyLevel = r?.Level;
            op.Early = op.Retry ? $"{op.Early}/{text}" : text;
        }
        else op.Settled = op.Retry ? $"{op.Settled}/{text}" : text;
        if (r?.Level != null || r?.Muted == true) _everReported = true;
        if (r is { } seen && (seen.Level != op.Before || seen.Muted != op.Muted)) op.SawChange = true;
        return r;
    }

    async Task CheckAsync(Operation op, bool ok)
    {
        _ = SampleAsync(op, 300);
        var r = await SampleAsync(op, 1500);
        if (op != _pending) return;
        if (!Valid(r) || r is not { } report)
        {
            _unconfirmed = pear.SessionLevel == null;
            if (pear.SessionLevel is { } mixer) Display(mixer.Level, mixer.Muted);
            else if (ok && !_everReported && r != null) Save(op);
            else if (!ok) Display(Observed?.Level, Observed?.Muted ?? false);
            Finish(ok ? "unconfirmed" : "failed");
            return;
        }

        var mismatch = op.Level is int target && report.Level is int actual && Math.Abs(target - actual) > 2;
        // A third value (or a value that changed back) may be a newer outside edit.
        if (mismatch && !op.Retry && op.Kind == Kind.Level && !op.SawChange && report.Level == op.Before && !report.Muted)
        {
            Trace(op, "retry");
            op.Retry = true;
            op.LevelSent = false;
            await WriteAsync();
            return;
        }
        // Only the current operation's settled sample can replace the optimistic display.
        Observe(report);
        if (!mismatch && op.Kind is (Kind.Level or Kind.Preview) && report.Level != null)
            RecoveryChanged?.Invoke(null);
        if (mismatch)
        {
            Divergences++;
            Diverged?.Invoke();
        }
        else if (report.Level != null && report.Muted == op.Muted) Save(op);
        Finish(mismatch ? "diverged" : report.Muted != op.Muted ? "mute mismatch" : "settled");
    }

    void Save(Operation op)
    {
        if (op.Kind is not (Kind.Level or Kind.Mute) || op.Level is not int level || LastConfirmed == level) return;
        LastConfirmed = level;
        Confirmed?.Invoke(level);
    }

    void Finish(string result)
    {
        if (_pending is not { } op) return;
        _pending = null;
        PendingUntil = null;
        if (result is not ("superseded" or "reset")) Display(Level, Muted);
        Trace(op, result);
    }

    string Context() => $"crossfade={(Crossfade ? "on" : "off")} playing={_playing} trackLast5s={DateTime.UtcNow - _trackChanged <= TimeSpan.FromSeconds(5)} {pear.Diagnostics}";

    void Trace(Operation op, string phase)
    {
        var detail = phase == "issued" ? $"before={Format(Output, Muted)} -1s {MixAt?.Invoke(op.Started - 1000)}"
            : $"observed@300ms={op.Early} observed@1.5s={op.Settled} displayed={Format(Output, Muted)}";
        Log.Write($"volume #{op.Id} {phase} source={op.Source} {op.Kind} requested={Format(op.Level, op.Muted)} {detail} {Context()}");
    }

    async Task AfterAsync(Operation op)
    {
        await Task.Delay(1500);
        if (Generation != op.Generation) return;
        pear.Probe(op.Id, "after");
        Log.Write($"volume #{op.Id} +1.5s latest=#{_id} {MixAt?.Invoke(op.Started + 1500)} {Context()}");
    }
}
