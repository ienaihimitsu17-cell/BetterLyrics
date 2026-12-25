using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Flow.Services.Lyrics;

namespace Flow.Services;

/// <summary>Where Flow keeps its files: %LocalAppData%\Flow.</summary>
internal static class FlowPaths
{
    public static string Root { get; } = Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flow")).FullName;

    public static void WriteAtomic(string path, string text)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string WebData => Path.Combine(Root, "WebView2");
    public static string Logs => Directory.CreateDirectory(Path.Combine(Root, "logs")).FullName;

    /// <summary>The folder next to Flow.exe that holds the screens (ui\).</summary>
    public static string Ui => Path.Combine(AppContext.BaseDirectory, "ui");
    public static string Asset(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", name);
}

[JsonConverter(typeof(JsonStringEnumConverter))] internal enum WidgetSize { Small, Normal, Large }
/// <summary>Widget looks from the mockup: 앨범 배경 / 앨범 색 / 미니멀 / 글래스.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum WidgetStyle { Cover, Album, Minimal, Glass }
/// <summary>배경 무드: cover colours / slow gradient / time of day / calm single colour.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum Mood { Album, Gradient, Time, Calm }
/// <summary>밝기 테마 of the main menu, settings and menus: by the time of day, or always light / dark.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum Appearance { Auto, Light, Dark }
/// <summary>커버 자리 on the big lyrics screens.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum CoverSlot { Cover, Framed, Clock, Hidden }
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum LyricsAlign { Auto, Center, Left }
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum TextSize { Small, Normal, Large }
[JsonConverter(typeof(JsonStringEnumConverter))] internal enum ToastCorner { TopRight, BottomRight, BottomLeft }

internal sealed record RecentSong(string VideoId, string Title, string Artist, string? Image);

/// <summary>A phone paired for 폰으로 조작. Only a hash of its key is kept.</summary>
internal sealed record RemoteDevice(string Id, string Name, string KeyHash, DateTime Added, DateTime LastSeen);

/// <summary>Everything the user can change. Saved as JSON shortly after every change.</summary>
internal sealed class FlowSettings
{
    // ---- 일반
    /// <summary>On by default (or the installer's checkbox) until the user changes it (설정 → 일반, or the first-run screen).</summary>
    public bool StartWithWindows { get; set; } = true;
    /// <summary>The user has set 윈도우를 켜면 Flow 시작 themselves (older builds turned it on by default).</summary>
    public bool StartupChosen { get; set; }
    /// <summary>Playback device for the music (Windows endpoint id); null = whatever Windows uses by default.</summary>
    public string? MusicOutput { get; set; }
    public string? MusicOutputName { get; set; }
    /// <summary>When the chosen device disconnects: keep playing on the default device (true) or pause (false).</summary>
    public bool MusicOutputFallback { get; set; } = true;
    /// <summary>"Follow Windows" was chosen while Pear was closed: Windows still has the old per-app device
    /// for Pear and it is cleared when Pear next starts (kept across restarts of Flow).</summary>
    public bool MusicOutputPendingClear { get; set; }
    /// <summary>The update version whose main-menu popover was answered with "다음에 켤 때".</summary>
    public string? UpdateDismissed { get; set; }
    /// <summary>Last confirmed user setting. Never sent automatically on startup.</summary>
    public int? LastVolume { get; set; }
    public SessionLimit? PearSessionLimit { get; set; }
    public FadeRecovery? InterruptedFade { get; set; }
    /// <summary>The music panel sits against the lyrics window (true) or where it was dragged.</summary>
    public bool PanelDocked { get; set; } = true;
    public bool HideWhenPaused { get; set; }
    /// <summary>The user set 일시정지하면 위젯 숨기기 themselves (earlier builds had it on without asking).</summary>
    public bool PauseHideChosen { get; set; }
    public bool SongToast { get; set; } = true;
    /// <summary>Old name of <see cref="IslandOn"/> (when the island replaced the widget); read once, then dropped.</summary>
    public string? BLook { get; set; }
    /// <summary>섬: a small pill at the top centre with the line being sung, in every mode (alone in D).</summary>
    public bool IslandOn { get; set; }
    /// <summary>위젯 (B). Off: B shows only what else is on (taskbar lyrics, the island).</summary>
    public bool WidgetOn { get; set; } = true;
    /// <summary>Where the island sits: its centre as a share of the monitor's width, at the top or the bottom.</summary>
    public double IslandX { get; set; } = 0.5;
    public bool IslandBottom { get; set; }
    /// <summary>How far (CSS px) the island sits from that top or bottom edge.</summary>
    public double IslandY { get; set; }
    /// <summary>The monitor the island was dragged to ("" = the B monitor).</summary>
    public string IslandMonitor { get; set; } = "";
    /// <summary>설정 › 섬을 띄울 모니터 › 모든 모니터: one island on every monitor (IslandMonitor holds the main one).</summary>
    public bool IslandAll { get; set; }
    /// <summary>작업표시줄 가사 (B).</summary>
    public bool StripOn { get; set; } = true;
    /// <summary>미디어 키 · 소리 크기를 바꾸면 Flow의 작은 알림 (위쪽 가운데).</summary>
    public bool MediaFlyout { get; set; } = true;
    /// <summary>곡이 끝나기 10초 전에 다음 곡을 살짝 알려 줘요.</summary>
    public bool UpNext { get; set; } = true;
    /// <summary>A 감상형 배경이 지금 나오는 소리에 맞춰 움직여요.</summary>
    public bool StageReactive { get; set; } = true;
    /// <summary>Which player Flow follows ("" = 자동: Pear first, else what Windows calls current).</summary>
    public string PreferredPlayer { get; set; } = "";
    public ToastCorner ToastPosition { get; set; } = ToastCorner.TopRight;
    public bool CheckUpdates { get; set; } = true;

