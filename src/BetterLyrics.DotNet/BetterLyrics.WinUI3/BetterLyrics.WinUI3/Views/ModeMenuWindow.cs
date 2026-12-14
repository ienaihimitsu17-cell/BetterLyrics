using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.ViewModels;
using BetterLyrics.WinUI3.Controls.Flow;
using BetterLyrics.WinUI3.Extensions;
using BetterLyrics.WinUI3.Helpers;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Views;

/// <summary>
/// The mode menu of the approved mockup (상세 2 · 모드 메뉴), manual version: the song, the next song,
/// A B C D with the current one ticked, widget lock and settings. Opens from the tray (left click) or
/// the widget's layers icon, and closes as soon as it loses focus.
/// </summary>
public sealed partial class ModeMenuWindow : BaseWindow
{
    private const double MenuWidth = 300;
    private static readonly Thickness Room = new(24, 16, 24, 32);

    private static ModeMenuWindow? _instance;

    private readonly Grid _root = new() { Background = null };
    private readonly FlowSurface _surface = new() { Width = MenuWidth, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly FlowState _state = FlowState.Instance;
    private readonly IDesktopModeService _modes = Ioc.Default.GetRequiredService<IDesktopModeService>();
    private bool _shown, _attached;

    private ModeMenuWindow()
    {
        _surface.Margin = Room;
        _root.Children.Add(_surface);
        Content = _root;

        this.Init(title: "모드", titleBarHeightOption: TitleBarHeightOption.Collapsed, backdropType: BackdropType.Transparent);
        _windowManagerProvider.SetIsBorderless(this, true);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) HideMenu();
        };
        Closed += (_, _) =>
        {
            Detach();
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
    }

    private static ModeMenuWindow Instance => _instance ??= new ModeMenuWindow();

    /// <summary>Opens below (or above) an element of a lyrics window, right-aligned to it.</summary>
    public static void ShowFor(Window owner, FrameworkElement anchor)
    {
        var scale = anchor.XamlRoot?.RasterizationScale ?? 1.0;
        var p = anchor.TransformToVisual(null).TransformPoint(new Point(0, 0));
        var pos = owner.AppWindow.Position;
        var left = pos.X + (int)Math.Round(p.X * scale);
        var top = pos.Y + (int)Math.Round(p.Y * scale);
        var rect = new RectInt32(left, top, (int)Math.Round(anchor.ActualWidth * scale), (int)Math.Round(anchor.ActualHeight * scale));
        Instance.Open(rect, fromTray: false);
    }

    /// <summary>Opens at the mouse pointer (tray icon), above the taskbar.</summary>
    public static void ShowAtCursor()
    {
        GetCursorPos(out var p);
        Instance.Open(new RectInt32(p.X, p.Y, 0, 0), fromTray: true);
    }

    private void Open(RectInt32 anchor, bool fromTray)
    {
        Attach();
        Build();

        var scale = MonitorDpi.ScaleAt(anchor.X, anchor.Y);
        var body = (FrameworkElement)_surface.Body.Children[0];
        body.Measure(new Size(MenuWidth, double.PositiveInfinity));
        var cardHeight = Math.Max(200, body.DesiredSize.Height);
        var width = (int)Math.Round((MenuWidth + Room.Left + Room.Right) * scale);
        var height = (int)Math.Round((cardHeight + Room.Top + Room.Bottom) * scale);

        var area = DisplayArea.GetFromPoint(new PointInt32(anchor.X, anchor.Y), DisplayAreaFallback.Nearest).WorkArea;
        int x, y;
        var roomLeft = (int)Math.Round(Room.Left * scale);
        var roomTop = (int)Math.Round(Room.Top * scale);
        if (fromTray)
        {
            // Card's bottom-right corner at the pointer, kept above the taskbar.
            x = anchor.X - width + (int)Math.Round(Room.Right * scale);
            y = anchor.Y - height + (int)Math.Round(Room.Bottom * scale);
        }
        else
        {
            // Card right-aligned with the anchor, just below it (or above when there's no room).
            x = anchor.X + anchor.Width - (width - (int)Math.Round(Room.Right * scale));
            y = anchor.Y + anchor.Height + (int)Math.Round(8 * scale) - roomTop;
            if (y + height > area.Y + area.Height) y = anchor.Y - height + (int)Math.Round((Room.Bottom - 8) * scale);
        }
        x = Math.Clamp(x, area.X - roomLeft, Math.Max(area.X - roomLeft, area.X + area.Width - width + (int)Math.Round(Room.Right * scale)));
        y = Math.Clamp(y, area.Y - roomTop, Math.Max(area.Y - roomTop, area.Y + area.Height - height + (int)Math.Round(Room.Bottom * scale)));

        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        if (!_shown)
        {
            _shown = true;
            Activate();
        }
        else
        {
            AppWindow.Show(true);
            Activate();
        }
        Enter(_surface, 0, fromTray ? 10 : -8, 0.97, 260);
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    private void HideMenu()
    {
        if (!_shown) return;
        AppWindow.Hide();
        Detach();
    }

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        _state.Attach();
        _state.Changed += OnChanged;
        _state.StyleChanged += OnChanged;
        _modes.StateChanged += OnChanged;
        Services.AutoModeService.Instance.Changed += OnChanged;
    }

