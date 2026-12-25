using System.Text.Json;
using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

// Lyric searches, page updates, timing offsets and manual choices.
internal sealed partial class FlowApp
{
    LyricsService.Search? _search;

    // The validated Pear response belongs to this exact video. Its duration
    // must not alter the Windows playback clock or the per-song preference key.
    static NowPlaying LyricsRecording(NowPlaying song, TrackContext track) =>
        track.Info is { } info && info.VideoId == song.VideoId && DurationMs(info) is > 0 and var duration
            ? song with { DurationMs = duration } : song;

    async Task LoadLyricsAsync(NowPlaying song, TrackContext track, bool refining = false, bool fresh = false)
    {
        _lyricsCts?.Cancel();
        var cts = _lyricsCts = new CancellationTokenSource();
        if (!refining)
        {
            _search?.Cancel();
            _search = fresh ? new LyricsService.Search { Fresh = true } : null;
            if (!song.IsPear) Lyrics.ForgetNext();
            SendLyrics(LyricsState.Loading(song.Key));
        }
        song = LyricsRecording(song, track);
        _search = Lyrics.Begin(song, _search);
        _search.MusicVideo = track.Info?.MediaType is "ORIGINAL_MUSIC_VIDEO" or "MUSIC_VIDEO_TYPE_OMV";
        var finished = false;
        void Show(LyricsState state)
        {
            if (finished || !Current(track) || cts.IsCancellationRequested) return;
            if (_lyrics?.Status == state.Status && _lyrics?.Result?.Source == state.Result?.Source &&
                _lyrics?.Result?.CandidateId == state.Result?.CandidateId &&
                _lyrics?.Result?.Timing?.Changes == state.Result?.Timing?.Changes) return;
            if (state.Result is { } r)
                Log.Write($"lyrics displayed: {r.Source} after {(DateTime.UtcNow - _songStarted).TotalMilliseconds:0}ms for {song.Title}");
            SendLyrics(state);
        }
        try
        {
            var found = await Lyrics.GetAsync(song, cts.Token, _search, state => UiThread.Run(() => Show(state)));
            if (!Current(track) || cts.IsCancellationRequested) return;
            Show(found);
            LogTiming(song, found);
            if (Current(track) && !cts.IsCancellationRequested && song.VideoId != null)
            {
                // A disk hit can win while the provisional name-based search is still running.
                _search?.Cancel();
                _search = null;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"lyrics failed: {ex}");
            if (_lyrics?.Result == null) Show(LyricsState.None(song.Key));
        }
        finally { finished = true; }
    }

    void LogTiming(NowPlaying song, LyricsState state)
    {
        var r = state.Result;
        var timing = r?.Timing;
        var manual = Lyrics.OffsetFor(state.Key);
        var diff = r?.Source != LyricsSource.YouTubeMusic && r?.DurationMs > 0 && song.DurationMs > 0
            ? $"{r.DurationMs - song.DurationMs:+0;-0;0}" : "?";
        var media = _track.Info?.MediaType;
        if (media is not { Length: > 0 and <= 48 } || media.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) media = "?";
        var changes = manual == 0 ? timing?.Changes : null;
        var applied = changes?.Count > 0 ? $"{changes.Count}({changes.Values.Min()}..{changes.Values.Max()}ms)" : "0";
        Log.Write($"lyrics timing: playback={_track.Playback} source={r?.Source.ToString() ?? state.Status} " +
            $"media={media} lengthDeltaMs={diff} agreement={timing?.Lines ?? 0} " +
            $"offsetCandidateMs={timing?.OffsetMs?.ToString() ?? "?"} introCandidateMs={timing?.VideoIntroMs?.ToString() ?? "?"} " +
            $"shiftedLines={applied} manualMs={manual} appliedOffsetMs={LyricsOffset(state.Key)} {r?.MatchInfo}");
    }

    LyricsResult DisplayLyrics(LyricsResult raw) =>
        LyricsService.Clean(Lyrics.OffsetFor(raw.Key) == 0 ? LyricsConsensus.Apply(raw) : raw, Media.Current);

    // Selection indices belong to one cleaned set of lines. Offset deltas don't invalidate them.
    int _lyricsRevision;

    void SendLyrics(LyricsState state)
    {
        ++_lyricsRevision;
        _lyrics = state;
        _lastLyricsMessage = null;
        BroadcastLyrics();
        if (_captionOnly && Screens.Available && !_quitting) ArrangeCaption();
        if (_fix is { IsShown: true }) PushSync(_fix);
    }

    void BroadcastLyrics(object? offset = null)
    {
        ++_lyricsVersion;
        foreach (var s in Live)
        {
            if (!s.Rendering || !UsesLyrics(s)) continue;
            // A delta only makes sense if this renderer received the preceding version.
            if (offset != null && s.LyricsVersion == _lyricsVersion - 1) s.Post(offset);
            else s.Post(_lastLyricsMessage ??= LyricsMessage(_lyrics!));
            s.LyricsVersion = _lyricsVersion;
        }
        // Phones get the whole lyrics each time (a delta needs a version they may have missed).
        if (_remote is { HasClients: true } phones && _lyrics != null) phones.Broadcast(_lastLyricsMessage ??= LyricsMessage(_lyrics));
    }

    double LyricsOffset(string key) => Lyrics.OffsetFor(key) + S.LyricsGlobalOffset;

