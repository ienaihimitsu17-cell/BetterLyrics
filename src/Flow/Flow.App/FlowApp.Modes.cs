using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Mode selection, monitor assignment, fullscreen handling and overlay placement.
internal sealed partial class FlowApp
{
    string _lastDesired = "B";
    bool _pauseHidden;
    bool _captionSilent; // C: no song for 5 s, the caption is faded away
    bool _gameActive, _captionOnly;
    bool _exclusiveNotice, _deferredNotice;

    void ExplainExclusive(Screen? free, bool exclusive)
    {
        if (_exclusiveNotice || S.HiddenAll || _touring) return;
        if (exclusive && free == null) { _deferredNotice = true; return; }
        if (!exclusive && (!_deferredNotice || Fullscreen != null)) return;
        var target = exclusive ? free! : Screens.Roles().Work;
        if (Surface(ref _toast, () => new ToastSurface(this)) is not { } toast) return;
        _exclusiveNotice = true;
        toast.Pop(target, ToastCorner.TopRight, "독점 전체화면에서는 프레임 보호를 위해 게임 위 자막을 숨겨요. 게임을 ‘창 모드 전체화면(보더리스)’으로 바꾸면 게임 위에 가사가 떠요.", game: true);
    }

    void GameActivity(bool active, bool automatic)
    {
        if (active != _gameActive)
        {
            _gameActive = active;
            if (active)
            {
                Meter.GameStarted();
                _recognition?.Cancel();
                _testCancel?.Cancel();
                _mixUntil = 0;
                StopStageBeat();
                WatchMix();
            }
        }
        var quiet = active && automatic;
        if (quiet == _captionOnly) return;
        _captionOnly = quiet;
        // A deliberate reopen from the tray during play must stay usable.
        foreach (var surface in Live.ToArray())
        {
            if (quiet && surface is ContextMenuSurface or ModeMenuSurface or FixSurface or CaptionEditSurface)
            {
                if (surface.IsShown) surface.HideNow();
            }
            else surface.GameMinimize(quiet);
        }
        Log.Write($"game: captionOnly={quiet} active={active} loopback={_monitor != null}");
    }

    void HideOverlay(WebSurface? surface)
    {
        if (surface is not { IsShown: true }) return;
        if (_captionOnly) surface.HideNow();
        else surface.Hide();
    }

    /// <summary>
    /// A: big lyrics on the wallpaper. B: widget + taskbar lyrics. C: game captions.
    /// D: nothing. Choosing by hand stops "자동" until it is turned back on.
    /// </summary>
    public void ApplyMode(string mode, bool auto, bool first = false)
    {
        if (mode is not ("A" or "B" or "C" or "D")) mode = "B";
        if (!auto && !first && S.AutoMode)
        {
            S.AutoMode = false;
            Log.Write("auto mode off (chosen by hand)");
        }
        // A game interrupting B must not reopen a widget dismissed with ×.
        var keepClosed = (auto && (mode == "C" || _applied == "C")) || (mode == "C" && S.GameCompanion != "off");
        if (!keepClosed && (!auto || mode != _applied)) S.WidgetClosed = false;
        if (!auto) S.HiddenAll = false;
        S.Mode = mode;
        FlowSettings.Save();
        var reason = first ? "startup" : !auto ? "manual" :
            mode == "C" || _applied == "C" ? _fullscreen.Reason : mode == "A" ? "idle" : "active";
        _applied = mode;
        Log.Write($"mode {mode}{(auto ? " (auto)" : "")} reason={reason}");
        Arrange();
        PushModes();
    }

