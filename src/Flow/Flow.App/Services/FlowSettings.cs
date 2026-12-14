using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flow.Services;

/// <summary>Where Flow keeps its files: %LocalAppData%\Flow.</summary>
internal static class FlowPaths
{
    public static string Root { get; } = Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flow")).FullName;

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string WebData => Path.Combine(Root, "WebView2");
    public static string Logs => Directory.CreateDirectory(Path.Combine(Root, "logs")).FullName;
    public static string LyricsCache => Directory.CreateDirectory(Path.Combine(Root, "lyrics")).FullName;

    /// <summary>The folder next to Flow.exe that holds the screens (ui\).</summary>
    public static string Ui => Path.Combine(AppContext.BaseDirectory, "ui");
    public static string Asset(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", name);
}

internal enum WidgetSize { Small, Normal, Large }

internal sealed record RecentSong(string VideoId, string Title, string Artist, string? Image);

/// <summary>Widget looks from the mockup: 앨범 배경 / 앨범 색 / 미니멀 / 글래스.</summary>
internal enum WidgetStyle { Cover, Album, Minimal, Glass }

/// <summary>Everything the user can change. Saved as JSON whenever something changes.</summary>
internal sealed class FlowSettings
{
    public WidgetSize WidgetSize { get; set; } = WidgetSize.Normal;
    public WidgetStyle WidgetStyle { get; set; } = WidgetStyle.Cover;
    public bool WidgetVisible { get; set; } = true;

    /// <summary>Bottom-right corner of the widget card in physical pixels; null = default corner.</summary>
    public int? WidgetRight { get; set; }
    public int? WidgetBottom { get; set; }

    public int PearPort { get; set; } = 26538;

    /// <summary>The last Pear song Flow saw, for "이어서 듣기" on the main menu.</summary>
    public RecentSong? LastSong { get; set; }

    /// <summary>Switch A/B/C/D by itself (game → C, away → A). Saved now, used when modes arrive.</summary>
    public bool AutoMode { get; set; } = true;

    public string Mode { get; set; } = "B";

    /// <summary>Access token Pear hands out after the user allows Flow once. Local to this PC.</summary>
    public string PearToken { get; set; } = "";

    [JsonIgnore] public static FlowSettings Current { get; private set; } = new();

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static void Load()
    {
        try
        {
            if (File.Exists(FlowPaths.Settings))
                Current = JsonSerializer.Deserialize<FlowSettings>(File.ReadAllText(FlowPaths.Settings), Json) ?? new();
        }
        catch (Exception ex)
        {
            Log.Write($"settings unreadable, using defaults: {ex.Message}");
            Current = new();
        }
    }

    static Timer? _saveTimer;

    /// <summary>Saves shortly after the last change, so dragging or scrolling doesn't write every frame.</summary>
    public static void Save()
    {
        _saveTimer?.Dispose();
        _saveTimer = new Timer(_ =>
        {
            try { File.WriteAllText(FlowPaths.Settings, JsonSerializer.Serialize(Current, Json)); }
            catch (Exception ex) { Log.Write($"settings save failed: {ex.Message}"); }
        }, null, 400, Timeout.Infinite);
    }
}

/// <summary>Plain text log in %LocalAppData%\Flow\logs, one file per day.</summary>
internal static class Log
{
    static readonly object Gate = new();

    public static void Write(string line)
    {
        System.Diagnostics.Debug.WriteLine("[Flow] " + line);
        try
        {
            lock (Gate)
                File.AppendAllText(Path.Combine(FlowPaths.Logs, $"flow-{DateTime.Now:yyyyMMdd}.log"), $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch { /* logging must never take the app down */ }
    }
}
