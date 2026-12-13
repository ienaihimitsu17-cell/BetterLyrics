using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Models.Domain;
using CommunityToolkit.Mvvm.DependencyInjection;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Views;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterLyrics.WinUI3.Services;

/// <summary>
/// Switches between desktop modes: each mode is a set of saved lyrics windows that are shown
/// together, everything else is closed. Built on the existing window records and window manager.
/// </summary>
public class DesktopModeService : IDesktopModeService
{
    private static readonly (string Code, string Name, string Description)[] DefaultModes =
    [
        ("A", "감상형", "배경 가사 크게"),
        ("B", "작업형", "구석 위젯 + 한 줄 가사"),
        ("C", "게임형", "게임 모니터 비우기"),
        ("D", "숨김", "가사 창 모두 숨김"),
    ];

    private readonly ISettingsService _settingsService;
    private readonly IWindowManagerProvider _windowManagerProvider;
    private readonly IMonitorProvider _monitorProvider;
    private readonly ILogger<DesktopModeService> _logger;

    public event EventHandler? StateChanged;

    public DesktopModeService(ISettingsService settingsService, IWindowManagerProvider windowManagerProvider,
        IMonitorProvider monitorProvider, ILogger<DesktopModeService> logger)
    {
        _settingsService = settingsService;
        _windowManagerProvider = windowManagerProvider;
        _monitorProvider = monitorProvider;
        _logger = logger;
        EnsureDefaultModes();
    }

    private AppSettings AppSettings => _settingsService.AppSettings;

    public IReadOnlyList<DesktopMode> Modes => AppSettings.DesktopModes;

    public DesktopMode? ActiveMode => AppSettings.DesktopModes.FirstOrDefault(m => m.Id == AppSettings.ActiveDesktopModeId);

    public bool AreWindowsLocked
    {
        get
        {
            var statuses = OpenWindows().Select(w => w.LyricsWindowStatus).ToList();
            return statuses.Count > 0 && statuses.All(s => s.IsLocked);
        }
    }

