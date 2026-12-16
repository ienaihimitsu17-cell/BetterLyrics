using System.Diagnostics;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Flow.Services;

/// <summary>What is playing right now. Position is "PositionMs at PositionAt"; screens move it forward themselves.</summary>
internal sealed record NowPlaying(
    string Title,
    string Artist,
    string Album,
    double DurationMs,
    double PositionMs,
    long PositionAt,      // unix ms when PositionMs was true
    bool Playing,
    string? Art,          // https://flow.art/... or null
    string[] Palette,     // three colours from the cover (top, middle, darkened bottom)
    string Source,
    bool IsPear,
    string? VideoId = null,
    string? SmallArt = null)
{
    public static readonly string[] DefaultPalette = ["#E2553F", "#A83273", "#4A2384"];
    public static readonly NowPlaying Empty = new("", "", "", 0, 0, 0, false, null, DefaultPalette, "", false);
    public double Rate { get; init; } = 1;
    // Hold the clock/cache identity stable if Windows fills in the album later.
    public string? InitialAlbum { get; init; }
    public string MetadataKey => $"{Source}\u0001{Key}\u0001{InitialAlbum ?? Album}";
    public string RecordingKey => $"{MetadataKey}\u0001{VideoId}";
    // Existing hand picks and timing corrections are stored by title and artist.
    public string? OriginalKey { get; init; }
    public string Key => OriginalKey ?? $"{Title}\u0001{Artist}";
}

/// <summary>
/// Reads the Windows media session (the same thing the volume flyout shows). Pear is preferred when it
/// is playing; any other player still works. Raises <see cref="Changed"/> on the UI thread.
/// </summary>
internal sealed class MediaService
{
    public const string PearAppId = "com.github.th-ch.youtube-music";

    GlobalSystemMediaTransportControlsSessionManager? _manager;
    GlobalSystemMediaTransportControlsSession? _session;
    int _selection, _published;
    // The worker can already see a different session (even of the same app) while
    // the user is still looking at the previous one.
    GlobalSystemMediaTransportControlsSession? CommandSession()
    {
        var session = _session;
        try { return Volatile.Read(ref _selection) == _published && session?.SourceAppUserModelId == Current.Source ? session : null; }
        catch (Exception) { return null; }
    }
    CancellationTokenSource? _cover;
    IRandomAccessStreamReference? _thumbnail;
    int _coverGeneration, _identifiedCover, _appliedCover;
    bool _stopped;
    readonly SemaphoreSlim _refreshGate = new(1, 1);
    int _refreshQueued, _metadataQueued;

    public NowPlaying Current { get; private set; } = NowPlaying.Empty;
    public event Action<NowPlaying>? Changed;
    public event Action? MetadataChanged;
    public event Action? ArtworkChanged;

    public NowPlaying Identify(string videoId)
    {
        // An unknown id becoming known is still the same playback. A different
        // known id invalidates Windows artwork even if all displayed tags match.
        if (Current.VideoId != null && videoId != Current.VideoId)
        {
            // Windows can publish the new thumbnail before Pear resolves the id.
            // Keep that request (even when two recordings share an album image).
            if (_coverGeneration == _identifiedCover)
            {
                _thumbnail = null;
                LoadCover(null);
            }
            if (_appliedCover != _coverGeneration)
                Current = Current with { Art = null, SmallArt = null, Palette = NowPlaying.DefaultPalette };
        }
        _identifiedCover = _coverGeneration;
        return Current = Current with { VideoId = videoId };
    }

