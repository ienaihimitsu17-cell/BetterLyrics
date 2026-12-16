using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Mode selection, monitor assignment, fullscreen handling and overlay placement.
internal sealed partial class FlowApp
{
    string _lastDesired = "B";
    bool _pauseHidden;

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
        // A widget closed with × comes back when the mode changes or a mode is picked by hand.
        if (!auto || mode != _applied) S.WidgetClosed = false;
        if (!auto) S.HiddenAll = false;
        S.Mode = mode;
        FlowSettings.Save();
        _applied = mode;
        Log.Write($"mode {mode}{(auto ? " (auto)" : "")}");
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
            var sorted = screens.OrderBy(x => x.Bounds.Left).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                var sc = sorted[i];
                var where = sorted.Count != 2 ? $"{i + 1}번째 모니터"
                    : sorted[0].Bounds.Right <= sorted[1].Bounds.Left ? (i == 0 ? "왼쪽 모니터" : "오른쪽 모니터")
                    : sc.Bounds.Top == sorted.Min(s => s.Bounds.Top) ? "위쪽 모니터" : "아래쪽 모니터";
                pickers[i].Open(sc, new
                {
                    type = "pick", mode, modeName = name, what, screen = sc.Name, where,
                    size = $"{sc.Bounds.Width}×{sc.Bounds.Height}", primary = sc.Primary, current = sc.Id == current,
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
        _widget?.PlaceFor(null);
        _strip?.Place();
    }

    void SetAuto(bool on)
    {
        S.AutoMode = on;
        FlowSettings.Save();
        if (on) { _stableTicks = 0; ModeTick(); }
        PushModes();
    }

    /// <summary>Shows and places every screen for the current mode, fullscreen apps and pause state.</summary>
    void Arrange()
    {
        if (_quitting || Screens.All().Count == 0 || !Screens.Available) return;
        var mode = _touring ? "B" : _applied;
        var hidden = !_touring && (S.HiddenAll || _pauseHidden);
        var (work, game) = Screens.Roles();
        var fs = Fullscreen;

        Screen? Picked(string m) => Screens.ByDevice(S.ModeMonitors.GetValueOrDefault(m) ?? "");

        // 섬: its own switch, in every mode (alone in D); never over a full-screen game
        var islandScreen = FlyoutScreen();
        var islandOn = S.IslandOn && !S.HiddenAll && !_touring && !Covered(islandScreen);
        if (islandOn) Surface(ref _island, () => new IslandSurface(this), Arrange)?.SetPersistent(true, islandScreen);
        else if (_island is { Persistent: true } isl) { isl.SetPersistent(false, islandScreen); isl.HideNow(); }

        // Widget (B)
        var widgetOn = !hidden && mode == "B" && (_touring || (S.WidgetOn && !S.WidgetClosed));
        if (widgetOn && Surface(ref _widget, () => new WidgetSurface(this), Arrange) is { } widget)
        {
            widget.PlaceFor(null);
            var onFsScreen = Covered(widget.AnchorScreen);
            if (onFsScreen) widget.HideNow();
            else if (!widget.IsShown)
            {
                widget.Show(_introPending ? new { type = "intro" } : null);
                _introPending = false;
            }
        }
        else if (_widget is { IsShown: true }) _widget.Hide();

        // Taskbar lyrics (B only)
        var stripOn = !hidden && mode == "B" && S.StripOn;
        if (stripOn && Surface(ref _strip, () => new StripSurface(this), Arrange) is { } strip && strip.Place())
        {
            var onFsScreen = Covered(Screens.Of(strip.Hwnd));
            if (onFsScreen) strip.HideNow(); else if (!strip.IsShown) strip.Show();
        }
        else if (_strip is { IsShown: true }) _strip.Hide();

        // Wallpaper lyrics (A)
        if (!S.HiddenAll && mode == "A")
        {
            if (Surface(ref _stage, () => new StageSurface(this), Arrange) is { } stage)
                stage.ShowOn(Picked("A") ?? work);
        }
        else if (_stage is { IsShown: true }) _stage.Hide();

        // Game subtitles (C): on the full-screen game's monitor, else the one picked for C, else the game monitor
        if (!hidden && mode == "C")
            Surface(ref _caption, () => new CaptionSurface(this), Arrange)?.ShowOn(fs ?? Picked("C") ?? game);
        else if (_caption is { IsShown: true }) _caption.Hide();

        // The free lyrics window follows "모두 숨기기"
        if (S.HiddenAll && _lyricsWindow is { IsShown: true } lyrics)
        {
            _restoreLyrics = true;
            lyrics.Hide();
        }
        else if (!S.HiddenAll && _restoreLyrics)
        {
            _restoreLyrics = false;
            OpenLyricsWindow();
        }
        UpdateStageReactive();
    }

    Screen WidgetScreen => WidgetSurface.SavedAnchor().Screen;
    Screen FlyoutScreen() => Screens.ByDevice(S.IslandMonitor) ?? WidgetScreen;

    public void WidgetMoved()
    {
        // A drop can change the default island monitor or put the card over a game.
        if (Fullscreen != null || (S.IslandOn && string.IsNullOrEmpty(S.IslandMonitor))) Arrange();
        if (_settings is { IsShown: true }) PushSettings(_settings, false);
    }

    /// <summary>Once a second: full-screen apps, being away, and "일시정지하면 위젯 숨기기".</summary>
    void ModeTick()
    {
        SleepTick();
        if (!Screens.Available && !_refreshPending) RefreshDisplays();
        var covered = Screens.OwnWindowInFront() ? _covered : Screens.Fullscreen();
        var fsChanged = !_covered.SequenceEqual(covered);
        _covered = covered;
        var fsNow = Fullscreen;
        if (fsChanged && fsNow != null)
        {
            if (_toast is { IsShown: true } t && Covered(Screens.Of(t.Hwnd))) t.HideNow();
            if (_island is { IsShown: true, Persistent: false } i && Covered(FlyoutScreen())) i.HideNow();
        }
        UpNextTick();

        var idle = Native.IdleSeconds();
        _desired = fsNow != null && S.AutoGame ? "C" : S.AutoIdle && idle >= S.IdleMinutes * 60 ? "A" : "B";
        if (_desired == _lastDesired) _stableTicks++; else { _stableTicks = 0; _lastDesired = _desired; }

        var pauseHide = S.HideWhenPaused && _pausedSince is { } since && DateTime.UtcNow - since > TimeSpan.FromSeconds(5);
        var pauseChanged = pauseHide != _pauseHidden;
        _pauseHidden = pauseHide;

        if (S.AutoMode && !_touring && !S.HiddenAll && _stableTicks >= 2 && _desired != _applied)
        {
            ApplyMode(_desired, auto: true);
            return;
        }
        if (fsChanged || pauseChanged) Arrange();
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
