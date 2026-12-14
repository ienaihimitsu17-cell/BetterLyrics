using BetterLyrics.Core.Enums;

using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Models.Domain;
using CommunityToolkit.Mvvm.DependencyInjection;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Controls;
using BetterLyrics.WinUI3.Helpers;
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
        AppSettings.AutoModeEnabled = false;
        ApplyModeCore(code);
    }

    public void ApplyModeAutomatically(string code) => ApplyModeCore(code);

    private void ApplyModeCore(string code)
    {
        var mode = FindMode(code);
        if (mode == null) return;

        // A mode nobody has saved yet gets the layout from the approved mode mockups.
        if (mode.WindowIds.Count == 0 && !IsHideMode(mode))
        {
            try
            {
                mode.WindowIds = CreateDefaultLayout(mode.Code);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Creating the default windows of desktop mode {Code} failed", code);
                Toast($"모드 {mode.Code} {mode.Name}: 기본 창을 만들지 못했어요 — {ex.Message}", MessageSeverity.Error);
                StateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
            if (mode.WindowIds.Count == 0)
            {
                Toast($"모드 {mode.Code} {mode.Name}: 모니터 정보를 읽지 못해 기본 창을 만들지 못했어요.", MessageSeverity.Warning);
                StateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }

        UpgradeDefaultWindows(mode);

        var wanted = AppSettings.WindowBoundsRecords
            .Where(r => mode.WindowIds.Contains(r.Id))
            .Where(IsMonitorAvailable)
            .ToList();

        if (wanted.Count > 1 && !AppSettings.GeneralSettings.MultiNowPlayingWindowMode)
            AppSettings.GeneralSettings.MultiNowPlayingWindowMode = true;

        // Windows of other modes are only hidden, not closed: switching back just shows them again,
        // which is instant (creating a lyrics window takes about a second).
        var modeWindowIds = AppSettings.DesktopModes.SelectMany(m => m.WindowIds).ToHashSet();
        foreach (var window in OpenWindows().Where(w => !wanted.Contains(w.LyricsWindowStatus)))
        {
            try
            {
                if (modeWindowIds.Contains(window.LyricsWindowStatus.Id))
                {
                    if (_windowManagerProvider.IsWindowVisible(window))
                        window.HideFromVisibilityPolicy(LyricsWindowHideReason.UserHidden);
                }
                else
                {
                    _windowManagerProvider.CloseWindow(window);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hiding a lyrics window for desktop mode {Code} failed", code);
            }
        }

        foreach (var status in wanted)
        {
            try
            {
                var existing = OpenWindows().FirstOrDefault(w => ReferenceEquals(w.LyricsWindowStatus, status));
                if (existing != null) existing.ShowFromVisibilityPolicy();
                else _windowManagerProvider.OpenOrShowWindow<NowPlayingWindow>(status);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Opening lyrics window {Name} for desktop mode {Code} failed", status.Name, code);
            }
        }

        AppSettings.ActiveDesktopModeId = mode.Id;
        _settingsService.TryWriteImmediately();

        // Say what happened, so a mode that changes nothing visible is not a mystery.
        var openWindows = OpenWindows();
        var open = openWindows.Select(w => w.LyricsWindowStatus).ToList();
        var opened = wanted.Where(open.Contains).Select(w => w.Name).ToList();
        var hidden = openWindows.Where(w => wanted.Contains(w.LyricsWindowStatus) && !_windowManagerProvider.IsWindowVisible(w))
            .Select(w => $"{w.LyricsWindowStatus.Name}({w.LyricsWindowStatus.HideReasons})").ToList();
        // (New windows show themselves once loaded, so "not visible yet" right here is normal.)
        if (hidden.Count > 0) _logger.LogDebug("Desktop mode {Code}: not visible yet [{Hidden}]", code, string.Join(", ", hidden));
        var skipped = AppSettings.WindowBoundsRecords.Where(r => mode.WindowIds.Contains(r.Id) && !wanted.Contains(r)).Select(r => r.Name).ToList();
        _logger.LogInformation("Desktop mode {Code} applied: opened [{Opened}], skipped (monitor off) [{Skipped}]",
            code, string.Join(", ", opened), string.Join(", ", skipped));
        // A switch that worked says nothing (the A B C D buttons show the mode); only problems get a toast.
        if (IsHideMode(mode))
            Toast($"모드 {mode.Code} {mode.Name}: 가사 창을 모두 숨겼어요.", MessageSeverity.Informational);
        else if (opened.Count == 0)
            Toast($"모드 {mode.Code} {mode.Name}: 열린 창이 없어요." + (skipped.Count > 0 ? $" 모니터가 꺼져 있어요: {string.Join(", ", skipped)}" : " 설정 → 모드에서 '기본 배치로'를 눌러 보세요."),
                MessageSeverity.Warning);
        else if (skipped.Count > 0)
            Toast($"모드 {mode.Code} {mode.Name}: 꺼진 모니터라 못 연 창 — {string.Join(", ", skipped)}", MessageSeverity.Warning);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Toast(string message, MessageSeverity severity)
    {
        try
        {
            Ioc.Default.GetService<IGlobalToastProvider>()?.Show(string.Empty, message, severity, TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Desktop mode toast failed");
        }
    }

    /// <summary>Throws away the saved windows of a mode and applies its default layout from the mockups.</summary>
    public void ResetModeToDefault(string code)
    {
        var mode = FindMode(code);
        if (mode == null || IsHideMode(mode)) return;

        // Remove windows this service created for the mode earlier ("A · …") that no other mode uses.
        var prefix = $"{mode.Code} · ";
        var usedElsewhere = AppSettings.DesktopModes.Where(m => m != mode).SelectMany(m => m.WindowIds).ToHashSet();
        foreach (var record in AppSettings.WindowBoundsRecords
                     .Where(r => mode.WindowIds.Contains(r.Id) && r.Name.StartsWith(prefix, StringComparison.Ordinal) && !usedElsewhere.Contains(r.Id))
                     .ToList())
        {
            foreach (var window in OpenWindows().Where(w => w.LyricsWindowStatus == record).ToList())
                _windowManagerProvider.CloseWindow(window);
            AppSettings.WindowBoundsRecords.Remove(record);
        }

        mode.WindowIds = [];
        ApplyMode(code);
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
                var widget = New(LyricsWindowMode.Narrow, WidgetName, left.Info, left.Bounds);
                UseWidget(widget, FlowWidget.NormalSize, left.Bounds);
                created.Add(widget);

                var taskbar = New(LyricsWindowMode.Taskbar, TaskbarName, right.Info, right.Bounds);
                taskbar.WindowBounds = taskbar.GetTaskbarDemoBounds();
                taskbar.UseFlowWidget = true; // mockup 작업표시줄 가사: cover + karaoke line + time
                created.Add(taskbar);
                break;
            }
            case "C":
            {
                var player = New(LyricsWindowMode.Standard, PlayerName, right.Info, right.Bounds);
                UseWidget(player, FlowWidget.LargeSize, right.Bounds);
                created.Add(player);
                break;
            }
        }

        foreach (var status in created) AppSettings.WindowBoundsRecords.Add(status);
        _logger.LogInformation("Desktop mode {Code}: created {Count} default window(s)", code, created.Count);
        return created.Select(c => c.Id).ToList();
    }

    private const string WidgetName = "B · 작은 위젯", PlayerName = "C · 플레이어", TaskbarName = "B · 작업표시줄 가사";

    /// <summary>
    /// Turns a window into the mockup player widget: B = 보통 in the bottom-right corner, C = 크게 at the
    /// right edge, vertically centred. Sized in physical pixels for that monitor's scale.
    /// </summary>
    private static void UseWidget(LyricsWindowStatus status, global::Windows.Foundation.Size card, AppRect monitor)
    {
        var scale = MonitorDpi.ScaleAt(monitor.X + monitor.Width / 2, monitor.Y + monitor.Height / 2);
        var size = FlowWidget.WindowSizeFor(card, scale);
        var large = card.Height >= 400;
        var x = monitor.Right - size.Width - Math.Round(16 * scale);
        var y = large
            ? monitor.Y + (monitor.Height - size.Height) / 2
            : monitor.Bottom - size.Height - Math.Round(56 * scale);
        status.WindowBounds = new AppRect(x, y, size.Width, size.Height);
        status.UseFlowWidget = true;
        status.IsLocked = false;
        status.IsAlwaysOnTop = !large;
        status.IsShownInSwitchers = false;
    }

    /// <summary>Windows made by an older default layout become the new widget the first time their mode is used.</summary>
    private void UpgradeDefaultWindows(DesktopMode mode)
    {
        foreach (var record in AppSettings.WindowBoundsRecords.Where(r => mode.WindowIds.Contains(r.Id) && !r.UseFlowWidget))
        {
            if (record.Name == WidgetName) UseWidget(record, FlowWidget.NormalSize, record.MonitorBounds);
            else if (record.Name == PlayerName) UseWidget(record, FlowWidget.LargeSize, record.MonitorBounds);
            else if (record.Name == TaskbarName) record.UseFlowWidget = true;
        }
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
