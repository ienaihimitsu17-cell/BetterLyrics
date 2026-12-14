using BetterLyrics.Core.Enums;
using BetterLyrics.WinUI3.Controls.Flow;
using BetterLyrics.WinUI3.Extensions;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.Foundation;
using Windows.Graphics;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Views;

/// <summary>
/// Song-change notification of the approved mockup (상세 2 · 곡 바뀜 알림): a 360-wide Flow card with the
/// cover, title, artist and a heart, shown for 3 seconds in a corner. During a fullscreen game it goes
/// to a corner of another monitor.
/// </summary>
public sealed partial class FlowToastWindow : BaseWindow
{
    private const double CardWidth = 360;
    private static readonly Thickness Room = new(24, 16, 24, 32);

    private readonly Grid _root = new();
    private readonly FlowSurface _surface = new() { Width = CardWidth, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _shown, _hovered;

    public bool IsShown => _shown;

    private static bool _stateAttached;

    public FlowToastWindow()
    {
        _surface.Margin = Room;
        _root.Children.Add(_surface);
        Content = _root;

        this.Init(title: "곡 알림", titleBarHeightOption: TitleBarHeightOption.Collapsed, backdropType: BackdropType.Transparent);
        _windowManagerProvider.SetIsBorderless(this, true);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_hovered) HideCard();
        };
        _surface.PointerEntered += (_, _) => _hovered = true;
        _surface.PointerExited += (_, _) =>
        {
            _hovered = false;
            if (!_hideTimer.IsEnabled) _hideTimer.Start();
        };
    }

    /// <summary>Shows the card in a corner of the given work area (physical pixels).</summary>
    public void ShowCard(RectInt32 workArea, NowPlayingNotificationCorner corner, string title, string artist, ImageSource? art)
    {
        var state = FlowState.Instance;
        if (!_stateAttached)
        {
            _stateAttached = true;
            state.Attach(); // keeps album colours and like state current for the next cards
        }
        var kind = state.Style;
        var t = state.Tokens;
        _surface.Paint(kind, state.Palette, state.BlurredArt, state.BackgroundOpacity, t, state.Radius);
        FlowSurface.Shadow(_surface, kind, state.Palette, state.Radius);

        var cover = Cover(null, 48, 10, 0, art);
        if (art == null) ((Border)cover.Children[0]).Background = Linear(180, 48, 48, (0xFFFF7A59, 0), (0xFFC23B6F, 0.55), (0xFF3B1E6E, 1));
        var texts = Column(2, Text("다음 곡", 11, 500, t.Sub), Text(title, 14, 700, t.Text), Text(artist, 12, 500, t.Sub));
        texts.VerticalAlignment = VerticalAlignment.Center;
        var heart = Click(new Grid
        {
            Children = { state.Liked ? IconFilled("heart", FlowTokens.Liked, 18) : Icon("heart", t.Heart, 18) },
        }, async () =>
        {
            await state.ToggleLikeAsync();
            ShowCard(workArea, corner, title, artist, art);
        }, "좋아요");
        var row = Bar(12, cover, texts, heart);
        row.Padding = new Thickness(14, 12, 14, 12);
        _surface.Body.Children.Clear();
        _surface.Body.Children.Add(row);

        var scale = MonitorDpi(workArea);
        row.Measure(new Size(CardWidth, double.PositiveInfinity));
        var cardHeight = Math.Max(72, row.DesiredSize.Height);
        var width = (int)Math.Round((CardWidth + Room.Left + Room.Right) * scale);
        var height = (int)Math.Round((cardHeight + Room.Top + Room.Bottom) * scale);
        var gap = (int)Math.Round(8 * scale);

        var left = workArea.X + gap - (int)Math.Round(Room.Left * scale);
        var right = workArea.X + workArea.Width - width - gap + (int)Math.Round(Room.Right * scale);
        var center = workArea.X + (workArea.Width - width) / 2;
        var top = workArea.Y + gap - (int)Math.Round(Room.Top * scale);
        var bottom = workArea.Y + workArea.Height - height - gap + (int)Math.Round(Room.Bottom * scale);
        var middle = workArea.Y + (workArea.Height - height) / 2;
        var (x, y) = corner switch
        {
            NowPlayingNotificationCorner.TopLeft => (left, top),
            NowPlayingNotificationCorner.TopCenter => (center, top),
            NowPlayingNotificationCorner.TopRight => (right, top),
            NowPlayingNotificationCorner.LeftCenter => (left, middle),
            NowPlayingNotificationCorner.RightCenter => (right, middle),
            NowPlayingNotificationCorner.BottomLeft => (left, bottom),
            NowPlayingNotificationCorner.BottomCenter => (center, bottom),
            _ => (right, bottom),
        };

        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        _shown = true;
        // Shown without activation, like the original toast: it never takes focus from a game.
        Vanara.PInvoke.User32.ShowWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), Vanara.PInvoke.ShowWindowCommand.SW_SHOWNOACTIVATE);
        Vanara.PInvoke.User32.SetWindowPos(WinRT.Interop.WindowNative.GetWindowHandle(this), Vanara.PInvoke.HWND.HWND_TOPMOST, 0, 0, 0, 0,
            Vanara.PInvoke.User32.SetWindowPosFlags.SWP_NOMOVE | Vanara.PInvoke.User32.SetWindowPosFlags.SWP_NOSIZE | Vanara.PInvoke.User32.SetWindowPosFlags.SWP_NOACTIVATE);
        var fromBelow = corner is NowPlayingNotificationCorner.BottomLeft or NowPlayingNotificationCorner.BottomCenter or NowPlayingNotificationCorner.BottomRight;
        Enter(_surface, 0, fromBelow ? 14 : -14, 0.97, 300);
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void HideCard()
    {
        Exit(_surface, 0, 10, 0.97, 220, () => AppWindow.Hide());
    }

    private static double MonitorDpi(RectInt32 area) =>
        Helpers.MonitorDpi.ScaleAt(area.X + area.Width / 2.0, area.Y + area.Height / 2.0);
}