    // Runs from the constructor, which can happen before the UI dispatcher exists, so it must not
    // save settings itself; the modes are written with the next settings save.
    private void EnsureDefaultModes()
    {
        foreach (var (code, name, description) in DefaultModes)
        {
            if (AppSettings.DesktopModes.Any(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase)))
                continue;

            AppSettings.DesktopModes.Add(new DesktopMode { Code = code, Name = name, Description = description });
        }
    }

    public static bool IsHideMode(DesktopMode mode) => string.Equals(mode.Code, "D", StringComparison.OrdinalIgnoreCase);

    public string GetMenuText(string code)
    {
        var mode = FindMode(code);
        if (mode == null) return code;
        var label = $"{mode.Code}   {mode.Name}";
        if (IsHideMode(mode)) return label + " (가사 창 모두 닫기)";
        return mode.WindowIds.Count == 0 ? label + " · 기본 배치" : $"{label} · 창 {mode.WindowIds.Count}개";
    }

    public IReadOnlyList<string> GetWindowNames(string code)
    {
        var mode = FindMode(code);
        if (mode == null) return [];
        return AppSettings.WindowBoundsRecords
            .Where(r => mode.WindowIds.Contains(r.Id))
            .Select(r => string.IsNullOrWhiteSpace(r.Name) ? "이름 없는 창" : r.Name)
            .ToList();
    }

    public void ClearMode(string code)
    {
        var mode = FindMode(code);
        if (mode == null) return;
        mode.WindowIds = [];
        _settingsService.TryWriteImmediately();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RenameMode(string code, string name)
    {
        var mode = FindMode(code);
        if (mode == null || string.IsNullOrWhiteSpace(name) || mode.Name == name.Trim()) return;
        mode.Name = name.Trim();
        _settingsService.TryWriteImmediately();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private DesktopMode? FindMode(string code) =>
        AppSettings.DesktopModes.FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase));

    private List<NowPlayingWindow> OpenWindows() =>
        _windowManagerProvider.GetWindows<NowPlayingWindow>() ?? [];

    public void ApplyMode(string code)
    {
        var mode = FindMode(code);
        if (mode == null) return;

        // A mode nobody has saved yet gets the layout from the approved mode mockups.
        if (mode.WindowIds.Count == 0 && !IsHideMode(mode))
        {
            mode.WindowIds = CreateDefaultLayout(mode.Code);
            if (mode.WindowIds.Count == 0)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }

        var wanted = AppSettings.WindowBoundsRecords
            .Where(r => mode.WindowIds.Contains(r.Id))
            .Where(IsMonitorAvailable)
            .ToList();

        if (wanted.Count > 1 && !AppSettings.GeneralSettings.MultiNowPlayingWindowMode)
            AppSettings.GeneralSettings.MultiNowPlayingWindowMode = true;

        foreach (var window in OpenWindows().Where(w => !wanted.Contains(w.LyricsWindowStatus)))
        {
            try
            {
                _windowManagerProvider.CloseWindow(window);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Closing a lyrics window for desktop mode {Code} failed", code);
            }
        }

        foreach (var status in wanted)
        {
            try
            {
                _windowManagerProvider.OpenOrShowWindow<NowPlayingWindow>(status);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Opening lyrics window {Name} for desktop mode {Code} failed", status.Name, code);
            }
        }

        AppSettings.ActiveDesktopModeId = mode.Id;
        _settingsService.TryWriteImmediately();
        _logger.LogInformation("Desktop mode {Code} applied with {Count} window(s)", code, wanted.Count);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveOpenWindowsAsMode(string code)
    {
        var mode = FindMode(code);
        if (mode == null) return;

        mode.WindowIds = OpenWindows().Select(w => w.LyricsWindowStatus.Id).Distinct().ToList();
        AppSettings.ActiveDesktopModeId = mode.Id;
        _settingsService.TryWriteImmediately();
        _logger.LogInformation("Desktop mode {Code} saved with {Count} window(s)", code, mode.WindowIds.Count);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetWindowsLocked(bool locked)
    {
        foreach (var window in OpenWindows())
            window.LyricsWindowStatus.IsLocked = locked;

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool IsMonitorAvailable(LyricsWindowStatus status)
    {
        if (string.IsNullOrEmpty(status.MonitorDeviceName) && string.IsNullOrEmpty(status.MonitorDevicePath))
            return true;

        return _monitorProvider.IsMonitorConnected(status.MonitorDevicePath, status.MonitorEdid, status.MonitorDeviceName);
    }

    // ---- Default layouts (mockups "모드 A~C") -------------------------------------------------

    /// <summary>
    /// A 감상형: lyrics as the wallpaper of the left monitor.
    /// B 작업형: a small locked widget in the left monitor's bottom-right corner + taskbar lyrics on the right monitor.
    /// C 게임형: a small player (standard mode, bar always shown) on the right side of the other monitor.
    /// </summary>
    private List<Guid> CreateDefaultLayout(string code)
    {
        var monitors = _monitorProvider.GetMonitors()
            .Where(m => m.IsActive && !string.IsNullOrEmpty(m.GdiDeviceName))
            .Select(m => (Info: m, Bounds: _monitorProvider.GetMonitorRectFromDeviceName(m.GdiDeviceName)))
            .Where(m => !m.Bounds.IsEmpty)
            .OrderBy(m => m.Bounds.X)
            .ToList();
        if (monitors.Count == 0) return [];
        var left = monitors[0];
        var right = monitors.Count > 1 ? monitors[^1] : monitors[0];

        var created = new List<LyricsWindowStatus>();
        switch (code.ToUpperInvariant())
        {
            case "A":
            {
                var wallpaper = New(LyricsWindowMode.Wallpaper, "A · 배경화면 가사", left.Info, left.Bounds);
                wallpaper.WindowBounds = left.Bounds.ToCenterPart(3);
                created.Add(wallpaper);
                break;
            }
            case "B":
            {
                var widget = New(LyricsWindowMode.Narrow, "B · 작은 위젯", left.Info, left.Bounds);
                var w = Math.Round(left.Bounds.Width / 4);
                var h = Math.Round(left.Bounds.Height / 4);
                widget.WindowBounds = new AppRect(left.Bounds.Right - w - 24, left.Bounds.Bottom - h - 72, w, h);
                widget.IsLocked = true;
                widget.IsAlwaysOnTop = true;
                widget.IsShownInSwitchers = false;
                created.Add(widget);

                var taskbar = New(LyricsWindowMode.Taskbar, "B · 작업표시줄 가사", right.Info, right.Bounds);
                taskbar.WindowBounds = taskbar.GetTaskbarDemoBounds();
                created.Add(taskbar);
                break;
            }
            case "C":
            {
                var player = New(LyricsWindowMode.Standard, "C · 플레이어", right.Info, right.Bounds);
                var w = Math.Round(right.Bounds.Width / 4);
                var h = Math.Round(right.Bounds.Height / 2.6);
                player.WindowBounds = new AppRect(right.Bounds.Right - w - 32, right.Bounds.Y + (right.Bounds.Height - h) / 2, w, h);
                player.IsNowPlayingBarResident = true;
                created.Add(player);
                break;
            }
        }

        foreach (var status in created) AppSettings.WindowBoundsRecords.Add(status);
        _logger.LogInformation("Desktop mode {Code}: created {Count} default window(s)", code, created.Count);
        return created.Select(c => c.Id).ToList();
    }

    private LyricsWindowStatus New(LyricsWindowMode kind, string name, MonitorInfo monitor, AppRect bounds)
    {
        var status = new LyricsWindowStatus(kind)
        {
            Name = name,
            MonitorDeviceName = monitor.GdiDeviceName,
            MonitorDevicePath = monitor.DevicePath,
            MonitorEdid = monitor.EdidId,
            MonitorBounds = bounds,
        };
        var profile = AppSettings.LayoutProfiles.FirstOrDefault(x => x.Mode == status.GetDefaultLayoutProfileMode())
            ?? AppSettings.LayoutProfiles.FirstOrDefault();
        if (profile != null) status.LayoutProfileId = profile.Id;
        Ioc.Default.GetService<IMonitorBindingService>()?.Normalize(status);
        return status;
    }
}