    /// <summary>
    /// A mode picked with the mouse: with two or more monitors, ask where it goes first (each monitor shows
    /// "이 화면에 띄우기"). Shortcuts and automatic switching use the last pick without asking.
    /// </summary>
    public async void RequestMode(string mode)
    {
        var screens = Screens.All();
        if (mode is not ("A" or "B" or "C") || screens.Count < 2 || !S.AskMonitor || _touring)
        {
            ApplyMode(mode, auto: false);
            return;
        }
        var generation = Screens.Generation;
        _picking = mode;
        try
        {
            _pickers.RemoveAll(p => p.IsClosed);
            while (_pickers.Count < screens.Count) _pickers.Add(new PickerSurface(this));
            var pickers = _pickers.ToArray();
            await Task.WhenAll(pickers.Select(p => p.InitAsync()));
            if (_quitting || _picking != mode || generation != Screens.Generation) return;
            if (!_pickers.SequenceEqual(pickers) || pickers.Any(p => !p.IsReady))
            {
                MonitorPicked(null, false);
                return;
            }
            var (work, game) = Screens.Roles();
            var current = mode == "B" ? WidgetScreen.Id : Screens.ByDevice(S.ModeMonitors.GetValueOrDefault(mode) ?? "")?.Id ?? (mode == "C" ? game.Id : work.Id);
            var (name, what) = mode switch
            {
                "A" => ("A 감상형", "바탕화면에 큰 가사"),
                "B" => ("B 작업형", "위젯 + 작업표시줄 가사"),
                _ => ("C 게임형", "게임 화면 아래 자막 가사"),
            };
            var sorted = screens.OrderBy(x => x.Bounds.Left).ThenBy(x => x.Bounds.Top).ToList();
            // The same names as 설정 › 모드·배치: side by side 왼쪽 · 가운데 · 오른쪽, else numbers.
            var sideBySide = sorted.Zip(sorted.Skip(1)).All(p => p.First.Bounds.Right <= p.Second.Bounds.Left);
            string Where(int i) => sorted.Count == 2 && !sideBySide
                    ? (sorted[i].Bounds.Top == sorted.Min(s => s.Bounds.Top) ? "위쪽" : "아래쪽")
                : !sideBySide || sorted.Count > 3 ? $"{i + 1}번째"
                : i == 0 ? "왼쪽" : i == sorted.Count - 1 ? "오른쪽" : "가운데";
            // The main monitor's card also lists them all (click one there instead of on its screen).
            var main = sorted.FirstOrDefault(x => x.Primary) ?? sorted[0];
            var list = sorted.Select((x, i) => new
            {
                device = x.Id, n = i + 1, where = Where(i), name = x.Name, size = $"{x.Bounds.Width}×{x.Bounds.Height}",
                w = x.Bounds.Width, h = x.Bounds.Height, primary = x.Primary,
            }).ToArray();
            for (var i = 0; i < sorted.Count; i++)
            {
                var sc = sorted[i];
                pickers[i].Open(sc, new
                {
                    type = "pick", mode, modeName = name, what, screen = sc.Name, where = Where(i) + " 모니터",
                    size = $"{sc.Bounds.Width}×{sc.Bounds.Height}", primary = sc.Primary, current = sc.Id == current,
                    list = sc == main ? list : list[..0],
                });
            }
            foreach (var p in pickers.Skip(sorted.Count)) p.HideNow();
        }
        catch (Exception ex)
        {
            Log.Write($"monitor picker failed: {ex.Message}");
            if (_quitting || _picking != mode || generation != Screens.Generation) return;
            MonitorPicked(null, false);
            ApplyMode(mode, auto: false);
        }
    }

    /// <summary>The user picked a monitor (or cancelled with Esc / 취소: device null).</summary>
    public void MonitorPicked(string? device, bool neverAsk)
    {
        var mode = _picking;
        _picking = null;
        foreach (var p in _pickers) p.Hide();
        if (mode == null) return;
        if (neverAsk) { S.AskMonitor = false; FlowSettings.Save(); }
        if (device == null || Screens.ByDevice(device) == null) return;
        var before = S.ModeMonitors.GetValueOrDefault(mode);
        S.ModeMonitors[mode] = device;
        if (mode == "B")
        {
            // The card may have been dragged to a different monitor since the last pick.
            if (WidgetScreen.Id != device || S.WidgetAnchor?.Monitor != device) { S.WidgetAnchor = null; S.WidgetRight = S.WidgetBottom = null; }
            if (before != device) S.SetStripOffset(null);
        }
        FlowSettings.Save();
        ApplyMode(mode, auto: false);
    }

    void SetAuto(bool on)
    {
        S.AutoMode = on;
        FlowSettings.Save();
        if (on) _stableTicks = 0;
        Arrange();
        PushModes();
    }

