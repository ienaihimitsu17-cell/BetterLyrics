using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// System audio recognition and the sound-reactive stage background.
internal sealed partial class FlowApp
{
    SongRecognizer.Match? _found;

    public async void RecognizeNow()
    {
        if (_recognizing) return;
        _recognizing = true;
        Log.Write("recognize: listening");
        Flash(new { type = "flash", kind = "next", label = "듣는 중…", title = "지금 나오는 소리를 10초 들어요", artist = "", ms = 12000 });
        Broadcast(new { type = "recognizing", value = true });
        try
        {
            var (m, err) = await SongRecognizer.RecognizeAsync(10, CancellationToken.None);
            _found = m;
            if (m != null)
            {
                Flash(new { type = "flash", kind = "found", label = "찾았어요", title = m.Title, artist = m.Artist, image = m.Image, ms = 6500 });
                _panel?.Post(new { type = "found", title = m.Title, artist = m.Artist, image = m.Image });
            }
            else
            {
                Flash(new { type = "flash", kind = "next", label = "못 찾았어요", title = err ?? "어떤 곡인지 찾지 못했어요", artist = "음악이 나오는 동안 다시 해 보세요", ms = 4000 });
                _panel?.Post(new { type = "found", error = err ?? "어떤 곡인지 찾지 못했어요" });
            }
        }
        catch (Exception ex) { Log.Write($"recognize failed: {ex}"); }
        finally { _recognizing = false; Broadcast(new { type = "recognizing", value = false }); }
    }

    /// <summary>The recognized song, played in YouTube Music (Pear).</summary>
    async Task PlayFoundAsync(WebSurface? from)
    {
        if (_found is not { } m) return;
        var page = await Pear.SearchAsync($"{m.Title} {m.Artist}");
        var song = page?.Shelves.SelectMany(s => s.Items).FirstOrDefault(i => i.CanPlay && i.VideoId != null);
        if (song != null) { await Pear.PlayAsync(song.VideoId, null); from?.Post(new { type = "toast", text = $"{m.Title} 재생" }); }
        else from?.Post(new { type = "toast", text = "YouTube Music에서 그 곡을 찾지 못했어요" });
    }

    // ---------------------------------------------------------------- A: the background moves with the music
    double _beatLp, _beatSq, _beatBass;
    int _beatCount;

    void UpdateStageReactive()
    {
        var want = S.StageReactive && _applied == "A" && _stage is { IsShown: true, IsReady: true } && !S.HiddenAll;
        if (want && _beat == null) _beat = Audio.StartLoopback(OnBeatSamples);
        else if (!want && _beat != null) { _beat.Dispose(); _beat = null; }
    }

    /// <summary>On the loopback thread: loudness and bass, 25 times a second.</summary>
    void OnBeatSamples(float[] buf, int n, int rate)
    {
        var a = 1 - Math.Exp(-2 * Math.PI * 150 / rate); // one-pole low-pass: the bass
        for (var i = 0; i < n; i++)
        {
            double x = buf[i];
            _beatLp += a * (x - _beatLp);
            _beatSq += x * x;
            _beatBass += _beatLp * _beatLp;
            if (++_beatCount < rate / 25) continue;
            var l = Math.Round(Math.Sqrt(_beatSq / _beatCount), 4);
            var b = Math.Round(Math.Sqrt(_beatBass / _beatCount), 4);
            _beatSq = _beatBass = 0;
            _beatCount = 0;
            UiThread.Run(() => { if (_stage is { IsShown: true, IsReady: true }) _stage.Post(new { type = "beat", l, b }); });
        }
    }
}
