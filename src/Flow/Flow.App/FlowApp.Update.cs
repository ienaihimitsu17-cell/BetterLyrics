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
        // First look a little after start (not while Flow and Pear are busy starting), then every 6 hours.
        // Pear is kept up to date also by a Flow that doesn't update itself (a local build).
        _updateTimer = new System.Threading.Timer(_ => UiThread.Run(() =>
        {
            if (_quitting || !S.CheckUpdates) return;
            if (Updater.Enabled) _ = CheckUpdateAsync(manual: false);
            _ = CheckPearUpdateAsync(manual: false);
        }), null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(6));
    }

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
    };

    string[] _updateNotes = [];

    public void PushUpdateTo(WebSurface to) => to.Post(UpdateStatus());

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
        if (_updateState is "checking" or "downloading") return;
        if (!Updater.Enabled)
        {
            _updateState = "dev";
            PushUpdate();
            return;
        }
        if (_updateState == "ready" && !manual) return;
        _updateCts?.Cancel();
        var cts = _updateCts = new CancellationTokenSource();
        _updateState = "checking";
        PushUpdate();
        try
        {
            var release = await Updater.LatestAsync(cts.Token);
            if (_quitting) return;
            if (release == null || release.Version <= Updater.Current)
            {
                _updateState = Updater.Ready() != null ? "ready" : "latest";
                _updateLatest = release?.Version.ToString();
                return;
            }
            _updateLatest = release.Version.ToString();
            _updateNotes = release.Notes ?? [];
            if (Updater.Ready() == release.Version) { _updateState = "ready"; return; }
            // A version that failed to install twice waits for a manual check (or a newer version).
            if (!manual && Updater.Skipped == release.Version) { _updateState = "installFailed"; return; }
            if (manual) Updater.Unskip();
            _updateState = "downloading";
            _updateProgress = 0;
            PushUpdate();
            var lastPush = 0.0;
            var progress = new Progress<double>(p =>
            {
                _updateProgress = p;
                if (p - lastPush >= 0.05 || p >= 1) { lastPush = p; PushUpdate(); }
            });
            var ok = await Updater.DownloadAsync(release, progress, cts.Token);
            if (_quitting) return;
            _updateState = ok ? "ready" : "downloadFailed";
            if (ok && !_updateToastShown)
            {
                _updateToastShown = true;
                Notify($"Flow {release.Version} 업데이트를 받았어요 · 다음에 켤 때 적용돼요 (설정 › 정보에서 바로 적용)");
            }
        }
        catch (OperationCanceledException) { _updateState = "idle"; }
        catch (Exception ex)
        {
            Log.Write($"update: check failed: {ex.Message}");
            _updateState = "failed";
        }
        finally
        {
            if (!_quitting) PushUpdate();
        }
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
