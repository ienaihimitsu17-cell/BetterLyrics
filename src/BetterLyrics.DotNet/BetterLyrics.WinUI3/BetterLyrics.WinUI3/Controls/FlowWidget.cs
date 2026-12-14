using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Controls.Flow;
using BetterLyrics.WinUI3.Views;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Controls;

/// <summary>
/// The player widget of the approved mockups (상세 1 · 플레이어 위젯, 상세 4 · 스타일별 위젯,
/// 상세 5 · 모드 바로 바꾸기). One widget, three looks picked from the window size:
/// 크게 (mode C player), 보통 (mode B), 작게 (one line that opens like a dynamic island on hover).
/// Wheel = Pear volume, cover = music panel, heart = like, layers = modes (hover: A B C D, click: menu).
/// </summary>
public sealed partial class FlowWidget : Grid
{
    private enum WidgetSize { Small, Normal, Large }

    /// <summary>Transparent room around the card for its shadow (the shadow falls downwards).</summary>
    public static readonly Thickness ShadowMargin = new(28, 18, 28, 38);

    /// <summary>Card sizes of the mockups, in DIPs.</summary>
    public static readonly Size LargeSize = new(420, 520), NormalSize = new(400, 236), SmallSize = new(340, 84);
    private const double ExpandedWidth = 420;

    private readonly NowPlayingWindow _window;
    private readonly LyricsWindowStatus _status;
    private readonly FlowState _state = FlowState.Instance;
    private readonly IDesktopModeService _modes = Ioc.Default.GetRequiredService<IDesktopModeService>();
    private readonly FlowSurface _surface = new();

