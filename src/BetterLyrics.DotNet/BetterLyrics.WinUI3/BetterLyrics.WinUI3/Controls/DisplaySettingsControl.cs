using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Controls.Flow;
using BetterLyrics.WinUI3.Views;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Foundation;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Controls;

/// <summary>
/// 설정 → 화면 of the approved mockup (상세 3): style cards (5 / 1 / 2 / 3), blur, transparency and
/// corner sliders, and per mode (A B C) a picture of the monitors with that mode's windows, which can
/// be dragged to move them.
/// </summary>
public sealed partial class DisplaySettingsControl : UserControl
{
    private readonly ISettingsService _settings = Ioc.Default.GetRequiredService<ISettingsService>();
    private readonly IMonitorProvider _monitors = Ioc.Default.GetRequiredService<IMonitorProvider>();
    private readonly IWindowManagerProvider _windows = Ioc.Default.GetRequiredService<IWindowManagerProvider>();
    private readonly IDesktopModeService _modes = Ioc.Default.GetRequiredService<IDesktopModeService>();
    private readonly Grid _host = new();
    private string _layoutMode = "B";
    private bool _attached;

    private AppSettings App => _settings.AppSettings;

    public DisplaySettingsControl()
    {
        Content = _host;
        Loaded += (_, _) =>
        {
            if (_attached) return;
            _attached = true;
            _layoutMode = FlowModes.ActiveCode is "A" or "B" or "C" ? FlowModes.ActiveCode! : "B";
            _modes.StateChanged += OnModesChanged;
            Build();
        };
        Unloaded += (_, _) =>
        {
            _attached = false;
            _modes.StateChanged -= OnModesChanged;
        };
    }