    void Publish(NowPlaying now, bool metadata, IRandomAccessStreamReference? thumb)
    {
        if (_stopped) return;
        if (now == NowPlaying.Empty) { _tlKey = ""; _modelPlaying = false; _modelPos = 0; }
        else
        {
            // A late album field enriches the display without resetting the clock,
            // playback instance, sleep timer or the in-flight recording search.
            if (now.Source == Current.Source && now.Key == Current.Key &&
                (now.Album == Current.Album || now.Album.Length == 0 || Current.Album.Length == 0))
                now = now with { Album = now.Album.Length == 0 ? Current.Album : now.Album,
                    InitialAlbum = Current.InitialAlbum ?? Current.Album };
            var (pos, at) = Track(now.MetadataKey, now.Playing, now.PositionMs, now.PositionAt, now.Rate, now.DurationMs);
            now = now with { PositionMs = pos, PositionAt = at };
        }
        var same = now.MetadataKey == Current.MetadataKey;
        // MediaPropertiesChanged may replace an existing placeholder. Avoid opening
        // Pear's stream on every timeline event just because WinRT wrapped it again.
        var replacement = thumb != null && (metadata || _thumbnail == null ||
            !now.IsPear && !ReferenceEquals(thumb, _thumbnail));
        if (!same || replacement) _thumbnail = thumb;
        if (same) now = now with
        {
            VideoId = Current.VideoId, Art = Current.Art, SmallArt = Current.SmallArt, Palette = Current.Palette,
        };
        if (now != Current)
        {
            Current = now;
            Changed?.Invoke(now);
        }
        if (!same || replacement) LoadCover(thumb);
        // Two recordings may have identical displayed metadata.
        if (metadata && same && now.IsPear) MetadataChanged?.Invoke();
    }

    void LoadCover(IRandomAccessStreamReference? thumb)
    {
        var generation = ++_coverGeneration;
        _cover?.Cancel();
        _cover?.Dispose();
        _cover = null;
        if (thumb == null || _stopped) return;
        var token = (_cover = new()).Token;
        _ = Task.Run(async () =>
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var art = await Artwork.ThumbnailAsync(thumb, token);
                if (art == null || token.IsCancellationRequested) return;
                UiThread.Run(() =>
                {
                    if (token.IsCancellationRequested || generation != _coverGeneration) return;
                    _appliedCover = generation;
                    if (art.Full == Current.Art) return;
                    // Merge into the latest sample, preserving seeks, pause and resolved video id.
                    Current = Current with { Art = art.Full, SmallArt = art.Small, Palette = art.Palette };
                    Log.Trace($"media: cover {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms");
                    ArtworkChanged?.Invoke();
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Log.Write($"cover read failed: {ex.Message}"); }
        }, token);
    }

    public void Stop()
    {
        _stopped = true;
        LoadCover(null);
    }

    public static string ArtFolder { get; } = Directory.CreateDirectory(Path.Combine(FlowPaths.Root, "art")).FullName;

    public MediaService() { }

