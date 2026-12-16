using Flow.Services;
using Flow.Services.Lyrics;

namespace Flow;

internal sealed partial class FlowApp
{
    // Developer experiment. Never write the estimate to a song's preferences.
    static readonly bool ProbeEnabled = Environment.GetEnvironmentVariable("FLOW_LYRIC_ONSET") == "1";
    OnsetProbe? _probe;
    long _attemptedPlayback = -1;

    void UpdateProbe()
    {
        var now = Media.Current;
        if (_probe?.Playback != _track.Playback) _probe = null;
        if (_quitting || _gameActive || Fullscreen != null || _applied == "C" || _budget.Constrained ||
            !now.Playing || now.Rate != 1 || now.Title.Length == 0 || _monitor?.Failed == true ||
            _testCancel != null || Lyrics.OffsetFor(now.Key) != 0)
        {
            _probe = null;
            return;
        }
        var position = Media.PositionNow();
        var tick = Environment.TickCount64;
        if (_probe == null)
        {
            if (_attemptedPlayback == _track.Playback || position > 1000) return;
            _attemptedPlayback = _track.Playback;
            _probe = new(_track.Playback, tick - (long)position);
            return;
        }
        // Reject seeks, clock jumps and discontinuities instead of attributing
        // them to the timing of the lyrics.
        var elapsed = tick - _probe.Zero;
        if (Math.Abs(position - elapsed) > 200) { _probe = null; return; }
        if (elapsed < 30000) return;
        var done = _probe;
        _probe = null;
        if (_lyrics?.Result is not { Synced: true } r || r.Key != now.Key) return;
        var estimate = done.Finish(DisplayLyrics(r).Lines.Select(l => l.T));
        Log.Write($"lyrics onset: playback={done.Playback} source={r.Source} hits={estimate.Hits}/{estimate.Count} " +
            $"ratio={estimate.Ratio:0.00} candidateMs={(estimate.Count == 0 ? "?" : estimate.OffsetMs)} " +
            $"confident={estimate.Confident} applied=false");
    }
}
