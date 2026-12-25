using System.Text.Json;
using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

// Settings page state, preference changes and Pear plugin restarts.
internal sealed partial class FlowApp
{
    // A settings snapshot can be sent by any surface during a restart, or to
    // a newly opened window. Keep the requested value until Pear settles.
    string? _applying;
    object? _requestedSetting;

    async Task ApplyPearAsync(string key, object value, WebSurface from)
    {
        if (_quitting) return;
        if (_repairing)
        {
            from.Post(new { type = "pearApplied", key, ok = false, text = "Pear에 연결 중이에요. 잠시 후 다시 시도해 주세요." });
            return;
        }
        _repairing = true;
        _applying = key;
        _requestedSetting = value;
        var ok = false;
        var port = key == "pearPort";
        var error = port ? "새 포트에 연결하지 못했어요. Pear의 API 포트와 접근 승인을 확인해 주세요."
            : "Pear 설정을 저장하지 못했어요. 설정 파일과 실행 권한을 확인해 주세요.";
        try
        {
            PushSettingsIfOpen();
            PublishPearStatus();
            if (port)
            {
                ok = await Pear.ChangePortAsync((int)value, () => _quitting);
            }
            else
            {
                _testCancel?.Cancel();
                _volume.Reset(starting: true);
                var id = key == "pearDiscord" ? "discord" : "crossfade";
                var running = PearProcess.IsRunning();
                ok = await PearPlugins.SetAsync(id, (bool)value, Pear);
                if (_quitting) return;
                if (!ok && running && !PearProcess.IsRunning())
                    error = "Pear를 다시 시작하지 못했어요. Pear를 직접 켜 주세요.";
                _volume.Crossfade = PearPlugins.IsEnabled("crossfade");
                _volume.Reset(starting: true);
                if (running && PearProcess.IsRunning())
                {
                    Pear.Connection.RefreshProcess();
                    await Pear.PingAsync();
                }
                if (!_quitting) _ = _volume.RefreshAsync(12);
            }
        }
        catch (Exception ex) { Log.Write($"Pear setting {key} failed ({ex.GetType().Name})"); }
        finally
        {
            _repairing = false;
            _applying = null;
            _requestedSetting = null;
            if (!_quitting)
            {
                PushSettingsIfOpen();
                PublishPearStatus();
                var text = ok ? (port ? "새 포트에 연결했어요" : "Pear 설정을 적용했어요") : error;
                from.Post(new { type = "pearApplied", key, ok, value, text });
                if (!ok && !from.Presented && Screens.Available) Toast?.Pop(Screens.Roles().Work, S.ToastPosition, text);
            }
        }
    }

    void PushSettingsIfOpen()
    {
        foreach (var s in new WebSurface?[] { _settings, _firstRun }) if (s is { IsShown: true }) PushSettings(s, withPearStatus: false);
    }

    // Changes made from Home or the tray must survive even if B has never been opened.
    void SetWidgetSize(WidgetSize size)
    {
        if (size == S.WidgetSize && S.WidgetWidth == null && S.WidgetHeight == null) return;
        S.WidgetSize = size;
        S.WidgetWidth = S.WidgetHeight = null;
        _widget?.PresetChanged();
        FlowSettings.Save();
    }

    static void SetWidgetStyle(WidgetStyle style)
    {
        S.WidgetStyle = style;
        FlowSettings.Save();
    }

