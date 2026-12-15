namespace Flow.Services;

internal interface IVolumeTransport
{
    Task<(int? Level, bool Muted)?> GetVolumeAsync();
    Task<bool> SetVolumeAsync(int volume);
    Task<bool> ToggleMuteAsync();
}

/// <summary>
/// Runs on the UI thread. Writes share a single queue with room for the newest intent. Readbacks
/// can take their time without holding up the next key or slider movement.
/// </summary>
internal sealed class VolumeController(IVolumeTransport pear, int? saved, bool crossfade)
{
    enum Kind { Level, Mute, Preview, Fade, Restore, Fallback }

    sealed class Operation(long id, int generation, Kind kind, int? level, bool muted, bool playing)
    {
        public readonly long Id = id;
        public readonly int Generation = generation;
        public Kind Kind = kind;
        public readonly int? Level = level;
        public readonly bool Muted = muted;
        public readonly bool Playing = playing;
        public readonly DateTime Started = DateTime.UtcNow;
        public bool Retry, LevelSent;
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
    public int Divergences { get; private set; }
    public bool Crossfade { get; set; } = crossfade;
    public event Action<bool>? Changed;
    public event Action<int>? Confirmed;
    public event Action? Diverged;

    Operation? _pending;
    long _id, _read;
    bool _writing, _sentMute, _everReported, _playing;
    DateTime _startupUntil, _trackChanged;
    int? _fadeFrom;
    bool _fadeCancelled;
    public bool Fading => _fadeFrom != null;
    public bool AwaitingPause { get; private set; }

    public void Player(bool isPear, bool playing, bool trackChanged)
    {
        _playing = playing;
        if (trackChanged) _trackChanged = DateTime.UtcNow;
        if (isPear == IsPear) return;
        IsPear = isPear;
        Reset();
    }

    // Responses from the previous player or Pear process must never confirm a new request.
    public void Reset(bool starting = false)
    {
        Generation++;
        _read++;
        Finish("reset");
        Observed = null;
        ObservedAt = default;
        _sentMute = false;
        _fadeFrom = null;
        AwaitingPause = _fadeCancelled = false;
        if (starting) _startupUntil = DateTime.UtcNow.AddSeconds(6);
        Display(null, false);
    }

    void Display(int? level, bool muted, bool show = false)
    {
        if (Level == level && Muted == muted && !show) return;
        Level = level;
        Muted = muted;
        Changed?.Invoke(show);
    }

    async Task<(int? Level, bool Muted)?> ReadAsync()
    {
        try { return await pear.GetVolumeAsync(); }
        catch (Exception ex) { Log.Write($"volume read failed: {ex.GetType().Name}"); return null; }
    }

    void Observe((int? Level, bool Muted) report)
    {
        Observed = report;
        ObservedAt = DateTime.UtcNow;
        _everReported = true;
        _sentMute = report.Muted;
        Display(report.Level, report.Muted);
    }

    public async Task RefreshAsync(int retries = 0)
    {
        if (!IsPear || _pending != null || _fadeFrom != null) return;
        var read = ++_read;
        var generation = Generation;
        for (var i = 0; ; i++)
        {
            var r = await ReadAsync();
            if (read != _read || generation != Generation) return;
            if (r is { } report && (report.Level != null || report.Muted))
            {
                _everReported = true;
                // Pear also uses 0/false before its first volume event. Never restore over it.
                if (report.Level != 0 || report.Muted || Observed != null || DateTime.UtcNow >= _startupUntil)
                {
                    Observe(report);
                    return;
                }
            }
            if (i >= retries)
            {
                if (retries > 0 && r is { Level: null, Muted: false } && !_everReported && Level == null
                    && !Muted && LastConfirmed is int fallback and >= 0 and <= 100)
                    await RequestAsync(Kind.Fallback, fallback, false);
                return;
            }
            await Task.Delay(5000);
            if (generation != Generation || _pending != null || _fadeFrom != null || Level != null) return;
            read = ++_read;
        }
    }

    public async Task NudgeAsync(int step)
    {
        if (!IsPear) return;
        var generation = Generation;
        var id = _id;
        if (Level == null) await RefreshAsync();
        if (generation == Generation && id == _id && Level is int level)
            await SetAsync(Math.Clamp(level + step, 0, 100), true, show: true);
    }

    public Task SetAsync(int value, bool final, bool show = false)
    {
        if (!IsPear) return Task.CompletedTask;
        CancelRestore();
        // A click or a stationary release often ends on the very same live value.
        if (final && !show && _pending is { Kind: Kind.Preview, Muted: false } drag && drag.Level == value)
        {
            drag.Kind = Kind.Level;
            return Task.CompletedTask;
        }
        return RequestAsync(final ? Kind.Level : Kind.Preview, Math.Clamp(value, 0, 100), !final && Muted, show || !final);
    }

    public Task ToggleAsync()
    {
        if (!IsPear) return Task.CompletedTask;
        // A mute arriving behind a queued slider change carries that level forward.
        var level = _pending?.Kind is Kind.Level or Kind.Preview or Kind.Mute ? _pending.Level : null;
        CancelRestore();
        return RequestAsync(Kind.Mute, level, !Muted);
    }