    object LyricsMessage(LyricsState state)
    {
        // Keep the original lines so changing credit visibility never needs a new search.
        var r = state.Result is { } raw ? DisplayLyrics(raw) : null;
        return new
        {
            type = "lyrics",
            revision = _lyricsRevision,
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
                explicitEnd = l.ExplicitEnd,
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

    public void NudgeOffset(double deltaMs, bool flash = false)
    {
        if (string.IsNullOrEmpty(Media.Current.Title) || Media.Current.Key != _lyricsKey) return;
        var wasAutomatic = Lyrics.OffsetFor(_lyricsKey) == 0;
        var v = Lyrics.ChangeOffset(_lyricsKey, deltaMs);
        // Switching between consensus and a hand adjustment needs the original
        // word times. Further nudges are the usual small offset-only messages.
        if (wasAutomatic != (v == 0) && _lyrics?.Result?.Timing?.Changes?.Count > 0)
        {
            _lastLyricsMessage = null;
            BroadcastLyrics();
        }
        else SendLyricsOffset();
        if (_fix is { IsShown: true }) _fix.Post(new { type = "offset", value = v, undo = _fix.UndoOffset != null });
        if (flash) Flash(new { type = "flash", kind = "offset", value = v, ms = 1600 });
    }

    void PushSync(FixSurface fix, int? selected = null)
    {
        fix.UndoOffset = null;
        var r = _lyrics?.Result is { Synced: true } raw ? DisplayLyrics(raw) : null;
        var lines = r?.Lines.Select((l, i) => new { index = i, t = l.T, text = l.Text })
            .Where(l => l.t >= 0 && !string.IsNullOrWhiteSpace(l.text) && l.text != "♪").ToArray() ?? [];
        var pos = Media.PositionNow() + LyricsOffset(_lyricsKey);
        var line = selected ?? lines.LastOrDefault(l => l.t <= pos)?.index;
        var current = _lyrics?.Result;
        fix.Post(new
        {
            type = "syncState", revision = _lyricsRevision, lines, line, offset = Lyrics.OffsetFor(_lyricsKey),
            status = _lyrics?.Status,
            info = current == null ? null : new
            {
                key = $"{current.Source}|{current.CandidateId}",
                name = LyricsSourceInfo.Name(current.Source), sync = current.SyncLabel,
                fit = LyricsService.Fit(current, LyricsService.Query(LyricsRecording(Media.Current, _track))),
            },
        });
    }

    public bool CurrentFix(FixSurface fix, JsonElement msg) =>
        fix == _fix && fix.IsShown && msg.TryGetProperty("revision", out var revision) &&
        revision.TryGetInt32(out var n) && n == _lyricsRevision && _lyrics?.Key == Media.Current.Key &&
        !string.IsNullOrEmpty(Media.Current.Title);

    public void AdjustSync(FixSurface fix, string type, JsonElement msg)
    {
        if (!CurrentFix(fix, msg)) return;
        var before = Lyrics.OffsetFor(_lyricsKey);
        switch (type)
        {
            case "offset": NudgeOffset(msg.GetProperty("delta").GetDouble()); return;
            case "resetOffset": fix.UndoOffset = null; NudgeOffset(-before); return;
            case "undoOffset" when fix.UndoOffset is double original:
                fix.UndoOffset = null;
                NudgeOffset(original - before);
                return;
            case "tapSync" when _lyrics?.Result is { Synced: true } raw:
                var lines = LyricsService.Clean(raw, Media.Current).Lines;
                var index = msg.GetProperty("line").GetInt32();
                if ((uint)index >= (uint)lines.Count || lines[index].T < 0) return;
                // Anchor to the press, before the WebView message crossed to the UI thread.
                var pos = Media.PositionNow();
                if (Media.Current.Playing)
                    pos -= Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - msg.GetProperty("at").GetInt64(), 0, 1000) * Media.Current.Rate;
                fix.UndoOffset = before;
                NudgeOffset(lines[index].T - Math.Max(0, pos) - S.LyricsGlobalOffset - before);
                return;
        }
    }

    public async Task LoadCandidatesAsync(FixSurface fix)
    {
        var track = _track;
        var song = Media.Current;
        PushSync(fix, fix.Selection);
        fix.Selection = null;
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
        var q = LyricsService.Query(LyricsRecording(song, track));
        try { list = await Lyrics.CandidatesAsync(LyricsRecording(song, track), track.Lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log.Write($"candidates failed: {ex}"); list = []; }
        if (!fix.IsShown || !Current(track)) return;
        fix.Post(new
        {
            type = "candidates",
            items = list.OrderByDescending(c => LyricsService.Rank(c, q, 0)).Take(8).Select(c => LyricsService.Clean(c, song)).Select(c => new
            {
                source = c.Source.ToString(),
                sourceName = LyricsSourceInfo.Name(c.Source),
                id = c.CandidateId,
                title = c.Title,
                artist = c.Artist,
                first = c.Lines.FirstOrDefault(l => l.Text.Length > 0 && !l.Text.StartsWith('♪'))?.Text ?? "",
                sync = c.SyncLabel,
                translation = c.HasTranslation,
                match = (int)Math.Round(c.Score * 100),
                fit = LyricsService.Fit(c, q),
            }).ToArray(),
        });
    }

    public bool PickLyrics(string source, string id)
    {
        var song = Media.Current;
        if (string.IsNullOrEmpty(song.Title)) return false;
        var picked = Lyrics.Pick(song, source, id);
        if (picked.Status == "none") return false; // the candidate is no longer available
        _lyricsCts?.Cancel();
        _search?.Cancel();
        _search = null;
        SendLyrics(picked);
        LogTiming(LyricsRecording(song, _track), picked);
        return true;
    }

    public void ResearchLyrics()
    {
        var song = Media.Current;
        if (string.IsNullOrEmpty(song.Title)) return;
        Lyrics.ClearPick(song);
        _ = LoadLyricsAsync(song, _track, fresh: true);
    }
}
