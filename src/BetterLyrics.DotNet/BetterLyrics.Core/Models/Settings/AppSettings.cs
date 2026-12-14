using BetterLyrics.Core.Collections;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Entities;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterLyrics.Core.Models.Settings;

public partial class AppSettings : ObservableObject
{
    public string Version { get; set; } = MetadataHelper.AppVersion;

    [ObservableProperty]
    public partial TranslationSettings TranslationSettings { get; set; } = new();

    [ObservableProperty]
    public partial GeneralSettings GeneralSettings { get; set; } = new();

    [ObservableProperty]
    public partial MusicGallerySettings MusicGallerySettings { get; set; } = new();

    [ObservableProperty]
    public partial LyricsCardSettings LyricsCardSettings { get; set; } = new();

    [ObservableProperty]
    public partial AdvancedSettings AdvancedSettings { get; set; } = new();

    [ObservableProperty]
    public partial LyricsSaveConfig LyricsSaveConfig { get; set; } = new();

    [ObservableProperty] public partial SystemTraySettings SystemTraySettings { get; set; } = new();

    [ObservableProperty] public partial WidgetSettings WidgetSettings { get; set; } = new();

    [ObservableProperty]
    public partial DiscordSettings DiscordSettings { get; set; } = new();

    [ObservableProperty]
    public partial LastFMSettings LastFMSettings { get; set; } = new();

    [ObservableProperty]
    public partial FullyObservableCollection<MediaFolder> LocalMediaFolders { get; set; } = [];

    [ObservableProperty]
    public partial FullyObservableCollection<MediaSourceProviderInfo> MediaSourceProvidersInfo { get; set; } = [];

    [Obsolete]
    [ObservableProperty]
    public partial FullyObservableCollection<MappedSongSearchQuery> MappedSongSearchQueries { get; set; } = [];

    [ObservableProperty]
    public partial FullyObservableCollection<LyricsWindowStatus> WindowBoundsRecords { get; set; } = [];

    /// <summary>Desktop modes (A/B/C/D): sets of lyrics windows switched together from the tray.</summary>
    [ObservableProperty]
    public partial FullyObservableCollection<DesktopMode> DesktopModes { get; set; } = [];

    [ObservableProperty]
    public partial Guid ActiveDesktopModeId { get; set; }

    /// <summary>Port of Pear Desktop's API Server plugin (its default is 26538).</summary>
    [ObservableProperty]
    public partial int PearApiPort { get; set; } = 26538;

    /// <summary>Access token Pear handed out after the user allowed BetterLyrics once.</summary>
    [ObservableProperty]
    public partial string PearApiToken { get; set; } = string.Empty;

    /// <summary>Start Pear Desktop hidden in the background when BetterLyrics starts.</summary>
    [ObservableProperty]
    public partial bool AutoLaunchPear { get; set; } = true;

    /// <summary>Widget / menu style of the approved mockups: 5 album background (default), 1 glass, 2 album colour, 3 minimal.</summary>
    [ObservableProperty]
    public partial int FlowStyle { get; set; } = 5;

    /// <summary>Background blur of the album-art style, 0–100 (mockup default 60%).</summary>
    [ObservableProperty]
    public partial int FlowBlurPercent { get; set; } = 60;

    /// <summary>Widget transparency, 0–100 (mockup default 15%).</summary>
    [ObservableProperty]
    public partial int FlowTransparencyPercent { get; set; } = 15;

    /// <summary>Corner radius of widgets and menus in DIPs (mockup default 26).</summary>
    [ObservableProperty]
    public partial int FlowCornerRadius { get; set; } = 26;

    /// <summary>
    /// Automatic mode switching (mockup 전체 구조): fullscreen game → C, away → A, otherwise B.
    /// Picking a mode by hand turns it off until "자동으로 돌아가기".
    /// </summary>
    [ObservableProperty]
    public partial bool AutoModeEnabled { get; set; } = true;

    /// <summary>Minutes without mouse/keyboard input before the automatic mode treats you as away.</summary>
    [ObservableProperty]
    public partial int AutoModeIdleMinutes { get; set; } = 5;

    /// <summary>Set once the Flow song-change notification has been switched on by default.</summary>
    public bool FlowNotificationDefaultApplied { get; set; }

    /// <summary>Recent searches of the music panel, newest first.</summary>
    [ObservableProperty]
    public partial List<string> MusicRecentSearches { get; set; } = [];

    [ObservableProperty]
    public partial FullyObservableCollection<SongsTabInfo> StarredPlaylists { get; set; } = [];

    [ObservableProperty]
    public partial FullyObservableCollection<PluginInfo> PluginsInfo { get; set; } = [];

    [ObservableProperty]
    public partial FullyObservableCollection<LyricsCardConfig> LyricsCardConfigs { get; set; } = [];

    [ObservableProperty]
    public partial FullyObservableCollection<LayoutProfile> LayoutProfiles { get; set; } = [];
}