    private void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _state.Detach();
        _state.Changed -= OnChanged;
        _state.StyleChanged -= OnChanged;
        _modes.StateChanged -= OnChanged;
        Services.AutoModeService.Instance.Changed -= OnChanged;
    }

    private void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Build);

    // ---- Content (mockup: width 300, padding 12, rows 6×10, letter boxes 26) ---------------------

    private void Build()
    {
        var kind = _state.Style;
        var t = _state.Tokens;
        _surface.Paint(kind, _state.Palette, _state.BlurredArt, _state.BackgroundOpacity, t, _state.Radius);
        FlowSurface.Shadow(_surface, kind, _state.Palette, _state.Radius);

        var selected = t.IsDark ? 0x29FFFFFFu : 0x0F000000u;
        var line = t.IsDark ? 0x40FFFFFFu : 0xFFDEDCD6u;
        var column = new StackPanel { Spacing = 3, Padding = new Thickness(12) };

        // Song
        var cover = Cover(null, 40, 8, 0, _state.Art);
        if (_state.Art == null) ((Border)cover.Children[0]).Background = Linear(180, 40, 40, (0xFFFF7A59, 0), (0xFFC23B6F, 0.55), (0xFF3B1E6E, 1));
        var songInfo = Column(2,
            Text(string.IsNullOrEmpty(_state.Title) ? "재생 중인 곡 없음" : _state.Title, 13, 700, t.Text),
            Text(_state.Artist, 11, 500, t.Sub));
        songInfo.VerticalAlignment = VerticalAlignment.Center;
        var song = Bar(10, cover, songInfo, null);
        song.Padding = new Thickness(8, 4, 8, 10);
        column.Children.Add(song);

        // Next song
        if (!string.IsNullOrEmpty(_state.NextSong))
        {
            var next = Bar(8, Row(8, Icon("next", t.Sub, 14), Text("다음 곡", 11, 500, t.Sub)), Text(_state.NextSong, 11, 700, t.Text), null);
            column.Children.Add(new Border
            {
                Margin = new Thickness(4, 0, 4, 6),
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(10),
                Background = B(t.IsDark ? 0x1AFFFFFFu : 0x0D000000u),
                Child = next,
            });
        }

        // Automatic switching (mockup: "자동일 때" / "직접 고른 뒤")
        var auto = Services.AutoModeService.Instance;
        var active = FlowModes.ActiveCode;
        var activeLabel = active == null ? "모드" : FlowModes.Label(active);
        var autoIcon = new Grid { Width = 26, Height = 26, Children = { Icon("auto", t.Text, 18) }, VerticalAlignment = VerticalAlignment.Center };
        if (auto.Enabled)
        {
            var now = auto.Desired switch
            {
                "C" => "지금: C 게임형 · 게임 끄면 B",
                "A" => "지금: A 감상형 · 돌아오면 B",
                _ => "지금: B 작업형 · 게임 켜면 C",
            };
            var texts = Column(1, Text("자동", 13, 700, t.Text), Text(now, 11, 500, t.Sub));
            texts.VerticalAlignment = VerticalAlignment.Center;
            column.Children.Add(new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(12),
                Background = B(selected),
                Child = Bar(10, autoIcon, texts, Icon("check", t.Text, 16)),
            });
        }
        else
        {
            column.Children.Add(new Border
            {
                Margin = new Thickness(4, 2, 4, 6),
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(10),
                Background = B(t.IsDark ? 0x24FFFFFFu : 0x0F000000u),
                Child = new TextBlock
                {
                    Text = $"게임을 켜도 {activeLabel} 유지 · 자동으로 돌아가려면 아래를 누르세요",
                    FontSize = 11,
                    FontFamily = Font(500),
                    LineHeight = 16,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = B(t.Text),
                },
            });
            var texts = Column(1, Text("자동으로 돌아가기", 13, 700, t.Text), Text($"지금은 직접 고른 {activeLabel} 사용 중", 11, 500, t.Sub));
            texts.VerticalAlignment = VerticalAlignment.Center;
            column.Children.Add(Click(new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(12),
                Child = Bar(10, autoIcon, texts, null),
            }, () =>
            {
                HideMenu();
                auto.Resume();
            }));
        }

        // Modes
        foreach (var code in FlowModes.Codes)
        {
            var mode = FlowModes.Mode(code);
            var on = string.Equals(code, active, StringComparison.OrdinalIgnoreCase);
            var letter = Text(code, 11, 900, t.Text);
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            letter.VerticalAlignment = VerticalAlignment.Center;
            var box = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = B(t.Dim),
                Child = letter,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var description = on ? (auto.Enabled ? "자동이 고른 모드" : "직접 선택")
                : code == "D" ? "Ctrl+Alt+H" : mode?.Description ?? string.Empty;
            var modeTexts = Column(1, Text(mode?.Name ?? code, 13, 700, t.Text), Text(description, 11, 500, t.Sub));
            modeTexts.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement? mark = !on ? null : auto.Enabled ? Text("지금", 11, 500, t.Sub) : Icon("check", t.Text, 16);
            var row = Bar(10, box, modeTexts, mark);
            var item = new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(12),
                Background = B(on && !auto.Enabled ? selected : 0x00000000u),
                Child = row,
            };
            var c = code;
            column.Children.Add(Click(item, () =>
            {
                HideMenu();
                FlowModes.Apply(c);
            }));
        }

        column.Children.Add(new Border { Height = 1, Margin = new Thickness(4, 6, 4, 6), Background = B(line) });

        // Widget lock
        var locked = _modes.AreWindowsLocked;
        var lockRow = Bar(10, Icon("lock", t.Sub, 16), Text("위젯 잠금", 13, 500, t.Text), Toggle(t, locked));
        column.Children.Add(Click(new Border { Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(12), Child = lockRow },
            () => _modes.SetWindowsLocked(!_modes.AreWindowsLocked)));

        // Settings
        var settingsRow = Bar(10, Icon("gear", t.Sub, 16), Text("설정 열기", 13, 500, t.Text), null);
        column.Children.Add(Click(new Border { Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(12), Child = settingsRow }, () =>
        {
            HideMenu();
            Ioc.Default.GetRequiredService<IWindowManagerProvider>().OpenOrShowWindow<SettingsWindow>();
            Ioc.Default.GetRequiredService<SettingsPageViewModel>().NavigateToSection(SettingsSection.Display);
        }));

        _surface.Body.Children.Clear();
        _surface.Body.Children.Add(column);
    }

    /// <summary>Mockup switch: 34×18, knob 14.</summary>
    private static Border Toggle(FlowTokens t, bool on)
    {
        var knob = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(7),
            Background = B(on ? t.AccentText : W),
            HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = new Thickness(2),
        };
        return new Border
        {
            Width = 34,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = B(on ? t.Accent : t.Track),
            Child = knob,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
