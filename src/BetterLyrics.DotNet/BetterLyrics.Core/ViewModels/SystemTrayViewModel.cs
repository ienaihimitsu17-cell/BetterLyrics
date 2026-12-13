using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Interfaces.ViewModels;
using BetterLyrics.Core.Messages.AppSettings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace BetterLyrics.Core.ViewModels;

/// <summary>
/// Singleton ViewModel
/// </summary>
public partial class SystemTrayViewModel : ObservableRecipient, ISingletonViewModel,
    IRecipient<ColorfulSystemTrayIconChangedMessage>
{
    private readonly IWindowManagerProvider _windowManagerProvider;
    private readonly ISettingsService _settingsService;
    private readonly ISystemUIProvider _systemUiProvider;
    private readonly IDesktopModeService _desktopModeService;
    private readonly IGsmtcService _gsmtcService;
    private readonly IAppUIThreadProvider _appUiThreadProvider;

    public INavigationService NavigationService { get; }
    public IAppLifecycleService AppLifecycleService { get; }

    [ObservableProperty] public partial string TrayIconPath { get; set; } = GetDefaultTrayIconPath();

    // Desktop modes shown at the top of the tray menu
    [ObservableProperty] public partial string NowPlayingText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsModeAActive { get; set; }
    [ObservableProperty] public partial bool IsModeBActive { get; set; }
    [ObservableProperty] public partial bool IsModeCActive { get; set; }
    [ObservableProperty] public partial bool IsModeDActive { get; set; }
    [ObservableProperty] public partial bool AreWindowsLocked { get; set; }
    [ObservableProperty] public partial string ModeAText { get; set; } = "A";
    [ObservableProperty] public partial string ModeBText { get; set; } = "B";
    [ObservableProperty] public partial string ModeCText { get; set; } = "C";
    [ObservableProperty] public partial string ModeDText { get; set; } = "D";

    public SystemTrayViewModel(
        INavigationService navigationService,
        IAppLifecycleService appLifecycleService,
        IWindowManagerProvider windowManagerProvider,
        ISettingsService settingsService,
        ISystemUIProvider systemUiProvider,
        IDesktopModeService desktopModeService,
        IGsmtcService gsmtcService,
        IAppUIThreadProvider appUiThreadProvider)
    {
        _desktopModeService = desktopModeService;
        _gsmtcService = gsmtcService;
        _appUiThreadProvider = appUiThreadProvider;

        _windowManagerProvider = windowManagerProvider;
        _settingsService = settingsService;
        _systemUiProvider = systemUiProvider;
        NavigationService = navigationService;
        AppLifecycleService = appLifecycleService;

        IsActive = true;
    }

    private void TrayIconClickedCallback(SystemTrayClickCallback callback)
    {
        switch (callback)
        {
            case SystemTrayClickCallback.None:
                break;
            case SystemTrayClickCallback.LyricsWindowSwitchWindow:
                _windowManagerProvider.OpenOrShowWindow(WindowType.LyricsWindowSwitchWindow);
                break;
            case SystemTrayClickCallback.LyricsSearchWindow:
                _windowManagerProvider.OpenOrShowWindow(WindowType.LyricsSearchWindow);
                break;
            case SystemTrayClickCallback.MusicGalleryWindow:
                _windowManagerProvider.OpenOrShowWindow(WindowType.MusicGalleryWindow);
                break;
            case SystemTrayClickCallback.StatsWindow:
                _windowManagerProvider.OpenOrShowWindow(WindowType.StatsDashboardWindow);
                break;
            case SystemTrayClickCallback.LyricsCardWindow:
                _windowManagerProvider.OpenOrShowWindow(WindowType.LyricsShareWindow);
                break;
            case SystemTrayClickCallback.SettingsWindow:
                _windowManagerProvider.OpenOrShowWindow(WindowType.SettingsWindow);
                break;
        }
    }

    private static string GetDefaultTrayIconPath()
    {
        return PackageHelper.IsDevPackage
            ? "ms-appx:///Assets/Logo.Dev.ico"
            : "ms-appx:///Assets/Logo.ico";
    }

    public void UpdateSystemTrayIcon()
    {
        var suffix = PackageHelper.IsDevPackage ? ".Dev" : "";

        if (_settingsService.AppSettings.SystemTraySettings.ColorfulSystemTrayIcon)
        {
            TrayIconPath = $"ms-appx:///Assets/Logo{suffix}.ico";
        }
        else
        {
            var isDark = _systemUiProvider.GetSystemTheme() == AppTheme.Dark;
            TrayIconPath = $"ms-appx:///Assets/Logo{(isDark ? "White" : "Black")}{suffix}.ico";
        }
    }

    private bool _desktopModeEventsHooked;

    // Hooked on first refresh (from the tray icon's Loaded event) instead of the constructor:
    // the view model is created before the UI dispatcher exists, and song changes arriving that
    // early would make the UI-thread helper throw "DispatcherQueue is not initialized".
    private void HookDesktopModeEvents()
    {
        if (_desktopModeEventsHooked) return;
        _desktopModeEventsHooked = true;

        _desktopModeService.StateChanged += (_, _) => RunOnUiThread(RefreshDesktopModeState);
        if (_gsmtcService is System.ComponentModel.INotifyPropertyChanged observableGsmtc)
        {
            observableGsmtc.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(IGsmtcService.CurrentSongInfo))
                    RunOnUiThread(RefreshNowPlayingText);
            };
        }
    }

    private void RunOnUiThread(Action action)
    {
        try
        {
            _appUiThreadProvider.Execute(action);
        }
        catch (InvalidOperationException)
        {
            // UI not ready yet; the next refresh picks up the current state.
        }
    }

    public void RefreshDesktopModeState()
    {
        HookDesktopModeEvents();
        var active = _desktopModeService.ActiveMode?.Code;
        IsModeAActive = active == "A";
        IsModeBActive = active == "B";
        IsModeCActive = active == "C";
        IsModeDActive = active == "D";
        AreWindowsLocked = _desktopModeService.AreWindowsLocked;
        ModeAText = _desktopModeService.GetMenuText("A");
        ModeBText = _desktopModeService.GetMenuText("B");
        ModeCText = _desktopModeService.GetMenuText("C");
        ModeDText = _desktopModeService.GetMenuText("D");
        // Re-raise so menu check marks reset even when a click toggled them without a state change.
        foreach (var name in new[] { nameof(IsModeAActive), nameof(IsModeBActive), nameof(IsModeCActive), nameof(IsModeDActive), nameof(AreWindowsLocked) })
            OnPropertyChanged(name);
        RefreshNowPlayingText();
    }

    private void RefreshNowPlayingText()
    {
        var song = _gsmtcService.CurrentSongInfo;
        var title = song?.Title;
        NowPlayingText = string.IsNullOrWhiteSpace(title) || title == "N/A"
            ? "재생 중인 곡 없음"
            : string.IsNullOrWhiteSpace(song!.Artist) || song.Artist == "N/A" ? title : $"{title} · {song.Artist}";
    }

    [RelayCommand]
    private void ApplyDesktopMode(string code) => _desktopModeService.ApplyMode(code);

    [RelayCommand]
    private void SaveDesktopMode(string code) => _desktopModeService.SaveOpenWindowsAsMode(code);

    [RelayCommand]
    private void ToggleWindowsLocked() => _desktopModeService.SetWindowsLocked(!_desktopModeService.AreWindowsLocked);

    [RelayCommand]
    private void TrayIconClicked()
    {
        TrayIconClickedCallback(_settingsService.AppSettings.SystemTraySettings.SystemTrayClickCallback);
    }

    [RelayCommand]
    private void TrayIconDoubleClicked()
    {
        TrayIconClickedCallback(_settingsService.AppSettings.SystemTraySettings.SystemTrayDoubleClickCallback);
    }

    [RelayCommand]
    private void TrayIconMiddleClicked()
    {
        TrayIconClickedCallback(_settingsService.AppSettings.SystemTraySettings.SystemTrayMiddleClickCallback);
    }

    public void Receive(ColorfulSystemTrayIconChangedMessage message)
    {
        UpdateSystemTrayIcon();
    }
}