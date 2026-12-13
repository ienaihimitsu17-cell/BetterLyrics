using BetterLyrics.WinUI3.Extensions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using Vanara.PInvoke;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx.Messaging;

namespace BetterLyrics.WinUI3.Views;

/// <summary>
/// The music panel always lives in this one window. Normally it sits on (or next to) a lyrics window
/// and moves with it. Its top is a real caption area, so Windows itself moves the window at the
/// display's refresh rate; near its docked spot it snaps in like a magnet (small radius), dropped on
/// a lyrics window it stays where it was put and follows that window, anywhere else it floats.
/// </summary>
public sealed partial class MusicPanelWindow : BaseWindow
{
    // Mockup panel 440 × 780, plus transparent room around it for the shadow.
    private const int PanelWidth = 440, PanelHeight = 780, ShadowMargin = 24, Gap = 8;

    /// <summary>How close (DIPs) to its docked spot the panel must come to snap back there.</summary>
    private const int MagnetRadius = 36;

    private const uint WM_MOVING = 0x0216, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;

    private static MusicPanelWindow? _instance;

    /// <summary>The shared panel window (created on first use).</summary>
    public static MusicPanelWindow Instance => _instance ??= new MusicPanelWindow();

    /// <summary>Creates the window ahead of time so the first open is instant.</summary>
    public static void Warm() => _ = Instance;

    /// <summary>Hides the panel if it belongs to a lyrics window that is going away.</summary>
    public static void ReleaseOwner(NowPlayingWindow owner)
    {
        if (_instance is { } panel && ReferenceEquals(panel._owner, owner)) panel.HideNow(detach: true);
    }

    private NowPlayingWindow? _owner;
    private bool _docked, _shownOnce, _visible;
    private PointInt32 _dockOffset;
    private DispatcherQueueTimer? _snapTimer;
    private readonly WindowMessageMonitor _monitor;
    private RectInt32? _magnetHome;
    private bool _magnetEngaged;

    private MusicPanelWindow()
    {
        InitializeComponent();
        this.Init(title: "음악", titleBarHeightOption: TitleBarHeightOption.Collapsed,
            backdropType: BetterLyrics.Core.Enums.BackdropType.Transparent);
        _windowManagerProvider.SetIsBorderless(this, true);
        AppWindow.IsShownInSwitchers = false;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            // A caption area must never maximize or resize this window.
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsResizable = false;
        }

        PanelHost.CloseRequested += (_, _) => HideNow(detach: false);
        PanelHost.DragRegionsChanged += (_, _) => UpdateDragRegions();
        PanelHost.Loaded += (_, _) => { if (_visible) PanelHost.Open(); };

        _monitor = new WindowMessageMonitor(this);
        _monitor.WindowMessageReceived += OnWindowMessage;

        Closed += (_, _) =>
        {
            _monitor.Dispose();
            SetOwner(null);
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
    }

    private IntPtr Handle => WindowNative.GetWindowHandle(this);

    public bool IsShownFor(NowPlayingWindow owner) => _visible && ReferenceEquals(_owner, owner);

    public void Toggle(NowPlayingWindow owner)
    {
        if (IsShownFor(owner)) PanelHost.RequestClose();
        else ShowFor(owner, search: false);
    }

    /// <summary>Shows the panel docked to a lyrics window (inside it when it is big, next to it when small).</summary>
    public void ShowFor(NowPlayingWindow owner, bool search)
    {
        StopSnap();
        SetOwner(owner);
        _docked = true;
        var target = DockedRect(owner, null);
        AppWindow.MoveAndResize(target);
        RememberOffset();

        var wasVisible = _visible;
        _visible = true;
        if (!_shownOnce)
        {
            _shownOnce = true;
            Activate(); // Loaded → Open
        }
        else
        {
            AppWindow.Show(true);
            if (!wasVisible) PanelHost.Open();
        }
        if (search) PanelHost.OpenSearch();
    }

    private void HideNow(bool detach)
    {
        StopSnap();
        _visible = false;
        AppWindow.Hide();
        if (detach) SetOwner(null);
    }

    // ---- Owner (the lyrics window the panel is docked to) ------------------------------------

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private const int GWLP_HWNDPARENT = -8;

