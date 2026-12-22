using Flow.Services;

namespace Flow;

// Keeps Pear (the music app) up to date. A new build is fetched in the background and installed only
// while Pear is not in use: not playing for a while, no Pear window open, no sign-in or device change
// going on, and no music screen of Flow open. Then Pear closes, updates and starts again hidden.
internal sealed partial class FlowApp
{
    System.Threading.Timer? _pearUpdateTimer;
    CancellationTokenSource? _pearUpdateCts;
    string _pearUpdState = "idle"; // idle · none (no Pear) · checking · latest · downloading · waiting · installing · failed · installFailed
    string? _pearUpdLatest;
    double _pearUpdProgress;
    DateTime _pearBusyAt = DateTime.UtcNow; // last time Pear was seen in use (or not running)
    int _pearPostponed; // Pear would not close: stop trying after a few times until Flow starts again

    // Nothing loaded in Pear: a short quiet moment is enough. A paused song: wait much longer, because the
    // restart forgets it (Pear starts empty).
    static readonly TimeSpan PearIdleEmpty = TimeSpan.FromMinutes(2);
    static readonly TimeSpan PearIdlePaused = TimeSpan.FromMinutes(30);

    object PearUpdateStatus() => new
    {
        type = "pearUpdate",
        state = _pearUpdState,
        installed = PearUpdater.Installed() is { } v ? PearUpdater.Describe(v) : null,
        latest = _pearUpdLatest,
        progress = Math.Round(_pearUpdProgress * 100),
    };

    void PushPearUpdate()
    {
        if (_settings is { Presented: true }) _settings.Post(PearUpdateStatus());
    }