    /// <summary>Shows and places every screen for the current mode, fullscreen apps and pause state.</summary>
    void Arrange()
    {
        if (_quitting || Screens.All().Count == 0 || !Screens.Available) return;
        var mode = _touring ? "B" : _applied;
        var hidden = !_touring && (S.HiddenAll || _pauseHidden);
        var (work, game) = Screens.Roles();
        // Keep the caption on the same display during the automatic exit debounce.
        // Manual C works even without a foreground fullscreen window.
        var previous = S.AutoMode && S.AutoGame && _captionScreen != null ? Screens.ByDevice(_captionScreen.Id) : null;
        var exclusive = mode == "C" && _fullscreen.Exclusive;
        _captionScreen = mode == "C" && !exclusive ? Fullscreen ?? previous ?? Picked("C") ?? game : null;
        GameActivity(mode == "C" && Fullscreen != null, exclusive || (S.AutoMode && S.AutoGame));
        var free = mode == "C" ? FreeScreen() : null;
        var companion = (!_captionOnly || exclusive) && (S.GameCompanion == "A" ||
            (S.GameCompanion == "B" && (!exclusive || (S.WidgetOn && !S.WidgetClosed)))) ? free : null;
        if (exclusive && companion == null) _captionScreen = free;
        var desktop = companion == null ? mode : S.GameCompanion;

        if (_toast is { IsShown: true } toast && ((!toast.GameNotice && _captionOnly) ||
            Covered(Screens.Of(toast.Hwnd)) || (!toast.GameNotice && Screens.Of(toast.Hwnd) == _captionScreen))) toast.HideNow();
        ExplainExclusive(free, exclusive);

        // 섬: its own switch, in every mode (alone in D); never over a full-screen game
        var islandScreen = FlyoutScreen();
        // 모든 모니터: a game on the main island's monitor only moves the main one to a free monitor.
        if (S.IslandAll && Reserved(islandScreen) && Screens.All().FirstOrDefault(m => !Reserved(m)) is { } freeIsland) islandScreen = freeIsland;
        var islandOn = !_captionOnly && S.IslandOn && !S.HiddenAll && !_touring && !Reserved(islandScreen);
        if (islandOn) Surface(ref _island, () => new IslandSurface(this), Arrange)?.SetPersistent(true, islandScreen);
        else if (_island is { Persistent: true } isl) { isl.SetPersistent(false, islandScreen); isl.HideNow(); }
        else if (_island is { IsShown: true } flash && (_captionOnly || flash.Display is { } on && Reserved(on))) flash.HideNow();
        ArrangeIslandCopies(islandOn ? islandScreen : null);

        // Widget (B)
        var widgetOn = !hidden && desktop == "B" && (_touring || (S.WidgetOn && !S.WidgetClosed));
        if (widgetOn && Surface(ref _widget, () => new WidgetSurface(this), Arrange) is { } widget)
        {
            widget.PlaceFor(companion != null && Reserved(WidgetScreen) ? companion : null);
            var onFsScreen = Covered(widget.AnchorScreen);
            if (onFsScreen) widget.HideNow();
            else if (!widget.IsShown)
            {
                widget.Show(_introPending ? new { type = "intro" } : null);
                _introPending = false;
            }
        }
        else HideOverlay(_widget);

        // Taskbar lyrics (B only)
        var stripOn = !hidden && !exclusive && desktop == "B" && S.StripOn;
        if (stripOn && Surface(ref _strip, () => new StripSurface(this), Arrange) is { } strip && strip.Place())
        {
            var onFsScreen = Covered(StripScreen);
            if (onFsScreen) strip.HideNow(); else if (!strip.IsShown) strip.Show();
        }
        else HideOverlay(_strip);

        // Wallpaper lyrics (A)
        if (!S.HiddenAll && desktop == "A")
        {
            if (Surface(ref _stage, () => new StageSurface(this), Arrange) is { } stage)
                stage.ShowOn(CompanionTarget(Picked("A") ?? work));
        }
        else HideOverlay(_stage);

        ArrangeCaption();

        // The free lyrics window follows "모두 숨기기"
        if (S.HiddenAll && _lyricsWindow is { IsShown: true } lyrics)
        {
            _restoreLyrics = true;
            lyrics.Hide();
        }
        else if (!_captionOnly && !S.HiddenAll && _restoreLyrics)
        {
            _restoreLyrics = false;
            OpenLyricsWindow();
        }
        UpdateStageReactive();
    }

    void ArrangeCaption()
    {
        // Keep the HWND through a quick source change, but don't leave a
        // transparent topmost window over a game with no lyrics.
        var content = !_captionOnly || _lyrics?.Status == "ok" ||
            (_lyrics?.Status == "loading" && _caption is { IsShown: true });
        // A manual C or a cold start can precede the first confirmed sample.
        if (Fullscreen == null && Screens.FullscreenState.Notification() == 3) content = false;
        if (content && !_pauseHidden && !_captionSilent && !S.HiddenAll && !EditingCaption && _captionScreen is { } caption)
            Surface(ref _caption, () => new CaptionSurface(this), Arrange)?.ShowOn(caption);
        else if (_caption is { IsShown: true })
        {
            if (_captionSilent) _caption.Hide(); // the song stopped: a soft fade over the game
            else _caption.HideNow();
        }
    }

