using System.Text.Json;
using Flow.Services;
using Flow.Services.Lyrics;

namespace Flow;

// Recording identity, playback events, clock correction, cover art and playback controls.
internal sealed partial class FlowApp
{
    // Object identity rejects delayed A → B → A replies, even with identical tags.
    // Resolving an initially unknown video id replaces the context, but the user
    // is still listening to the same playback (sleep timer, toast, progress).
    sealed class TrackContext(string key, long playback)
    {
        public readonly string Key = key;
        public readonly long Playback = playback;
        public readonly CancellationTokenSource Lifetime = new();
        public int Probe, LikeRequest, QueueRequest, RelatedRequest;
        public bool UpNextBusy, UpNextShown;
        public PearClient.SongRef? Info;
    }

    bool Current(TrackContext track) => !_quitting && track == _track && track.Key == Media.Current.RecordingKey;

    void OnSongChanged(NowPlaying now, PearClient.SongRef? identified = null)
    {
        if (_quitting) return;
        var previous = _previous;
        _previous = now;
        var refining = identified != null && previous.VideoId == null && previous.MetadataKey == now.MetadataKey;
        var previousPosition = previous.PositionMs + (previous.Playing ? Math.Max(0, now.PositionAt - previous.PositionAt) : 0);
        var replay = now.RecordingKey == _track.Key && now.PositionMs < 2000 && previous.DurationMs >= 30000
            && previousPosition >= previous.DurationMs - 11000;
        var changed = now.RecordingKey != _track.Key || replay;
        if (changed)
        {
            var old = _track;
            old.Lifetime.Cancel();
            _track = new TrackContext(now.RecordingKey, old.Playback + (refining ? 0 : 1))
            {
                Info = identified,
                UpNextShown = refining && old.UpNextShown,
            };
            // Seeking to the start also re-arms up-next, but shouldn't fire the sleep timer.
            if (replay && _sleepEndOfSong && _sleepPlayback == old.Playback) _sleepPlayback = _track.Playback;
            _lyricsCts?.Cancel();
            _nextSong = null;
            _lastLikedMessage = null;
            if (!refining) _songStarted = DateTime.UtcNow;
        }
        var track = _track;
        var connected = now.IsPear && !_volume.IsPear;
        _volume.Player(now.IsPear, now.Playing, changed && !refining);
        if (connected || (changed && !refining && now.IsPear)) _ = _volume.RefreshAsync(connected ? 12 : 0);
        _lastSongMessage = new
        {
            type = "song",
            playback = track.Playback,
            title = now.Title,
            artist = now.Artist,
            album = now.Album,
            art = _hiArt.TryGetValue(track.Key, out var hi) ? hi : now.Art,
            duration = now.DurationMs,
            position = now.PositionMs,
            at = now.PositionAt,
            playing = now.Playing,
            isPear = now.IsPear,
            palette = now.Palette,
        };
        Broadcast(_lastSongMessage);

        if (changed)
        {
            _lyricsKey = now.Key;
            _ = LoadLyricsAsync(now, track, refining);
            if (_fix is { IsShown: true }) _ = LoadCandidatesAsync(_fix);
            if (now.IsPear)
            {
                if (identified == null) _ = IdentifyAsync(track);
                else
                {
                    _ = RememberSongAsync(track, identified);
                    _ = LoadSharpArtAsync(track, identified);
                    _ = RefreshLikedAsync(track);
                }
            }
            if (_panel is { IsShown: true }) { _ = SendQueueAsync(_panel); _ = SendRelatedAsync(_panel); }
            if (!refining && !replay && !string.IsNullOrEmpty(now.Title)) PopToast();
        }
        // Check the lyrics clock against Pear right after the moments drift can start: new song, resume, seek.
        var resumed = now.Playing && !_wasPlaying;
        if (now.IsPear && now.Playing && resumed)
            UiThread.After(TimeSpan.FromSeconds(3), () => _ = CheckDriftAsync());
        _wasPlaying = now.Playing;
        _pausedSince = now.Playing || string.IsNullOrEmpty(now.Title) ? null : _pausedSince ?? DateTime.UtcNow;
        UpdateTooltip(Meter.Last);
    }