    private WidgetSize _size = WidgetSize.Normal;
    private bool _built, _expanded, _animating, _modeOpen, _attached;
    private string _signature = string.Empty;
    private RectInt32 _restRect;
    private Storyboard? _sizeStoryboard;
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer _leaveTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private readonly DispatcherTimer _modeCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(380) };

    // Live parts (rebuilt with the layout)
    private Run? _sung, _rest;
    private TextBlock? _prevLine, _nextLine, _nextLine2, _elapsed, _total;
    private Border? _progressTrack, _progressFill, _volumeFill;
    private double _volumeWidth;
    private Grid? _playIcon;
    private bool _lastPlaying;
    private int _lastLine = int.MinValue;

    /// <summary>Heart + layers (or lock). Stays clickable while the widget is locked.</summary>
    public Grid HeaderRight { get; } = new() { VerticalAlignment = VerticalAlignment.Center };

    public FlowWidget(NowPlayingWindow window, LyricsWindowStatus status)
    {
        _window = window;
        _status = status;
        _surface.Margin = ShadowMargin;
        Children.Add(_surface);

        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); Expand(); };
        _leaveTimer.Tick += (_, _) => { _leaveTimer.Stop(); Collapse(); };
        _modeCloseTimer.Tick += (_, _) => { _modeCloseTimer.Stop(); SetModeOpen(false); };

        _surface.PointerEntered += (_, _) =>
        {
            _leaveTimer.Stop();
            if (_size == WidgetSize.Small && !_expanded && !_status.IsLocked) _hoverTimer.Start();
        };
        _surface.PointerExited += (_, _) =>
        {
            _hoverTimer.Stop();
            if (_expanded) _leaveTimer.Start();
        };
        _surface.PointerPressed += Surface_PointerPressed;
        _surface.RightTapped += Surface_RightTapped;
        PointerWheelChanged += (_, e) =>
        {
            var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
            if (delta != 0) _state.NudgeVolume(delta > 0 ? 5 : -5);
            e.Handled = true;
        };

        HeaderRight.PointerEntered += (_, _) => _modeCloseTimer.Stop();
        HeaderRight.PointerExited += (_, _) => { if (_modeOpen) _modeCloseTimer.Start(); };

        SizeChanged += (_, _) => OnSizeChanged();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    private double Scale => XamlRoot?.RasterizationScale ?? 1.0;

    // ---- Lifetime ----------------------------------------------------------------------------

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        _state.Attach();
        _state.Changed += OnStateChanged;
        _state.StyleChanged += OnStyleChanged;
        _modes.StateChanged += OnModesChanged;
        _status.PropertyChanged += OnStatusChanged;
        CompositionTarget.Rendering += OnFrame;
        Rebuild();
    }

    private void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _state.Detach();
        _state.Changed -= OnStateChanged;
        _state.StyleChanged -= OnStyleChanged;
        _modes.StateChanged -= OnModesChanged;
        _status.PropertyChanged -= OnStatusChanged;
        CompositionTarget.Rendering -= OnFrame;
        _hoverTimer.Stop();
        _leaveTimer.Stop();
        _modeCloseTimer.Stop();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        var signature = string.Join("\u0001", _state.Title, _state.Artist, _state.NextSong, _state.Liked,
            _state.Art?.GetHashCode(), _state.BlurredArt?.GetHashCode(), _state.Palette.GetHashCode());
        if (signature != _signature) Rebuild();
        else UpdateVolume();
    }

    private void OnStyleChanged(object? sender, EventArgs e) => Rebuild();

    private void OnModesChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Rebuild);

    private void OnStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LyricsWindowStatus.IsLocked))
        {
            if (_status.IsLocked && _expanded) Collapse();
            Rebuild();
        }
    }

    private void OnSizeChanged()
    {
        if (_expanded || _animating) return;
        var h = ActualHeight - ShadowMargin.Top - ShadowMargin.Bottom;
        var size = h >= 400 ? WidgetSize.Large : h >= 170 ? WidgetSize.Normal : WidgetSize.Small;
        if (size != _size || !_built)
        {
            _size = size;
            Rebuild();
        }
    }

    // ---- Layout ------------------------------------------------------------------------------

    private void Rebuild()
    {
        if (!_attached) return;
        _built = true;
        _signature = string.Join("\u0001", _state.Title, _state.Artist, _state.NextSong, _state.Liked,
            _state.Art?.GetHashCode(), _state.BlurredArt?.GetHashCode(), _state.Palette.GetHashCode());

        var kind = _state.Style;
        var t = _state.Tokens;
        var radius = _state.Radius + (_expanded ? 4 : 0);
        _surface.Paint(kind, _state.Palette, _state.BlurredArt, _state.BackgroundOpacity, t, radius);
        FlowSurface.Shadow(_surface, kind, _state.Palette, radius);

        if (HeaderRight.Parent is Panel old) old.Children.Remove(HeaderRight);
        _surface.Body.Children.Clear();
        _sung = _rest = null;
        _prevLine = _nextLine = _nextLine2 = _elapsed = _total = null;
        _progressTrack = _progressFill = _volumeFill = null;
        _playIcon = null;
        _lastLine = int.MinValue;

        FrameworkElement content = _size switch
        {
            WidgetSize.Large => BuildLarge(t),
            WidgetSize.Small when _expanded => BuildExpanded(t),
            WidgetSize.Small => BuildSmall(t),
            _ => BuildNormal(t),
        };
        _surface.Body.Children.Add(content);
        _lastPlaying = !_state.IsPlaying;
        UpdateLive(force: true);
        UpdateVolume();
    }

    private FrameworkElement BuildNormal(FlowTokens t)
    {
        var panel = new Grid { Padding = new Thickness(18), RowSpacing = 12 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Place(panel, Header(t, 64, 14), 0);
        _prevLine = Text(string.Empty, 12, 500, t.Dim);
        var lyrics = Column(4, _prevLine, Karaoke(t, 18));
        lyrics.VerticalAlignment = VerticalAlignment.Center;
        Place(panel, lyrics, 1);
        Place(panel, Progress(t), 2);
        Place(panel, ControlsRow(t, 18, 34, 90), 3);
        return panel;
    }

    private FrameworkElement BuildLarge(FlowTokens t)
    {
        var panel = new Grid { Padding = new Thickness(22), RowSpacing = 16 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Place(panel, Header(t, 84, 14), 0);
        _prevLine = Text(string.Empty, 16, 900, t.Dim);
        _nextLine = Text(string.Empty, 16, 900, t.Dim);
        _nextLine2 = Text(string.Empty, 16, 900, t.Dim);
        _nextLine2.Opacity = 0.75;
        var lyrics = Column(12, _prevLine, Karaoke(t, 24, wrap: true), _nextLine, _nextLine2);
        lyrics.VerticalAlignment = VerticalAlignment.Center;
        Place(panel, lyrics, 1);
        Place(panel, Progress(t), 2);
        Place(panel, ControlsRow(t, 22, 40, 100), 3);
        return panel;
    }

    private FrameworkElement BuildSmall(FlowTokens t)
    {
        var meta = Text(Meta(), 11, 500, t.Sub);
        var info = Column(4, meta, Karaoke(t, 14));
        info.VerticalAlignment = VerticalAlignment.Center;
        var play = PlayButton(t, 34);
        var row = Bar(12, CoverButton(t, 58), info, play);
        row.Padding = new Thickness(14, 12, 14, 12);
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    private FrameworkElement BuildExpanded(FlowTokens t)
    {
        var meta = Text(Meta(), 11, 500, t.Sub);
        var info = Column(2, meta, Karaoke(t, 14));
        info.VerticalAlignment = VerticalAlignment.Center;
        BuildHeaderRight(t);
        var header = Bar(12, CoverButton(t, 58), info, HeaderRight);

        _nextLine = Text(string.Empty, 13, 700, t.Dim);
        var column = new StackPanel { Spacing = 10, Padding = new Thickness(18, 16, 18, 16), VerticalAlignment = VerticalAlignment.Top };
        column.Children.Add(header);
        column.Children.Add(_nextLine);
        column.Children.Add(Progress(t));
        column.Children.Add(ControlsRow(t, 18, 34, 110));
        if (!string.IsNullOrEmpty(_state.NextSong)) column.Children.Add(NextSongRow(t));
        return column;
    }

    private static void Place(Grid grid, FrameworkElement child, int row)
    {
        SetRow(child, row);
        grid.Children.Add(child);
    }

    private string Meta() => string.IsNullOrEmpty(_state.Artist) ? _state.Title : $"{_state.Title} · {_state.Artist}";

    private Grid CoverButton(FlowTokens t, double size)
    {
        var cover = Cover(null, size, t.CoverRadius, 0, _state.Art);
        if (_state.Art == null) ((Border)cover.Children[0]).Background = Linear(180, size, size, (0xFFFF7A59, 0), (0xFFC23B6F, 0.55), (0xFF3B1E6E, 1));
        cover.VerticalAlignment = VerticalAlignment.Center;
        return Click(cover, () => MusicPanelWindow.Instance.Toggle(_window), "음악 패널");
    }

    private Grid Header(FlowTokens t, double coverSize, double gap)
    {
        var cover = CoverButton(t, coverSize);
        if (_size != WidgetSize.Small) DropShadow(cover, 6, 16, 0x4D000000u, t.CoverRadius);

        var title = Text(string.IsNullOrEmpty(_state.Title) ? "재생 중인 곡 없음" : _state.Title, 16, 700, t.Text);
        var sub = _modeOpen
            ? Text($"모드 바꾸기 · 지금 {ModeNow()}", 12, 500, t.Sub)
            : Text(_state.Artist, 12, 500, t.Sub);
        var info = Column(3, title, sub);
        info.VerticalAlignment = VerticalAlignment.Center;

        BuildHeaderRight(t);
        return Bar(gap, cover, info, HeaderRight);
    }

    private string ModeNow()
    {
        var code = FlowModes.ActiveCode;
        return code == null ? "없음" : FlowModes.Label(code);
    }

    private void BuildHeaderRight(FlowTokens t)
    {
        if (HeaderRight.Parent is Panel old) old.Children.Remove(HeaderRight);
        HeaderRight.Children.Clear();

        if (_modeOpen && !_status.IsLocked)
        {
            var dark = !t.IsDark;
            HeaderRight.Children.Add(FlowModes.Segment(26, _ => SetModeOpen(false),
                activeBack: dark ? 0xFF1C1C1E : W,
                activeText: dark ? W : t.AccentText,
                idleText: t.Sub,
                trackBack: dark ? 0x0F000000u : 0x47000000u,
                trackBorder: dark ? 0xFFDEDCD6 : 0x24FFFFFFu));
            return;
        }

        var heart = Click(new Grid
        {
            Children = { _state.Liked ? IconFilled("heart", FlowTokens.Liked, 18) : Icon("heart", t.Heart, 18) },
        }, () => _ = _state.ToggleLikeAsync(), _state.Liked ? "좋아요 취소" : "좋아요");

        FrameworkElement second;
        if (_status.IsLocked)
        {
            second = Click(new Grid { Children = { Icon("lock", t.Sub, 16) } }, () => _status.IsLocked = false, "잠금 해제");
        }
        else
        {
            var layers = new Grid { Children = { Icon("layers", t.Sub, 18) } };
            layers.PointerEntered += (_, _) => SetModeOpen(true);
            second = Click(layers, () => ModeMenuWindow.ShowFor(_window, layers), "모드");
        }
        HeaderRight.Children.Add(Row(10, heart, second));
    }

    private void SetModeOpen(bool open)
    {
        if (_modeOpen == open) return;
        _modeOpen = open;
        if (!open) _modeCloseTimer.Stop();
        Rebuild();
    }

    private TextBlock Karaoke(FlowTokens t, double size, bool wrap = false)
    {
        var block = new TextBlock
        {
            FontSize = size,
            FontFamily = Font(900),
            FontWeight = Weight(900),
            LineHeight = Math.Round(size * 1.3),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = wrap ? 2 : 1,
        };
        _sung = new Run { Foreground = B(t.Text) };
        _rest = new Run { Foreground = B(t.Dim) };
        block.Inlines.Add(_sung);
        block.Inlines.Add(_rest);
        return block;
    }

    private Grid Progress(FlowTokens t)
    {
        _elapsed = Text("0:00", 11, 500, t.Sub);
        _total = Text("0:00", 11, 500, t.Sub);
        _progressFill = new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = B(t.Fill),
            RenderTransform = new ScaleTransform { ScaleX = 0 },
            RenderTransformOrigin = new Point(0, 0.5),
        };
        _progressTrack = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = B(t.Track),
            Child = _progressFill,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var seek = new Grid { Background = B(0x00000000u), Padding = new Thickness(0, 6, 0, 6), Margin = new Thickness(0, -6, 0, -6) };
        seek.Children.Add(_progressTrack);
        var track = _progressTrack;
        seek.Tapped += (_, e) =>
        {
            e.Handled = true;
            var duration = _state.Duration;
            if (duration <= 0 || track.ActualWidth <= 0) return;
            _ = _state.SeekAsync(Math.Clamp(e.GetPosition(track).X / track.ActualWidth, 0, 1) * duration);
        };
        MarkClickable(seek);
        return Bar(10, _elapsed, seek, _total);
    }

    private Grid ControlsRow(FlowTokens t, double gap, double playSize, double volumeWidth)
    {
        var buttons = Row(gap,
            Click(new Grid { Children = { Icon("prev", t.Text, 20) } }, () => _ = _state.PreviousAsync(), "이전 곡"),
            PlayButton(t, playSize),
            Click(new Grid { Children = { Icon("next", t.Text, 20) } }, () => _ = _state.NextAsync(), "다음 곡"));
        buttons.VerticalAlignment = VerticalAlignment.Center;

        _volumeWidth = volumeWidth;
        _volumeFill = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = B(t.Fill),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var volumeTrack = new Border
        {
            Width = volumeWidth,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = B(t.Track),
            Child = _volumeFill,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var volumeHit = new Grid { Background = B(0x00000000u), Padding = new Thickness(0, 8, 0, 8), Margin = new Thickness(0, -8, 0, -8) };
        volumeHit.Children.Add(volumeTrack);
        volumeHit.Tapped += (_, e) =>
        {
            e.Handled = true;
            var target = (int)Math.Round(Math.Clamp(e.GetPosition(volumeTrack).X / volumeWidth, 0, 1) * 100);
            _state.NudgeVolume(target - _state.Volume);
        };
        MarkClickable(volumeHit);
        var volume = Row(8, Icon("vol", t.Sub, 16), volumeHit);
        volume.VerticalAlignment = VerticalAlignment.Center;

        var row = new Grid();
        row.Children.Add(buttons);
        volume.HorizontalAlignment = HorizontalAlignment.Right;
        row.Children.Add(volume);
        return row;
    }

    private Border PlayButton(FlowTokens t, double size)
    {
        _playIcon = new Grid();
        var button = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = B(t.Accent),
            Child = _playIcon,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _playIconColor = t.AccentText;
        return Click(button, () => _ = _state.TogglePlayAsync(), "재생/일시정지");
    }

    private uint _playIconColor = 0xFF2A1020;

    private Border NextSongRow(FlowTokens t)
    {
        var label = Text("다음 곡", 11, 500, t.Sub);
        var title = Text(_state.NextSong, 11, 700, t.Text);
        var row = Bar(8, Row(8, Icon("next", t.Sub, 14), label), title, null);
        return new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(10),
            Background = B(t.IsDark ? 0x1AFFFFFFu : 0x0D000000u),
            Child = row,
        };
    }

    // ---- Live updates ------------------------------------------------------------------------

    private void OnFrame(object? sender, object e) => UpdateLive(force: false);

    private void UpdateLive(bool force)
    {
        var duration = _state.Duration;
        var position = _state.Position;
        if (_progressFill?.RenderTransform is ScaleTransform scale)
            scale.ScaleX = duration > 0 ? Math.Clamp(position / duration, 0, 1) : 0;
        if (_elapsed != null) SetText(_elapsed, FlowState.Clock(position));
        if (_total != null) SetText(_total, FlowState.Clock(duration));

        var playing = _state.IsPlaying;
        if ((force || playing != _lastPlaying) && _playIcon != null)
        {
            _lastPlaying = playing;
            _playIcon.Children.Clear();
            var iconSize = _size == WidgetSize.Large ? 18 : 16;
            _playIcon.Children.Add(Icon(playing ? "pause" : "play", _playIconColor, iconSize, 2.4));
        }

        var lines = _state.Lines;
        var ms = position * 1000;
        if (_sung != null && _rest != null)
        {
            var (sung, rest) = FlowLyrics.Parts(lines, ms);
            if (_sung.Text != sung) _sung.Text = sung;
            if (_rest.Text != rest) _rest.Text = rest;
        }

        var index = FlowLyrics.IndexAt(lines, ms);
        if (force || index != _lastLine)
        {
            _lastLine = index;
            if (_prevLine != null) _prevLine.Text = FlowLyrics.Line(lines, index - 1);
            if (_nextLine != null) _nextLine.Text = FlowLyrics.Line(lines, index + 1);
            if (_nextLine2 != null) _nextLine2.Text = FlowLyrics.Line(lines, index + 2);
        }
    }

    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    private void UpdateVolume()
    {
        if (_volumeFill != null) _volumeFill.Width = Math.Round(_volumeWidth * _state.Volume / 100.0);
    }

    // ---- Drag (native move loop: Windows moves the window at the display's refresh rate) ---------

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;

    private void Surface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_status.IsLocked) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (IsInsideClickable(e.OriginalSource as DependencyObject, _surface)) return;
        e.Handled = true;
        _leaveTimer.Stop();
        var hwnd = WindowNative.GetWindowHandle(_window);
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
        if (_expanded) _restRect = RestRectAfterMove();
    }

    /// <summary>After moving an opened one-line widget, it closes back to where it now is.</summary>
    private RectInt32 RestRectAfterMove()
    {
        var app = _window.AppWindow;
        var pos = app.Position;
        var size = app.Size;
        var x = _anchorRight ? pos.X + size.Width - _restRect.Width : pos.X;
        var y = _anchorBottom ? pos.Y + size.Height - _restRect.Height : pos.Y;
        return new RectInt32(x, y, _restRect.Width, _restRect.Height);
    }

    // ---- Right-click menu: size, lyrics, lock ------------------------------------------------

    private void Surface_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        var menu = new MenuFlyout();
        void Add(string text, bool on, Action act)
        {
            var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = on };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        Add("크게", _size == WidgetSize.Large, () => ResizeTo(LargeSize));
        Add("보통", _size == WidgetSize.Normal, () => ResizeTo(NormalSize));
        Add("작게 (한 줄)", _size == WidgetSize.Small, () => ResizeTo(SmallSize));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("위젯 잠금", _status.IsLocked, () => _status.IsLocked = !_status.IsLocked);
        var lyrics = new MenuFlyoutItem { Text = "가사 화면으로 바꾸기" };
        lyrics.Click += (_, _) => _status.UseFlowWidget = false;
        menu.Items.Add(lyrics);
        menu.ShowAt(this, e.GetPosition(this));
    }

    /// <summary>Window size (physical pixels) for a card size, including the shadow room.</summary>
    public static SizeInt32 WindowSizeFor(Size card, double scale) => new(
        (int)Math.Round((card.Width + ShadowMargin.Left + ShadowMargin.Right) * scale),
        (int)Math.Round((card.Height + ShadowMargin.Top + ShadowMargin.Bottom) * scale));

    private void ResizeTo(Size card)
    {
        if (_expanded) CollapseNow();
        var app = _window.AppWindow;
        var size = WindowSizeFor(card, Scale);
        var (right, bottom) = Anchors();
        var pos = app.Position;
        var old = app.Size;
        var x = right ? pos.X + old.Width - size.Width : pos.X;
        var y = bottom ? pos.Y + old.Height - size.Height : pos.Y;
        app.MoveAndResize(Clamp(new RectInt32(x, y, size.Width, size.Height)));
    }

    // ---- One-line widget: opens like a dynamic island ----------------------------------------

    private bool _anchorRight, _anchorBottom;

    /// <summary>Grows towards the middle of the screen: from the right edge when on the right half, upwards when low.</summary>
    private (bool Right, bool Bottom) Anchors()
    {
        var app = _window.AppWindow;
        var area = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest).WorkArea;
        var cx = app.Position.X + app.Size.Width / 2.0;
        var cy = app.Position.Y + app.Size.Height / 2.0;
        return (cx > area.X + area.Width / 2.0, cy > area.Y + area.Height / 2.0);
    }

    private RectInt32 Clamp(RectInt32 rect)
    {
        var area = DisplayArea.GetFromWindowId(_window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var x = Math.Clamp(rect.X, area.X, Math.Max(area.X, area.X + area.Width - rect.Width));
        var y = Math.Clamp(rect.Y, area.Y, Math.Max(area.Y, area.Y + area.Height - rect.Height));
        return new RectInt32(x, y, rect.Width, rect.Height);
    }

    private void Expand()
    {
        if (_size != WidgetSize.Small || _expanded || _animating || _status.IsLocked) return;
        var collapsedW = _surface.ActualWidth;
        var collapsedH = _surface.ActualHeight;
        if (collapsedW <= 0 || collapsedH <= 0) return;

        _expanded = true;
        var app = _window.AppWindow;
        _restRect = new RectInt32(app.Position.X, app.Position.Y, app.Size.Width, app.Size.Height);
        (_anchorRight, _anchorBottom) = Anchors();

        Rebuild(); // expanded content
        var content = (FrameworkElement)_surface.Body.Children[0];
        var width = Math.Max(collapsedW, ExpandedWidth);
        content.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Max(collapsedH + 60, content.DesiredSize.Height);

        var scale = Scale;
        var size = WindowSizeFor(new Size(width, height), scale);
        var x = _anchorRight ? _restRect.X + _restRect.Width - size.Width : _restRect.X;
        var y = _anchorBottom ? _restRect.Y + _restRect.Height - size.Height : _restRect.Y;

        _surface.Width = collapsedW;
        _surface.Height = collapsedH;
        _surface.HorizontalAlignment = _anchorRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _surface.VerticalAlignment = _anchorBottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        app.MoveAndResize(new RectInt32(x, y, size.Width, size.Height));

        content.Opacity = 0;
        FadeTo(content, 1, 260);
        AnimateSurface(width, height, null);
    }

    private void Collapse()
    {
        if (!_expanded || _animating) return;
        if (_modeOpen) { _modeOpen = false; }
        _expanded = false;
        Rebuild(); // one-line content, shown while the card shrinks
        var content = (FrameworkElement)_surface.Body.Children[0];
        content.Opacity = 0;
        FadeTo(content, 1, 220);
        var target = new Size(SmallCardWidth(), SmallCardHeight());
        AnimateSurface(target.Width, target.Height, CollapseNow);
    }

    private double SmallCardWidth() => _restRect.Width / Scale - ShadowMargin.Left - ShadowMargin.Right;
    private double SmallCardHeight() => _restRect.Height / Scale - ShadowMargin.Top - ShadowMargin.Bottom;

    private void CollapseNow()
    {
        _sizeStoryboard?.Stop();
        _sizeStoryboard = null;
        _animating = false;
        var wasExpanded = _expanded;
        _expanded = false;
        _surface.Width = double.NaN;
        _surface.Height = double.NaN;
        _surface.HorizontalAlignment = HorizontalAlignment.Stretch;
        _surface.VerticalAlignment = VerticalAlignment.Stretch;
        if (_restRect.Width > 0) _window.AppWindow.MoveAndResize(_restRect);
        if (wasExpanded) Rebuild();
    }

    private void AnimateSurface(double width, double height, Action? done)
    {
        _sizeStoryboard?.Stop();
        _animating = true;
        var storyboard = new Storyboard();
        foreach (var (property, from, to) in new[] { ("Width", _surface.Width, width), ("Height", _surface.Height, height) })
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromMilliseconds(340),
                EasingFunction = Ease,
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(animation, _surface);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(storyboard, _sizeStoryboard)) return;
            storyboard.Stop();
            _surface.Width = width;
            _surface.Height = height;
            _sizeStoryboard = null;
            _animating = false;
            done?.Invoke();
            if (done == null && _expanded && !IsPointerOver()) _leaveTimer.Start();
        };
        _sizeStoryboard = storyboard;
        storyboard.Begin();
    }

    private bool IsPointerOver()
    {
        if (!GetCursorPos(out var p)) return true;
        var app = _window.AppWindow;
        var scale = Scale;
        var left = app.Position.X + (int)(ShadowMargin.Left * scale);
        var top = app.Position.Y + (int)(ShadowMargin.Top * scale);
        var right = app.Position.X + app.Size.Width - (int)(ShadowMargin.Right * scale);
        var bottom = app.Position.Y + app.Size.Height - (int)(ShadowMargin.Bottom * scale);
        return p.X >= left && p.X <= right && p.Y >= top && p.Y <= bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);
}