    Screen WidgetScreen => WidgetSurface.SavedAnchor().Screen;
    Screen? _captionScreen;
    static Screen? Picked(string mode) => Screens.ByDevice(S.ModeMonitors.GetValueOrDefault(mode) ?? "");
    internal bool Reserved(Screen s) => s == _captionScreen || Covered(s);

    // Only the effective display changes. Never replace the user's regular placement.
    Screen? FreeScreen(Screen? preferred = null)
    {
        if (preferred != null && !Reserved(preferred)) return preferred;
        var work = Screens.Roles().Work;
        return !Reserved(work) ? work : Screens.All().FirstOrDefault(s => !Reserved(s));
    }

    Screen CompanionTarget(Screen preferred) =>
        (_captionScreen != null || _gameActive) && S.GameCompanion is "A" or "B" ? FreeScreen(preferred) ?? preferred : preferred;
    internal Screen StripScreen => CompanionTarget(Picked("B") ?? Screens.Roles().Work);
    Screen FlyoutScreen() => CompanionTarget(Screens.ByDevice(S.IslandMonitor) ?? WidgetScreen);

    public void WidgetMoved()
    {
        // A drop can change the default island monitor or put the card over a game.
        if (_captionScreen != null || Fullscreen != null || (S.IslandOn && string.IsNullOrEmpty(S.IslandMonitor))) Arrange();
        if (_settings is { IsShown: true }) PushSettings(_settings, false);
    }

    /// <summary>Once a second: full-screen apps, being away, and "일시정지하면 위젯 숨기기".</summary>
    void ModeTick()
    {
        SleepTick();
        if (!Screens.Available && !_refreshPending) RefreshDisplays();
        var before = _fullscreen.Exclusive;
        var covered = _fullscreen.Sample(_covered);
        var fsChanged = before != _fullscreen.Exclusive || !_covered.SequenceEqual(covered);
        _covered = covered;
        if (_probe != null) WatchMix();
        var fsNow = Fullscreen;

        var idle = Native.IdleSeconds();
        _desired = fsNow != null && S.AutoGame ? "C" : S.AutoIdle && idle >= S.IdleMinutes * 60 ? "A" : "B";
        if (_desired == _lastDesired) _stableTicks++; else { _stableTicks = 0; _lastDesired = _desired; }

        var pauseHide = S.HideWhenPaused && _pausedSince is { } since && DateTime.UtcNow - since > TimeSpan.FromSeconds(5);
        var pauseChanged = pauseHide != _pauseHidden;
        _pauseHidden = pauseHide;
        var silent = S.CaptionHidePaused && _silentSince is { } quiet && DateTime.UtcNow - quiet > TimeSpan.FromSeconds(5);
        if (silent != _captionSilent) { _captionSilent = silent; ArrangeCaption(); }

        // Fullscreen entry/exit has already settled. Only idle still needs its own debounce.
        var settled = _stableTicks >= 2 || _desired == "C" || (_applied == "C" && fsChanged);
        if (S.AutoMode && !_touring && !S.HiddenAll && settled && _desired != _applied)
        {
            ApplyMode(_desired, auto: true);
            return;
        }
        if (fsChanged) Log.Write($"coverage: {_fullscreen.Reason} mode={_applied}");
        if (fsChanged || pauseChanged) Arrange();
        UpNextTick();
    }

    void SetIsland(bool on)
    {
        S.IslandOn = on;
        FlowSettings.Save();
        Log.Write($"island {(on ? "on" : "off")}");
        Arrange();
        PushModes();
        PushSettingsIfOpen();
    }

    void SetStrip(bool on)
    {
        S.StripOn = on;
        FlowSettings.Save();
        Arrange();
        PushModes();
        PushSettingsIfOpen();
    }

    bool _restoreLyrics;

    void ShowWidget()
    {
        S.HiddenAll = false;
        S.WidgetClosed = false;
        if (_applied is not ("B" or "C")) ApplyMode("B", auto: false);
        else { FlowSettings.Save(); Arrange(); PushModes(); }
    }

    /// <summary>The widget's ×: in B the taskbar lyrics stay; with nothing left on screen it becomes D.</summary>
    public void HideWidget()
    {
        S.WidgetClosed = true;
        FlowSettings.Save();
        if (_applied == "B" && _strip is not { IsShown: true }) { ApplyMode("D", auto: false); return; }
        Arrange();
        PushModes();
    }

    void ToggleHideAll()
    {
        S.HiddenAll = !S.HiddenAll;
        FlowSettings.Save();
        Arrange();
        PushModes();
    }
}
