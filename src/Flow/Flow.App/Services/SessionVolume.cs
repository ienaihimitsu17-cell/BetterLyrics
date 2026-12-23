using Reading = (int? Level, bool Muted);

namespace Flow.Services;

// Pear's player bar takes a slider value, but its event cache reports the player API value.
internal interface IPearVolume
{
    Task<Reading?> GetVolumeAsync();
    Task<bool> SetVolumeAsync(int volume);
    Task<bool> ToggleMuteAsync();
}

internal interface IPearSession : IDisposable
{
    string Id { get; }
    bool Active { get; }
    string? Device => null;
    /// <summary>The process that plays this stream (the one Windows routes to a device).</summary>
    int Pid => 0;
    float Gain { get; }
    bool Muted { get; }
    void SetGain(float value);
    void SetMuted(bool value);
}

// A replacement endpoint may start at full volume even if Pear remembers our pin.
// This is only a ceiling, never permission to increase gain or unmute.
internal sealed record SessionLimit(float Gain, bool Muted);

/// <summary>
/// Keep the user control downstream of both of Pear's crossfade streams. All state lives
/// on the UI thread. Each Core Audio batch opens and releases its interfaces on one MTA thread.
/// </summary>
internal sealed partial class SessionVolume(IPearVolume pear, Func<List<IPearSession>> open, Func<bool> awayFromEnd,
    Func<long>? clock = null, SessionLimit? previous = null, double guardMs = 6000, Func<Task<Reading?>>? inspect = null) : IVolumeTransport
{
    readonly SemaphoreSlim _gate = new(1, 1);
    long Now => clock?.Invoke() ?? Environment.TickCount64;
    int _generation, _intent, _levelIntent;
    double _holdUntil;
    bool _playing, _pearMuted, _fallbackLogged;
    // A saved mixer ceiling is also the durable record of a handoff. Windows keeps
    // the gain even when there is no stream to enumerate (including after a restart).
    bool _confirmed, _warned, _probeDue, _levelBlocked;
    // Set on the audio worker at the first successful change, before the next
    // stream can fail. Never switch back to the player bar after a partial write.
    volatile bool _wroteMixer;
    bool Owned => _limit != null || _confirmed || _wroteMixer;
    public event Action? WriteBlocked;
    public event Action? PinCheckDue;
    int _guard;
    public bool MissingSession { get; private set; }
    public Reading? SessionLevel => _limit is { } limit ? (Slider(limit.Gain), limit.Muted) : null;
    public string Mode => Owned ? "session" : "fallback";
    int? _pinSent;
    long _lastProbe;
    bool _firstTransfer;
    readonly Dictionary<string, float> _original = [];
    Dictionary<string, float> _previousTargets = [];
    readonly Dictionary<string, float> _limits = [];
    public event Action<SessionLimit>? LimitChanged;
    int? _candidate, _requested;
    long _sampledAt;
    HashSet<string> _known = [];
    SessionLimit? _limit = previous is { Gain: >= 0 and <= 1 } ? previous : null;

    long _writer;
    string _streams = "?", _raw = "?";
    long _rawAt;
    public void Writing(long id) => _writer = id;
    public string Diagnostics => $"path={Mode} streams={_streams} raw={_raw} rawAgeMs={(_rawAt == 0 ? -1 : Now - _rawAt)}";

    // Don't log the Core Audio instance id (it contains paths). The hash is stable within this run.
    static string Mix(List<IPearSession> sessions)
    {
        try
        {
            return "[" + string.Join(",", sessions.Select(s =>
                $"{s.Id.GetHashCode():x8}:{(s.Active ? "active" : "idle")} output={s.Device?.GetHashCode():x8} gain={s.Gain:F6} muted={s.Muted}")) + "]";
        }
        catch (Exception) { return "?"; } // diagnostics must never trigger a fallback
    }

    static string Raw(Reading? r) => r is { } v ? $"{v.Level?.ToString() ?? "?"} pearMuted={v.Muted}" : "unavailable";

    async Task<Reading?> ReadPearAsync()
    {
        var generation = _generation;
        var result = await pear.GetVolumeAsync();
        if (generation == _generation) { _raw = Raw(result); _rawAt = Now; }
        return result;
    }

    Task<Reading?>? _probe;
    long _probeAt;
    public async void Probe(long id, string phase)
    {
        if (inspect == null) return;
        try
        {
            // A slider can issue another preview before the loopback HTTP request completes.
            var generation = _generation;
            if (_probe == null || _probe.IsCompleted)
            {
                _probeAt = Now;
                _probe = inspect();
            }
            var started = _probeAt;
            var sample = await _probe;
            if (generation != _generation) return;
            if (started >= _rawAt) { _rawAt = started; _raw = Raw(sample); }
            Log.Write($"volume #{id} {phase} GET raw={Raw(sample)} elapsedMs={Now - started}");
            // An inspection can advance the next check, but can never authorize a pin.
            if (Owned && started >= _lastProbe && sample is { Level: > 0 and < 100, Muted: false })
            {
                _probeDue = true;
                if (CanPin) PinCheckDue?.Invoke();
            }
        }
        catch (Exception ex) { Log.Write($"volume #{id} {phase} GET {ex.GetType().Name}"); }
    }

    public void Reset()
    {
        Interlocked.Increment(ref _generation);
        _pearMuted = false;
        MissingSession = false;
        _probe = null;
        _raw = _streams = "?";
        _rawAt = 0;
        _pinSent = _requested = null;
        GuardPin();
        // Windows keeps per-application gain across process restarts. Keep the cap
        // for replacement sessions too, including a new endpoint after a reconnect.
    }

    public void Playback(bool playing, bool changed)
    {
        var restart = changed || playing != _playing;
        _playing = playing;
        if (restart) GuardPin();
    }

    void GuardPin()
    {
        _candidate = null;
        _probeDue = true;
        _holdUntil = Now + guardMs;
        var guard = ++_guard;
        if (_playing && Owned && PinCheckDue != null) _ = CheckAfterGuardAsync(guard);
    }

    async Task CheckAfterGuardAsync(int guard)
    {
        while (guard == _guard && _probeDue && Now < _holdUntil)
            await Task.Delay((int)Math.Clamp(Math.Ceiling(_holdUntil - Now), 1, int.MaxValue));
        if (guard == _guard && _probeDue && CanPin) PinCheckDue?.Invoke();
    }

    static int Slider(double gain) => (int)Math.Round(100 * Math.Sqrt(gain));
    internal static float Gain(int level) => level * level / 10000f;
    internal static int Transfer(float gain, int raw) =>
        (int)Math.Floor(100 * Math.Sqrt(gain * (raw / 100.0)) + 1e-5);

    Reading? Fallback(Reading? raw)
    {
        if (raw is not { Level: int value } r) return raw;
        // Several adjacent low slider positions produce the same integer report.
        // Preserve a matching user request, but never turn a reported zero into sound.
        if (_requested is int n && value > 0 && Math.Round(n * n / 100.0, MidpointRounding.AwayFromZero) == value)
            return (n, r.Muted);
        _requested = null;
        return (Slider(value / 100.0), r.Muted);
    }

    sealed record Batch(Dictionary<string, float> Gains, bool Active, float Gain, bool Muted, bool AnyMuted);

    void Remember(Batch batch, bool written = false)
    {
        _known = batch.Gains.Keys.ToHashSet();
        // Reading a full-scale session alone does not prove a read-only driver
        // accepts writes. Keep first-use fallback possible until we have taken control.
        if (!Owned || (_limit?.Gain == batch.Gain && _limit.Muted == batch.Muted)) return;
        if (!written && _limit == null && batch.Gain == 1 && !batch.AnyMuted) return;
        _limit = new(batch.Gain, batch.Muted);
        LimitChanged?.Invoke(_limit);
    }

    static Batch Snapshot(List<IPearSession> sessions)
    {
        var active = sessions.Where(s => s.Active).ToList();
        var audible = active.Count > 0 ? active : sessions;
        return new(sessions.ToDictionary(s => s.Id, s => s.Gain), active.Count > 0,
            audible.Min(s => s.Gain), audible.All(s => s.Muted), sessions.Any(s => s.Muted));
    }

    T ChangeMixer<T>(T before, T target, Action<T> set, Func<T> read) where T : struct, IEquatable<T>
    {
        if (before.Equals(target)) return before;
        T actual;
        try { set(target); }
        finally
        {
            // A driver can change the mixer and still report failure. If readback
            // also fails, we cannot safely put a second volume control in series.
            try { actual = read(); }
            catch { _wroteMixer = true; throw; }
            if (!before.Equals(actual)) _wroteMixer = true;
        }
        return actual;
    }

    void SetGain(IPearSession session, float gain, float? before = null)
    {
        var actual = ChangeMixer(before ?? session.Gain, gain, session.SetGain, () => session.Gain);
        if (Math.Abs(actual - gain) > 0.000001f) throw new InvalidOperationException("gain readback");
    }

    void SetMute(IPearSession session, bool mute, ref bool changing)
    {
        var before = session.Muted;
        if (before == mute) return;
        changing = true;
        if (ChangeMixer(before, mute, session.SetMuted, () => session.Muted) != mute)
            throw new InvalidOperationException("mute readback");
    }

    // A partial enumeration/write or a failed readback must never authorize a pin.
    async Task<Batch?> SessionsAsync(int generation, int? level = null, bool? mute = null, bool transfer = false)
    {
        var known = _known;
        var limit = _limit;
        var writer = _writer;
        var write = level != null || mute != null || transfer;
        if (write) MissingSession = false;
        string before = "?", after = "?";
        bool empty = false;
        Exception? failure = null;
        var batch = await Task.Run<Batch?>(() =>
        {
            List<IPearSession> sessions = [];
            bool changing = false;
            try
            {
                sessions = open();
                before = Mix(sessions);
                empty = sessions.Count == 0;
                if (empty || generation != Volatile.Read(ref _generation)) return null;
                if (transfer && (!sessions.Any(s => s.Active) || sessions.Any(s => s.Muted || !_limits.ContainsKey(s.Id)))) return null;
                foreach (var s in sessions)
                {
                    if (generation != Volatile.Read(ref _generation)) return null;
                    var fresh = limit != null && !known.Contains(s.Id);
                    if (mute == true || (fresh && limit!.Muted && mute == null))
                        SetMute(s, true, ref changing);
                    var gain = s.Gain;
                    var target = level is int n ? Gain(n) : fresh ? Math.Min(gain, limit!.Gain) : gain;
                    if (transfer)
                    {
                        var planned = _limits[s.Id];
                        // Only undo our own partial attenuation, after validating the new raw.
                        if (_previousTargets.TryGetValue(s.Id, out var old) && gain == old && !fresh)
                            target = planned;
                        else target = Math.Min(target, planned);
                    }
                    if (target != gain)
                    {
                        changing = true;
                        SetGain(s, target, gain);
                    }
                }
                // Complete every gain change before allowing any stream to unmute.
                if (mute == false)
                    foreach (var s in sessions)
                    {
                        if (generation != Volatile.Read(ref _generation)) return null;
                        SetMute(s, false, ref changing);
                    }
                after = Mix(sessions);
                return Snapshot(sessions);
            }
            catch (Exception ex) when (!changing)
            {
                // Endpoint changes can invalidate enumeration before we even reach a setter.
                empty = true;
                before = $"unavailable ({ex.GetType().Name})";
                return null;
            }
            catch (Exception ex)
            {
                // Read the same interfaces without reapplying caps or retrying a failed write.
                failure = ex;
                after = Mix(sessions);
                try { return sessions.Count == 0 ? null : Snapshot(sessions); }
                catch (Exception) { return null; }
            }
            finally
            {
                if (!empty && write && after == "?") after = Mix(sessions);
                foreach (var s in sessions) s.Dispose();
                if (!empty && (write || (before != after && after != "?")))
                    Log.Write($"volume {(transfer ? "pin" : write ? $"#{writer}" : "startup cap")} path=session mixer {before} -> {after}");
            }
        });
        if (generation != _generation) return null;
        if (write) MissingSession = Owned && empty;
        if (_streams != before)
            Log.Write($"volume: mode={Mode} mixer observed {before}");
        _streams = batch == null ? before : after;
        if (failure != null)
        {
            if (_limit == null && !_wroteMixer) throw failure;
            // Re-pinning could amplify a stream that refused the requested reduction.
            if (level != null) _levelBlocked = true;
            // Never persist a failed startup cap as a higher user preference.
            if (batch != null && write && _wroteMixer) Remember(batch, written: true);
            Log.Write($"volume #{writer} mixer blocked ({failure.GetType().Name}) {before} -> {after}");
            if (!_warned)
            {
                _warned = true;
                WriteBlocked?.Invoke();
            }
            throw new MixerWriteException(batch == null ? null : (Slider(batch.Gain), batch.Muted), failure);
        }
        if (batch == null) return null;
        if (level != null && _levelBlocked)
        {
            _levelBlocked = false;
            _probeDue = true;
        }
        Remember(batch, written: write);
        return batch;
    }

    bool CanPin => !_levelBlocked && _playing && Now >= _holdUntil && awayFromEnd();

    async Task<Batch?> TransferAsync(Batch batch, int raw, int generation, int intent)
    {
        // Keep the combined gain when raising Pear to 100, including after a restart.
        // Only the first migration rounds down to a whole slider step.
        // A failed or changed preflight sample must leave the mixer untouched.
        if (await ReadPearAsync() != (raw, false) || generation != _generation || intent != _intent || !CanPin)
            return batch;
        if (_original.Count == 0) _firstTransfer = !Owned;
        _previousTargets = new(_limits);
        foreach (var (id, gain) in batch.Gains)
        {
            // A failed pin can leave the previous attenuation in place. A different
            // live gain is an outside change and must never be raised to our plan.
            if (!_limits.TryGetValue(id, out var prior) || Math.Abs(prior - gain) > 1e-6f)
                _original[id] = gain;
            var basis = _original[id];
            _limits[id] = _firstTransfer ? Gain(Transfer(basis, raw)) : basis * (raw / 100f);
        }

        var adjusted = await SessionsAsync(generation, transfer: true);
        if (adjusted == null || generation != _generation) return null;
        if (intent != _intent || !CanPin || await ReadPearAsync() != (raw, false) ||
            generation != _generation || intent != _intent || !CanPin) return adjusted;

        // Recheck all endpoints before raising Pear. Persist the verified ceiling
        // for new devices, but only a later raw=100 confirms the handoff.
        var verified = await SessionsAsync(generation);
        if (verified is not { Active: true, AnyMuted: false } || generation != _generation || intent != _intent ||
            !CanPin || verified.Gains.Any(p => !_limits.TryGetValue(p.Key, out var cap) || p.Value > cap + 1e-6f))
            return verified;

        Log.Write($"volume pin issued requested=100 {Diagnostics}");
        var ok = await pear.SetVolumeAsync(100);
        if (ok && generation == _generation) _pinSent = raw; // stale GETs are common until the next volumechange
        Log.Write($"volume: session handoff raw={raw} level={Slider(verified.Gain)} streams={verified.Gains.Count} sent={ok}");
        return verified;
    }

    async Task CheckStableAsync(int guard, int intent, long sampledAt)
    {
        await Task.Delay(500);
        if (guard == _guard && intent == _intent && _candidate != null && sampledAt == _sampledAt && CanPin)
            PinCheckDue?.Invoke();
    }

    public async Task<Reading?> GetVolumeAsync(bool refresh = false) => (await ReadVolumeAsync(refresh)).Value;

    public async Task<VolumeRead> ReadVolumeAsync(bool refresh = false)
    {
        var generation = _generation;
        var intent = _intent;
        if (refresh && _gate.CurrentCount == 0) return default;
        await _gate.WaitAsync();
        Reading? raw = null;
        try
        {
            if (generation != _generation || intent != _intent) return default;
            // Apply a saved cap to replacement outputs before waiting for HTTP.
            var sessions = await SessionsAsync(generation);
            if (generation != _generation || intent != _intent) return default;
            if (sessions == null && Owned)
            {
                _candidate = null;
                return new(null, true); // no live mixer reading, even if the player reports 100
            }
            if (!Owned || (refresh && CanPin && (_probeDue || _candidate != null || _pinSent != null || Now - _lastProbe >= 4000)))
            {
                raw = await ReadPearAsync();
                if (generation != _generation || intent != _intent) return default;
                _probeDue = Owned && raw is { Level: > 0 and < 100, Muted: false };
                _lastProbe = Now;
                if (raw is { } report) _pearMuted = report.Muted;
            }
            if (sessions == null)
            {
                _candidate = null;
                if (!_fallbackLogged) Log.Write("volume: no Pear session yet, using player bar");
                _fallbackLogged = true;
                return new(Fallback(raw));
            }
            // A readback for a player-bar write must settle on the same scale.
            if (raw is { Level: 100 } && (Owned || refresh || _requested == null))
            {
                if (!Owned || _pinSent != null) Log.Write($"volume: session confirmed ({sessions.Gains.Count} streams)");
                _confirmed = true;
                Remember(sessions);
                _pinSent = _candidate = null;
                _limits.Clear();
                _original.Clear();
            }
            else if (refresh && CanPin && sessions.Active && !sessions.AnyMuted &&
                raw is { Level: int n and > 0 and < 100, Muted: false } && n != _pinSent)
            {
                if (_candidate != n)
                {
                    _candidate = n;
                    _sampledAt = Now;
                    if (Owned && PinCheckDue != null) _ = CheckStableAsync(_guard, intent, _sampledAt);
                }
                else if (Now - _sampledAt >= 500)
                {
                    _candidate = null;
                    sessions = await TransferAsync(sessions, n, generation, intent);
                    if (sessions == null || generation != _generation || intent != _intent) return default;
                }
            }
            else if (refresh) _candidate = null;
            return new(Owned ? (Slider(sessions.Gain), sessions.Muted || _pearMuted) : Fallback(raw));
        }
        catch (MixerWriteException ex) { return new(ex.Actual); }
        catch (Exception ex)
        {
            _candidate = null;
            if (!_fallbackLogged) Log.Write($"volume: session read failed ({ex.GetType().Name})");
            _fallbackLogged = true;
            if (Owned || generation != _generation) return default;
            raw ??= await ReadPearAsync();
            return new(generation == _generation && intent == _intent ? Fallback(raw) : null);
        }
        finally { _gate.Release(); }
    }

    public Task<bool> SetVolumeAsync(int volume) => WriteAsync(volume, null);
    public Task<bool> SetMutedAsync(bool value) => WriteAsync(null, value);

    async Task<bool> WriteBarAsync(int generation, int? level)
    {
        Log.Write($"volume #{_writer} path=fallback {(level is int v ? $"slider={v}" : "toggle mute")} {Diagnostics}");
        if (level is not int n) return await pear.ToggleMuteAsync();
        if (!await pear.SetVolumeAsync(n) || generation != _generation) return false;
        _requested = n;
        return true;
    }

    async Task<bool> WriteAsync(int? level, bool? mute)
    {
        var generation = _generation;
        _intent++;
        if (level != null) _levelIntent++;
        _candidate = null;
        await _gate.WaitAsync();
        try
        {
            if (generation != _generation) return false;
            if (!Owned) return await WriteBarAsync(generation, level);
            try
            {
                if (await SessionsAsync(generation, level, mute) == null) return false;
                if (level != null) { _original.Clear(); _limits.Clear(); }
            }
            catch (Exception ex) when (_limit == null && !_wroteMixer && generation == _generation)
            {
                // Some sessions can be read but not controlled. Only fall back if
                // we have never established an independent downstream volume.
                Log.Write($"volume #{_writer} session write failed ({ex.GetType().Name}), switching to fallback");
                _confirmed = false;
                return await WriteBarAsync(generation, level);
            }
            // Pear can also have been muted directly in its own UI.
            if (mute == false && _pearMuted)
            {
                var state = await ReadPearAsync();
                if (generation != _generation || state == null) return false;
                if (state.Value.Muted && !await pear.ToggleMuteAsync()) return false;
                _pearMuted = false;
            }
            return true;
        }
        finally { _gate.Release(); }
    }
}