    // ---- 모드 · 배치
    public string Mode { get; set; } = "B";
    public bool AutoMode { get; set; } = true;
    public string GameCompanion { get; set; } = "off";
    public bool AutoGame { get; set; } = true;
    public bool AutoIdle { get; set; } = true;
    public int IdleMinutes { get; set; } = 5;
    /// <summary>Display ids (legacy GDI names are upgraded on startup). Empty = decide automatically.</summary>
    public string WorkMonitor { get; set; } = "";
    public string GameMonitor { get; set; } = "";
    public bool WidgetLocked { get; set; }
    /// <summary>"모두 숨기기" (Ctrl+Alt+H): every lyrics screen hidden, whatever the mode.</summary>
    public bool HiddenAll { get; set; }
    /// <summary>The widget's × was pressed: B shows only the taskbar lyrics until the widget is asked for again.</summary>
    public bool WidgetClosed { get; set; }

    // ---- 위젯
    public WidgetSize WidgetSize { get; set; } = WidgetSize.Normal;
    /// <summary>Card size the user dragged the widget to (CSS px); null = the chosen size's default.</summary>
    public double? WidgetWidth { get; set; }
    public double? WidgetHeight { get; set; }
    public WidgetStyle WidgetStyle { get; set; } = WidgetStyle.Cover;
    /// <summary>Monitor (device name) picked for each mode: "A" wallpaper lyrics, "B" widget + taskbar, "C" game subtitles.</summary>
    public Dictionary<string, string> ModeMonitors { get; set; } = [];
    /// <summary>Ask which monitor when a mode is picked with the mouse (with 2+ monitors). Shortcuts never ask.</summary>
    public bool AskMonitor { get; set; } = true;
    // Work-area-relative CSS insets survive changes of DPI and desktop origin.
    public sealed record Anchor(string Monitor, double Right, double Bottom);
    public Anchor? WidgetAnchor { get; set; }
    public void SaveAnchor(Screen screen, int right, int bottom)
    {
        WidgetAnchor = new(screen.Id, (screen.Work.Right - right) / screen.Scale, (screen.Work.Bottom - bottom) / screen.Scale);
        WidgetRight = WidgetBottom = null;
    }
    // Absolute coordinates written by older versions.
    public int? WidgetRight { get; set; }
    public int? WidgetBottom { get; set; }

