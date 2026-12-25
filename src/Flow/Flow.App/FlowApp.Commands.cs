using System.Text.Json;
using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Page commands, host messages, shortcuts, and menus for the tray and widget.
internal sealed partial class FlowApp
{
    /// <summary>Commands any screen may send: search, play, modes, opening other screens.</summary>
    public bool HandleCommon(string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (type)
        {
            case "cancelSearch": CancelSearch(Str("page") == "panel" ? "panel" : "home"); return true;
            case "search": _ = SearchAsync(Str("q") ?? "", Str("requestId"), Str("page") == "panel" ? "panel" : "home"); return true;
            case "openList" when Str("browseId") is { Length: > 0 } bid && _home != null:
                _ = OpenListAsync(_home, bid, Str("title"), Str("playlistId"), Str("continuation"), Str("requestId"));
                return true;
            case "mode": RequestMode(Str("mode") ?? "B"); return true;
            case "auto": SetAuto(msg.GetProperty("value").GetBoolean()); return true;
            case "lock": S.WidgetLocked = !S.WidgetLocked; FlowSettings.Save(); PushLook(); PushModes(); return true;
            case "widgetStyle":
                if (Enum.TryParse<WidgetStyle>(Str("value"), true, out var style)) { SetWidgetStyle(style); PushLook(); }
                return true;
            case "widgetSize":
                if (Enum.TryParse<WidgetSize>(Str("value"), true, out var size)) { SetWidgetSize(size); PushLook(); }
                return true;
            case "openSettings": OpenSettings(Str("page") ?? "general"); return true;
            case "openTour": StartTour(); return true;
            case "openFix": ShowLyricsFix(null, msg); return true;
            case "openLyricsWindow": OpenLyricsWindow(); return true;
            case "openPanel": TogglePanel("now"); return true;
            case "recognize": RecognizeNow(); return true;
            case "sleep" when msg.TryGetProperty("minutes", out var sm) && sm.TryGetInt32(out var minutes): SetSleep(minutes); return true;
            case "openHome": ShowHome(); return true;
            case "pearAction": PearAction(Str("action")); return true;
            case "pearShow": PearProcess.Show(); return true;
            case "account": _ = RefreshAccountAsync(); return true;
            case "accountLogin": _ = StartLoginAsync(msg.TryGetProperty("choose", out var ch) && ch.ValueKind == JsonValueKind.True); return true;
            case "accountLogout": _ = SignOutAsync(); return true;
            case "accountCancel": CancelLogin(); return true;
            case "updateNow": UpdateNow(); return true;
            case "updateLater": UpdateLater(msg.TryGetProperty("version", out var uv) && uv.ValueKind == JsonValueKind.String ? uv.GetString() : null); return true;
            case "showWidget": ShowWidget(); return true;
        }
        return false;
    }

