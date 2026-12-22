using System.Diagnostics;
using Flow.Services;

namespace Flow;

// One settled signal feeds both notices. The settings page can also ask for
// the latest measurement without changing the island's priority or lifetime.
internal sealed partial class FlowApp
{
    bool _repairing, _announced, _enablingApi;
    long _probeNext, _waitingSince;

    // Pear is running but not answering yet (a newly installed Pear can take well over the 15 s start
    // window on its first launch). Without music playing nothing else would ask again, so keep asking:
    // every 5 s for the first 2 minutes, then every 30 s. One cheap local request each time.
    void ProbePearWhileWaiting()
    {
        var state = Pear.Connection.Current;
        var waiting = state is PearState.Starting or PearState.Checking or PearState.Unresponsive or PearState.ApiError;
        var now = Environment.TickCount64;
        if (!waiting || _repairing || _enablingApi || _quitting) { _waitingSince = 0; return; }
        if (_waitingSince == 0) { _waitingSince = now; _probeNext = now + 5000; return; }
        if (now < _probeNext) return;
        _probeNext = now + (now - _waitingSince < 120_000 ? 5000 : 30_000);
        if (PearProcess.IsRunning()) _ = Pear.PingAsync();
    }
    Process? _pearWatch;

    object PanelConnection() => new
    {
        type = "pearStatus", state = Pear.Connection.Stable.ToString(), busy = _repairing,
    };

    object PearStatus()
    {
        var connection = Pear.Connection;
        string? version = null;
        var installed = PearProcess.Installed;
        if (installed)
        {
            try { version = FileVersionInfo.GetVersionInfo(PearProcess.ExecutablePath).FileVersion; }
            catch (Exception) { } // e.g. the executable is being updated
        }
        return new
        {
            type = "pearStatus", state = connection.Current.ToString(), busy = _repairing, enabling = _enablingApi,
            running = PearProcess.IsRunning(), installed, version,
            ok = connection.Current == PearState.Connected, ms = connection.ResponseMs,
            mixer = _sessions?.Mode == "session",
            issue = connection.LastIssue.ToString(), seconds = connection.IssueSeconds, ongoing = connection.Stable != PearState.Connected,
            at = connection.IssueAt == default ? null : connection.IssueAt.ToString("O"),
        };
    }

    void PublishPearStatus()
    {
        if (_panel is { Presented: true }) _panel.Post(PanelConnection());
        if (_settings is { Presented: true }) _settings.Post(PearStatus());
    }

    void PearSettled(PearState state)
    {
        if (_quitting) return;
        PublishPearStatus();
        if (state == PearState.Connected && Media.Current.IsPear && (_announced || _repairing || _track.Liked == null))
            _ = RefreshLikedAsync(_track, "connected");
        if (state == PearState.Connected) { OutputPearReady(); AccountPearReady(); }
        else if (state is PearState.NotInstalled or PearState.Stopped) AccountPearGone();
        if (state == PearState.Connected && _pearWatch == null)
        {
            // Idle Pear may have no media or mixer session to report its exit.
            var process = PearProcess.FindRunning();
            if (process != null)
            {
                _pearWatch = process;
                process.Exited += (_, _) => UiThread.Run(() =>
                {
                    if (_quitting || _pearWatch != process) return;
                    _pearWatch = null;
                    process.Dispose();
                    if (!_repairing) Pear.Connection.RefreshProcess();
                    // Pear closed (an old build quits when its window is closed): the moment to install
                    // a downloaded update, without waiting for the next check.
                    // With "Flow와 같이 켜고 끄기" the new Pear starts again (hidden) right after.
                    if (!_repairing && !PearProcess.Updating && PearUpdater.Ready() != null && S.CheckUpdates)
                    {
                        _pearStartWanted = S.PearWithFlow;
                        _ = InstallThenStartPearAsync();
                    }
                });
                try { process.EnableRaisingEvents = true; }
                catch (Exception) { process.Dispose(); _pearWatch = null; }
            }
        }
        if (_repairing) return;
        // Checking can be the only signal if an idle player never publishes a song.
        // Resolve it once on entry. No recurring connection probes.
        if (state is PearState.Checking or PearState.Starting) _ = Pear.PingAsync();
        if (state == PearState.Checking) return;
        var recovered = state == PearState.Connected;
        if (recovered && !_announced) return;
        var ms = recovered ? 2000 : state is PearState.Starting or PearState.Authorizing ? 5000 : 8500;
        FlashWhen(new { type = "flash", kind = "pear", state = state.ToString(), ms }, () =>
        {
            if (_quitting || _repairing || state != Pear.Connection.Current) return false;
            _announced = !recovered;
            return true;
        });
    }

    void PearAction(string? action)
    {
        switch (action)
        {
            case "enableConfirmed" when Pear.Connection.Current == PearState.ApiDisabled:
            case "start":
            case "reconnect": _ = RepairPearAsync(action); break;
            case "approval": OpenSettings("connect"); break;
            // The personal Pear (it has the endpoints Flow needs), not the upstream one.
            case "install": Shell.Open("https://github.com/ienaihimitsu17-cell/pear-desktop/releases/latest/download/Pear-Personal-Setup.exe"); break;
            case "logs": Shell.Open(FlowPaths.Logs); break;
            case "diagnose": DiagnoseVolume(); break;
            case "login": _ = StartLoginAsync(chooseAccount: false); break;
        }
    }

    async Task RepairPearAsync(string action)
    {
        if (_repairing || _quitting) return;
        _repairing = true;
        _enablingApi = action == "enableConfirmed";
        PublishPearStatus();
        try
        {
            var enable = action == "enableConfirmed";
            if (enable)
            {
                _testCancel?.Cancel();
                _volume.Reset(starting: true);
                if (!await PearPlugins.EnableApiAsync())
                {
                    Pear.Connection.RefreshProcess();
                    if (!_quitting && Screens.Available) Toast?.Pop(Screens.Roles().Work, S.ToastPosition, "API 서버를 켜지 못했어요. Pear 설정을 확인해 주세요.");
                    return;
                }
            }
            if (_quitting) return;
            var launch = !PearProcess.IsRunning() && PearProcess.Installed;
            if (launch && action == "start" && UpdatePearBeforeStart()) return;
            if (launch)
            {
                _volume.Player(false, false, false);
                _volume.Reset(starting: true);
                PearProcess.EnsureRunning(hidden: true);
            }
            if (Pear.Connection.Current != PearState.AccessDenied || launch || enable)
                Pear.Connection.RefreshProcess(launch || enable);
            await Pear.ReconnectAsync(() => _quitting);
            if (_quitting) return;
            UpdateVolumePlayer(Media.Current);
            if (Pear.Connection.Current == PearState.Connected)
            {
                if (_volume.IsPear) _ = _volume.RefreshAsync();
                if (_panel is { Presented: true }) RefreshPanel(_panel);
            }
        }
        catch (Exception ex) { Log.Write($"Pear reconnect failed ({ex.GetType().Name})"); }
        finally
        {
            _repairing = _enablingApi = false;
            if (!_quitting)
            {
                var state = Pear.Connection.Current;
                // Don't start another ping after the explicit retry budget.
                if (state == Pear.Connection.Stable && state is not (PearState.Checking or PearState.Starting))
                    PearSettled(state);
                else PublishPearStatus();
            }
        }
    }
}