    private void OnModesChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Build);

    private void Build()
    {
        var page = new StackPanel { Spacing = 22, Padding = new Thickness(30, 26, 30, 26) };
        page.Children.Add(Text("화면", 22, 900));
        page.Children.Add(StyleSection());
        page.Children.Add(LayoutSection());

        // Mockup: dark wash over the album colours, radius 22.
        var panel = new Grid { CornerRadius = new CornerRadius(22), BorderBrush = B(0x1AFFFFFFu), BorderThickness = new Thickness(1) };
        panel.Children.Add(new Border { Background = Linear(180, 1, 1, (0xFFFF7A59, 0), (0xFFC23B6F, 0.55), (0xFF3B1E6E, 1)) });
        panel.Children.Add(new Border { Background = Linear(180, 1, 1, (0xD10E0A12, 0), (0xE60E0A12, 1)) });
        panel.Children.Add(page);

        _host.Children.Clear();
        _host.Children.Add(new ScrollViewer { Content = panel, Padding = new Thickness(0, 0, 0, 24) });
    }

    // ---- 스타일 ---------------------------------------------------------------------------------

    private FrameworkElement StyleSection()
    {
        var grid = new Grid { ColumnSpacing = 14 };
        var kinds = new[] { FlowStyleKind.AlbumBackground, FlowStyleKind.Glass, FlowStyleKind.AlbumColor, FlowStyleKind.Minimal };
        for (var i = 0; i < kinds.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var card = StyleCard(kinds[i]);
            Grid.SetColumn(card, i);
            grid.Children.Add(card);
        }

        var sliders = new StackPanel { Spacing = 12 };
        sliders.Children.Add(SliderRow("배경 흐림 정도", App.FlowBlurPercent, 0, 100, "%", v => App.FlowBlurPercent = v));
        sliders.Children.Add(SliderRow("위젯 투명도", App.FlowTransparencyPercent, 0, 90, "%", v => App.FlowTransparencyPercent = v));
        sliders.Children.Add(SliderRow("모서리 둥글기", App.FlowCornerRadius, 0, 36, "px", v => App.FlowCornerRadius = v));
        var sliderPanel = new Border { Background = B(0x0DFFFFFFu), CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 16, 18, 16), Child = sliders };

        return Column(12, Text("스타일", 14, 700), grid, sliderPanel);
    }

    private FrameworkElement StyleCard(FlowStyleKind kind)
    {
        var selected = FlowStyles.Kind(App.FlowStyle) == kind;
        var palette = AlbumPalette.Default;
        var t = FlowStyles.Tokens(kind, palette);

        // Preview: the style's background page with a mini widget on it.
        var preview = new Grid { Height = 96, CornerRadius = new CornerRadius(10) };
        preview.Children.Add(new Border { Background = PreviewPage(kind) });
        var mini = new FlowSurface { Margin = new Thickness(12, 16, 12, 16) };
        mini.Paint(kind, palette, null, 1, t, FlowStyles.DefaultRadius(kind));
        var bars = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        bars.Children.Add(PreviewBar(6, 0.7, t.Text));
        bars.Children.Add(PreviewBar(5, 0.45, t.Dim));
        bars.Children.Add(PreviewBar(3, 0.9, t.Track));
        var cover = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(6),
            Background = Linear(135, 40, 40, (0xFFFF7A59, 0), (0xFFB23A7A, 0.6), (0xFF3B1E6E, 1)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var content = Bar(8, cover, bars, null);
        content.Padding = new Thickness(10, 0, 10, 0);
        mini.Body.Children.Add(content);
        preview.Children.Add(mini);

        var label = Bar(8, null, Text(FlowStyles.Name(kind), 13, 700), selected ? Icon("check", W, 16) : null);
        var card = new Border
        {
            Background = B(0xFF1C1A22),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10),
            BorderBrush = B(selected ? W : 0x24FFFFFFu),
            BorderThickness = new Thickness(selected ? 2 : 1),
            Child = Column(8, preview, label),
        };
        return Click(card, () =>
        {
            App.FlowStyle = (int)kind;
            App.FlowCornerRadius = FlowStyles.DefaultRadius(kind);
            Build();
        }, FlowStyles.Name(kind));
    }

    private static FrameworkElement PreviewBar(double height, double widthFraction, uint color)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widthFraction, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - widthFraction, GridUnitType.Star) });
        grid.Children.Add(new Border { Height = height, CornerRadius = new CornerRadius(height / 2), Background = B(color) });
        return grid;
    }

    private static Brush PreviewPage(FlowStyleKind kind) => kind switch
    {
        FlowStyleKind.Glass => Linear(135, 1, 1, (0xFFFF6B4A, 0), (0xFF20142A, 0.5), (0xFF7C4DFF, 1)),
        FlowStyleKind.AlbumColor => B(0xFF120A14),
        FlowStyleKind.Minimal => B(0xFFECEBE7),
        _ => B(0xFF0B0A0F),
    };

    /// <summary>Mockup slider: label 120, track 4px (.18 / white), value 40 right-aligned.</summary>
    private static FrameworkElement SliderRow(string label, int value, int min, int max, string unit, Action<int> changed)
    {
        var name = Text(label, 13, 500);
        name.Width = 120;
        var valueText = Text($"{value}{unit}", 13, 500, 0x99FFFFFF);
        valueText.Width = 44;
        valueText.TextAlignment = TextAlignment.Right;

        var fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = B(W), HorizontalAlignment = HorizontalAlignment.Left };
        var track = new Grid { Height = 4, CornerRadius = new CornerRadius(2), Background = B(0x2EFFFFFFu), VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(fill);
        var hit = new Grid { Background = B(0x00000000u), Height = 22 };
        hit.Children.Add(track);

        var current = value;
        void Show()
        {
            fill.Width = Math.Max(0, track.ActualWidth * (current - min) / (double)(max - min));
            valueText.Text = $"{current}{unit}";
        }
        void SetFrom(PointerRoutedEventArgs e)
        {
            var x = e.GetCurrentPoint(track).Position.X;
            var next = (int)Math.Round(min + Math.Clamp(x / Math.Max(1, track.ActualWidth), 0, 1) * (max - min));
            if (next == current) return;
            current = next;
            Show();
            changed(current);
        }
        track.SizeChanged += (_, _) => Show();
        var dragging = false;
        hit.PointerPressed += (_, e) => { dragging = hit.CapturePointer(e.Pointer); SetFrom(e); e.Handled = true; };
        hit.PointerMoved += (_, e) => { if (dragging) SetFrom(e); };
        hit.PointerReleased += (_, e) => { dragging = false; hit.ReleasePointerCapture(e.Pointer); };
        hit.PointerCaptureLost += (_, _) => dragging = false;

        return Bar(14, name, hit, valueText);
    }

    // ---- 배치 -----------------------------------------------------------------------------------

    private FrameworkElement LayoutSection()
    {
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var code in new[] { "A", "B", "C" })
        {
            var on = code == _layoutMode;
            var chip = new Border
            {
                Padding = new Thickness(12, 6, 12, 6),
                Background = B(on ? W : 0x14FFFFFFu),
                Child = Text(FlowModes.Label(code), 12, 700, on ? 0xFF1A1020 : 0xB3FFFFFF),
            };
            Pill(chip);
            var c = code;
            chips.Children.Add(Click(chip, () => { _layoutMode = c; Build(); }));
        }
        var hint = Text("위젯을 끌어서 위치를 바꾸면 이 모드에 저장돼요", 12, 500, 0x99FFFFFF);
        hint.HorizontalAlignment = HorizontalAlignment.Right;
        hint.VerticalAlignment = VerticalAlignment.Center;
        var header = Bar(14, Row(14, Text("배치", 14, 700), chips), hint, null);

        var monitors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 30, HorizontalAlignment = HorizontalAlignment.Center };
        var screens = Screens();
        var records = ModeRecords(_layoutMode);
        for (var i = 0; i < screens.Count; i++)
        {
            var side = screens.Count == 1 ? "모니터" : i == 0 ? "왼쪽" : i == screens.Count - 1 ? "오른쪽" : "가운데";
            monitors.Children.Add(MonitorPicture(screens[i].Info, screens[i].Bounds, side, records));
        }
        var picture = new Border
        {
            Background = B(0x0DFFFFFFu),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18),
            Child = records.Count == 0
                ? Column(14, monitors, Muted("이 모드에는 아직 창이 없어요 · 모드를 한 번 적용하면 기본 배치가 생겨요"))
                : monitors,
        };
        return Column(12, header, picture);
    }

    private List<(MonitorInfo Info, AppRect Bounds)> Screens() =>
        _monitors.GetMonitors()
            .Where(m => m.IsActive && !string.IsNullOrEmpty(m.GdiDeviceName))
            .Select(m => (Info: m, Bounds: _monitors.GetMonitorRectFromDeviceName(m.GdiDeviceName)))
            .Where(m => !m.Bounds.IsEmpty)
            .OrderBy(m => m.Bounds.X)
            .ToList();

    private List<LyricsWindowStatus> ModeRecords(string code)
    {
        var mode = FlowModes.Mode(code);
        if (mode == null) return [];
        return App.WindowBoundsRecords.Where(r => mode.WindowIds.Contains(r.Id)).ToList();
    }

    private FrameworkElement MonitorPicture(MonitorInfo info, AppRect bounds, string side, List<LyricsWindowStatus> records)
    {
        const double width = 230;
        var scale = width / bounds.Width;
        var height = Math.Round(bounds.Height * scale);
        var canvas = new Canvas { Width = width, Height = height };
        var screen = new Border
        {
            Width = width + 4,
            Height = height + 4,
            CornerRadius = new CornerRadius(6),
            Background = B(0xFF2A2833),
            BorderBrush = B(0xFF3A3846),
            BorderThickness = new Thickness(2),
            Child = canvas,
        };

        foreach (var record in records.Where(r => OnMonitor(r, info, bounds)))
        {
            var r = record.WindowBounds;
            var x = Math.Clamp((r.X - bounds.X) * scale, 0, width - 8);
            var y = Math.Clamp((r.Y - bounds.Y) * scale, 0, height - 6);
            var w = Math.Clamp(r.Width * scale, 8, width - x);
            var h = Math.Clamp(r.Height * scale, 6, height - y);
            var accent = record.UseFlowWidget || record.IsPinToTaskbar || r.Width < bounds.Width / 2.5;
            var label = Text(ShortName(record), 10, 700);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(2, 0, 2, 0);
            var box = new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(4),
                Background = B(accent ? 0xD9FF7A59 : 0x1AFFFFFFu),
                Child = h >= 10 ? label : null,
            };
            ToolTipService.SetToolTip(box, record.Name);
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            canvas.Children.Add(box);
            MakeDraggable(box, canvas, record, bounds, scale);
        }

        var caption = Text($"{side} · {(string.IsNullOrWhiteSpace(info.FriendlyName) ? info.GdiDeviceName : info.FriendlyName)}", 11, 500, 0x99FFFFFF);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        var column = Column(6, screen, caption);
        column.HorizontalAlignment = HorizontalAlignment.Center;
        return column;
    }

    private static string ShortName(LyricsWindowStatus record)
    {
        var name = record.Name ?? string.Empty;
        var dot = name.IndexOf(" · ", StringComparison.Ordinal);
        return dot >= 0 ? name[(dot + 3)..] : name;
    }

    private static bool OnMonitor(LyricsWindowStatus record, MonitorInfo info, AppRect bounds)
    {
        if (!string.IsNullOrEmpty(record.MonitorDeviceName))
            return string.Equals(record.MonitorDeviceName, info.GdiDeviceName, StringComparison.OrdinalIgnoreCase);
        var r = record.WindowBounds;
        var cx = r.X + r.Width / 2;
        var cy = r.Y + r.Height / 2;
        return cx >= bounds.X && cx < bounds.Right && cy >= bounds.Y && cy < bounds.Bottom;
    }

    /// <summary>Drag a window in the picture; on release it is stored in the mode (and moved if it is open).</summary>
    private void MakeDraggable(Border box, Canvas canvas, LyricsWindowStatus record, AppRect bounds, double scale)
    {
        Point start = default;
        double left = 0, top = 0;
        var dragging = false;
        box.PointerPressed += (_, e) =>
        {
            dragging = box.CapturePointer(e.Pointer);
            start = e.GetCurrentPoint(canvas).Position;
            left = Canvas.GetLeft(box);
            top = Canvas.GetTop(box);
            e.Handled = true;
        };
        box.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var p = e.GetCurrentPoint(canvas).Position;
            Canvas.SetLeft(box, Math.Clamp(left + p.X - start.X, 0, Math.Max(0, canvas.Width - box.Width)));
            Canvas.SetTop(box, Math.Clamp(top + p.Y - start.Y, 0, Math.Max(0, canvas.Height - box.Height)));
        };
        box.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            box.ReleasePointerCapture(e.Pointer);
            var r = record.WindowBounds;
            var moved = new AppRect(
                Math.Round(bounds.X + Canvas.GetLeft(box) / scale),
                Math.Round(bounds.Y + Canvas.GetTop(box) / scale),
                r.Width, r.Height);
            record.WindowBounds = moved;
            var open = _windows.GetWindows<NowPlayingWindow>()?.FirstOrDefault(w => ReferenceEquals(w.LyricsWindowStatus, record) || w.LyricsWindowStatus.Id == record.Id);
            if (open != null && !record.IsWallpaper && !record.IsPinToTaskbar) _windows.MoveAndResize(open, moved);
        };
        box.PointerCaptureLost += (_, _) => dragging = false;
        box.PointerEntered += (_, _) => box.Opacity = 0.85;
        box.PointerExited += (_, _) => box.Opacity = 1;
    }
}