    // ---- 화면
    public int BlurPercent { get; set; } = 60;
    public int OpacityPercent { get; set; } = 15;
    public int CornerRadius { get; set; } = 26;
    public Mood Mood { get; set; } = Mood.Album;
    public Appearance Appearance { get; set; } = Appearance.Auto;
    public CoverSlot CoverSlot { get; set; } = CoverSlot.Cover;
    public LyricsAlign LyricsAlign { get; set; } = LyricsAlign.Auto;
    public TextSize LyricsTextSize { get; set; } = TextSize.Normal;

    // ---- C 게임 자막: where the current line sits on the game monitor, as fractions of
    // that monitor (center x, center y of the current line), and its size in CSS px
    // (null: follows 글자 크기 and the monitor width, as before).
    public const double CaptionHomeX = .5, CaptionHomeY = .85;
    public const int CaptionMinSize = 16, CaptionMaxSize = 64;
    public double CaptionX { get; set; } = CaptionHomeX;
    public double CaptionY { get; set; } = CaptionHomeY;
    public int? CaptionSize { get; set; }
    /// <summary>C: the caption fades away when no song has played for a few seconds.</summary>
    public bool CaptionHidePaused { get; set; } = true;

    // ---- 작업표시줄 가사
    // Relative to the taskbar's left edge in CSS px. Old files saved physical
    // pixels, sometimes without a scale. Migrate once on the selected display.
    public double? StripOffset { get; set; }
    public double? StripScale { get; set; }
    public int? StripLeft { get; set; }
    public void SetStripOffset(double? offset)
    {
        StripOffset = offset;
        StripLeft = null;
        StripScale = null;
    }
    public int StripWidth { get; set; } = 420;     // CSS px
    public int StripLevel { get; set; } = 0;       // 0 = one line in the taskbar, 1 = three lines above it

    // ---- 가사
    public List<LyricsSource> LyricsOrder { get; set; } = [.. LyricsSourceInfo.DefaultOrder];
    public HashSet<LyricsSource> LyricsEnabled { get; set; } =
        [LyricsSource.YouTubeMusic, LyricsSource.LrcLib, LyricsSource.QQ, LyricsSource.Netease, LyricsSource.Kugou, LyricsSource.Amll, LyricsSource.Local];
    /// <summary>YouTube Music's own lyrics were switched on (and put first) once for older settings files.</summary>
    public bool LyricsYouTubeAdded { get; set; }
    /// <summary>Moves every song's lyrics earlier (+) or later (−), in ms, on top of each song's own fix.</summary>
    public int LyricsGlobalOffset { get; set; }
    public bool ShowTranslation { get; set; } = true;
    public bool ShowRomanization { get; set; }
    public bool LyricsHideCredits { get; set; } = true;
    public bool LyricsCache { get; set; } = true;

    // ---- 단축키 (action → "Ctrl+Alt+1")
    public Dictionary<string, string> Hotkeys { get; set; } = Services.Hotkeys.Defaults();

    // ---- 연결
    public int PearPort { get; set; } = 26538;
    /// <summary>Access token Pear hands out after the user allows Flow once. Local to this PC.</summary>
    [JsonIgnore] public string PearToken { get; set; } = "";

    // Tokens from older versions were issued to the default installation.
    internal string? PearOwner { get; set; }
    string Credential => PearOwner == null ? PearToken : PearOwner + "\n" + PearToken;

    // Disk only. Cache the protected value across frequent slider saves.
    static string? _plain, _protected;
    static void LoadToken(string text, FlowSettings loaded)
    {
        _plain = _protected = null;
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("PearCredential", out var secret))
        {
            try
            {
                _protected = secret.GetString();
                if (!string.IsNullOrEmpty(_protected))
                {
                    _plain = PearSecret.Unprotect(_protected);
                    var split = _plain.IndexOf('\n');
                    if (split >= 0) loaded.PearOwner = _plain[..split];
                    loaded.PearToken = _plain[(split + 1)..];
                }
            }
            catch (Exception) { Log.Write("Pear credential unavailable, approval required"); }
        }
        else if (doc.RootElement.TryGetProperty("PearToken", out var token) && token.ValueKind == JsonValueKind.String)
            loaded.PearToken = token.GetString() ?? "";
    }
    public bool PearWithFlow { get; set; } = true;
    public bool PearHidden { get; set; } = true;
    public bool PearOnly { get; set; } = true;