    void CancelRestore()
    {
        if (_fadeFrom == null) return;
        _fadeFrom = null;
        _fadeCancelled = true;
        AwaitingPause = false;
    }

    // The temporary output level is never the user's level or the starting point for a key press.
    public void Fade(double fraction)
    {
        if (!IsPear || _fadeCancelled || AwaitingPause || Muted || Level is not int level || level == 0) return;
        _fadeFrom ??= level;
        var target = (int)Math.Round(_fadeFrom.Value * Math.Clamp(fraction, 0, 1));
        _ = RequestAsync(Kind.Fade, target, Muted);
    }

    public void WaitForPause() => AwaitingPause = _fadeFrom != null;

    public void EndFade(bool paused = false)
    {
        if (AwaitingPause && !paused) return;
        AwaitingPause = _fadeCancelled = false;
        if (_fadeFrom is not int level) return;
        _fadeFrom = null;
        _ = RequestAsync(Kind.Restore, level, Muted);
    }

    Task RequestAsync(Kind kind, int? level, bool muted, bool show = false)
    {
        _read++;
        // A following mute inherits the level for confirmation, even if its POST is still in flight.
        var sent = kind == Kind.Mute && level != null && _pending?.LevelSent == true;
        Finish("superseded");
        _pending = new Operation(++_id, Generation, kind, level, muted, _playing) { LevelSent = sent };
        if (kind != Kind.Fade) Display(level ?? Level, muted, show);
        return WriteAsync();
    }

    async Task<bool> ApplyMuteAsync(Operation op)
    {
        // Pear only has a toggle. Even if superseded mid-flight, remember a completed
        // toggle so the next request can decide whether another one is needed.
        if (op.Retry || op.Muted == _sentMute) return true;
        var ok = await pear.ToggleMuteAsync();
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
                bool ok = true;
                try
                {
                    // Unmute before setting a new level. If the user muted last, apply that last.
                    if (!op.Muted) ok = await ApplyMuteAsync(op);
                    if (op == _pending && !op.LevelSent && op.Level is int target)
                    {
                        op.LevelSent = true;
                        ok &= await pear.SetVolumeAsync(target);
                    }
                    if (op == _pending && op.Muted) ok &= await ApplyMuteAsync(op);
                }
                catch (Exception ex) { Log.Write($"volume write failed: {ex.GetType().Name}"); ok = false; }
                if (op != _pending) continue;
                if (op.Kind == Kind.Fade) Finish("fade");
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

    static string Format(int? level, bool muted) => (level?.ToString() ?? "?") + (muted ? " muted" : "");

    async Task<(int? Level, bool Muted)?> SampleAsync(Operation op, int delay)
    {
        var retry = op.Retry;
        await Task.Delay(delay);
        if (op != _pending || retry != op.Retry) return null;
        var r = await ReadAsync();
        if (op != _pending || retry != op.Retry) return null;
        var text = r is { } value ? Format(value.Level, value.Muted) : "unavailable";
        if (delay == 300) op.Early = op.Retry ? $"{op.Early}/{text}" : text;
        else op.Settled = op.Retry ? $"{op.Settled}/{text}" : text;
        if (r?.Level != null || r?.Muted == true) _everReported = true;
        return r;
    }

    async Task CheckAsync(Operation op, bool ok)
    {
        _ = SampleAsync(op, 300);
        var r = await SampleAsync(op, 1500);
        if (op != _pending) return;
        if (r is not { } report || (report.Level == null && !report.Muted))
        {
            if (ok && !_everReported && r != null) Save(op);
            else if (!ok) Display(Observed?.Level, Observed?.Muted ?? false);
            Finish(ok ? "unconfirmed" : "failed");
            return;
        }

        var mismatch = op.Level is int target && report.Level is int actual && Math.Abs(target - actual) > 2;
        if (mismatch && !op.Retry && op.Kind != Kind.Fallback)
        {
            op.Retry = true;
            op.LevelSent = false;
            await WriteAsync();
            return;
        }
        // Only the current operation's settled sample can replace the optimistic display.
        Observe(report);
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
        // A drag is logged at release, a temporary fade at restore.
        if (op.Kind != Kind.Fade && (op.Kind != Kind.Preview || result != "superseded"))
            _ = LogAsync(op, result, Crossfade);
    }

    async Task LogAsync(Operation op, string result, bool enabled)
    {
        // Include the next track as well as the previous one when a fade straddles the change.
        var until = op.Started.AddSeconds(5);
        var remaining = until - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        var nearby = Math.Abs((_trackChanged - op.Started).TotalSeconds) <= 5;
        Log.Write($"volume #{op.Id} {op.Kind} requested={Format(op.Level, op.Muted)} observed@300ms={op.Early} observed@1.5s={op.Settled} crossfade={(enabled ? "on" : "off")} playing={op.Playing} track±5s={nearby} {result}");
    }
}
