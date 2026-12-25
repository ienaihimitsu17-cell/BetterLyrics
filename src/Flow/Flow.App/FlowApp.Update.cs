using Flow.Surfaces;
using Flow.Services;

namespace Flow;

// Checking for and fetching new versions (Settings › 정보, tray). Installing happens at the next start.
internal sealed partial class FlowApp
{
    System.Threading.Timer? _updateTimer;
    CancellationTokenSource? _updateCts;
    string _updateState = "idle"; // idle · checking · latest · downloading · ready · failed (check) · downloadFailed · installFailed · dev
    double _updateProgress;
    string? _updateLatest;
    bool _updateToastShown;

    void StartUpdates()
    {
        if (!Updater.Enabled) _updateState = "dev";
        else
        {
            Updater.Cleanup();
            if (Updater.Ready() is { } ready) { _updateState = "ready"; _updateLatest = ready.ToString(); _updateNotes = Updater.ReadyNotes(); }
        }
        // First look a little after start (not while Flow and Pear are busy starting), then every hour,
        // and when the main menu or settings open after a while. Pear is kept up to date also by a Flow
        // that doesn't update itself (a local build).
        _updateTimer = new System.Threading.Timer(_ => UiThread.Run(() => CheckUpdatesNow()),
            null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(1));
    }

    DateTime _lastUpdateCheck = DateTime.MinValue;

    void CheckUpdatesNow()
    {
        if (_quitting || !S.CheckUpdates) return;
        _lastUpdateCheck = DateTime.UtcNow;
        if (Updater.Enabled) _ = CheckUpdateAsync(manual: false);
        _ = CheckPearUpdateAsync(manual: false);
    }

    /// <summary>The main menu or settings opened: look again if the last look is a while ago.</summary>
    void CheckUpdatesSoon()
    {
        // Not while Flow is still starting (the timer's first look comes at 2 minutes).
        if (DateTime.UtcNow - _lastUpdateCheck >= TimeSpan.FromMinutes(15) && _updatesStarted.Elapsed > TimeSpan.FromMinutes(2)) CheckUpdatesNow();
    }

    readonly System.Diagnostics.Stopwatch _updatesStarted = System.Diagnostics.Stopwatch.StartNew();

    // A version whose download failed: automatic looks retry it after 6 h, then 24 h (a manual look at once).
    string? _failedVersion;
    int _failedTimes;
    DateTime _failedAt;
    bool RetryLater(Version v) => _failedVersion == v.ToString() &&
        DateTime.UtcNow - _failedAt < TimeSpan.FromHours(_failedTimes >= 2 ? 24 : 6);

    object UpdateStatus() => new
    {
        type = "update",
        state = _updateState,
        current = Updater.Current.ToString(),
        latest = _updateLatest,
        progress = Math.Round(_updateProgress * 100),
        notes = _updateState == "ready" ? _updateNotes : [],
        // "다음에 켤 때" was chosen for this version in the main menu: no popover, only the dot on the gear.
        dismissed = _updateLatest != null && S.UpdateDismissed == _updateLatest,
        // minutes since the last look (settings shows "3분 전 확인")
        checkedAt = _lastUpdateCheck == DateTime.MinValue ? (long?)null : new DateTimeOffset(_lastUpdateCheck).ToUnixTimeMilliseconds(),
    };

    string[] _updateNotes = [];

    public void PushUpdateTo(WebSurface to)
    {
        to.Post(UpdateStatus());
        CheckUpdatesSoon();
    }

    void PushUpdate()
    {
        var status = UpdateStatus();
        if (_settings is { Presented: true }) _settings.Post(status);
        if (_home is { Presented: true }) _home.Post(status);
    }

    /// <summary>"다음에 켤 때" in the main menu: no popover for this version (it installs at the next start).</summary>
    void UpdateLater(string? version)
    {
        if (string.IsNullOrEmpty(version) || version != _updateLatest) return;
        S.UpdateDismissed = version;
        FlowSettings.Save();
        Log.Write($"update: {version} postponed to the next start");
        PushUpdate();
    }