    void StartPearUpdates()
    {
        PearUpdater.Cleanup();
        if (PearUpdater.Ready() is { } ready) { _pearUpdState = "waiting"; _pearUpdLatest = PearUpdater.Describe(ready); }
        // Every 30 s: is a waiting update installable now? (cheap: no network)
        _pearUpdateTimer = new System.Threading.Timer(_ => UiThread.Run(() =>
        {
            if (!_quitting) _ = TryInstallPearUpdateAsync();
        }), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Pear is about to be started and a newer build is waiting: install it first and start the
    /// new Pear afterwards (hidden as usual). True when that took over the start.</summary>
    bool UpdatePearBeforeStart()
    {
        if (_pearUpdState == "installing" || PearProcess.Updating)
        {
            // Already installing (e.g. it started when Pear closed): start Pear when that is done.
            _pearStartWanted = true;
            Notify("음악 앱을 새 버전으로 바꾸는 중이에요. 끝나면 바로 켤게요");
            return true;
        }
        if (!S.CheckUpdates || PearUpdater.Ready() == null || _pearUpdState is "downloading") return false;
        Notify("음악 앱을 새 버전으로 바꾸는 중이에요. 끝나면 바로 켤게요");
        _pearStartWanted = true;
        _ = InstallThenStartPearAsync();
        return true;
    }

    async Task InstallThenStartPearAsync()
    {
        await TryInstallPearUpdateAsync();
        // Whatever happened (installed, failed, or not possible right now): Pear was asked for, start it.
        if (_pearStartWanted) StartPearAfterUpdate();
    }

    bool _pearStartWanted; // the user asked for Pear while it was being updated

    void StartPearAfterUpdate()
    {
        _pearStartWanted = false;
        if (_quitting || PearProcess.IsRunning()) return;
        _volume.Player(false, false, false);
        _volume.Reset(starting: true);
        PearProcess.EnsureRunning(S.PearHidden);
        Pear.Connection.RefreshProcess(true);
        UpdateVolumePlayer(Media.Current);
    }

    void StopPearUpdates()
    {
        _pearUpdateTimer?.Dispose();
        _pearUpdateCts?.Cancel();
    }

    async Task CheckPearUpdateAsync(bool manual)
    {
        if (_pearUpdState is "checking" or "downloading" or "installing") return;
        if (!PearProcess.Installed) { _pearUpdState = "none"; PushPearUpdate(); return; }
        _pearUpdateCts?.Cancel();
        var cts = _pearUpdateCts = new CancellationTokenSource();
        _pearUpdState = "checking";
        PushPearUpdate();
        try
        {
            var release = await PearUpdater.LatestAsync(cts.Token);
            if (_quitting) return;
            var installed = PearUpdater.Installed();
            if (release == null || installed == null || release.Version <= installed)
            {
                _pearUpdState = installed == null ? "none" : "latest";
                _pearUpdLatest = release == null ? null : PearUpdater.Describe(release.Version);
                return;
            }
            _pearUpdLatest = PearUpdater.Describe(release.Version);
            if (PearUpdater.Ready() == release.Version) { _pearUpdState = "waiting"; return; }
            if (!manual && PearUpdater.Skipped == release.Version) { _pearUpdState = "installFailed"; return; }
            if (manual) PearUpdater.Unskip();
            _pearUpdState = "downloading";
            _pearUpdProgress = 0;
            PushPearUpdate();
            var lastPush = 0.0;
            var progress = new Progress<double>(p =>
            {
                _pearUpdProgress = p;
                if (p - lastPush >= 0.05 || p >= 1) { lastPush = p; PushPearUpdate(); }
            });
            var ok = await PearUpdater.DownloadAsync(release, progress, cts.Token);
            if (_quitting) return;
            _pearUpdState = ok ? "waiting" : "failed";
        }
        catch (OperationCanceledException) { _pearUpdState = "idle"; }
        catch (Exception ex)
        {
            Log.Write($"pear update: check failed: {ex.Message}");
            _pearUpdState = "failed";
        }
        finally
        {
            if (!_quitting) PushPearUpdate();
        }
        if (_pearUpdState == "waiting") _ = TryInstallPearUpdateAsync();
    }

    /// <summary>Why Pear counts as "in use" right now (null: free to update).</summary>
    async Task<string?> PearInUseAsync()
    {
        if (Media.Current.IsPear && Media.Current.Playing) return "playing";
        if (_accountWaiting || _signingOut) return "signing in";
        if (_outputBusy) return "changing device";
        if (_repairing || _enablingApi) return "being repaired";
        // The music panel is opened to pick music; the home window can stay on screen all day, so it only
        // counts while the user is working in it.
        if (_panel is { Presented: true } || _home is { IsForeground: true }) return "music screen in use";
        if (PearUpdater.WindowShown()) return "Pear window open";
        // Playing while another player is the one Flow shows: Pear's own audio session tells.
        List<IPearSession> sessions = [];
        try
        {
            sessions = await Task.Run(Audio.PearSessions);
            if (sessions.Any(s => s.Active)) return "playing (session)";
        }
        catch (Exception) { }
        finally { foreach (var s in sessions) s.Dispose(); }
        return null;
    }

    static DateTime? PearStartedAt()
    {
        try { using var p = PearProcess.FindRunning(installedOnly: true); return p?.StartTime.ToUniversalTime(); }
        catch (Exception) { return null; }
    }

    async Task TryInstallPearUpdateAsync()
    {
        if (_quitting || _pearUpdState is "installing" or "downloading" or "checking" || PearProcess.Updating) return;
        var ready = PearUpdater.Ready();
        if (ready == null)
        {
            if (_pearUpdState == "waiting") { _pearUpdState = "latest"; PushPearUpdate(); }
            return;
        }
        if (!S.CheckUpdates || _pearPostponed >= 3) return;
        // Pear closed: nothing to interrupt. Otherwise it must have been unused for a while, counted from
        // the later of "last seen in use" and "started" (a Pear just launched is about to be used).
        if (PearProcess.IsRunning())
        {
            if (await PearInUseAsync() != null) { _pearBusyAt = DateTime.UtcNow; return; }
            if (_quitting || _pearUpdState is "installing") return;
            var since = PearStartedAt() is { } started && started > _pearBusyAt ? started : _pearBusyAt;
            var paused = Media.Current.IsPear && !string.IsNullOrEmpty(Media.Current.Title);
            if (DateTime.UtcNow - since < (paused ? PearIdlePaused : PearIdleEmpty)) return;
        }
        _pearUpdState = "installing";
        PushPearUpdate();
        Log.Write($"pear update: installing {PearUpdater.Describe(ready)} while Pear is idle");
        _repairing = true; // no "Pear is off" notices while it restarts on purpose
        _volume.Reset(starting: true);
        var ok = false;
        try
        {
            var result = await PearPlugins.UpdateAsync(Pear, PearUpdater.InstallPendingAsync, () => _quitting);
            if (result == null && !_quitting) _pearPostponed++;
            ok = result == true;
        }
        finally
        {
            _repairing = false;
            _pearBusyAt = DateTime.UtcNow;
            if (!_quitting)
            {
                Pear.Connection.RefreshProcess(true);
                _ = _volume.RefreshAsync(12);
                _pearUpdState = ok ? "latest" : PearUpdater.Ready() != null ? "waiting" : PearUpdater.Skipped == ready ? "installFailed" : "failed";
                if (ok) _pearUpdLatest = PearUpdater.Describe(ready);
                PushPearUpdate();
                PublishPearStatus();
                if (_pearStartWanted) StartPearAfterUpdate();
            }
        }
    }
}
