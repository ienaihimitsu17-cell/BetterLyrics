using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

// Lyric searches, page updates, timing offsets and manual choices.
internal sealed partial class FlowApp
{
    async Task LoadLyricsAsync(NowPlaying song, TrackContext track)
    {
        _lyricsCts?.Cancel();
        var cts = _lyricsCts = new CancellationTokenSource();
        SendLyrics(LyricsState.Loading(song.Key));
        try
        {
            // Normally identification wins within one local round trip. Never
            // hold the other sources up for a slow Pear authorization dialog.
            if (song.IsPear && song.VideoId == null) await Task.Delay(450, cts.Token);
            var found = await Lyrics.GetAsync(song, cts.Token);
            if (!Current(track) || cts.IsCancellationRequested) return;
            SendLyrics(found);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"lyrics failed: {ex}");
            if (Current(track) && !cts.IsCancellationRequested) SendLyrics(LyricsState.None(song.Key));
        }
    }

    void SendLyrics(LyricsState state)
    {
        _lyrics = state;
        _lastLyricsMessage = null;
        BroadcastLyrics();
    }

    void BroadcastLyrics(object? offset = null)
    {
        ++_lyricsVersion;
        foreach (var s in Live)
        {
            if (!s.IsShown || !s.IsReady || !UsesLyrics(s)) continue;
            // A delta only makes sense if this renderer received the preceding version.
            if (offset != null && s.LyricsVersion == _lyricsVersion - 1) s.Post(offset);
            else s.Post(_lastLyricsMessage ??= LyricsMessage(_lyrics!));
            s.LyricsVersion = _lyricsVersion;
        }
    }

    double LyricsOffset(string key) => Lyrics.OffsetFor(key) + S.LyricsGlobalOffset;

    object LyricsMessage(LyricsState state)
    {
        // Keep the original lines so changing credit visibility never needs a new search.
        var r = state.Result is { } raw ? LyricsService.Clean(raw) : null;
        return new
        {
            type = "lyrics",
            key = state.Key,
            status = state.Status,
            synced = r?.Synced ?? false,
            wordSynced = r?.WordSynced ?? false,
            source = r == null ? null : LyricsSourceInfo.Name(r.Source),
            offset = LyricsOffset(state.Key),
            lines = r?.Lines.Select(l => new
            {
                t = l.T,
                e = l.E,
                text = l.Text,
                words = l.Words?.Select(w => new object[] { w.T, w.D, w.Text }).ToArray(),
                tr = l.Tr,
                ro = l.Ro,
                side = l.Side,
                bg = l.Bg,
            }).ToArray() ?? [],
        };
    }

    void SendLyricsOffset()
    {
        if (_lyrics == null) return;
        _lastLyricsMessage = null; // rebuild with the new offset only if another screen asks for a replay
        BroadcastLyrics(new { type = "lyricsOffset", offset = LyricsOffset(_lyrics.Key) });
    }

    public void NudgeOffset(double deltaMs)
    {
        if (string.IsNullOrEmpty(_lyricsKey)) return;
        var v = Lyrics.ChangeOffset(_lyricsKey, deltaMs);
        SendLyricsOffset();
        if (_fix is { IsShown: true }) _fix.Post(new { type = "offset", value = v });
    }

    public async Task LoadCandidatesAsync(FixSurface fix)
    {
        var track = _track;
        var song = Media.Current;
        fix.Post(new
        {
            type = "fixState",
            title = song.Title,
            offset = Lyrics.OffsetFor(song.Key),
            current = _lyrics?.Result is { } cur ? $"{cur.Source}|{cur.CandidateId}" : _lyrics?.Status == "hidden" ? "none" : "",
            loading = true,
        });
        if (string.IsNullOrEmpty(song.Title)) { fix.Post(new { type = "candidates", items = Array.Empty<object>() }); return; }
        List<LyricsResult> list;
        var q = LyricsService.Query(song);
        try { list = await Lyrics.CandidatesAsync(song, track.Lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log.Write($"candidates failed: {ex}"); list = []; }
        if (!fix.IsShown || !Current(track)) return;
        fix.Post(new
        {
            type = "candidates",
            items = list.OrderByDescending(c => LyricsService.Rank(c, q, 0)).Take(8).Select(c => new
            {
                source = c.Source.ToString(),
                sourceName = LyricsSourceInfo.Name(c.Source),
                id = c.CandidateId,
                title = c.Title,
                artist = c.Artist,
                first = c.Lines.FirstOrDefault(l => l.Text.Length > 0 && !l.Text.StartsWith('♪'))?.Text ?? "",
                sync = c.SyncLabel,
                translation = c.Lines.Any(l => l.Tr != null) && (LyricsService.IsChinese(c.Lines.Select(l => l.Text)) || c.Lines.Any(l => l.Tr != null && !LyricsService.IsChinese([l.Tr]))),
                match = (int)Math.Round(c.Score * 100),
                fit = LyricsService.Fit(c, q),
            }).ToArray(),
        });
    }

    public void PickLyrics(string source, string id)
    {
        var song = Media.Current;
        if (string.IsNullOrEmpty(song.Title)) return;
        var picked = Lyrics.Pick(song, source, id);
        if (picked.Status == "none") return; // the candidate is no longer available
        _lyricsCts?.Cancel();
        SendLyrics(picked);
    }

    public void ResearchLyrics()
    {
        var song = Media.Current;
        if (string.IsNullOrEmpty(song.Title)) return;
        Lyrics.ClearPick(song);
        _ = LoadLyricsAsync(song, _track);
    }
}