    // ---- 도움말 / 첫 실행
    public bool Hints { get; set; } = true;
    public bool FirstRunDone { get; set; }

    // ---- 기억
    /// <summary>The last Pear song Flow saw, for "이어서 듣기" on the main menu.</summary>
    public RecentSong? LastSong { get; set; }
    /// <summary>최근 들은 곡: newest first, each song once.</summary>
    public List<RecentSong> RecentSongs { get; set; } = [];

    // ---- 폰으로 조작: a remote page for phones on the same Wi-Fi (off until turned on in the main menu)
    public bool RemoteOn { get; set; }
    public int RemotePort { get; set; } = 47213;
    public List<RemoteDevice> RemoteDevices { get; set; } = [];
    public bool RecentTextDecoded { get; set; }

    [JsonIgnore] public static FlowSettings Current { get; private set; } = new();

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static bool SaveBlocked { get; private set; }
    public static bool Recovered { get; private set; }
    public static event Action? Resumed;

    static FlowSettings Defaults()
    {
        var value = new FlowSettings();
        value.Repair();
        return value;
    }

    public static void Load()
    {
        lock (SaveGate)
        {
            ++_revision;
            _saveTimer?.Dispose();
            Recovered = false;
            var loaded = Read(startup: true);
            SaveBlocked = loaded == null;
            Current = loaded ?? Defaults();
            if (Recovered) Write(Current);
        }
    }