    // ---- safety net for the lyrics clock: compare with Pear's own clock every few seconds ----
    bool _driftBusy, _wasPlaying;

    /// <summary>
    /// Pear's clock is only trusted when it is clearly consistent: the song has been playing a while (around a song
    /// change Pear reports the old song's time with the new title), two readings 1.5 s apart move forward by about
    /// 1.5 s, both disagree with ours by the same amount, and that amount is a few seconds, not minutes.
    /// </summary>
    async Task CheckDriftAsync()
    {
        var track = _track;
        var now = Media.Current;
        if (_driftBusy || !now.IsPear || !now.Playing || string.IsNullOrEmpty(now.Title)) return;
        if (DateTime.UtcNow - _songStarted < TimeSpan.FromSeconds(8)) return;
        _driftBusy = true;
        try
        {
            var a = await Pear.ProgressAsync();
            if (!Current(track)) return;
            var oursA = Media.PositionNow();
            await Task.Delay(1500);
            var b = await Pear.ProgressAsync();
            var oursB = Media.PositionNow();
            if (a is not { Paused: false } pa || b is not { Paused: false } pb) return;
            if (!Current(track) || !Media.Current.Playing) return;
            if (pb.VideoId != null && pb.VideoId != Media.Current.VideoId)
            {
                _ = IdentifyAsync(track);
                return;
            }
            if (pb.Title == null || !string.Equals(pb.Title, now.Title, StringComparison.OrdinalIgnoreCase)) return;
            var step = pb.ElapsedSeconds - pa.ElapsedSeconds;
            if (step < 0 || step > 3) return; // Pear's clock itself jumped (song change, seek): not now
            // Pear counts whole seconds: its real position is in [s, s+1)
            var diffA = oursA - (pa.ElapsedSeconds * 1000 + 500);
            var diffB = oursB - (pb.ElapsedSeconds * 1000 + 500);
            if (Math.Abs(diffA - diffB) > 1200) return;              // not consistent
            var diff = (diffA + diffB) / 2;
            if (Math.Abs(diff) < 1300 || Math.Abs(diff) > 30000) return; // fine, or too odd to trust
            Log.Write($"lyrics clock off by {diff / 1000:0.0}s, corrected");
            Media.Correct(oursB - diffB);
        }
        catch (Exception) { }
        finally { _driftBusy = false; }
    }

    // ---- sharp cover: Windows hands over a small thumbnail; Pear knows the full-size image ----
    readonly Dictionary<string, string> _hiArt = [];
    static readonly HttpClient ArtHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    static bool Matches(NowPlaying now, PearClient.SongRef song)
    {
        var title = LyricsConvert.NormalizeTitle(now.Title);
        var artist = LyricsConvert.NormalizeArtists(now.Artist).FirstOrDefault();
        return title.Length > 0 && title == LyricsConvert.NormalizeTitle(song.Title)
            && artist != null && artist == LyricsConvert.NormalizeArtists(song.Artist).FirstOrDefault();
    }

