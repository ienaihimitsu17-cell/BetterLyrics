using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flow.Services;
using Microsoft.Web.WebView2.Core;

namespace Flow.Surfaces;

/// <summary>
/// One Flow screen: a plain Win32 window with no frame, the page (an HTML file from ui\) drawn into it
/// through DirectComposition with real transparency. Created once at startup, then only shown/hidden.
///
/// The page tells the window which parts can be grabbed to move it ("drag" areas) and which can't
/// (buttons). Grab areas are reported to Windows as the title bar, so moving is Windows' own drag:
/// instant, no waiting on the page.
/// </summary>
internal abstract partial class WebSurface
{
    // ---------------------------------------------------------------- shared browser engine
    static Task<CoreWebView2Environment>? _environment;

    public static Task<CoreWebView2Environment> Environment => _environment ??= CoreWebView2Environment.CreateAsync(
        null, FlowPaths.WebData, new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = "--disable-features=msSmartScreenProtection,msWebOOUI,msPdfOOUI --force-color-profile=srgb",
        });

    protected static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // ---------------------------------------------------------------- window
    const string ClassName = "FlowSurface";
    static readonly Dictionary<nint, WebSurface> Windows = [];
    static WndProcDelegate? _proc;

    readonly string _page;
    readonly bool _noActivate;
    readonly TaskCompletionSource _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CoreWebView2CompositionController? _cc;
    Composition.IDCompositionTarget? _target;
    Composition.IDCompositionVisual? _visual;
    bool _tracking;
    RectangleF[] _drag = [], _noDrag = [];
    int _visibilityVersion;
    bool _shownOnce;

    public nint Hwnd { get; }
    public bool IsShown { get; private set; }
    public double Scale => Native.GetDpiForWindow(Hwnd) / 96.0;
    protected CoreWebView2? Core => _cc?.CoreWebView2;

    /// <param name="page">File in ui\.</param>
    /// <param name="topmost">Stays above other windows (widgets).</param>
    /// <param name="appWindow">Has a taskbar button and takes focus (the main menu). Otherwise it never steals focus.</param>
    protected WebSurface(string page, bool topmost, bool appWindow)
    {
        _page = page;
        _noActivate = !appWindow;
        RegisterClass();

        uint ex = WS_EX_NOREDIRECTIONBITMAP | (topmost ? WS_EX_TOPMOST : 0) | (appWindow ? WS_EX_APPWINDOW : WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        uint style = WS_POPUP | (appWindow ? WS_MINIMIZEBOX | WS_SYSMENU : 0);
        Hwnd = CreateWindowEx(ex, ClassName, "Flow", style, 0, 0, 100, 100, 0, 0, GetModuleHandle(null), 0);
        if (Hwnd == 0) throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()})");
        Windows[Hwnd] = this;
    }

    static void RegisterClass()
    {
        if (_proc != null) return;
        _proc = StaticProc;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            style = 0x0008, // CS_DBLCLKS
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(0, 32512 /* IDC_ARROW */),
            hIcon = Native.LoadImage(0, FlowPaths.Asset("Flow.ico"), Native.IMAGE_ICON, 32, 32, Native.LR_LOADFROMFILE),
            lpszClassName = ClassName,
        };
        RegisterClassEx(ref wc);
    }

    // ---------------------------------------------------------------- page
    public async Task InitAsync()
    {
        var env = await Environment;
        _cc = await env.CreateCoreWebView2CompositionControllerAsync(Hwnd);
        (_target, _visual) = Composition.AttachTo(Hwnd);
        _cc.RootVisualTarget = _visual;
        _cc.DefaultBackgroundColor = Color.Transparent;
        _cc.ShouldDetectMonitorScaleChanges = false;
        _cc.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
        ResizeBrowser();
        _cc.IsVisible = false;
        _cc.CursorChanged += (_, _) => { if (IsShown && _cc != null) SetCursor(_cc.Cursor); };

        var core = _cc.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping("flow.ui", FlowPaths.Ui, CoreWebView2HostResourceAccessKind.Allow);
        core.SetVirtualHostNameToFolderMapping("flow.art", MediaService.ArtFolder, CoreWebView2HostResourceAccessKind.Allow);

        var s = core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
#if DEBUG
        s.AreDevToolsEnabled = true;
#else
        s.AreDevToolsEnabled = false;
#endif
        core.WebMessageReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                switch (type)
                {
                    case "ready": _pageReady.TrySetResult(); break;
                    case "regions": ReadRegions(root); break;
                    default: OnMessage(type, root); break;
                }
            }
            catch (Exception ex) { Log.Write($"{_page}: bad message {ex.Message}"); }
        };
        core.ProcessFailed += (_, e) =>
        {
            Log.Write($"{_page}: web process failed ({e.ProcessFailedKind}), reloading");
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                core.Reload();
        };
        core.Navigate($"https://flow.ui/{_page}");
        await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
        OnPageReady();
    }

    protected abstract void OnMessage(string type, JsonElement msg);
    protected virtual void OnPageReady() { }
    protected virtual void OnMoved() { }
    protected virtual void OnCaptionRightClick() { }
    protected virtual void OnCloseRequested() => Hide();

    public void Post(object message)
    {
        try { Core?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json)); }
        catch (Exception ex) { Log.Write($"{_page}: post failed {ex.Message}"); }
    }

    void ReadRegions(JsonElement msg)
    {
        static RectangleF[] Read(JsonElement list) => list.EnumerateArray()
            .Select(r => new RectangleF(r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle())).ToArray();
        _drag = msg.TryGetProperty("drag", out var d) ? Read(d) : [];
        _noDrag = msg.TryGetProperty("nodrag", out var n) ? Read(n) : [];
    }

    // ---------------------------------------------------------------- show / hide / place
    /// <summary>Shows the window. The first time, <paramref name="firstMessage"/> (e.g. the launch intro) is sent once it is really on screen.</summary>
    public async void Show(object? firstMessage = null)
    {
        try { await ShowCore(firstMessage); }
        catch (Exception ex)
        {
            Log.Write($"{_page}: show failed {ex}");
            Post(new { type = "visible", value = true }); // at least make the page visible
        }
    }

    async Task ShowCore(object? firstMessage)
    {
        var version = ++_visibilityVersion;
        IsShown = true;
        if (Core is { IsSuspended: true } core) core.Resume();
        if (_cc != null) _cc.IsVisible = true;
        Composition.Commit();
        ShowWindow(Hwnd, _noActivate ? Native.SW_SHOWNOACTIVATE : 5 /* SW_SHOW */);
        if (!_noActivate) { Native.SetForegroundWindow(Hwnd); FocusPage(); }

        if (!_shownOnce)
        {
            _shownOnce = true;
            // Give the compositor a few frames to put the window on screen before the intro starts,
            // otherwise the intro plays while nothing is visible yet.
            await Task.Delay(140);
            if (version != _visibilityVersion) return;
            Post(new { type = "visible", value = true });
            if (firstMessage != null) Post(firstMessage);
        }
        else Post(new { type = "visible", value = true, animate = true });
    }

    /// <summary>The page fades out first, then the window goes away.</summary>
    public async void Hide()
    {
        var version = ++_visibilityVersion;
        IsShown = false;
        Post(new { type = "visible", value = false, animate = true });
        await Task.Delay(230);
        if (version != _visibilityVersion) return; // shown again meanwhile
        ShowWindow(Hwnd, Native.SW_HIDE);
        if (_cc != null) _cc.IsVisible = false; // the engine stops drawing while hidden
        // The main menu sleeps completely while it is closed (frees CPU and some memory); widgets stay awake for updates.
        if (!_noActivate && Core != null)
        {
            try { await Core.TrySuspendAsync(); } catch (Exception) { }
        }
    }

    public void Toggle() { if (IsShown) Hide(); else Show(); }

    public void BringToFront()
    {
        if (!IsShown) { Show(); return; }
        ShowWindow(Hwnd, 9 /* SW_RESTORE */);
        Native.SetForegroundWindow(Hwnd);
    }

    /// <summary>Moves/resizes in physical pixels.</summary>
    protected void SetBounds(int x, int y, int w, int h)
    {
        Native.SetWindowPos(Hwnd, 0, x, y, w, h, 0x0004 /* NOZORDER */ | Native.SWP_NOACTIVATE);
        ResizeBrowser();
    }

    /// <summary>Puts the window's bottom-right corner at (right, bottom); size in CSS px.</summary>
    protected void PlaceBottomRight(int right, int bottom, double cssWidth, double cssHeight)
    {
        var w = (int)Math.Round(cssWidth * Scale);
        var h = (int)Math.Round(cssHeight * Scale);
        SetBounds(right - w, bottom - h, w, h);
    }

    /// <summary>Centers the window on the monitor under the cursor; size in CSS px.</summary>
    protected void PlaceCentered(double cssWidth, double cssHeight)
    {
        Native.GetCursorPos(out var pt);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        Native.GetMonitorInfo(Native.MonitorFromPoint(pt, 2), ref info);
        var work = info.rcWork;
        // Step onto that monitor first so Scale is that monitor's scale.
        Native.SetWindowPos(Hwnd, 0, work.Left + 10, work.Top + 10, 10, 10, 0x0004 | Native.SWP_NOACTIVATE);
        var w = Math.Min((int)Math.Round(cssWidth * Scale), work.Width);
        var h = Math.Min((int)Math.Round(cssHeight * Scale), work.Height);
        SetBounds(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
    }

    void ResizeBrowser()
    {
        if (_cc == null) return;
        GetClientRect(Hwnd, out var rc);
        _cc.RasterizationScale = Scale;
        _cc.Bounds = new Rectangle(0, 0, rc.Width, rc.Height);
        Composition.Commit();
    }

    // ---------------------------------------------------------------- messages
    static nint StaticProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (Windows.TryGetValue(hwnd, out var surface))
        {
            try
            {
                if (surface.Proc(msg, wParam, lParam, out var result)) return result;
            }
            catch (Exception ex) { Log.Write($"window message {msg:X} failed: {ex}"); }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    bool Proc(uint msg, nint wParam, nint lParam, out nint result)
    {
        result = 0;
        switch (msg)
        {
            case 0x0005: // WM_SIZE
                ResizeBrowser();
                return false;
            case 0x0003: // WM_MOVE
                _cc?.NotifyParentWindowPositionChanged();
                return false;
            case 0x02E0: // WM_DPICHANGED
                ResizeBrowser();
                return false;
            case 0x0010: // WM_CLOSE
                OnCloseRequested();
                return true;
            case 0x0021: // WM_MOUSEACTIVATE
                if (_noActivate) { result = 3; /* MA_NOACTIVATE */ return true; }
                return false;
            case 0x0006: // WM_ACTIVATE
                if ((wParam & 0xFFFF) != 0) FocusPage();
                return false;
            case 0x0084: // WM_NCHITTEST
                result = HitTest(lParam);
                return true;
            case 0x00A3: // WM_NCLBUTTONDBLCLK: no maximize
                return true;
            case 0x00A4: // WM_NCRBUTTONDOWN: no system menu
                return true;
            case 0x00A5: // WM_NCRBUTTONUP on a grab area
                OnCaptionRightClick();
                return true;
            case 0x0232: // WM_EXITSIZEMOVE
                OnMoved();
                return false;
            case 0x0020: // WM_SETCURSOR
                if ((lParam & 0xFFFF) == 1 /* HTCLIENT */ && _cc != null) { SetCursor(_cc.Cursor); result = 1; return true; }
                return false;
            case 0x00A0: // WM_NCMOUSEMOVE: over a grab area the page still gets hover
                SendMouse(CoreWebView2MouseEventKind.Move, 0, 0, ScreenToClientPoint(lParam));
                TrackLeave(nonClient: true);
                return false;
            case 0x02A2: // WM_NCMOUSELEAVE
            case 0x02A3: // WM_MOUSELEAVE
                _tracking = false;
                if (!CursorInside()) SendMouse(CoreWebView2MouseEventKind.Leave, 0, 0, Point.Empty);
                return true;
        }

        if (msg is >= 0x0200 and <= 0x020E) // client mouse messages, forwarded to the page
        {
            var keys = (CoreWebView2MouseEventVirtualKeys)(wParam & 0xFFFF);
            uint data = 0;
            Point pt;
            if (msg is 0x020A or 0x020E) // wheels come in screen coordinates
            {
                data = unchecked((uint)(short)((wParam >> 16) & 0xFFFF));
                pt = ScreenToClientPoint(lParam);
            }
            else
            {
                if (msg is 0x020B or 0x020C or 0x020D) data = (uint)((wParam >> 16) & 0xFFFF); // X buttons
                pt = new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
            }
            if (msg is 0x0201 or 0x0204 or 0x0207 or 0x020B) SetCapture(Hwnd);
            if (msg is 0x0202 or 0x0205 or 0x0208 or 0x020C && (wParam & 0x73) == 0) ReleaseCapture();
            if (msg == 0x0200) TrackLeave(nonClient: false);
            SendMouse((CoreWebView2MouseEventKind)msg, keys, data, pt);
            return true;
        }
        return false;
    }

    /// <summary>Gives keyboard focus to the page. The engine can refuse while it is still starting; that's fine.</summary>
    void FocusPage()
    {
        try { _cc?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
        catch (Exception) { UiThread.After(TimeSpan.FromMilliseconds(300), () => { try { _cc?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch (Exception) { } }); }
    }

    void SendMouse(CoreWebView2MouseEventKind kind, CoreWebView2MouseEventVirtualKeys keys, uint data, Point pt)
    {
        try { _cc?.SendMouseInput(kind, keys, data, pt); }
        catch (Exception) { /* engine restarting */ }
    }

    void TrackLeave(bool nonClient)
    {
        if (_tracking) return;
        var t = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 0x2 | (nonClient ? 0x10u : 0), hwndTrack = Hwnd };
        _tracking = TrackMouseEvent(ref t);
    }

    bool CursorInside()
    {
        Native.GetCursorPos(out var p);
        Native.GetWindowRect(Hwnd, out var r);
        return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
    }

    Point ScreenToClientPoint(nint lParam)
    {
        var p = new Native.POINT { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
        ScreenToClient(Hwnd, ref p);
        return new Point(p.X, p.Y);
    }

    nint HitTest(nint lParam)
    {
        var p = ScreenToClientPoint(lParam);
        var css = new PointF((float)(p.X / Scale), (float)(p.Y / Scale));
        foreach (var r in _noDrag) if (r.Contains(css)) return 1; // HTCLIENT
        foreach (var r in _drag) if (r.Contains(css)) return 2;   // HTCAPTION: Windows moves the window
        return 1;
    }

    // ---------------------------------------------------------------- Win32
    delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    const uint WS_POPUP = 0x80000000, WS_MINIMIZEBOX = 0x00020000, WS_SYSMENU = 0x00080000;
    const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000, WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hWnd, out Native.RECT rect);
    [DllImport("user32.dll")] static extern bool ScreenToClient(nint hWnd, ref Native.POINT point);
    [DllImport("user32.dll")] static extern nint SetCapture(nint hWnd);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] static extern nint LoadCursor(nint inst, nint name);
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}