    public void PushSettings(WebSurface to, bool withPearStatus = true)
    {
        var (work, game) = Screens.Roles();
        // Everything the settings screens show, without the Pear access token.
        var node = JsonSerializer.SerializeToNode(S, SettingsJson)!.AsObject();
        node.Remove("pearToken");
        node.Remove("lastSong");
        node.Remove("recentSongs");
        node.Remove("bLook");
        node["workMonitor"] = Screens.ByDevice(S.WorkMonitor)?.Id ?? "";
        node["gameMonitor"] = Screens.ByDevice(S.GameMonitor)?.Id ?? "";
        node["islandMonitor"] = S.IslandAll ? "all" : Screens.ByDevice(S.IslandMonitor)?.Id ?? "";
        var assignments = S.ModeMonitors.Where(kv => Screens.ByDevice(kv.Value) != null).ToDictionary();
        node["widgetMonitor"] = WidgetScreen.Id;
        node["stripMonitor"] = assignments.GetValueOrDefault("B") ?? work.Id;
        node["modeMonitors"] = JsonSerializer.SerializeToNode(assignments);
        node["pearDiscord"] = PearPlugins.IsEnabled("discord");
        node["pearCrossfade"] = PearPlugins.IsEnabled("crossfade");
        node["caption"] = JsonSerializer.SerializeToNode(CaptionSettings());
        if (_applying != null) node[_applying] = JsonSerializer.SerializeToNode(_requestedSetting);
        to.Post(new
        {
            type = "settings", applying = _applying,
            s = node,
            monitors = Screens.All().Select(m => new { device = m.Id, name = m.Name, primary = m.Primary, w = m.Bounds.Width, h = m.Bounds.Height, x = m.Bounds.Left, y = m.Bounds.Top }).ToArray(),
            work = work.Id,
            game = game.Id,
            sources = S.LyricsOrder.Where(LyricsSourceInfo.DefaultOrder.Contains).Select(x => new { id = x.ToString(), name = LyricsSourceInfo.Name(x), desc = LyricsSourceInfo.Description(x), on = S.LyricsEnabled.Contains(x), available = true }).ToArray(),
            hotkeys = Hotkeys.Actions.Select(a => new { id = a.Id, label = a.Label, keys = S.Hotkeys.GetValueOrDefault(a.Id, ""), failed = _hotkeys?.Failed.Contains(a.Id) == true }).ToArray(),
            cached = LyricsService.CachedCount(),
            version = Updater.Current.ToString(),
            pearInstalled = PearProcess.Installed,
        });
        to.Post(AccountJson());
        // On opening only (not after every setting change): ask Pear and send the update state.
        if (withPearStatus)
        {
            _ = PushPearStatusAsync(to);
            if (to == _settings) { to.Post(UpdateStatus()); to.Post(PearUpdateStatus()); CheckUpdatesSoon(); }
            _ = RefreshAccountAsync();
        }
    }

    /// <summary>While the settings page records a new shortcut, the old ones must not fire.</summary>
    public void SuspendHotkeys(bool on)
    {
        if (_quitting) return;
        if (on) _hotkeys?.Release();
        else _hotkeys?.Apply();
    }

    static readonly JsonSerializerOptions SettingsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    async Task PushPearStatusAsync(WebSurface to)
    {
        if (!_repairing)
        {
            // Opening the approval guide must not launch a second authorization dialog.
            if (!PearProcess.IsRunning() || PearPlugins.ApiEnabled() == false) Pear.Connection.RefreshProcess();
            else if (Pear.Connection.Current is not (PearState.AccessDenied or PearState.Authorizing)) await Pear.PingAsync();
        }
        if (to.IsShown) to.Post(PearStatus());
    }