    static FlowSettings? Read(bool startup)
    {
        string? damaged = null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                string text;
                try { text = File.ReadAllText(FlowPaths.Settings); }
                catch (FileNotFoundException) { return Defaults(); }
                try
                {
                    var loaded = JsonSerializer.Deserialize<FlowSettings>(text, Json) ?? throw new JsonException();
                    loaded.Repair();
                    LoadToken(text, loaded);
                    return loaded;
                }
                catch (JsonException)
                {
                    // A writer may briefly have truncated the file. Never replace a
                    // changing file or reset until the original has been preserved.
                    if (text == damaged)
                    {
                        File.Move(FlowPaths.Settings, FlowPaths.Settings + ".corrupt", overwrite: true);
                        Recovered = true;
                        Log.Write("settings: invalid JSON preserved as settings.json.corrupt, using defaults");
                        return Defaults();
                    }
                    if (attempt >= 4) return null;
                    damaged = text;
                }
            }
            catch (Exception ex)
            {
                if (!startup || attempt >= 4 || ex is not (IOException or UnauthorizedAccessException))
                {
                    if (startup) Log.Write($"settings unavailable ({ex.GetType().Name}), retry on save");
                    return null;
                }
            }
            Thread.Sleep(60 << attempt); // initial load only: 60 + 120 + 240 + 480 ms
        }
    }

    // A late unlock must not turn a session started with defaults into a
    // wholesale reset. Merge on the caller thread, before taking a timer snapshot.
    static bool ResumeSaving()
    {
        if (!SaveBlocked) return true;
        var disk = Read(startup: false);
        if (disk == null) return false;
        var original = JsonSerializer.SerializeToNode(Defaults(), Json)!.AsObject();
        var live = JsonSerializer.SerializeToNode(Current, Json)!.AsObject();
        var merged = JsonSerializer.SerializeToNode(disk, Json)!.AsObject();
        foreach (var (key, value) in live)
            if (!JsonNode.DeepEquals(value, original[key])) merged[key] = value?.DeepClone();
        var result = merged.Deserialize<FlowSettings>(Json)!;
        var issuer = Current.PearToken.Length > 0 ? Current : disk;
        result.PearToken = issuer.PearToken;
        result.PearOwner = issuer.PearOwner;
        Current = result;
        SaveBlocked = false;
        Log.Write("settings: saving resumed");
        Resumed?.Invoke();
        return true;
    }

    /// <summary>Fills in anything an older settings file did not have and keeps values in range.</summary>
    void Repair()
    {
        LyricsOrder ??= [];
        if (BLook == "island") IslandOn = true;
        BLook = null;
        PreferredPlayer ??= "";
        IslandMonitor ??= "";
        if (IslandX is < 0 or > 1 || double.IsNaN(IslandX)) IslandX = 0.5;
        if (IslandY is < 0 or > 4000 || double.IsNaN(IslandY)) IslandY = 0;
        RecentSongs ??= [];
        if (!RecentTextDecoded)
        {
            static RecentSong Decode(RecentSong song) => song with
                { Title = ExternalText.Decode(song.Title), Artist = ExternalText.Decode(song.Artist) };
            if (LastSong != null) LastSong = Decode(LastSong);
            RecentSongs = RecentSongs.Where(s => s != null).Select(Decode).ToList();
            RecentTextDecoded = true;
        }
        LyricsEnabled ??= [];
        Hotkeys ??= [];
        ModeMonitors ??= [];
        if (!LyricsYouTubeAdded)
        {
            LyricsYouTubeAdded = true;
            LyricsOrder.Remove(LyricsSource.YouTubeMusic);
            LyricsOrder.Insert(0, LyricsSource.YouTubeMusic);
            LyricsEnabled.Add(LyricsSource.YouTubeMusic);
        }
        foreach (var s in LyricsSourceInfo.DefaultOrder)
            if (!LyricsOrder.Contains(s)) LyricsOrder.Add(s);
        LyricsOrder = LyricsOrder.Where(LyricsSourceInfo.DefaultOrder.Contains).Distinct().ToList();
        LyricsEnabled.IntersectWith(LyricsSourceInfo.DefaultOrder);
        foreach (var (k, v) in Services.Hotkeys.Defaults())
            Hotkeys.TryAdd(k, v);
        // Starting with Windows is the default; the installer's checkbox wins until the user picks in settings.
        if (!StartupChosen) StartWithWindows = Startup.InstallerChoice() ?? true;
        if (!PauseHideChosen) HideWhenPaused = false;  // same: the widget vanished 5 s after pausing
        if (Mode is not ("A" or "B" or "C" or "D")) Mode = "B";
        if (GameCompanion is not ("A" or "B")) GameCompanion = "off";
        IdleMinutes = Math.Clamp(IdleMinutes, 1, 120);
        BlurPercent = Math.Clamp(BlurPercent, 0, 100);
        OpacityPercent = Math.Clamp(OpacityPercent, 0, 80);
        CornerRadius = Math.Clamp(CornerRadius, 0, 40);
        if (RemotePort is < 1024 or > 65535) RemotePort = 47213;
        RemoteDevices ??= [];
        CaptionX = double.IsFinite(CaptionX) ? Math.Clamp(CaptionX, 0, 1) : CaptionHomeX;
        CaptionY = double.IsFinite(CaptionY) ? Math.Clamp(CaptionY, 0, 1) : CaptionHomeY;
        if (CaptionSize is { } cs) CaptionSize = Math.Clamp(cs, CaptionMinSize, CaptionMaxSize);
        StripWidth = Math.Clamp(StripWidth, 160, 900);
        StripLevel = Math.Clamp(StripLevel, 0, 1);
        LyricsGlobalOffset = Math.Clamp(LyricsGlobalOffset, -3000, 3000);
        if (WidgetWidth is { } ww) WidgetWidth = double.IsFinite(ww) ? Math.Clamp(ww, 300, 1100) : null;
        if (WidgetHeight is { } wh) WidgetHeight = double.IsFinite(wh) ? Math.Clamp(wh, 84, 1000) : null;
        if (PearPort is < 1 or > 65535) PearPort = 26538;
    }

    static Timer? _saveTimer;
    static readonly object SaveGate = new();

    static int _revision;

    // The timer must never enumerate a collection the UI can still change.
    FlowSettings Snapshot()
    {
        var copy = (FlowSettings)MemberwiseClone();
        copy.ModeMonitors = new(ModeMonitors);
        copy.Hotkeys = new(Hotkeys);
        copy.LyricsEnabled = new(LyricsEnabled);
        copy.LyricsOrder = [.. LyricsOrder];
        copy.RecentSongs = [.. RecentSongs];
        copy.RemoteDevices = [.. RemoteDevices];
        return copy;
    }

    public static void Save()
    {
        if (!ResumeSaving()) return;
        var copy = Current.Snapshot();
        lock (SaveGate)
        {
            var revision = ++_revision;
            _saveTimer?.Dispose();
            _saveTimer = new Timer(_ =>
            {
                lock (SaveGate)
                    if (revision == _revision) Write(copy);
            }, null, 400, Timeout.Infinite);
        }
    }

    public static bool SaveNow()
    {
        if (!ResumeSaving()) return false;
        lock (SaveGate)
        {
            ++_revision;
            _saveTimer?.Dispose();
            _saveTimer = null;
            return Write(Current);
        }
    }

    static bool Write(FlowSettings value)
    {
        if (SaveBlocked) return false;
        try
        {
            var node = JsonSerializer.SerializeToNode(value, Json)!.AsObject();
            if (value.PearToken.Length == 0) _plain = _protected = null;
            else
            {
                var credential = value.Credential;
                if (_plain != credential)
                {
                    try
                    {
                        _protected = PearSecret.Protect(credential);
                        _plain = credential;
                    }
                    catch (Exception)
                    {
                        _plain = _protected = null;
                        Log.Write("Pear credential protection failed, saving preferences only");
                    }
                }
                if (_protected != null) node["PearCredential"] = _protected;
            }
            FlowPaths.WriteAtomic(FlowPaths.Settings, node.ToJsonString(Json));
            return true;
        }
        catch (Exception ex) { Log.Write($"settings save failed: {ex.GetType().Name}"); return false; }
    }
}

