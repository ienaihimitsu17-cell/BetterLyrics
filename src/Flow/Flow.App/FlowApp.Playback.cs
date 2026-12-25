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
        public int Probe, LikeRequest, QueueRequest, QueueRevision, RelatedRequest;
        public bool UpNextBusy, UpNextShown;
        public bool? Liked;
        public NextBanner? Banner;
        public PearClient.SongRef? Info;
        public Task<PearClient.WatchInfo?>? Watch;
        public Task<List<Music.MusicItem>>? Radio;
        public Artwork? Sharp;
    }

    bool Current(TrackContext track) => !_quitting && track == _track && track.Key == Media.Current.RecordingKey;

    void OnSongChanged(NowPlaying now, PearClient.SongRef? identified = null)
    {
        if (_quitting) return;
        var previous = _previous;
        _previous = now;
        var refining = identified != null && previous.VideoId == null && previous.MetadataKey == now.MetadataKey;
        var previousPosition = previous.PositionMs + (previous.Playing ? Math.Max(0, now.PositionAt - previous.PositionAt) * previous.Rate : 0);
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
                Liked = refining ? old.Liked : null,
                UpNextShown = refining && old.UpNextShown,
                Banner = refining ? old.Banner : null,
            };
            // Seeking to the start also re-arms up-next, but shouldn't fire the sleep timer.
            if (replay && _sleepEndOfSong && _sleepPlayback == old.Playback) _sleepPlayback = _track.Playback;
            _lyricsCts?.Cancel();
            _nextSong = null;
            if (!refining) _lastLikedMessage = null;
            if (!refining) _songStarted = DateTime.UtcNow;
        }
        var track = _track;
        var connected = now.IsPear && !previous.IsPear;
        if (!now.IsPear || !now.Playing || (changed && !refining)) _testCancel?.Cancel();
        WatchMix();
        UpdateVolumePlayer(now, changed && !refining, publish: false);
        if (connected || (now.IsPear && ((changed && !refining) || (now.Playing && !previous.Playing)))) _ = _volume.RefreshAsync(connected ? 12 : 0);
        SendSong();

        if (changed)
        {
            _lyricsKey = now.Key;
            _ = LoadLyricsAsync(now, track, refining);
            if (_fix is { IsShown: true }) _ = LoadCandidatesAsync(_fix);
            if (now.IsPear)
            {
                _ = RefreshLikedAsync(track);
                _ = RefreshNextAsync(track);
                if (identified == null) _ = IdentifyAsync(track);
                else
                {
                    _ = RememberSongAsync(track, identified);
                    _ = LoadSharpArtAsync(track, identified);
                }
            }
            RefreshQueues();
            if (_panel is { IsShown: true }) _ = SendRelatedAsync(_panel);
            if (!refining && !replay && !string.IsNullOrEmpty(now.Title)) PopToast();
        }
        // Check the lyrics clock against Pear right after the moments drift can start: new song, resume, seek.
        var resumed = now.Playing && !_wasPlaying;
        if (resumed || changed || previous.Rate != now.Rate) ScheduleDrift();
        _wasPlaying = now.Playing;
        _pausedSince = now.Playing || string.IsNullOrEmpty(now.Title) ? null : _pausedSince ?? DateTime.UtcNow;
        _silentSince = now.Playing ? null : _silentSince ?? DateTime.UtcNow;
        // Playing again: the game caption comes back at once, not at the next tick.
        if (now.Playing && _captionSilent) { _captionSilent = false; ArrangeCaption(); }
        UpdateTooltip(Meter.Last);
    }

    void SendSong()
    {
        var now = Media.Current;
        var sharp = _track.Sharp;
        _lastSongMessage = new
        {
            type = "song",
            playback = _track.Playback,
            title = now.Title,
            artist = now.Artist,
            album = now.Album,
            art = sharp?.Full ?? now.Art,
            smallArt = sharp?.Small ?? now.SmallArt,
            duration = now.DurationMs,
            position = now.PositionMs,
            at = now.PositionAt,
            playing = now.Playing,
            rate = now.Rate,
            isPear = now.IsPear,
            pearVolume = _volume.IsPear,
            palette = now.Art == null && sharp != null ? sharp.Palette : now.Palette,
        };
        Broadcast(_lastSongMessage);
    }

    // ---- safety net for the lyrics clock: compare with Pear's own clock every few seconds ----
    bool _driftBusy, _wasPlaying;
    int _clockRevision;

    void ScheduleDrift()
    {
        var revision = ++_clockRevision;
        if (!Media.Current.IsPear || !Media.Current.Playing) return;
        var age = (DateTime.UtcNow - _songStarted).TotalSeconds;
        UiThread.After(TimeSpan.FromSeconds(Math.Clamp(8.1 - age, 3, 8.1)), () =>
        {
            if (!_quitting && revision == _clockRevision) _ = CheckDriftAsync();
        });
    }

    /// <summary>
    /// Pear's clock is only trusted when it is clearly consistent: the song has been playing a while (around a song
    /// change Pear reports the old song's time with the new title), two readings 1.5 s apart move forward by about
    /// 1.5 s at normal speed. Large corrections also require two exact video ids.
    /// </summary>
    async Task CheckDriftAsync()
    {
        var track = _track;
        var now = Media.Current;
        if (_driftBusy || !now.IsPear || !now.Playing || string.IsNullOrEmpty(now.Title)) return;
        if (DateTime.UtcNow - _songStarted < TimeSpan.FromSeconds(8)) return;
        var revision = _clockRevision;
        _driftBusy = true;
        try
        {
            var a = await Pear.ProgressAsync();
            if (!Current(track) || revision != _clockRevision) return;
            var oursA = Media.ClockPosition();
            await Task.Delay(1500);
            var b = await Pear.ProgressAsync();
            var oursB = Media.ClockPosition();
            if (a is not { Paused: false } pa || b is not { Paused: false } pb) return;
            if (!Current(track) || revision != _clockRevision || !Media.Current.Playing) return;
            if (pb.VideoId != null && pb.VideoId != Media.Current.VideoId)
            {
                _ = IdentifyAsync(track);
                return;
            }
            if (!string.Equals(pa.Title, now.Title, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(pb.Title, now.Title, StringComparison.OrdinalIgnoreCase) || pa.VideoId != pb.VideoId) return;
            var step = pb.ElapsedSeconds - pa.ElapsedSeconds;
            if (pa.ElapsedSeconds < 0 || step <= 0 || Math.Abs(step - 1.5 * now.Rate) > 1.5) return; // Pear's clock itself jumped (song change, seek): not now
            // Pear counts whole seconds: its real position is in [s, s+1)
            var diffA = oursA - (pa.ElapsedSeconds * 1000 + 500);
            var diffB = oursB - (pb.ElapsedSeconds * 1000 + 500);
            if (Math.Abs(diffA - diffB) > 1200) return;              // not consistent
            var diff = (diffA + diffB) / 2;
            if (Math.Abs(diff) < 1300) return;
            if (Math.Abs(diff) > 30000 && (string.IsNullOrEmpty(now.VideoId) || pb.VideoId != now.VideoId ||
                now.DurationMs <= 0 || pb.ElapsedSeconds * 1000 > now.DurationMs)) return;
            Log.Write($"lyrics clock off by {diff / 1000:0.0}s, corrected");
            Media.Correct(oursB - diffB);
        }
        catch (Exception) { }
        finally { _driftBusy = false; }
    }

    // ---- sharp cover: Windows hands over a small thumbnail; Pear knows the full-size image ----
    static double DurationMs(PearClient.SongRef song)
    {
        double seconds = 0;
        foreach (var part in (song.Duration ?? "").Split(':'))
        {
            if (!int.TryParse(part, out var n) || n < 0) return 0;
            seconds = seconds * 60 + n;
        }
        return seconds * 1000;
    }

    static bool Matches(NowPlaying now, PearClient.SongRef song)
    {
        var title = LyricsConvert.NormalizeTitle(now.Title);
        if (title.Length == 0 || title != LyricsConvert.NormalizeTitle(song.Title)) return false;
        var a = LyricsConvert.NormalizeArtists(now.Artist);
        var b = LyricsConvert.NormalizeArtists(song.Artist);
        if (a.Length > 0 && b.Length > 0 && a[0] == b[0]) return true;
        var duration = DurationMs(song);
        if (now.DurationMs <= 0 || duration <= 0 || Math.Abs(now.DurationMs - duration) > 3000) return false;
        // Co-credits may be in a different order. A missing or slightly misspelled
        // credit needs a second stable id as well as a matching running time.
        if (a.Length == 0 || b.Length == 0 || a.Intersect(b).Any()) return true;
        // The lyric ranker also awards .85 for a one-letter substring. Don't
        // accept such a coincidence as a recording match.
        return a.Any(x => b.Any(y => Math.Min(x.Length, y.Length) >= 5 && Math.Abs(x.Length - y.Length) <= 1
            && LyricsConvert.Match(x, y) >= .8));
    }

    async Task IdentifyAsync(TrackContext track, bool recheck = false)
    {
        // Pear can lag Windows at a skip. Share the validated id with lyrics,
        // history and cover art, including when only the recording changed.
        var probe = ++track.Probe;
        string? candidate = null;
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(i == 0 ? (recheck ? 450 : 80) : i < 7 ? 400 : 1500);
            if (!Current(track) || probe != track.Probe) return;
            var info = await Pear.CurrentSongAsync();
            if (!Current(track) || probe != track.Probe) return;
            var now = Media.Current;
            if (info == null || !Matches(now, info)) { candidate = null; continue; }
            var first = LyricsConvert.NormalizeArtists(now.Artist).FirstOrDefault();
            if ((first == null || first != LyricsConvert.NormalizeArtists(info.Artist).FirstOrDefault()) && candidate != info.VideoId)
            {
                candidate = info.VideoId;
                continue;
            }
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
            if (track.Sharp != null) return;
            var src = info.Image;
            if (string.IsNullOrEmpty(src)) return;
            // YouTube Music cover URLs carry their size ("=w544-h544-..."); ask for a big one.
            var m = System.Text.RegularExpressions.Regex.Match(src, @"=w\d+-h\d+");
            if (!m.Success) return; // video thumbnails (i.ytimg.com) are 16:9 with bars: keep Windows' square one
            var url = src[..m.Index] + "=w1200-h1200-l90-rj";
            var token = track.Lifetime.Token;
            var art = await Task.Run(() => Artwork.SharpAsync(url, token), token);
            if (art == null || !Current(track)) return;
            track.Sharp = art;
            SendSong();
        }
        catch (OperationCanceledException) when (!Current(track)) { }
        catch (Exception ex) { Log.Write($"sharp cover: {ex.Message}"); }
    }

    // /like-state samples a reusable YTM button, without a video id. The
    // player can publish the new song before the button has caught up.
    async Task RefreshLikedAsync(TrackContext track, string reason = "song")
    {
        var request = ++track.LikeRequest;
        bool Valid() => Current(track) && request == track.LikeRequest;
        var started = Environment.TickCount64;
        var samples = new List<string>(4);
        foreach (var delay in new[] { 0, 450, 1350, 2400 })
        {
            if (delay > 0) await Task.Delay(delay);
            if (!Valid()) return;
            var liked = await Pear.GetLikedAsync();
            if (!Valid()) return;
            samples.Add($"{Environment.TickCount64 - started}ms={liked?.ToString() ?? "?"}");
            if (liked == null || liked == track.Liked) continue;
            track.Liked = liked;
            _lastLikedMessage = new { type = "liked", value = liked.Value };
            Broadcast(_lastLikedMessage);
        }
        Log.Write($"like: {reason} playback={track.Playback} video={Media.Current.VideoId ?? "?"} {string.Join(" ", samples)}");
    }

    public async Task LikeAsync()
    {
        if (!Media.Current.IsPear) return;
        var track = _track;
        var request = ++track.LikeRequest;
        var sent = await Pear.LikeAsync();
        if (Current(track) && request == track.LikeRequest)
            await RefreshLikedAsync(track, sent ? "click" : "failed");
    }

    void EnsurePear()
    {
        if (PearProcess.Updating)
        {
            _pearStartWanted = true;
            Notify("음악 앱을 새 버전으로 바꾸는 중이에요. 끝나면 바로 켤게요");
            return;
        }
        var launching = !PearProcess.IsRunning();
        // A newer Pear is downloaded and Pear is closed: install it first, then start the new one.
        if (launching && UpdatePearBeforeStart()) return;
        if (launching)
        {
            _volume.Player(false, false, false);
            _volume.Reset(starting: true);
        }
        PearProcess.EnsureRunning(S.PearHidden);
        if (launching || Pear.Connection.Current != PearState.Connected) Pear.Connection.RefreshProcess(launching);
        UpdateVolumePlayer(Media.Current);
    }

    /// <summary>Playback commands shared by every screen.</summary>
    public bool HandlePlayback(string type, JsonElement msg)
    {
        string Source() => msg.TryGetProperty("page", out var page) && page.GetString() is
            ("widget" or "island" or "home" or "panel" or "lyricswin" or "strip" or "menu" or "fix" or "settings") and string name ? name : "page";
        switch (type)
        {
            case "toggle": _ = Media.TogglePlayAsync(); return true;
            case "next": _ = Media.NextAsync(); return true;
            case "prev": _ = Media.PreviousAsync(); return true;
            case "seek":
                if (_probe != null) { _probe = null; WatchMix(); }
                _ = Media.SeekAsync(msg.GetProperty("ms").GetDouble());
                ScheduleDrift();
                return true;
            case "lyricsNudge":
                if (msg.GetProperty("revision").GetInt32() == _lyricsRevision)
                    NudgeOffset(msg.GetProperty("delta").GetDouble(), flash: true);
                return true;
            case "volumeStep" when msg.TryGetProperty("d", out var d) && d.TryGetInt32(out var step): _ = NudgeVolumeAsync(step, flash: true, source: Source() + ".keys"); return true;
            case "volume": _ = SetVolumeAsync(msg.GetProperty("value").GetInt32(), !msg.TryGetProperty("live", out var live) || !live.GetBoolean(), Source() + ".bar"); return true;
            case "like": _ = LikeAsync(); return true;
            case "outputs": _ = RefreshOutputsAsync(msg.TryGetProperty("open", out var oopen) && oopen.ValueKind == JsonValueKind.True); return true;
            case "output":
                _ = SetOutputAsync(msg.TryGetProperty("id", out var oid) && oid.ValueKind == JsonValueKind.String ? oid.GetString() : null);
                return true;
            case "outputRestart": _ = RestartPearForOutputAsync(); return true;
            case "outputSettings": Shell.Open("ms-settings:apps-volume"); return true;
            case "mute": _ = ToggleMuteAsync(Source() + (msg.TryGetProperty("key", out _) ? ".keys" : ".mute")); return true;
        }
        return false;
    }
}
