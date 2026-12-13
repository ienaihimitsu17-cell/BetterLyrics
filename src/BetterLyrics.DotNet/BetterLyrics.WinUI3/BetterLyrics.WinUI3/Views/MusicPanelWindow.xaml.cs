using BetterLyrics.WinUI3.Controls;
using BetterLyrics.WinUI3.Extensions;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using System.Linq;
using Vanara.PInvoke;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;
using WinUIEx.Messaging;

namespace BetterLyrics.WinUI3.Views;

/// <summary>
/// The music panel in its own window, after it was dragged out of a lyrics window by its top.
/// Dragging the top moves this window; dropping it onto a lyrics window docks it back there.
/// </summary>
public sealed partial class MusicPanelWindow : BaseWindow
{
    // Panel 440 × 780 (the mockup) plus room for its shadow.
    private const int PanelWidth = 440, PanelHeight = 780, ShadowMargin = 24;
    private const uint WM_NCLBUTTONDOWN = 0x00A1, WM_EXITSIZEMOVE = 0x0232;
    private const int HTCAPTION = 2;

    private readonly WindowMessageMonitor _monitor;

    public MusicPanelWindow(MusicPanel? stateFrom)
    {
        InitializeComponent();
        this.Init(title: "음악", titleBarHeightOption: TitleBarHeightOption.Collapsed, backdropType: BetterLyrics.Core.Enums.BackdropType.Transparent);
        _windowManagerProvider.SetIsBorderless(this, true);
        AppWindow.IsShownInSwitchers = true;

        PanelHost.IsFloating = true;
        if (stateFrom != null) PanelHost.CopyStateFrom(stateFrom);
        PanelHost.CloseRequested += (_, _) => Close();
        PanelHost.MoveWindowRequested += (_, _) => BeginDragMove();
        PanelHost.Loaded += (_, _) => PanelHost.Open();

        _monitor = new WindowMessageMonitor(this);
        _monitor.WindowMessageReceived += OnWindowMessage;
        Closed += (_, _) => _monitor.Dispose();
    }

    private double DpiScale => User32.GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;

    /// <summary>Puts the window so the panel's top-left lands at the given screen point.</summary>
    public void PlacePanelAt(int panelLeft, int panelTop)
    {
        var scale = DpiScale;
        var margin = (int)Math.Round(ShadowMargin * scale);
        AppWindow.MoveAndResize(new RectInt32(panelLeft - margin, panelTop - margin,
            (int)Math.Round((PanelWidth + ShadowMargin * 2) * scale), (int)Math.Round((PanelHeight + ShadowMargin * 2) * scale)));
    }

    /// <summary>Hands the mouse to Windows' own window-move loop (works while the button is still held).</summary>
    public void BeginDragMove()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        User32.ReleaseCapture();
        User32.SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    private void OnWindowMessage(object? sender, WindowMessageEventArgs e)
    {
        if (e.Message.MessageId == WM_EXITSIZEMOVE) DispatcherQueue.TryEnqueue(TryDock);
    }

    /// <summary>Dropped onto a lyrics window: put the panel back inside it.</summary>
    private void TryDock()
    {
        if (!User32.GetCursorPos(out var cursor)) return;
        foreach (var window in _windowManagerProvider.GetWindows<NowPlayingWindow>())
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (!User32.IsWindowVisible(hwnd) || !User32.GetWindowRect(hwnd, out var rect)) continue;
            if (cursor.X < rect.left || cursor.X > rect.right || cursor.Y < rect.top || cursor.Y > rect.bottom) continue;
            window.DockMusicPanel(PanelHost);
            Close();
            return;
        }
    }
}