    async Task IdentifyAsync(TrackContext track, bool recheck = false)
    {
        // Pear can lag Windows at a skip. Share the validated id with lyrics,
        // history and cover art, including when only the recording changed.
        var probe = ++track.Probe;
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(i == 0 ? (recheck ? 450 : 80) : 400);
            if (!Current(track) || probe != track.Probe) return;
            var info = await Pear.CurrentSongAsync();
            if (!Current(track) || probe != track.Probe) return;
            var now = Media.Current;
            if (info == null || !Matches(now, info)) continue;
            if (now.VideoId != info.VideoId) OnSongChanged(Media.Identify(info.VideoId), info);
            else if (track.Info == null)
            {
                track.Info = info;
                _ = RememberSongAsync(track, info);
                _ = LoadSharpArtAsync(track, info);
                _ = RefreshLikedAsync(track);
                if (_panel is { IsShown: true }) _ = SendRelatedAsync(_panel);
            }
            else if (recheck && i == 0) continue; // Pear may still be on the previous id
            return;
        }
    }

    async Task LoadSharpArtAsync(TrackContext track, PearClient.SongRef info)
    {
        try
        {
            var key = track.Key;
            if (_hiArt.ContainsKey(key)) return;
            var src = info.Image;
            if (string.IsNullOrEmpty(src)) return;
            // YouTube Music cover URLs carry their size ("=w544-h544-..."); ask for a big one.
            var m = System.Text.RegularExpressions.Regex.Match(src, @"=w\d+-h\d+");
            if (!m.Success) return; // video thumbnails (i.ytimg.com) are 16:9 with bars: keep Windows' square one
            var url = src[..m.Index] + "=w1200-h1200-l90-rj";
            var bytes = await ArtHttp.GetByteArrayAsync(url, track.Lifetime.Token);
            if (bytes.Length < 2000 || !Current(track)) return;
            var name = $"hi-{Guid.NewGuid():N}.jpg";
            await File.WriteAllBytesAsync(Path.Combine(MediaService.ArtFolder, name), bytes, track.Lifetime.Token);
            if (!Current(track)) return;
            _hiArt[key] = $"https://flow.art/{name}?v={DateTime.UtcNow.Ticks % 100000}";
            if (_hiArt.Count > 40) _hiArt.Remove(_hiArt.Keys.First());
            OnSongChanged(Media.Current);
        }
        catch (OperationCanceledException) when (!Current(track)) { }
        catch (Exception ex) { Log.Write($"sharp cover: {ex.Message}"); }
    }

    async Task RefreshLikedAsync(TrackContext track)
    {
        var request = ++track.LikeRequest;
        var liked = await Pear.GetLikedAsync();
        if (liked == null || !Current(track) || request != track.LikeRequest) return;
        _lastLikedMessage = new { type = "liked", value = liked.Value };
        Broadcast(_lastLikedMessage);
    }

    public async Task LikeAsync()
    {
        if (!Media.Current.IsPear) return;
        var track = _track;
        ++track.LikeRequest;
        if (await Pear.LikeAsync() && Current(track)) await RefreshLikedAsync(track);
    }

    void EnsurePear()
    {
        if (!PearProcess.IsRunning()) _volume.Reset(starting: true);
        PearProcess.EnsureRunning(S.PearHidden);
    }

    /// <summary>Playback commands shared by every screen.</summary>
    public bool HandlePlayback(string type, JsonElement msg)
    {
        switch (type)
        {
            case "toggle": _ = Media.TogglePlayAsync(); return true;
            case "next": _ = Media.NextAsync(); return true;
            case "prev": _ = Media.PreviousAsync(); return true;
            case "seek":
                _ = Media.SeekAsync(msg.GetProperty("ms").GetDouble());
                UiThread.After(TimeSpan.FromSeconds(3), () => _ = CheckDriftAsync());
                return true;
            case "lyricsNudge":
                if (msg.GetProperty("revision").GetInt32() == _lyricsRevision)
                    NudgeOffset(msg.GetProperty("delta").GetDouble(), flash: true);
                return true;
            case "wheel": _ = NudgeVolumeAsync(msg.GetProperty("dy").GetDouble() < 0 ? +4 : -4, flash: true); return true;
            case "volumeStep" when msg.TryGetProperty("d", out var d) && d.TryGetInt32(out var step): _ = NudgeVolumeAsync(step, flash: true); return true;
            case "volume": _ = SetVolumeAsync(msg.GetProperty("value").GetInt32(), !msg.TryGetProperty("live", out var live) || !live.GetBoolean()); return true;
            case "like": _ = LikeAsync(); return true;
            case "mute": _ = ToggleMuteAsync(); return true;
        }
        return false;
    }
}