/// <summary>Plain text log in %LocalAppData%\Flow\logs, one file per day.</summary>
internal static class Log
{
    // Single writer, no disk I/O on the UI thread. Wake immediately on Write,
    // including volume commands. Bound the backlog even on a stalled disk.
    static readonly Queue<string> Pending = new();
    // A lone trace must not sit in memory until the next usage report.
    // Arm once per burst. Write (including volume and queue) still wakes immediately.
    static readonly Timer Deadline = new(_ =>
    {
        lock (Pending)
            if (Pending.Count != 0) _writer ??= Task.Run(Drain);
    });
    static Task? _writer;
    static int _dropped;

    public static void Trace(string line) => Enqueue(line, false);
    public static void Write(string line)
    {
        System.Diagnostics.Debug.WriteLine("[Flow] " + line);
        Enqueue(line, true);
    }

    static void Enqueue(string line, bool write)
    {
        lock (Pending)
        {
            if (!write && Pending.Count >= 128) return;
            if (Pending.Count >= 2048) { Pending.Dequeue(); _dropped++; }
            Pending.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            if (write)
            {
                if (_writer == null && Pending.Count > 1) Deadline.Change(Timeout.Infinite, Timeout.Infinite);
                _writer ??= Task.Run(Drain);
            }
            else if (_writer == null && Pending.Count == 1) Deadline.Change(180, Timeout.Infinite);
        }
    }

    static void Drain()
    {
        while (true)
        {
            string batch;
            lock (Pending)
            {
                if (Pending.Count == 0) { _writer = null; return; }
                batch = (_dropped > 0 ? $"log backlog: {_dropped} dropped{Environment.NewLine}" : "") + string.Concat(Pending);
                Pending.Clear();
                _dropped = 0;
            }
            try { File.AppendAllText(Path.Combine(FlowPaths.Logs, $"flow-{DateTime.Now:yyyyMMdd}.log"), batch); }
            catch { /* logging must never take the app down */ }
        }
    }

    public static void Flush()
    {
        Task? writer;
        lock (Pending)
        {
            if (Pending.Count != 0) _writer ??= Task.Run(Drain);
            writer = _writer;
        }
        writer?.Wait(1000);
    }
}
