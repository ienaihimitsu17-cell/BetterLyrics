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
    bool _playing, _owned, _pearMuted, _fallbackLogged, _sessionWritten;
    int? _pinSent;
    long _lastProbe;
    int? _planRaw;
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
    public string Diagnostics => $"path={(_owned ? "session" : "fallback")} streams={_streams} raw={_raw} rawAgeMs={(_rawAt == 0 ? -1 : Now - _rawAt)}";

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
        }
        catch (Exception ex) { Log.Write($"volume #{id} {phase} GET {ex.GetType().Name}"); }
    }

    public void Reset()
    {
        Interlocked.Increment(ref _generation);
        _pearMuted = false;
        _probe = null;
        _raw = _streams = "?";
        _rawAt = 0;
        _candidate = _requested = null;
        _holdUntil = Now + guardMs;
        // Windows keeps per-application gain across process restarts. Keep the cap
        // for replacement sessions too, including a new endpoint after a reconnect.
    }

    public void Playback(bool playing, bool changed)
    {
        if (changed || playing != _playing)
        {
            _holdUntil = Now + guardMs;
            _candidate = null;
        }
        _playing = playing;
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

    void Remember(Batch batch)
    {
        _known = batch.Gains.Keys.ToHashSet();
        if (!_owned || (_limit?.Gain == batch.Gain && _limit.Muted == batch.Muted)) return;
        _limit = new(batch.Gain, batch.Muted);
        LimitChanged?.Invoke(_limit);
    }

    // A partial enumeration/write or a failed readback must never authorize a pin.
    async Task<Batch?> SessionsAsync(int generation, int? level = null, bool? mute = null, bool transfer = false)
    {
        var known = _known;
        var limit = _limit;
        var writer = _writer;
        var write = level != null || mute != null || transfer;
        string before = "?", after = "?";
        var batch = await Task.Run<Batch?>(() =>
        {
            var sessions = open();
            try
            {
                before = Mix(sessions);
                if (sessions.Count == 0 || generation != Volatile.Read(ref _generation)) return null;
                var active = sessions.Where(s => s.Active).ToList();
                if (transfer && (active.Count == 0 || sessions.Any(s => s.Muted || !_limits.ContainsKey(s.Id)))) return null;
                foreach (var s in sessions)
                {
                    if (generation != Volatile.Read(ref _generation)) return null;
                    var fresh = limit != null && !known.Contains(s.Id);
                    if (mute == true || (fresh && limit!.Muted && mute == null)) s.SetMuted(true);
                    var gain = s.Gain;
                    var target = level is int n ? Gain(n) : fresh ? Math.Min(gain, limit!.Gain) : gain;
                    if (transfer) target = Math.Min(target, _limits[s.Id]);
                    if (target != gain) s.SetGain(target);
                    if (Math.Abs(s.Gain - target) > 0.000001f) throw new InvalidOperationException("gain readback");
                }
                // Complete every gain change before allowing any stream to unmute.
                if (mute == false)
                    foreach (var s in sessions)
                    {
                        if (generation != Volatile.Read(ref _generation)) return null;
                        s.SetMuted(false);
                    }
                if (mute.HasValue && sessions.Any(s => s.Muted != mute.Value)) throw new InvalidOperationException("mute readback");
                after = Mix(sessions);
                var audible = active.Count > 0 ? active : sessions;
                return new(sessions.ToDictionary(s => s.Id, s => s.Gain), active.Count > 0,
                    audible.Min(s => s.Gain), audible.All(s => s.Muted), sessions.Any(s => s.Muted));
            }
            finally
            {
                if (write && after == "?") after = Mix(sessions);
                foreach (var s in sessions) s.Dispose();
                if (write || (before != after && after != "?"))
                    Log.Write($"volume {(transfer ? "pin" : write ? $"#{writer}" : "startup cap")} path=session mixer {before} -> {after}");
            }
        });
        if (generation != _generation) return null;
        if (!write && _streams != before) Log.Write($"volume: mixer observed {before}");
        _streams = batch == null ? before : after;
        if (batch == null) return null;
        if (level != null || mute != null) _sessionWritten = true;
        Remember(batch);
        return batch;
    }

    bool CanPin => _playing && Now >= _holdUntil && awayFromEnd();

    async Task<Batch?> TransferAsync(Batch batch, int raw, int generation, int intent)
    {
        // Store absolute targets before touching the first stream. If a later stream
        // fails verification, retrying cannot multiply the first one's gain again.
        if (_planRaw != raw)
        {
            _limits.Clear();
            _planRaw = raw;
        }
        foreach (var (id, gain) in batch.Gains)
            _limits.TryAdd(id, Gain(Transfer(gain, raw)));

        var adjusted = await SessionsAsync(generation, transfer: true);
        if (adjusted == null || generation != _generation) return null;
        _owned = _sessionWritten = true;
        Remember(adjusted);
        if (intent != _intent || !CanPin || await ReadPearAsync() != (raw, false)
            || generation != _generation || intent != _intent || !CanPin) return adjusted;

        // The HTTP read can outlive a device switch. Check every endpoint again.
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

    public async Task<Reading?> GetVolumeAsync(bool refresh = false)
    {
        var generation = _generation;
        var intent = _intent;
        if (refresh && _gate.CurrentCount == 0) return null;
        await _gate.WaitAsync();
        Reading? raw = null;
        try
        {
            if (generation != _generation || intent != _intent) return null;
            // Apply a saved cap to replacement outputs before waiting for HTTP.
            var sessions = await SessionsAsync(generation);
            if (generation != _generation || intent != _intent) return null;
            if (!_owned || (refresh && CanPin && (_candidate != null || _pinSent != null || Now - _lastProbe >= 4000)))
            {
                raw = await ReadPearAsync();
                if (generation != _generation || intent != _intent) return null;
                _lastProbe = Now;
                if (raw is { } report) _pearMuted = report.Muted;
            }
            if (sessions == null)
            {
                _candidate = null;
                // A missing endpoint after a pin is not evidence that the user selected 100.
                if (_owned) return null;
                if (!_fallbackLogged) Log.Write("volume: no Pear session yet, using player bar");
                _fallbackLogged = true;
                return Fallback(raw);
            }
            if (raw is { Level: 100 })
            {
                if (!_owned || _pinSent != null) Log.Write($"volume: session confirmed ({sessions.Gains.Count} streams)");
                _owned = true;
                Remember(sessions);
                _pinSent = _candidate = _planRaw = null;
                _limits.Clear();
            }
            else if (refresh && CanPin && sessions.Active && !sessions.AnyMuted &&
                raw is { Level: int n and > 0 and < 100, Muted: false } && n != _pinSent)
            {
                if (_candidate != n)
                {
                    _candidate = n;
                    _sampledAt = Now;
                }
                else if (Now - _sampledAt >= 500)
                {
                    _candidate = null;
                    sessions = await TransferAsync(sessions, n, generation, intent);
                    if (sessions == null || generation != _generation || intent != _intent) return null;
                }
            }
            else if (refresh) _candidate = null;
            return _owned ? (Slider(sessions.Gain), sessions.Muted || _pearMuted) : Fallback(raw);
        }
        catch (Exception ex)
        {
            _candidate = null;
            if (!_fallbackLogged) Log.Write($"volume: session read failed ({ex.GetType().Name})");
            _fallbackLogged = true;
            if (_owned || generation != _generation) return null;
            raw ??= await ReadPearAsync();
            return generation == _generation && intent == _intent ? Fallback(raw) : null;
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
            if (!_owned) return await WriteBarAsync(generation, level);
            if (level != null && _pinSent == null) _planRaw = null;
            try
            {
                if (await SessionsAsync(generation, level, mute) == null) return false;
            }
            catch (Exception ex) when (!_sessionWritten && generation == _generation)
            {
                // Some sessions can be read but not controlled. Only fall back if
                // we have never established an independent downstream volume.
                Log.Write($"volume #{_writer} session write failed ({ex.GetType().Name}), switching to fallback");
                _owned = false;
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