    bool OnHostMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == Program.WM_EXIT_FLOW) { Quit(relaunch: true); return true; }
        if (msg == Program.WM_SHOW_HOME) { ShowHome(); return true; }
        if (msg == 0x02B1 /* WM_WTSSESSION_CHANGE */ && wParam == 8 /* unlock */)
        {
            _identityRetries = 0;
            QueueDisplayRefresh(force: false);
        }
        if (msg == 0x001A /* WM_SETTINGCHANGE */) QueueDisplayRefresh(force: false);
        if (msg == 0x007E /* WM_DISPLAYCHANGE */ ||
            msg == 0x0218 /* WM_POWERBROADCAST */ && wParam is 7 or 18 /* resume */)
        {
            QueueDisplayRefresh(force: true);
            if (msg == 0x0218) { _ = StartMediaAsync(); ScheduleDrift(); }
        }
        return false;
    }

    void OnHotkey(string action)
    {
        switch (action)
        {
            case "modeA": ApplyMode("A", auto: false); break;
            case "modeB": ApplyMode("B", auto: false); break;
            case "modeC": ApplyMode("C", auto: false); break;
            case "modeD": ApplyMode("D", auto: false); break;
            case "hideAll": ToggleHideAll(); break;
            case "toggle": _ = Media.TogglePlayAsync(); break;
            case "next": _ = Media.NextAsync(); break;
            case "prev": _ = Media.PreviousAsync(); break;
            case "volUp": _ = NudgeVolumeAsync(+5, flash: true); break;
            case "volDown": _ = NudgeVolumeAsync(-5, flash: true); break;
            case "lyricsSooner": NudgeOffset(+100, flash: true); break;
            case "lyricsLater": NudgeOffset(-100, flash: true); break;
        }
    }

    void UpdateTooltip(UsageSample usage)
    {
        var song = Media.Current is { Title.Length: > 0 } s ? $"{s.Title} · {s.Artist}" : "재생 중인 곡 없음";
        _tray?.SetTooltip($"Flow — {song}\n모드 {_applied} · {usage.Short}");
    }

    enum Cmd { Home = 1, ModeA, ModeB, ModeC, ModeD, Auto, HideAll, Lock, Small, Normal, Large, StyleCover, StyleAlbum, StyleMinimal, StyleGlass, Reset, LyricsWindow, Fix, Settings, Tour, Usage, Logs, Quit, HideWidget, Panel,
        SleepOff, Sleep15, Sleep30, Sleep45, Sleep60, Sleep90, SleepSong, Recognize, IslandToggle, StripToggle, WidgetToggle, VolumeTest, WidgetPanel }

    // ---------------------------------------------------------------- 따라갈 플레이어
    Services.MenuItem PlayerMenu()
    {
        var players = Media.Players();
        var items = new List<Services.MenuItem> { new(PlayerCmdBase, "자동 (Pear 먼저)", S.PreferredPlayer == "") };
        if (players.Count > 0) items.Add(Services.MenuItem.Separator);
        for (var i = 0; i < players.Count && i < 20; i++)
            items.Add(new(PlayerCmdBase + 1 + i, players[i].Name + (players[i].Playing ? " · 재생 중" : ""), players[i].Id == S.PreferredPlayer || S.PreferredPlayer == "" && players[i].Id == Media.SessionId));
        _playerChoices = players;
        var title = S.PreferredPlayer == "" ? "따라갈 플레이어 · 자동" : $"따라갈 플레이어 · {players.FirstOrDefault(p => p.Id == S.PreferredPlayer).Name ?? "없음"}";
        return new(0, title, Children: items);
    }

    const int PlayerCmdBase = 1000;
    IReadOnlyList<(string Id, string Name, bool Playing)> _playerChoices = [];

    void ChoosePlayer(int index)
    {
        S.PreferredPlayer = index < 0 ? "" : _playerChoices.ElementAtOrDefault(index).Id ?? "";
        FlowSettings.Save();
        Log.Write($"player: {(S.PreferredPlayer == "" ? "auto" : S.PreferredPlayer)}");
        Media.Repick();
    }

    Services.MenuItem SleepMenu()
    {
        var on = _sleepAt != null || _sleepEndOfSong;
        var title = _sleepEndOfSong ? "잠자기 타이머 · 이 곡 끝나면" : _sleepAt != null ? $"잠자기 타이머 · {SleepMinutesLeft}분 남음" : "잠자기 타이머";
        return new(0, title, on, Children: new Services.MenuItem[]
        {
            new((int)Cmd.Sleep15, "15분 뒤"),
            new((int)Cmd.Sleep30, "30분 뒤"),
            new((int)Cmd.Sleep45, "45분 뒤"),
            new((int)Cmd.Sleep60, "1시간 뒤"),
            new((int)Cmd.Sleep90, "1시간 30분 뒤"),
            new((int)Cmd.SleepSong, "이 곡 끝나면", _sleepEndOfSong),
            Services.MenuItem.Separator,
            new((int)Cmd.SleepOff, "끄기", !on, Enabled: on),
        });
    }

    static string Key(string action) => FlowSettings.Current.Hotkeys.TryGetValue(action, out var k) && k.Length > 0 ? "\t" + k : "";

    IEnumerable<Services.MenuItem> SizeAndStyleItems()
    {
        yield return new((int)Cmd.Small, "작게", S.WidgetSize == WidgetSize.Small);
        yield return new((int)Cmd.Normal, "보통", S.WidgetSize == WidgetSize.Normal);
        yield return new((int)Cmd.Large, "크게", S.WidgetSize == WidgetSize.Large);
        yield return Services.MenuItem.Separator;
        yield return new(0, "스타일", Children: new Services.MenuItem[]
        {
            new((int)Cmd.StyleCover, "앨범 배경", S.WidgetStyle == WidgetStyle.Cover),
            new((int)Cmd.StyleAlbum, "앨범 색", S.WidgetStyle == WidgetStyle.Album),
            new((int)Cmd.StyleMinimal, "미니멀", S.WidgetStyle == WidgetStyle.Minimal),
            new((int)Cmd.StyleGlass, "글래스", S.WidgetStyle == WidgetStyle.Glass),
        });
        yield return new((int)Cmd.Lock, "위젯 잠금", S.WidgetLocked);
        yield return new((int)Cmd.Reset, "제자리로 · 원래 크기");
    }

    /// <summary>The widget's menu (⋯, the top bar, right-click): main menu, modes, look, hide.</summary>
    public void ShowWidgetMenu()
    {
        var items = new List<Services.MenuItem>
        {
            new((int)Cmd.Home, "메인 메뉴 열기"),
            new((int)Cmd.WidgetPanel, "음악 창 (검색 · 대기열 · 내 음악)"),
            new((int)Cmd.LyricsWindow, "가사 창 열기"),
            new((int)Cmd.Fix, "가사 고치기 (싱크 · 다른 가사)"),
            SleepMenu(),
            new((int)Cmd.Recognize, "지금 나오는 곡 찾기", Enabled: !_gameActive),
            Services.MenuItem.Separator,
            new(0, "모드", Children: new Services.MenuItem[]
            {
                new((int)Cmd.Auto, "자동", S.AutoMode),
                Services.MenuItem.Separator,
                new((int)Cmd.IslandToggle, "섬 (화면 위 가운데)", S.IslandOn),
                new((int)Cmd.StripToggle, "작업표시줄 가사", S.StripOn),
                Services.MenuItem.Separator,
                new((int)Cmd.ModeA, "A 감상형" + Key("modeA"), _applied == "A"),
                new((int)Cmd.ModeB, "B 작업형" + Key("modeB"), _applied == "B"),
                new((int)Cmd.ModeC, "C 게임형" + Key("modeC"), _applied == "C"),
                new((int)Cmd.ModeD, "D 숨김" + Key("modeD"), _applied == "D"),
            }),
            Services.MenuItem.Separator,
        };
        items.AddRange(SizeAndStyleItems());
        items.Add(Services.MenuItem.Separator);
        items.Add(PlayerMenu());
        items.Add(new((int)Cmd.Settings, "설정"));
        items.Add(new((int)Cmd.HideWidget, "위젯 숨기기"));
        ShowMenu(items);
    }

    /// <summary>Flow's own menu at the pointer (the plain Windows one only if that can't open).</summary>
    async void ShowMenu(List<Services.MenuItem> items)
    {
        try
        {
            var generation = Screens.Generation;
            if (await ReadyAsync(ContextMenu) is { } menu)
            {
                if (generation != Screens.Generation) return;
                menu.Open(items, id => Run((Cmd)id));
                if (!menu.IsClosed) return;
            }
        }
        catch (Exception ex) { Log.Write($"menu failed: {ex.Message}"); }
        if (!_quitting) Run((Cmd)PopupMenu.Show(_host.Handle, items));
    }

    void ShowTrayMenu()
    {
        var items = new List<Services.MenuItem>
        {
            new((int)Cmd.Home, "메인 메뉴 열기"),
            new((int)Cmd.Panel, "음악 창"),
            SleepMenu(),
            new((int)Cmd.Recognize, "지금 나오는 곡 찾기", Enabled: !_gameActive),
            PlayerMenu(),
            Services.MenuItem.Separator,
            new((int)Cmd.Auto, "자동으로 돌아가기", S.AutoMode),
            new((int)Cmd.ModeA, "A 감상형" + Key("modeA"), _applied == "A"),
            new((int)Cmd.ModeB, "B 작업형" + Key("modeB"), _applied == "B"),
            new((int)Cmd.ModeC, "C 게임형" + Key("modeC"), _applied == "C"),
            new((int)Cmd.ModeD, "D 숨김" + Key("modeD"), _applied == "D"),
            new((int)Cmd.HideAll, "가사 창 모두 숨기기" + Key("hideAll"), S.HiddenAll),
            Services.MenuItem.Separator,
            new((int)Cmd.IslandToggle, "섬 (화면 위 가운데)", S.IslandOn),
            new((int)Cmd.WidgetToggle, "위젯", S.WidgetOn),
            new((int)Cmd.StripToggle, "작업표시줄 가사", S.StripOn),
            Services.MenuItem.Separator,
            new(0, "위젯", Children: SizeAndStyleItems().ToList()),
            new((int)Cmd.LyricsWindow, "가사 창 열기"),
            new((int)Cmd.Fix, "가사 고치기"),
            new((int)Cmd.Settings, "설정"),
            new((int)Cmd.Tour, "사용법 보기"),
            Services.MenuItem.Separator,
            new((int)Cmd.Usage, $"사용량 · {Meter.Last.Short}"),
            new((int)Cmd.VolumeTest, "음량 진단 (15초)", Enabled: !_gameActive),
            new((int)Cmd.Logs, "로그 폴더 열기"),
            Services.MenuItem.Separator,
            new((int)Cmd.Quit, "Flow 끝내기"),
        };
        ShowMenu(items);
    }

    async void ConfirmCommand(string title, string message, string label, Action yes)
    {
        if (Screens.Available && await ReadyAsync(ContextMenu) is { } menu)
        {
            menu.Confirm(title, message, label, yes);
            return;
        }
        // Keep the tray usable even without the WebView2 runtime.
        if (!_quitting && MessageBoxW(_host.Handle, message, title, 0x124 /* Yes/No, default No */) == 6) yes();
    }

    void Run(Cmd cmd)
    {
        switch (cmd)
        {
            case Cmd.VolumeTest: DiagnoseVolume(); break;
            case Cmd.Home: ShowHome(); break;
            case Cmd.ModeA: RequestMode("A"); break;
            case Cmd.ModeB: RequestMode("B"); break;
            case Cmd.ModeC: RequestMode("C"); break;
            case Cmd.ModeD: ApplyMode("D", auto: false); break;
            case Cmd.Auto: SetAuto(!S.AutoMode); break;
            case Cmd.HideAll: ToggleHideAll(); break;
            case Cmd.Lock: S.WidgetLocked = !S.WidgetLocked; FlowSettings.Save(); PushLook(); PushModes(); break;
            case Cmd.Small: SetWidgetSize(WidgetSize.Small); PushLook(); break;
            case Cmd.Normal: SetWidgetSize(WidgetSize.Normal); PushLook(); break;
            case Cmd.Large: SetWidgetSize(WidgetSize.Large); PushLook(); break;
            case Cmd.StyleCover: SetWidgetStyle(WidgetStyle.Cover); PushLook(); break;
            case Cmd.StyleAlbum: SetWidgetStyle(WidgetStyle.Album); PushLook(); break;
            case Cmd.StyleMinimal: SetWidgetStyle(WidgetStyle.Minimal); PushLook(); break;
            case Cmd.StyleGlass: SetWidgetStyle(WidgetStyle.Glass); PushLook(); break;
            case Cmd.Reset:
                ConfirmCommand("위젯 배치를 초기화할까요?", "위젯의 위치와 크기를 기본값으로 되돌려요.", "초기화", () =>
                {
                    S.WidgetAnchor = null; S.WidgetRight = S.WidgetBottom = null;
                    S.WidgetWidth = S.WidgetHeight = null;
                    FlowSettings.Save();
                    Arrange();
                });
                break;
            case Cmd.LyricsWindow: OpenLyricsWindow(); break;
            case Cmd.Fix: ShowLyricsFix(null); break;
            case Cmd.Settings: OpenSettings("general"); break;
            case Cmd.Tour: StartTour(); break;
            case Cmd.Usage: ShowUsage(); break;
            case Cmd.Logs: Shell.Open(FlowPaths.Logs); break;
            case Cmd.Quit:
                if (!FlowSettings.SaveBlocked && S.PearWithFlow && PearProcess.IsRunning())
                    ConfirmCommand("Flow를 끝낼까요?", "Pear도 함께 종료돼요. 듣고 있는 음악이 멈춰요.", "끝내기", () => Quit());
                else Quit();
                break;
            case Cmd.HideWidget: HideWidget(); break;
            case Cmd.Panel: TogglePanel("now"); break;
            case Cmd.WidgetPanel: TogglePanel("now", from: _widget is { IsShown: true } ? _widget : null); break;
            case Cmd.SleepOff: SetSleep(0); break;
            case Cmd.Sleep15: SetSleep(15); break;
            case Cmd.Sleep30: SetSleep(30); break;
            case Cmd.Sleep45: SetSleep(45); break;
            case Cmd.Sleep60: SetSleep(60); break;
            case Cmd.Sleep90: SetSleep(90); break;
            case Cmd.SleepSong: SetSleep(-1); break;
            case Cmd.Recognize: RecognizeNow(); break;
            case Cmd.IslandToggle: SetIsland(!S.IslandOn); break;
            case Cmd.StripToggle: SetStrip(!S.StripOn); break;
            case Cmd.WidgetToggle: S.WidgetOn = !S.WidgetOn; S.WidgetClosed = false; FlowSettings.Save(); Arrange(); PushModes(); PushSettingsIfOpen(); break;
            case >= (Cmd)PlayerCmdBase: ChoosePlayer((int)cmd - PlayerCmdBase - 1); break;
        }
    }

    async void ShowUsage()
    {
        var fps = _widget == null ? null : await _widget.MeasureFpsAsync();
        var u = Meter.Sample(WebSurface.ControllerCount);
        var lines = string.Join("\n", u.Parts.Select(p => $"  {p.Name}: {p.Mb:0} MB, CPU {p.Cpu:0.0}%"));
        var frames = fps is int f ? $"위젯 화면: 초당 {f}프레임" : "위젯 화면: 숨겨져 있어서 프레임을 못 쟀어요";
        Log.Write($"usage check {u.Short}, fps {fps?.ToString() ?? "-"}");
        MessageBox($"지금 Flow가 쓰는 양 (작업 관리자 기준)\n\n전체: {u.TotalMb:0} MB, CPU {u.CpuPercent:0.0}%\n{frames}\n\n{lines}", "Flow 사용량");
    }
}