    private void SetOwner(NowPlayingWindow? owner)
    {
        if (ReferenceEquals(_owner, owner)) return;
        if (_owner != null)
        {
            _owner.AppWindow.Changed -= Owner_Changed;
        }
        _owner = owner;
        // An owned window always stays above its lyrics window. Wallpaper-pinned windows live under the
        // desktop, so the panel is left unowned there.
        var ownerHandle = owner != null && !owner.LyricsWindowStatus.IsWallpaper ? WindowNative.GetWindowHandle(owner) : IntPtr.Zero;
        SetWindowLongPtr(Handle, GWLP_HWNDPARENT, ownerHandle);
        if (owner != null) owner.AppWindow.Changed += Owner_Changed;
    }

    private void Owner_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_docked || !_visible || _owner == null) return;
        if (args.DidSizeChange)
        {
            StopSnap();
            AppWindow.MoveAndResize(DockedRect(_owner, AppWindow.Position.X));
            RememberOffset();
        }
        else if (args.DidPositionChange)
        {
            StopSnap();
            var o = _owner.AppWindow.Position;
            AppWindow.Move(new PointInt32(o.X + _dockOffset.X, o.Y + _dockOffset.Y));
        }
    }

    private void RememberOffset()
    {
        if (_owner == null) return;
        var o = _owner.AppWindow.Position;
        var p = AppWindow.Position;
        _dockOffset = new PointInt32(p.X - o.X, p.Y - o.Y);
    }

    // ---- Placement ---------------------------------------------------------------------------

    private static double ScaleOf(IntPtr hwnd) => Math.Max(1, User32.GetDpiForWindow(hwnd)) / 96.0;

    private static bool IsBig(NowPlayingWindow owner, RectInt32 r, double s)
    {
        var status = owner.LyricsWindowStatus;
        if (status.IsPinToTaskbar || status.IsWorkArea) return false;
        return status.IsWallpaper || status.IsFullscreen || status.IsMaximized || (r.Width >= 700 * s && r.Height >= 560 * s);
    }

    /// <summary>
    /// Where the docked panel window goes. Big lyrics window: inside it, below its top bar, at
    /// <paramref name="preferredX"/> (or its left edge). Small widget: next to it (below, above, right, left).
    /// </summary>
    private RectInt32 DockedRect(NowPlayingWindow owner, int? preferredX)
    {
        var ownerHandle = WindowNative.GetWindowHandle(owner);
        var s = ScaleOf(ownerHandle);
        User32.GetWindowRect(ownerHandle, out var wr);
        var r = new RectInt32(wr.left, wr.top, wr.right - wr.left, wr.bottom - wr.top);
        var wa = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;

        int Px(double dip) => (int)Math.Round(dip * s);
        var m = Px(ShadowMargin);
        var w = Px(PanelWidth + ShadowMargin * 2);
        var h = Math.Min(Px(PanelHeight + ShadowMargin * 2), wa.Height + 2 * m);
        int x, y;

        if (IsBig(owner, r, s))
        {
            h = Math.Min(h, r.Height - Px(40 + Gap) + 2 * m);
            var minX = r.X + Px(Gap) - m;
            var maxX = r.X + r.Width - Px(Gap) - w + m;
            x = Math.Clamp(preferredX ?? minX, minX, Math.Max(minX, maxX));
            y = r.Y + Px(40) - m;
        }
        else if (r.Y + r.Height + Px(Gap) + h - 2 * m <= wa.Y + wa.Height)
        {
            x = r.X - m;
            y = r.Y + r.Height + Px(Gap) - m;
        }
        else if (r.Y - Px(Gap) - h + 2 * m >= wa.Y)
        {
            x = r.X - m;
            y = r.Y - Px(Gap) - h + m;
        }
        else if (r.X + r.Width + Px(Gap) + w - 2 * m <= wa.X + wa.Width)
        {
            x = r.X + r.Width + Px(Gap) - m;
            y = r.Y - m;
        }
        else
        {
            x = r.X - Px(Gap) - w + m;
            y = r.Y - m;
        }

        // Keep the visible panel on the work area (the shadow margin may overhang).
        x = Math.Clamp(x, wa.X - m, Math.Max(wa.X - m, wa.X + wa.Width - w + m));
        y = Math.Clamp(y, wa.Y - m, Math.Max(wa.Y - m, wa.Y + wa.Height - h + m));
        return new RectInt32(x, y, w, h);
    }

    // ---- Dragging: Windows moves the window from the caption area ------------------------------

    /// <summary>Marks the panel's top as the window caption (minus its buttons), in physical pixels.</summary>
    private void UpdateDragRegions()
    {
        if (Content is not UIElement root || root.XamlRoot == null) return;
        var scale = root.XamlRoot.RasterizationScale;
        var (caption, passthrough) = PanelHost.GetDragRegions(root);
        RectInt32 Px(Windows.Foundation.Rect r) => new(
            (int)Math.Round(r.X * scale), (int)Math.Round(r.Y * scale),
            (int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale));
        var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        source.SetRegionRects(NonClientRegionKind.Caption, caption.Select(Px).ToArray());
        source.SetRegionRects(NonClientRegionKind.Passthrough, passthrough.Select(Px).ToArray());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    private void OnWindowMessage(object? sender, WindowMessageEventArgs e)
    {
        switch (e.Message.MessageId)
        {
            case WM_ENTERSIZEMOVE:
                StopSnap();
                _docked = false;
                _magnetEngaged = false;
                _magnetHome = _owner != null && _visible ? DockedRect(_owner, null) : null;
                break;

            case WM_MOVING when _magnetHome is { } home && e.Message.LParam != IntPtr.Zero:
            {
                // Like a magnet: within a small radius of the docked spot, the window sits exactly there.
                var proposed = Marshal.PtrToStructure<NativeRect>(e.Message.LParam);
                var radius = MagnetRadius * ScaleOf(Handle);
                var dx = proposed.Left - home.X;
                var dy = proposed.Top - home.Y;
                _magnetEngaged = dx * dx + dy * dy <= radius * radius;
                if (_magnetEngaged)
                {
                    var w = proposed.Right - proposed.Left;
                    var h = proposed.Bottom - proposed.Top;
                    Marshal.StructureToPtr(new NativeRect { Left = home.X, Top = home.Y, Right = home.X + w, Bottom = home.Y + h }, e.Message.LParam, false);
                    e.Result = 1;
                    e.Handled = true;
                }
                break;
            }

            case WM_EXITSIZEMOVE:
                DispatcherQueue.TryEnqueue(OnMoveEnded);
                break;
        }
    }

    private void OnMoveEnded()
    {
        if (_magnetEngaged && _owner != null)
        {
            _docked = true;
            RememberOffset();
            return;
        }

        if (!User32.GetCursorPos(out var cursor)) return;

        // Dropped on a lyrics window: stays where it was put (inside a big one) and moves with it.
        foreach (var window in _windowManagerProvider.GetWindows<NowPlayingWindow>())
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (!User32.IsWindowVisible(hwnd) || !User32.GetWindowRect(hwnd, out var rect)) continue;
            if (cursor.X < rect.left || cursor.X > rect.right || cursor.Y < rect.top || cursor.Y > rect.bottom) continue;

            SetOwner(window);
            _docked = true;
            var s = ScaleOf(hwnd);
            var r = new RectInt32(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
            if (IsBig(window, r, s))
            {
                // Keep the visible panel inside the lyrics window (the shadow margin may overhang).
                var m = (int)Math.Round(ShadowMargin * s);
                var size = AppWindow.Size;
                var p = AppWindow.Position;
                var x = Math.Clamp(p.X, r.X - m, Math.Max(r.X - m, r.X + r.Width - size.Width + m));
                var y = Math.Clamp(p.Y, r.Y - m, Math.Max(r.Y - m, r.Y + r.Height - size.Height + m));
                if (x != p.X || y != p.Y)
                {
                    AnimateTo(new RectInt32(x, y, size.Width, size.Height), RememberOffset);
                    return;
                }
            }
            RememberOffset();
            return;
        }

        // Anywhere else: a free floating window.
        SetOwner(null);
        _docked = false;
    }

    // ---- Smooth settle (ease-out, ~60 fps) ------------------------------------------------------

    private void AnimateTo(RectInt32 target, Action? done = null)
    {
        StopSnap();
        var from = AppWindow.Position;
        if (AppWindow.Size.Height != target.Height || AppWindow.Size.Width != target.Width)
            AppWindow.Resize(new SizeInt32(target.Width, target.Height));

        var start = DateTime.UtcNow;
        const double duration = 260;
        _snapTimer = DispatcherQueue.CreateTimer();
        _snapTimer.Interval = TimeSpan.FromMilliseconds(8);
        _snapTimer.Tick += (t, _) =>
        {
            var k = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / duration);
            var e = 1 - Math.Pow(1 - k, 4); // ease-out quart
            AppWindow.Move(new PointInt32(
                (int)Math.Round(from.X + (target.X - from.X) * e),
                (int)Math.Round(from.Y + (target.Y - from.Y) * e)));
            if (k >= 1)
            {
                t.Stop();
                done?.Invoke();
            }
        };
        _snapTimer.Start();
    }

    private void StopSnap()
    {
        _snapTimer?.Stop();
        _snapTimer = null;
    }
}