    /// <summary>One setting changed in the settings window (or first run): save, apply, tell every screen.</summary>
    public void ChangeSetting(JsonElement msg, WebSurface from)
    {
        var key = msg.GetProperty("key").GetString() ?? "";
        var v = msg.GetProperty("value");
        bool B() => v.ValueKind == JsonValueKind.True;
        int I() => v.ValueKind == JsonValueKind.Number ? v.GetInt32() : int.TryParse(v.GetString(), out var n) ? n : 0;
        string Str() => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString();
        T E<T>() where T : struct, Enum => Enum.TryParse<T>(Str(), true, out var e) ? e : default;

        switch (key)
        {
            // 일반
            case "startWithWindows": S.StartWithWindows = B(); S.StartupChosen = true; Startup.Apply(S.StartWithWindows); break;
            case "pearHidden": S.PearHidden = B(); break;
            case "musicOutputFallback": S.MusicOutputFallback = B(); break;
            case "checkUpdates":
                S.CheckUpdates = B();
                if (S.CheckUpdates) { _ = CheckUpdateAsync(manual: false); _ = CheckPearUpdateAsync(manual: false); }
                else
                {
                    _updateCts?.Cancel();
                    Updater.Discard();
                    if (Updater.Enabled) { _updateState = "idle"; PushUpdate(); }
                    if (_pearUpdState != "installing")
                    {
                        _pearUpdateCts?.Cancel();
                        PearUpdater.Discard();
                        _pearUpdState = "idle";
                        PushPearUpdate();
                    }
                }
                break;
            case "hideWhenPaused": S.HideWhenPaused = B(); S.PauseHideChosen = true; break;
            case "songToast": S.SongToast = B(); break;
            case "islandOn": SetIsland(B()); break;
            case "islandMonitor":
                var where = Str();
                S.IslandAll = where == "all";
                if (!S.IslandAll) S.IslandMonitor = Screens.ByDevice(where)?.Id ?? "";
                Arrange();
                break;
            case "stripOn": SetStrip(B()); break;
            case "widgetOn": S.WidgetOn = B(); S.WidgetClosed = false; FlowSettings.Save(); Arrange(); PushModes(); break;
            case "mediaFlyout": S.MediaFlyout = B(); if (S.MediaFlyout) { MediaKeys.Start(); Audio.WatchSpeakerVolume(); } else MediaKeys.Stop(); break;
            case "upNext": S.UpNext = B(); break;
            case "stageReactive": S.StageReactive = B(); UpdateStageReactive(); break;
            case "pearDiscord" or "pearCrossfade": _ = ApplyPearAsync(key, B(), from); return;
            case "toastPosition": S.ToastPosition = E<ToastCorner>(); Toast?.Pop(Screens.Roles().Work, S.ToastPosition); break;
            // 모드 · 배치
            case "autoMode": S.AutoMode = B(); _stableTicks = 0; Arrange(); break;
            case "gameCompanion":
                S.GameCompanion = Str() switch { "A" => "A", "B" => "B", _ => "off" };
                Arrange();
                break;
            case "autoGame": S.AutoGame = B(); Arrange(); break;
            case "captionSize": S.CaptionSize = Math.Clamp(I(), FlowSettings.CaptionMinSize, FlowSettings.CaptionMaxSize); CaptionSettingChanged(); break;
            case "captionHome": S.CaptionX = FlowSettings.CaptionHomeX; S.CaptionY = FlowSettings.CaptionHomeY; CaptionSettingChanged(); break;
            case "captionEdit": EditCaption(); return;
            case "captionHidePaused":
                S.CaptionHidePaused = B();
                if (!S.CaptionHidePaused && _captionSilent) { _captionSilent = false; ArrangeCaption(); }
                break;
            case "autoIdle": S.AutoIdle = B(); break;
            case "idleMinutes": S.IdleMinutes = Math.Clamp(I(), 1, 120); break;
            case "workMonitor": S.WorkMonitor = Str(); if (S.GameMonitor == S.WorkMonitor) S.GameMonitor = ""; Arrange(); break;
            case "gameMonitor": S.GameMonitor = Str(); if (S.GameMonitor == S.WorkMonitor) S.WorkMonitor = ""; Arrange(); break;
            case "resetLayout": S.WidgetAnchor = null; S.WidgetRight = S.WidgetBottom = null; S.WidgetWidth = S.WidgetHeight = null; S.SetStripOffset(null); S.StripWidth = 420; S.StripLevel = 0; Arrange(); break;
            case "saveLayoutB":
                from.Post(new { type = "toast", text = FlowSettings.SaveNow()
                    ? "위젯과 작업표시줄 가사 위치를 저장했어요" : "배치를 저장하지 못했어요" });
                return;
            case "mode": RequestMode(Str()); break;
            case "askMonitor": S.AskMonitor = B(); break;
            // 화면
            case "widgetStyle": S.WidgetStyle = E<WidgetStyle>(); break;
            case "widgetSize": SetWidgetSize(E<WidgetSize>()); break;
            case "blur": S.BlurPercent = Math.Clamp(I(), 0, 100); break;
            case "opacity": S.OpacityPercent = Math.Clamp(I(), 0, 80); break;
            case "radius": S.CornerRadius = Math.Clamp(I(), 0, 40); break;
            case "mood": S.Mood = E<Mood>(); break;
            case "appearance": S.Appearance = E<Appearance>(); break;
            case "coverSlot": S.CoverSlot = E<CoverSlot>(); break;
            case "lyricsAlign": S.LyricsAlign = E<LyricsAlign>(); break;
            case "lyricsTextSize": S.LyricsTextSize = E<TextSize>(); CaptionSettingChanged(); break;
            // 가사
            case "lyricsOrder":
                var order = v.EnumerateArray().Select(x => Enum.TryParse<LyricsSource>(x.GetString(), out var s) ? s : (LyricsSource?)null).OfType<LyricsSource>().Where(LyricsSourceInfo.DefaultOrder.Contains).Distinct().ToList();
                foreach (var s in LyricsSourceInfo.DefaultOrder) if (!order.Contains(s)) order.Add(s);
                S.LyricsOrder = order;
                Lyrics.ForgetNext();
                break;
            case "lyricsSource":
                if (Enum.TryParse<LyricsSource>(msg.GetProperty("source").GetString(), out var src) && LyricsSourceInfo.DefaultOrder.Contains(src))
                {
                    if (B()) S.LyricsEnabled.Add(src); else S.LyricsEnabled.Remove(src);
                    Lyrics.ForgetNext();
                    if (_lyrics?.Status == "loading" || (!B() && (_lyrics?.Result?.Source == src || _search != null)))
                        _ = LoadLyricsAsync(Media.Current, _track);
                    if (_fix is { IsShown: true }) _ = LoadCandidatesAsync(_fix);
                }
                break;
            case "lyricsGlobalOffset":
                S.LyricsGlobalOffset = Math.Clamp((int)Math.Round(msg.GetProperty("value").GetDouble() / 100) * 100, -3000, 3000);
                SendLyricsOffset();
                break;
            case "showTranslation": S.ShowTranslation = B(); break;
            case "showRomanization": S.ShowRomanization = B(); break;
            case "hideCredits":
                S.LyricsHideCredits = B();
                if (_lyrics?.Result != null) SendLyrics(_lyrics);
                break;
            case "lyricsCache": S.LyricsCache = B(); if (!S.LyricsCache) Lyrics.ForgetNext(); break;
            case "clearCache":
                Lyrics.ForgetNext();
                Lyrics.ClearCache();
                from.Post(new { type = "toast", text = LyricsService.CachedCount() == 0
                    ? "저장된 가사를 비웠어요" : "일부 가사를 지우지 못했어요. 잠시 후 다시 시도해 주세요." });
                break;
            // 단축키
            case "hotkey":
                var action = msg.GetProperty("action").GetString() ?? "";
                var text = Str();
                if (Hotkeys.Actions.Any(a => a.Id == action) && (text.Length == 0 || Hotkeys.TryParse(text, out _, out _)))
                {
                    // Release the previous owner only if the user confirmed this exact conflict.
                    var owner = text.Length == 0 ? null : S.Hotkeys.FirstOrDefault(p => p.Key != action && p.Value == text).Key;
                    var replace = msg.TryGetProperty("replace", out var prior) ? prior.GetString() : null;
                    if (owner != replace)
                    {
                        from.Post(new { type = "toast", text = "단축키가 바뀌었어요. 다시 지정해 주세요." });
                        break;
                    }
                    if (owner != null) S.Hotkeys[owner] = "";
                    S.Hotkeys[action] = text;
                    _hotkeys?.Apply();
                }
                break;
            case "hotkeysDefault": S.Hotkeys = Hotkeys.Defaults(); _hotkeys?.Apply(); break;
            // 연결
            case "pearWithFlow": S.PearWithFlow = B(); if (S.PearWithFlow) EnsurePear(); break;
            case "pearOnly": S.PearOnly = B(); Media.Refresh(); break;
            case "pearReconnect": _ = RepairPearAsync("reconnect"); return;
            case "pearPort": _ = ApplyPearAsync(key, I(), from); return;
            // 도움말 · 정보
            case "hints": S.Hints = B(); break;
            case "openLogs": Shell.Open(FlowPaths.Logs); break;
            case "zipLogs":
                var zip = Shell.ZipLogs();
                from.Post(new { type = "toast", text = zip != null ? "바탕화면에 로그 압축 파일을 만들었어요" : "로그를 묶지 못했어요" });
                if (zip != null) Shell.Open(Path.GetDirectoryName(zip)!);
                break;
            case "checkUpdate": _ = CheckUpdateAsync(manual: true); _ = CheckPearUpdateAsync(manual: true); return;
            case "updateNow": UpdateNow(); return;
            default:
                Log.Write($"unknown setting {key}");
                return;
        }
        FlowSettings.Save();
        if (key is "widgetStyle" or "widgetSize" or "blur" or "opacity" or "radius" or "mood" or "appearance" or "coverSlot" or "lyricsAlign" or "lyricsTextSize" or "showTranslation" or "showRomanization" or "hints")
            PushLook();
        if (key is "autoMode" or "mode" or "hotkey" or "hotkeysDefault") PushModes();
        // Every open settings-like screen shows the new values.
        foreach (var s in new WebSurface?[] { _settings, _firstRun }) if (s is { IsShown: true }) PushSettings(s, withPearStatus: key == "pearWithFlow");
    }
}