    public async Task StartAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        if (_stopped) return;
        _manager.SessionsChanged += (_, _) => QueueRefresh(pickSession: true);
        _manager.CurrentSessionChanged += (_, _) => QueueRefresh(pickSession: true);
        QueueRefresh(pickSession: true);
    }

    void PickSession()
    {
        if (_manager == null) return;
        var sessions = _manager.GetSessions();
        // The player the user picked (따라갈 플레이어) while it is there; else Pear first (it is our music app);
        // unless "Pear만 읽기" is on, then whatever Windows calls current.
        var preferred = FlowSettings.Current.PreferredPlayer;
        var chosen = string.IsNullOrEmpty(preferred) ? null : sessions.FirstOrDefault(s => s.SourceAppUserModelId == preferred);
        var pear = sessions.FirstOrDefault(s => s.SourceAppUserModelId.Contains(PearAppId, StringComparison.OrdinalIgnoreCase));
        var next = chosen ?? (FlowSettings.Current.PearOnly ? pear : pear ?? _manager.GetCurrentSession() ?? sessions.FirstOrDefault());
        if (ReferenceEquals(next, _session)) return;

        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMetadata;
            _session.PlaybackInfoChanged -= OnSessionEvent;
            _session.TimelinePropertiesChanged -= OnSessionEvent;
        }
        Interlocked.Increment(ref _selection);
        _session = next;
        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnMetadata;
            _session.PlaybackInfoChanged += OnSessionEvent;
            _session.TimelinePropertiesChanged += OnSessionEvent;
            Log.Write($"media session: {_session.SourceAppUserModelId}");
        }
    }

    void OnMetadata(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        Interlocked.Exchange(ref _metadataQueued, 1);
        QueueRefresh(pickSession: false);
    }

    void OnSessionEvent(GlobalSystemMediaTransportControlsSession sender, object args) => QueueRefresh(pickSession: false);

    /// <summary>The player Flow follows right now (its Windows app id), or "".</summary>
    public string SessionId => _session?.SourceAppUserModelId ?? "";

    /// <summary>Every player Windows knows of right now, with a readable name.</summary>
    public IReadOnlyList<(string Id, string Name, bool Playing)> Players()
    {
        if (_manager == null) return [];
        var list = new List<(string, string, bool)>();
        foreach (var s in _manager.GetSessions())
        {
            var id = s.SourceAppUserModelId;
            bool playing;
            try { playing = s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
            catch (Exception) { playing = false; }
            list.Add((id, PlayerName(id), playing));
        }
        return list;
    }

    /// <summary>"Spotify.exe" → "Spotify", Pear → "YouTube Music (Pear)", browsers by name.</summary>
    public static string PlayerName(string id)
    {
        var low = id.ToLowerInvariant();
        if (low.Contains(PearAppId)) return "YouTube Music (Pear)";
        if (low.Contains("spotify")) return "Spotify";
        if (low.Contains("chrome")) return "Chrome";
        if (low.Contains("msedge")) return "Edge";
        if (low.Contains("firefox")) return "Firefox";
        if (low.Contains("whale")) return "Whale";
        if (low.Contains("zunemusic") || low.Contains("media.player")) return "미디어 플레이어";
        if (low.Contains("applemusic") || low.Contains("itunes")) return "Apple Music";
        if (low.Contains("melon")) return "멜론";
        var name = id.Split('!')[0].Split('\\').Last();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        var dot = name.LastIndexOf('.');
        if (dot > 0 && dot < name.Length - 1 && name.Contains('_')) name = name[..name.IndexOf('_')];
        return name.Length > 0 ? name : id;
    }

    /// <summary>Choose the player again (after 따라갈 플레이어 changed).</summary>
    public void Repick() => QueueRefresh(pickSession: true);

    void QueueRefresh(bool pickSession)
    {
        if (pickSession) Interlocked.Exchange(ref _pickQueued, 1);
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(40); // events arrive in bursts; read once
            await _refreshGate.WaitAsync();
            try
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                if (Interlocked.Exchange(ref _pickQueued, 0) == 1) PickSession();
                var metadata = Interlocked.Exchange(ref _metadataQueued, 0) != 0;
                var started = Stopwatch.GetTimestamp();
                var selection = _selection;
                var (now, thumb) = await ReadAsync();
                var tags = Stopwatch.GetElapsedTime(started);
                UiThread.Run(() =>
                {
                    if (selection != Volatile.Read(ref _selection)) return;
                    _published = selection;
                    if (now.MetadataKey != Current.MetadataKey) Log.Trace($"media: tags {tags.TotalMilliseconds:0}ms");
                    Publish(now, metadata, thumb);
                });
            }
            catch (Exception ex) { Log.Write($"media read failed: {ex.Message}"); }
            finally { _refreshGate.Release(); }
        });
    }
    int _pickQueued;

    async Task<(NowPlaying, IRandomAccessStreamReference?)> ReadAsync()
    {
        var s = _session;
        if (s == null) return (NowPlaying.Empty, null);

        var props = await s.TryGetMediaPropertiesAsync();
        var playback = s.GetPlaybackInfo();
        var timeline = s.GetTimelineProperties();
        if (props == null || string.IsNullOrWhiteSpace(props.Title)) return (NowPlaying.Empty, null);

        var playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var duration = (timeline.EndTime - timeline.StartTime).TotalMilliseconds;
        var artist = string.IsNullOrWhiteSpace(props.Artist) ? props.AlbumArtist : props.Artist;
        var now = new NowPlaying(ExternalText.Decode(props.Title), ExternalText.Decode(artist) ?? "", ExternalText.Decode(props.AlbumTitle) ?? "", Math.Max(0, duration),
            (timeline.Position - timeline.StartTime).TotalMilliseconds, timeline.LastUpdatedTime.ToUnixTimeMilliseconds(),
            playing, null, NowPlaying.DefaultPalette, s.SourceAppUserModelId, s.SourceAppUserModelId.Contains(PearAppId, StringComparison.OrdinalIgnoreCase));
        if (now.Title != props.Title || now.Artist != (artist ?? ""))
            now = now with { OriginalKey = $"{props.Title}\u0001{artist}" };
        if (playback?.PlaybackRate is double rate && rate > 0 && double.IsFinite(rate)) now = now with { Rate = rate };
        try { return (now, props.Thumbnail); }
        catch (Exception ex)
        {
            Log.Trace($"thumbnail unavailable: {ex.Message}");
            return (now, null);
        }
    }

    // ---- position model ----
    // Windows only gets a fresh position ("timeline") now and then. A play/pause event alone does NOT update it,
    // so reading Position + time since LastUpdatedTime after a pause would run ahead by the whole pause.
    // We keep our own clock: a new timeline sample resets it, play/pause events only start/stop it.
    string _tlKey = "";
    long _tlAt = -1;
    double _modelPos;
    long _modelAt;
    bool _modelPlaying;
    double _rate = 1;

    (double Pos, long At) Track(string key, bool playing, double tlPos, long tlAt, double rate, double duration)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        double pos;
        if (key != _tlKey || (tlAt > 0 && tlAt != _tlAt))
        {
            // a real sample from the player
            _tlKey = key;
            _tlAt = tlAt;
            var sampleAt = tlAt > 0 && tlAt <= now ? tlAt : now;
            pos = playing ? tlPos + (now - sampleAt) * rate : tlPos;
        }
        else
        {
            // only play/pause changed: continue from where our clock is
            pos = _modelPlaying ? _modelPos + (now - _modelAt) * _rate : _modelPos;
        }
        _modelPos = Bound(pos, duration);
        _rate = rate;
        _modelAt = now;
        _modelPlaying = playing;
        return (_modelPos, now);
    }

    /// <summary>Position right now by our clock.</summary>
    public double PositionNow() => Bound(ClockPosition(), Current.DurationMs);

    // A clamped end position would make two consistent drift samples appear to disagree.
    internal double ClockPosition() => _modelPlaying ? _modelPos + (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _modelAt) * _rate : _modelPos;
    static double Bound(double pos, double duration) => Math.Clamp(pos, 0, duration > 0 ? duration : double.MaxValue);

    /// <summary>Puts the clock right (Pear reported a clearly different position, e.g. after an ad or a seek in Pear).</summary>
    public void Correct(double positionMs)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _modelPos = Bound(positionMs, Current.DurationMs);
        _modelAt = now;
        Current = Current with { PositionMs = _modelPos, PositionAt = now };
        Changed?.Invoke(Current);
    }

    /// <summary>Picks the session again (after "Pear만 읽기" changed).</summary>
    public void Refresh() => QueueRefresh(pickSession: true);

    public bool IsPaused
    {
        get
        {
            try
            {
                var session = CommandSession();
                if (session == null || session.SourceAppUserModelId != Current.Source) return false;
                return session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;
            }
            catch (Exception) { return false; } // a disappearing session is not a pause confirmation
        }
    }

    public async Task PauseAsync()
    {
        var session = CommandSession();
        try
        {
            if (session == null || session.SourceAppUserModelId != Current.Source || IsPaused) return;
            if (!await session.TryPauseAsync()) Log.Write("sleep timer: pause was not accepted");
        }
        catch (Exception ex) { Log.Write($"sleep timer: pause failed: {ex.Message}"); }
    }

    public async Task TogglePlayAsync() { if (CommandSession() is { } session) await session.TryTogglePlayPauseAsync(); }
    public async Task NextAsync() { if (CommandSession() is { } session) await session.TrySkipNextAsync(); }
    public async Task PreviousAsync() { if (CommandSession() is { } session) await session.TrySkipPreviousAsync(); }
    int _seek;
    public async Task SeekAsync(double ms)
    {
        var session = CommandSession();
        var request = ++_seek;
        var key = Current.MetadataKey;
        try
        {
            if (session != null)
            {
                var target = session.GetTimelineProperties().StartTime + TimeSpan.FromMilliseconds(Bound(ms, Current.DurationMs));
                if (await session.TryChangePlaybackPositionAsync(target.Ticks)) return;
            }
        }
        catch (Exception ex) { Log.Trace($"seek: {ex.Message}"); }
        // Roll back the optimistic WebView seek even when Windows sends no event.
        if (request == _seek && session == CommandSession() && key == Current.MetadataKey)
        {
            Changed?.Invoke(Current);
            Refresh();
        }
    }
}