    async Task CheckUpdateAsync(bool manual)
    {
        if (_updateBusy || _updateState is "checking" or "downloading")
        {
            if (manual) PushUpdate(); // already looking: the screen just shows where it is
            return;
        }
        if (!Updater.Enabled)
        {
            _updateState = "dev";
            PushUpdate();
            return;
        }
        // A downloaded update doesn't stop the look: a newer one replaces it. Meanwhile the menu
        // keeps offering the one that is ready (no flicker of the update bubble).
        var quiet = !manual && Updater.Ready() != null;
        _updateCts?.Cancel();
        var cts = _updateCts = new CancellationTokenSource();
        _updateBusy = true;
        if (!quiet)
        {
            _updateState = "checking";
            PushUpdate();
        }
        try
        {
            var release = await Updater.LatestAsync(cts.Token);
            if (_quitting) return;
            if (release == null || release.Version <= Updater.Current)
            {
                if (Updater.Ready() is { } waiting) KeepReady(waiting);
                else { _updateState = "latest"; _updateLatest = release?.Version.ToString(); }
                return;
            }
            if (Updater.Ready() == release.Version) { KeepReady(release.Version); return; }
            // A version that failed to install twice waits for a manual check (or a newer version).
            if (!manual && Updater.Skipped == release.Version) { if (!quiet) _updateState = "installFailed"; return; }
            if (manual) Updater.Unskip();
            if (!manual && RetryLater(release.Version))
            {
                if (Updater.Ready() is { } waiting) KeepReady(waiting); else _updateState = "downloadFailed";
                return;
            }
            if (!quiet)
            {
                _updateLatest = release.Version.ToString();
                _updateState = "downloading";
            }
            _updateProgress = 0;
            if (!quiet) PushUpdate();
            var lastPush = 0.0;
            var progress = new Progress<double>(p =>
            {
                _updateProgress = p;
                if (!quiet && (p - lastPush >= 0.05 || p >= 1)) { lastPush = p; PushUpdate(); }
            });
            var ok = await Updater.DownloadAsync(release, progress, cts.Token);
            if (_quitting) return;
            if (!ok)
            {
                _failedTimes = _failedVersion == release.Version.ToString() ? _failedTimes + 1 : 1;
                _failedVersion = release.Version.ToString();
                _failedAt = DateTime.UtcNow;
            }
            if (!ok && Updater.Ready() is { } older)
            {
                // The newer one didn't come down; the one already downloaded still installs.
                KeepReady(older);
                return;
            }
            _updateState = ok ? "ready" : "downloadFailed";
            _updateLatest = release.Version.ToString();
            _updateNotes = ok ? Updater.ReadyNotes() : [];
            if (ok && !_updateToastShown)
            {
                _updateToastShown = true;
                Notify($"Flow {release.Version} 업데이트를 받았어요 · 다음에 켤 때 적용돼요 (설정 › 일반에서 바로 적용)");
            }
        }
        catch (OperationCanceledException) { if (Updater.Ready() is { } waiting) KeepReady(waiting); else _updateState = "idle"; }
        catch (Exception ex)
        {
            Log.Write($"update: check failed: {ex.Message}");
            if (Updater.Ready() is { } waiting) KeepReady(waiting); else _updateState = "failed";
        }
        finally
        {
            _updateBusy = false;
            if (!_quitting) PushUpdate();
        }
    }

    bool _updateBusy;

    /// <summary>The downloaded update stays the one offered (version and notes in the menu's bubble).</summary>
    void KeepReady(Version ready)
    {
        _updateState = "ready";
        _updateLatest = ready.ToString();
        _updateNotes = Updater.ReadyNotes();
    }

    void UpdateNow()
    {
        if (PearProcess.Updating) { Notify("음악 앱을 업데이트하는 중이에요. 끝나면 다시 눌러 주세요"); PushUpdate(); return; }
        if (Updater.Ready() == null || !Updater.StartNow())
        {
            _updateState = "installFailed";
            PushUpdate();
            return;
        }
        Log.Write("update: installing now at the user's request");
        Quit(relaunch: true); // Pear keeps playing; the installer starts Flow again
    }

    void StopUpdates()
    {
        _updateTimer?.Dispose();
        _updateCts?.Cancel();
    }
}
