using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// System audio recognition and the sound-reactive stage background.
internal sealed partial class FlowApp
{
    SongRecognizer.Match? _found;
    CancellationTokenSource? _recognition;

    public void DismissFound() => _found = null;

    public async void RecognizeNow()
    {
        if (_gameActive)
        {
            if (_panel is { Rendering: true }) _panel.Post(new { type = "toast", text = "게임이 끝난 뒤에 곡을 찾을 수 있어요" });
            return;
        }
        if (_recognizing) return;
        using var cancel = _recognition = new();
        _recognizing = true;
        _found = null;
        Log.Write("recognize: listening");
        Flash(new { type = "flash", kind = "next", label = "듣는 중…", title = "지금 나오는 소리를 10초 들어요", artist = "", ms = 12000 });
        Broadcast(new { type = "recognizing", value = true });
        try
        {
            var (m, err) = await SongRecognizer.RecognizeAsync(10, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            _found = m;
            if (m != null)
            {
                Flash(new { type = "flash", kind = "found", label = "찾았어요", title = m.Title, artist = m.Artist, image = m.Image, ms = 6500 });
                if (_panel is { IsShown: true }) _panel.Post(new { type = "found", title = m.Title, artist = m.Artist, image = m.Image });
            }
            else
            {
                Flash(new { type = "flash", kind = "next", label = "못 찾았어요", title = err ?? "어떤 곡인지 찾지 못했어요", artist = "음악이 나오는 동안 다시 해 보세요", ms = 4000 });
                if (_panel is { IsShown: true }) _panel.Post(new { type = "found", error = err ?? "어떤 곡인지 찾지 못했어요" });
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) { Log.Write($"recognize failed: {ex}"); }
        finally { _recognition = null; _recognizing = false; Broadcast(new { type = "recognizing", value = false }); }
    }

    // ---------------------------------------------------------------- A: the background moves with the music
    BeatMeter? _meter;

    void UpdateStageReactive()
    {
        var shown = _stage is { IsShown: true, IsReady: true } && !S.HiddenAll;
        var covered = _gameActive || _stage?.Display is { } display && Covered(display);
        var reactive = shown && !covered && S.StageReactive;
        if (shown) _stage!.Post(new { type = "stageActivity", covered, reactive });
        // The controls under the cover only listen while the wallpaper can actually be seen and pointed at.
        if (_stage != null) _stage.Interactive = shown && !covered;
        if (!reactive) { StopStageBeat(); return; }
        if (_meter != null && _monitor is { Failed: false }) return;

        _meter = new((source, l, b) =>
        {
            // A disposed loopback may still finish a buffer after the stage moved.
            if (_meter == source && _stage is { IsShown: true, IsReady: true })
                _stage.Post(new { type = "beat", l, b });
        });
        WatchMix();
    }

    void StopStageBeat()
    {
        if (_meter == null) return;
        _meter = null;
        WatchMix();
    }

    sealed class BeatMeter(Action<BeatMeter, double, double> send)
    {
        sealed record Sample(double Level, double Bass);
        Sample? _pending;
        double _lp, _sq, _bass;
        int _count;
        bool _silent = true;

        public void Add(float[] buf, int n, int rate)
        {
            var a = 1 - Math.Exp(-2 * Math.PI * 150 / rate);
            for (var i = 0; i < n; i++)
            {
                double x = buf[i];
                _lp += a * (x - _lp);
                _sq += x * x;
                _bass += _lp * _lp;
                if (++_count < rate / 25) continue;
                var l = Math.Round(Math.Sqrt(_sq / _count), 4);
                var b = Math.Round(Math.Sqrt(_bass / _count), 4);
                _sq = _bass = 0;
                _count = 0;
                var silent = l <= .0001 && b <= .001;
                if (silent && _silent) continue;
                _silent = silent;
                // At most one UI callback outstanding. Keep the transition to silence.
                if (Interlocked.Exchange(ref _pending, silent ? new(0, 0) : new(l, b)) == null)
                    UiThread.Run(Deliver);
            }
        }

        void Deliver()
        {
            if (Interlocked.Exchange(ref _pending, null) is { } s) send(this, s.Level, s.Bass);
        }
    }
}
