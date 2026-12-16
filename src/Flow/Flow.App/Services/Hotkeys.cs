namespace Flow.Services;

/// <summary>
/// Global shortcuts (설정 → 단축키). Each action has a text like "Ctrl+Alt+1"; registration happens on the host
/// window, and a shortcut another app already owns is reported instead of silently failing.
/// </summary>
internal sealed class Hotkeys
{
    public static readonly (string Id, string Label)[] Actions =
    [
        ("modeA", "모드 A 감상형"),
        ("modeB", "모드 B 작업형"),
        ("modeC", "모드 C 게임형"),
        ("modeD", "모드 D 숨김"),
        ("hideAll", "가사 창 모두 숨기기 · 보이기"),
        ("toggle", "재생 · 일시정지"),
        ("next", "다음 곡"),
        ("prev", "이전 곡"),
        ("volUp", "볼륨 올리기"),
        ("volDown", "볼륨 내리기"),
        ("lyricsSooner", "가사가 늦을 때: 가사 0.1초 당기기"),
        ("lyricsLater", "가사가 빠를 때: 가사 0.1초 미루기"),
    ];

    public static Dictionary<string, string> Defaults() => new()
    {
        ["modeA"] = "Ctrl+Alt+1",
        ["modeB"] = "Ctrl+Alt+2",
        ["modeC"] = "Ctrl+Alt+3",
        ["modeD"] = "Ctrl+Alt+4",
        ["hideAll"] = "Ctrl+Alt+H",
        ["toggle"] = "Ctrl+Alt+P", // Ctrl+Alt+Space is often taken (IME, other players)
        ["next"] = "Ctrl+Alt+Right",
        ["prev"] = "Ctrl+Alt+Left",
        ["volUp"] = "Ctrl+Alt+Up",
        ["volDown"] = "Ctrl+Alt+Down",
        ["lyricsSooner"] = "Ctrl+Alt+PageUp",
        ["lyricsLater"] = "Ctrl+Alt+PageDown",
    };

    readonly nint _hwnd;
    readonly Dictionary<int, string> _byId = [];
    public HashSet<string> Failed { get; } = [];
    public event Action<string>? Pressed;

    public Hotkeys(MessageWindow host)
    {
        _hwnd = host.Handle;
        host.Message += (msg, wParam, _) =>
        {
            if (msg != Native.WM_HOTKEY || !_byId.TryGetValue((int)wParam, out var action)) return false;
            Pressed?.Invoke(action);
            return true;
        };
    }

    /// <summary>(Re)registers every shortcut from the settings.</summary>
    public void Apply()
    {
        foreach (var id in _byId.Keys) Native.UnregisterHotKey(_hwnd, id);
        _byId.Clear();
        Failed.Clear();
        var next = 100;
        foreach (var (action, _) in Actions)
        {
            if (!FlowSettings.Current.Hotkeys.TryGetValue(action, out var text) || !TryParse(text, out var mods, out var vk)) continue;
            var id = next++;
            if (Native.RegisterHotKey(_hwnd, id, mods | Native.MOD_NOREPEAT, vk)) _byId[id] = action;
            else { Failed.Add(action); Log.Write($"shortcut {text} for {action} is taken by another app"); }
        }
    }

    public void Release()
    {
        foreach (var id in _byId.Keys) Native.UnregisterHotKey(_hwnd, id);
        _byId.Clear();
    }

    /// <summary>"Ctrl+Alt+Shift+Win+Key" with Key = A–Z, 0–9, F1–F24, Space, Left/Right/Up/Down, Home, End, PageUp, PageDown.</summary>
    public static bool TryParse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (var p in parts[..^1])
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift": mods |= 0x4; break;
                case "win": mods |= 0x8; break;
                default: return false;
            }
        }
        var key = parts[^1];
        if (key.Length is 2 or 3 && (key[0] is 'F' or 'f') && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24) { vk = (uint)(0x6F + f); return true; }
        if (mods == 0) return false;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) { vk = char.ToUpperInvariant(key[0]); return true; }
        if (key.Length == 7 && key.StartsWith("Numpad", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(key[6]))
        {
            if ((mods & 0x4) != 0) return false; // Shift can map keypad digits to navigation keys.
            vk = (uint)(0x60 + key[6] - '0');
            return true;
        }
        vk = key.ToLowerInvariant() switch
        {
            "space" => 0x20, "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28,
            "home" => 0x24, "end" => 0x23, "pageup" => 0x21, "pagedown" => 0x22, "insert" => 0x2D,
            _ => 0u,
        };
        return vk != 0;
    }
}
