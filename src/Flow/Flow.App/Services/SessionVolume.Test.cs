namespace Flow.Services;

internal sealed partial class SessionVolume
{
    sealed class WrongEndpoint : Exception { }

    // Run under the same writer lock. Never pin, unmute, fall back to the player bar or
    // save a diagnostic level. Preserve the exact (possibly different) Windows gains.
    public async Task<string> TestAsync(Audio.MixHistory history, Func<(int Level, bool Muted)?> endpoint,
        Action<int> show, CancellationToken token, int stepMs = 2500)
    {
        await _gate.WaitAsync(token);
        Dictionary<string, float> original = [], written = [];
        var restored = true;
        var manual = _levelIntent;
        var device = history.Device;
        var verdict = "측정하지 못했어요";
        try
        {
            if (!Owned || !_playing || inspect == null)
                return "Pear 음량 연결을 기다린 후 다시 시도해 주세요";
            var master = endpoint();
            var raw = await inspect();
            Log.Write($"volume test start defaultEndpoint={master} raw={Raw(raw)} {Diagnostics}");
            if (master is not { Level: > 0, Muted: false } || raw is not { Level: 100, Muted: false })
                return "음소거 또는 Pear 음량 상태를 확인해 주세요";

            var readings = new List<double?>();
            var stable = true;
            foreach (var level in new[] { 10, 20, 30, 20, 10 })
            {
                token.ThrowIfCancellationRequested();
                var beforeDb = history.At(Environment.TickCount64 - 1000);
                Log.Write($"volume test issued level={level} path=session raw={Raw(raw)} defaultEndpoint={endpoint()} systemMix@-1s={Db(beforeDb)}");
                string Check(List<IPearSession> sessions)
                {
                    if (device == null || device != history.Device || !sessions.Any(s => s.Active && s.Device == device))
                        throw new WrongEndpoint();
                    if (sessions.Any(s => s.Muted)) throw new InvalidOperationException("muted");
                    if (original.Count != 0 && (sessions.Count != original.Count ||
                        sessions.Any(s => !written.TryGetValue(s.Id, out var expected) || Math.Abs(s.Gain - expected) > 1e-6f)))
                        throw new InvalidOperationException("mixer changed");
                    return Mix(sessions);
                }

                var gains = await Task.Run(() => WithSessions(sessions =>
                {
                    var before = Check(sessions);
                    foreach (var s in sessions) original.TryAdd(s.Id, s.Gain);
                    foreach (var s in sessions)
                    {
                        token.ThrowIfCancellationRequested();
                        written[s.Id] = Gain(level);
                        SetGain(s, written[s.Id]);
                    }
                    return $"{before} -> {Check(sessions)}";
                }));
                var start = Environment.TickCount64;
                Log.Write($"volume test applied level={level} {gains}");
                show(level);
                var at = start + stepMs * 3 / 5;
                await Task.Delay(stepMs * 3 / 5, token);
                var db = history.At(at);
                readings.Add(db);
                var observed = await Task.Run(() => WithSessions(Check));
                raw = await inspect();
                var current = endpoint();
                stable &= current == master && raw is { Level: 100, Muted: false };
                Log.Write($"volume test settled level={level} mixer={observed} raw={Raw(raw)} defaultEndpoint={current} systemMix@+1.5s={Db(db)}");
                await Task.Delay((int)Math.Max(0, start + stepMs - Environment.TickCount64), token);
            }
            verdict = stable ? Verdict(readings) : "측정 중 Pear 또는 시스템 음량이 바뀌었어요";
        }
        catch (OperationCanceledException) { verdict = "음량 진단을 중단했어요"; }
        catch (WrongEndpoint)
        {
            verdict = "기본 출력 장치에 Pear 소리가 없어요";
        }
        catch (Exception ex) { Log.Write($"volume test stopped ({ex.GetType().Name})"); }
        finally
        {
            try
            {
                // A manual absolute edit is already queued behind this lock. Restoring
                // first could briefly play at a much higher level than either request.
                if (manual != _levelIntent) Log.Write("volume test: manual level pending, skipped restore");
                else if (written.Count > 0)
                    restored = await Task.Run(() => WithSessions(sessions =>
                    {
                        var count = 0;
                        foreach (var s in sessions)
                        {
                            // A new endpoint or external mixer edit belongs to the user.
                            if (!written.TryGetValue(s.Id, out var value)) continue;
                            try
                            {
                                if (Math.Abs(s.Gain - value) > 1e-6f) continue;
                                SetGain(s, original[s.Id]);
                                if (Math.Abs(s.Gain - original[s.Id]) <= 1e-6f) count++;
                            }
                            catch (Exception ex) { Log.Write($"volume test restore failed ({ex.GetType().Name})"); }
                        }
                        Log.Write($"volume test restored={count}/{written.Count} mixer={Mix(sessions)}");
                        return count == written.Count;
                    }));
            }
            catch (Exception ex) { restored = false; Log.Write($"volume test restore failed ({ex.GetType().Name})"); }
            finally { _gate.Release(); }
        }
        return restored ? verdict : "음량 복원을 확인하지 못했어요";
    }

    static string Db(double? db) => db is double d ? $"{d:F1}dBFS" : "unavailable";

    T WithSessions<T>(Func<List<IPearSession>, T> work)
    {
        var sessions = open();
        try { return work(sessions); }
        finally { foreach (var s in sessions) s.Dispose(); }
    }

    internal static string Verdict(List<double?> db)
    {
        if (db.Count != 5 || db.Any(x => x == null)) return "무음 구간이 있어 판정할 수 없어요";
        // Compare both passes separately: a change in the song can mask a step in just one direction.
        foreach (var (lo, hi, name) in new[] { (0, 1, "20이 10"), (1, 2, "30이 20") })
        {
            var a = db[hi] - db[lo];
            var b = db[4 - hi] - db[4 - lo];
            if (a < 0 && b < 0) return $"{name}보다 작음 · 두 구간 모두 역전";
            if (a <= 0 || b <= 0) return $"{name}보다 크지 않음 · 구간별 차이";
        }
        return "단계가 올라갈수록 커짐 · 정상";
    }
}
