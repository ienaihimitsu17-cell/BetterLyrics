using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flow.Services;
using Microsoft.Web.WebView2.Core;

namespace Flow.Surfaces;

/// <summary>How a screen's window behaves.</summary>
internal sealed record SurfaceOptions
{
    /// <summary>Stays above other windows.</summary>
    public bool Topmost { get; init; }
    /// <summary>For the taskbar and game overlays, which can lose their spot to another topmost window.</summary>
    public int TopmostCheckMs { get; init; }
    /// <summary>Has a taskbar button (main menu, settings).</summary>
    public bool AppWindow { get; init; }
    /// <summary>Clicking it never takes focus from the app you are using (widgets, strip, toast).</summary>
    public bool NoActivate { get; init; } = true;
    /// <summary>A menu-like popup: takes focus while open and hides itself when you click elsewhere.</summary>
    public bool Popup { get; init; }
    /// <summary>The window edges can be dragged to resize it.</summary>
    public bool Resizable { get; init; }
    /// <summary>Smallest size (CSS px) a resizable window can be dragged to.</summary>
    public int MinWidth { get; init; } = 320;
    public int MinHeight { get; init; } = 260;
}

/// <summary>
/// One Flow screen: a plain Win32 window with no frame; the page (an HTML file from ui\) is drawn into it through
/// DirectComposition with real transparency. Screens used all the time are created once and only shown/hidden;
/// occasional ones (settings, tour) are closed when you leave them.
///
/// The page tells the window which parts can be grabbed to move it ("drag" areas) and which can't (buttons).
/// Grab areas are reported to Windows as the title bar, so moving is Windows' own drag: instant, no waiting.
/// </summary>
internal abstract partial class WebSurface
{
    // ---------------------------------------------------------------- shared browser engine
    static Task<CoreWebView2Environment>? _environment;

    public static Task<CoreWebView2Environment> Environment => _environment ??= CoreWebView2Environment.CreateAsync(
        null, FlowPaths.WebData, new CoreWebView2EnvironmentOptions
        {
            // Lyrics are timed to the millisecond: the engine must never slow a window's timers down because it
            // thinks the window is in the background or covered (small, see-through or click-through windows
            // like the island, the widget and the taskbar lyrics look "covered" to it).
            AdditionalBrowserArguments = "--disable-features=msSmartScreenProtection,msWebOOUI,msPdfOOUI,CalculateNativeWinOcclusion,IntensiveWakeUpThrottling"
                + " --force-color-profile=srgb --disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows",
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
    readonly SurfaceOptions _opt;
    readonly TaskCompletionSource _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CoreWebView2CompositionController? _cc;
    Composition.IDCompositionTarget? _target;
    Composition.IDCompositionVisual? _visual;
    bool _tracking, _releasing;
    RectangleF[] _drag = [], _noDrag = [];
    int _visibilityVersion;
    bool _shownOnce;
    nint _parent;

    public nint Hwnd { get; }
    public bool IsShown { get; private set; }
    public bool IsClosed { get; private set; }
    public bool IsReady => _pageReady.Task.IsCompletedSuccessfully;
    public Task Ready => _pageReady.Task;
    public double Scale => Native.GetDpiForWindow(Hwnd) / 96.0;
    /// <summary>Extra zoom of the whole page (the widget can be resized freely, keeping its proportions).</summary>
    protected virtual double Zoom => 1;
    /// <summary>Physical pixels per CSS pixel of this page.</summary>
    public virtual double CssScale => Scale * Zoom;
    protected CoreWebView2? Core => _cc?.CoreWebView2;
    protected SurfaceOptions Options => _opt;

    protected WebSurface(string page, SurfaceOptions options)
    {
        _page = page;
        _opt = options;
        RegisterClass();

        uint ex = WS_EX_NOREDIRECTIONBITMAP
                  | (options.Topmost || options.Popup ? WS_EX_TOPMOST : 0)
                  | (options.AppWindow ? WS_EX_APPWINDOW : WS_EX_TOOLWINDOW)
                  | (options.NoActivate && !options.AppWindow && !options.Popup ? WS_EX_NOACTIVATE : 0);
        uint style = WS_POPUP | (options.AppWindow ? WS_MINIMIZEBOX | WS_SYSMENU : 0);
        Hwnd = CreateWindowEx(ex, ClassName, "Flow", style, 0, 0, 100, 100, 0, 0, GetModuleHandle(null), 0);
        if (Hwnd == 0) throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()})");
        Windows[Hwnd] = this;
    }

    bool NoActivate => _opt.NoActivate && !_opt.AppWindow && !_opt.Popup;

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
        core.NewWindowRequested += (_, e) => { e.Handled = true; Shell.Open(e.Uri); }; // links open in the browser
        core.WebMessageReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                switch (type)
                {
                    case "ready":
                        // A reloaded page starts hidden and the existing window won't get another Show.
                        if (!_pageReady.TrySetResult() && IsShown) Post(new { type = "visible", value = true });
                        break;
                    case "regions": ReadRegions(root); break;
                    case "openUrl": if (root.TryGetProperty("url", out var u) && u.GetString() is { } url && url.StartsWith("https://")) Shell.Open(url); break;
                    default: OnMessage(type, root); break;
                }
            }
            catch (Exception ex) { Log.Write($"{_page}: message failed {ex}"); }
        };
        core.ProcessFailed += (_, e) =>
        {
            Log.Write($"{_page}: web process failed ({e.ProcessFailedKind}), reloading");
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                core.Reload();
        };
        core.NavigationCompleted += (_, e) => { if (_pageReady.Task.IsCompleted && e.IsSuccess) UiThread.After(TimeSpan.FromMilliseconds(200), OnReloaded); };
        core.Navigate($"https://flow.ui/{_page}");
        await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
        OnPageReady();
        if (!IsShown) { SetMemoryLow(true); HiddenSince ??= DateTime.UtcNow; } // made ready ahead: counts as hidden from now
    }

    protected abstract void OnMessage(string type, JsonElement msg);
    protected virtual void OnPageReady() { }
    /// <summary>After a crash-reload the page starts empty; surfaces send their state again.</summary>
    protected virtual void OnReloaded() => OnPageReady();
    protected virtual void OnMoveStarted() { }
    // WM_LBUTTON* follows the logical primary button, including swapped mice. The browser
    // can post its drag start after we forwarded mouseup. Cancelling then can swallow a click.
    protected bool LeftReleased { get; private set; }
    protected bool LeftCaptureLost => !LeftReleased && GetCapture() != Hwnd;
    protected virtual void OnCaptureLost() { }
    protected virtual void OnMoved() { }
    /// <summary>The window moved or changed size (also while being dragged).</summary>
    protected virtual void OnBoundsChanged() { }
    /// <summary>The window went off screen (Hide or HideNow).</summary>
    protected virtual void OnHidden() { }
    protected virtual void OnCaptionRightClick() { }
    protected virtual void OnCloseRequested() => Hide();
    protected virtual void OnDeactivated() { if (_opt.Popup) Hide(); }

    public void Post(object message)
    {
        if (IsClosed) return;
        try { Core?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json)); }
        catch (InvalidOperationException) { Lost("its page was closed"); }
        catch (Exception ex) { Log.Write($"{_page}: post failed {ex.Message}"); }
    }

    void ReadRegions(JsonElement msg)
    {
        static RectangleF[] Read(JsonElement list) => list.EnumerateArray()
            .Where(r => r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 4)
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

    /// <summary>When it was hidden (null while on screen or never shown).</summary>
    public DateTime? HiddenSince { get; private set; }

    /// <summary>Raised when a hidden screen comes back, so it can be given what changed while it slept.</summary>
    public static event Action<WebSurface>? Reshown;

    async Task ShowCore(object? firstMessage)
    {
        if (IsClosed) return;
        var wasShown = IsShown;
        // Bringing a window forward must not cancel its pending first visible message.
        var version = wasShown ? _visibilityVersion : ++_visibilityVersion;
        IsShown = true;
        HiddenSince = null;
        if (Core is { IsSuspended: true } core) core.Resume();
        if (!wasShown && IsReady) Reshown?.Invoke(this);
        SetMemoryLow(false);
        SetVisible(true);
        Composition.Commit();
        ShowWindow(Hwnd, NoActivate ? Native.SW_SHOWNOACTIVATE : 5 /* SW_SHOW */);
        if (!NoActivate) { ForceForeground(); FocusPage(); }
        if (_opt.Popup) WatchOutsideClicks();
        if (wasShown) return; // already on screen: just brought forward

        if (_opt.TopmostCheckMs > 0 && IsShown)
            _keepOnTop ??= UiThread.Every(TimeSpan.FromMilliseconds(_opt.TopmostCheckMs), CheckTopmost);
        if (!_shownOnce)
        {
            _shownOnce = true;
            // Pages start "not visible" (their timers and animations wait), so the message must not be posted
            // before the page can hear it.
            if (!IsReady) { try { await Ready; } catch (Exception) { return; } }
            // Give the compositor a few frames to put the window on screen before any intro starts,
            // otherwise it would play while nothing is visible yet.
            await Task.Delay(140);
            if (version != _visibilityVersion || IsClosed) return;
            Post(new { type = "visible", value = true });
            if (firstMessage != null) Post(firstMessage);
        }
        else Post(new { type = "visible", value = true, animate = true });
    }

    IDisposable? _keepOnTop;

    void StopShowing()
    {
        IsShown = false;
        _keepOnTop?.Dispose();
        _keepOnTop = null;
    }

    // A shaped window can have a much larger transparent reserve than its visible surface.
    public virtual Native.RECT ContentRect() => WindowRect();

    void CheckTopmost()
    {
        if (!IsShown) return;
        var above = Hwnd;
        var own = ContentRect();
        // Bound the walk in case the z-order changes while reading it. Never fight our own popups.
        for (var i = 0; i < 64; i++)
        {
            above = GetWindow(above, 3 /* GW_HWNDPREV */);
            if (above == 0 || above == Hwnd) break;
            if (Windows.ContainsKey(above) || !Screens.IsWindowVisible(above) || IsIconic(above)) continue;
            if ((Native.GetWindowLongPtr(above, Native.GWL_EXSTYLE) & WS_EX_TOPMOST) == 0) continue;
            if (!Native.GetWindowRect(above, out var r) || r.Right <= own.Left || r.Left >= own.Right ||
                r.Bottom <= own.Top || r.Top >= own.Bottom) continue;
            if (DwmGetWindowAttribute(above, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0) continue;
            Native.SetWindowPos(Hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            break;
        }
    }

    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, uint size);

    IDisposable? _outsideWatch;

    /// <summary>Popups close on the next click outside them, even if Windows didn't let them take focus.</summary>
    void WatchOutsideClicks()
    {
        _outsideWatch?.Dispose();
        var armed = DateTime.UtcNow.AddMilliseconds(300);
        _outsideWatch = UiThread.Every(TimeSpan.FromMilliseconds(80), () =>
        {
            if (!IsShown || IsClosed) { _outsideWatch?.Dispose(); _outsideWatch = null; return; }
            if (DateTime.UtcNow < armed) return;
            var down = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (!down) return;
            Native.GetCursorPos(out var p);
            var wr = WindowRect();
            if (p.X < wr.Left || p.X >= wr.Right || p.Y < wr.Top || p.Y >= wr.Bottom) Hide();
        });
    }

    /// <summary>The page fades out first, then the window goes away.</summary>
    public async void Hide()
    {
        if (!IsShown || IsClosed) return;
        var version = ++_visibilityVersion;
        StopShowing();
        HiddenSince ??= DateTime.UtcNow;
        OnHidden();
        Post(new { type = "visible", value = false, animate = true });
        await Task.Delay(230);
        if (version != _visibilityVersion || IsClosed) return; // shown again meanwhile
        ShowWindow(Hwnd, Native.SW_HIDE);
        SetVisible(false); // the engine stops drawing while hidden
        SetMemoryLow(true);
        if (_opt.AppWindow && Core != null)
        {
            try { await Core.TrySuspendAsync(); } catch (Exception) { }
        }
    }

    /// <summary>Hides at once, without the fade (used when another screen replaces this one).</summary>
    public void HideNow()
    {
        if (IsClosed) return;
        ++_visibilityVersion;
        var was = IsShown;
        StopShowing();
        HiddenSince ??= DateTime.UtcNow;
        if (was) OnHidden();
        ShowWindow(Hwnd, Native.SW_HIDE);
        if (was) Post(new { type = "visible", value = false, animate = false }); // the page stops its timers too
        SetVisible(false);
        SetMemoryLow(true);
    }

    /// <summary>Hidden pages ask the browser engine to free what it can (caches, images); shown again, back to normal.</summary>
    void SetMemoryLow(bool low)
    {
        try { if (Core != null) Core.MemoryUsageTargetLevel = low ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal; }
        catch (Exception) { }
    }

    /// <summary>Resumes a hidden (suspended) page so messages sent before showing it are handled at once.</summary>
    public void Wake()
    {
        try { if (Core is { IsSuspended: true } core) core.Resume(); } catch (Exception) { }
    }

    public void Toggle() { if (IsShown) Hide(); else Show(); }

    public void BringToFront()
    {
        if (!IsShown) { Show(); return; }
        ShowWindow(Hwnd, 9 /* SW_RESTORE */);
        ForceForeground();
        FocusPage();
    }

    void SetVisible(bool on)
    {
        try { if (_cc != null) _cc.IsVisible = on; }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { Lost("the page was closed under it"); }
    }

    /// <summary>
    /// The window or its page went away without Flow closing it (the wallpaper's host window was rebuilt by
    /// Windows, the display driver reset…). It counts as closed, so Flow makes a fresh one the next time.
    /// </summary>
    void Lost(string why, bool destroying = false)
    {
        if (IsClosed) return;
        Log.Write($"{_page}: lost ({why}); a new one is made when needed");
        IsClosed = true;
        StopShowing();
        HiddenSince ??= DateTime.UtcNow;
        try { _cc?.Close(); } catch (Exception) { }
        _cc = null;
        ReleaseComposition();
        Windows.Remove(Hwnd);
        if (!destroying && IsWindow(Hwnd)) DestroyWindow(Hwnd);
        var self = this;
        UiThread.Run(() => LostSurface?.Invoke(self)); // after the current message, never inside it
    }

    /// <summary>Raised when a screen was lost (see <see cref="Lost"/>).</summary>
    public static event Action<WebSurface>? LostSurface;

    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);

    /// <summary>Lets go of the window's drawing surface right away (instead of whenever .NET gets to it).</summary>
    void ReleaseComposition()
    {
        try
        {
            if (_visual != null && Marshal.IsComObject(_visual)) Marshal.FinalReleaseComObject(_visual);
            if (_target != null && Marshal.IsComObject(_target)) Marshal.FinalReleaseComObject(_target);
        }
        catch (Exception) { }
        _visual = null;
        _target = null;
    }

    /// <summary>Destroys the window and its page (screens used now and then, to give the memory back).</summary>
    public void Close()
    {
        if (IsClosed) return;
        IsClosed = true;
        StopShowing();
        HiddenSince ??= DateTime.UtcNow;
        try { _cc?.Close(); } catch (Exception) { }
        _cc = null;
        ReleaseComposition();
        Windows.Remove(Hwnd);
        DestroyWindow(Hwnd);
    }

    /// <summary>Moves/resizes in physical pixels (screen coordinates, or the parent's when embedded).</summary>
    protected void SetBounds(int x, int y, int w, int h)
    {
        if (_parent != 0)
        {
            var (ox, oy) = Screens.VirtualOrigin();
            x -= ox; y -= oy;
        }
        Native.SetWindowPos(Hwnd, 0, x, y, w, h, 0x0004 /* NOZORDER */ | Native.SWP_NOACTIVATE);
        ResizeBrowser();
    }

    /// <summary>Puts the window's bottom-right corner at (right, bottom); size in CSS px at <paramref name="scale"/>.</summary>
    protected void PlaceBottomRight(int right, int bottom, double cssWidth, double cssHeight, double? scale = null)
    {
        var sc = scale ?? Scale;
        var w = (int)Math.Round(cssWidth * sc);
        var h = (int)Math.Round(cssHeight * sc);
        SetBounds(right - w, bottom - h, w, h);
    }

    /// <summary>Centers the window on <paramref name="screen"/> (or the monitor under the cursor); size in CSS px.</summary>
    protected void PlaceCentered(double cssWidth, double cssHeight, Screen? screen = null)
    {
        if (screen == null)
        {
            Native.GetCursorPos(out var pt);
            screen = Screens.At(pt.X, pt.Y);
        }
        var work = screen.Work;
        var sc = screen.Scale;
        var w = Math.Min((int)Math.Round(cssWidth * sc), work.Width);
        var h = Math.Min((int)Math.Round(cssHeight * sc), work.Height);
        SetBounds(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
    }

    /// <summary>Puts the window inside the wallpaper layer (behind the desktop icons), or back on top.</summary>
    protected bool EmbedInWallpaper(bool embed)
    {
        if (embed)
        {
            var host = Screens.WallpaperHost();
            if (host == 0) { Log.Write("wallpaper layer not found"); return false; }
            if (_parent == host) return true;
            var style = (uint)GetWindowLong(Hwnd, -16);
            SetWindowLong(Hwnd, -16, (int)((style & ~WS_POPUP) | WS_CHILD));
            SetParent(Hwnd, host);
            _parent = host;
            return true;
        }
        if (_parent == 0) return true;
        SetParent(Hwnd, 0);
        var s = (uint)GetWindowLong(Hwnd, -16);
        SetWindowLong(Hwnd, -16, (int)((s & ~WS_CHILD) | WS_POPUP));
        _parent = 0;
        return true;
    }

    /// <summary>
    /// Mouse clicks go through the window to whatever is under it (game subtitles). Same styles Electron uses for
    /// setIgnoreMouseEvents; the page still draws through DirectComposition.
    /// </summary>
    protected void SetClickThrough(bool on)
    {
        var ex = (uint)GetWindowLong(Hwnd, -20);
        ex = on ? ex | 0x20u /* WS_EX_TRANSPARENT */ | 0x80000u /* WS_EX_LAYERED */ : ex & ~(0x20u | 0x80000u);
        SetWindowLong(Hwnd, -20, (int)ex);
    }

    /// <summary>
    /// Limits the window to these rounded rectangles (CSS px): clicks outside them reach whatever is below
    /// (the transparent margin around a card). Null = the whole window.
    /// </summary>
    protected void SetShape(IReadOnlyList<(float X, float Y, float W, float H, float R)>? shapes)
    {
        if (shapes == null || shapes.Count == 0) { SetWindowRgn(Hwnd, 0, true); return; }
        var sc = CssScale;
        nint all = 0;
        foreach (var (x, y, w, h, r) in shapes)
        {
            var rgn = CreateRoundRectRgn((int)Math.Floor(x * sc), (int)Math.Floor(y * sc), (int)Math.Ceiling((x + w) * sc) + 1, (int)Math.Ceiling((y + h) * sc) + 1,
                (int)Math.Round(r * 2 * sc), (int)Math.Round(r * 2 * sc));
            if (all == 0) { all = rgn; continue; }
            CombineRgn(all, all, rgn, 2 /* RGN_OR */);
            DeleteObject(rgn);
        }
        if (SetWindowRgn(Hwnd, all, true) == 0) DeleteObject(all); // on success Windows owns the region
    }

    [DllImport("gdi32.dll")] static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
    [DllImport("gdi32.dll")] static extern int CombineRgn(nint dest, nint a, nint b, int mode);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] static extern int SetWindowRgn(nint hwnd, nint rgn, bool redraw);

    void ResizeBrowser()
    {
        if (_cc == null) return;
        GetClientRect(Hwnd, out var rc);
        _cc.RasterizationScale = CssScale;
        _cc.Bounds = new Rectangle(0, 0, rc.Width, rc.Height);
        Composition.Commit();
    }

    /// <summary>Screen rectangle of the window (physical px).</summary>
    public Native.RECT WindowRect() { Native.GetWindowRect(Hwnd, out var r); return r; }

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
            case 0x0002 when !IsClosed: // WM_DESTROY that Flow didn't ask for (e.g. the wallpaper host went away)
                Lost("its window was destroyed", destroying: true);
                return false;
            case 0x0005: // WM_SIZE
                ResizeBrowser();
                OnBoundsChanged();
                return false;
            case 0x0003: // WM_MOVE
                try { _cc?.NotifyParentWindowPositionChanged(); } catch (Exception) { }
                OnBoundsChanged();
                return false;
            case 0x02E0: // WM_DPICHANGED: we place our windows ourselves
                ResizeBrowser();
                OnDpiChanged();
                result = 0;
                return true;
            case 0x0010: // WM_CLOSE
                OnCloseRequested();
                return true;
            case 0x0021: // WM_MOUSEACTIVATE
                if (NoActivate) { result = 3; /* MA_NOACTIVATE */ return true; }
                return false;
            case 0x0006: // WM_ACTIVATE
                if ((wParam & 0xFFFF) != 0) FocusPage();
                else if (IsShown) UiThread.After(TimeSpan.FromMilliseconds(60), () => { if (IsShown && GetForegroundWindow() != Hwnd) OnDeactivated(); });
                return false;
            case 0x0084: // WM_NCHITTEST
                result = HitTest(lParam);
                return true;
            case 0x0024 when _opt.Resizable: // WM_GETMINMAXINFO: not smaller than the page can be
                Marshal.WriteInt32(lParam, 24, (int)Math.Round(_opt.MinWidth * Scale));
                Marshal.WriteInt32(lParam, 28, (int)Math.Round(_opt.MinHeight * Scale));
                return true;
            case 0x00A3: // WM_NCLBUTTONDBLCLK: no maximize
                return true;
            case 0x00A4: // WM_NCRBUTTONDOWN: no system menu
                return true;
            case 0x00A5: // WM_NCRBUTTONUP on a grab area
                OnCaptionRightClick();
                return true;
            case 0x0215: // WM_CAPTURECHANGED: a normal release is already forwarded as mouseup
                if (!_releasing) OnCaptureLost();
                return false;
            case 0x0231: // WM_ENTERSIZEMOVE
                OnMoveStarted();
                return false;
            case 0x0232: // WM_EXITSIZEMOVE
                OnMoved();
                return false;
            case 0x0216: // WM_MOVING: a surface may keep the window on a line (the taskbar strip)
                var rect = Marshal.PtrToStructure<Native.RECT>(lParam);
                if (OnMoving(ref rect)) { Marshal.StructureToPtr(rect, lParam, false); result = 1; return true; }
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
            if (msg is 0x0201 or 0x0202) LeftReleased = msg == 0x0202;
            if (msg is 0x0201 or 0x0204 or 0x0207 or 0x020B) SetCapture(Hwnd);
            if (msg == 0x0201 && NoActivate && TakesKeysOnClick && GetForegroundWindow() != Hwnd && Screens.FullscreenScreen() == null)
            {
                ForceForeground(); // clicked: the keys (Space, arrows, M…) now go to this screen; never over a game
                FocusPage();
            }
            if (msg is 0x0202 or 0x0205 or 0x0208 or 0x020C && (wParam & 0x73) == 0)
            {
                _releasing = true;
                try { ReleaseCapture(); }
                finally { _releasing = false; }
            }
            if (msg == 0x0200) TrackLeave(nonClient: false);
            SendMouse((CoreWebView2MouseEventKind)msg, keys, data, pt);
            return true;
        }
        return false;
    }

    protected virtual void OnDpiChanged() { }
    /// <summary>A screen that never takes focus by itself (the widget) may take the keyboard when clicked.</summary>
    protected virtual bool TakesKeysOnClick => false;
    /// <summary>Return true after changing <paramref name="rect"/> to constrain a drag.</summary>
    protected virtual bool OnMoving(ref Native.RECT rect) => false;

    /// <summary>Gives keyboard focus to the page. The engine can refuse while it is still starting; then it tries again.</summary>
    /// <summary>
    /// Takes the keyboard. Windows refuses SetForegroundWindow to an app that isn't in front (e.g. after a click
    /// on the widget, which never takes focus), so borrow the front app's input for a moment.
    /// </summary>
    void ForceForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == Hwnd) return;
        var me = GetCurrentThreadId();
        var other = fg != 0 ? GetWindowThreadProcessId(fg, 0) : 0;
        var attached = other != 0 && other != me && AttachThreadInput(me, other, true);
        try
        {
            BringWindowToTop(Hwnd);
            Native.SetForegroundWindow(Hwnd);
        }
        finally { if (attached) AttachThreadInput(me, other, false); }
    }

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

    protected virtual bool CursorInside()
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
        if (_opt.Resizable)
        {
            GetClientRect(Hwnd, out var rc);
            var edge = (int)Math.Round(6 * Scale);
            bool l = p.X < edge, r = p.X >= rc.Width - edge, t = p.Y < edge, b = p.Y >= rc.Height - edge;
            if (t && l) return 13; if (t && r) return 14; if (b && l) return 16; if (b && r) return 17;
            if (l) return 10; if (r) return 11; if (t) return 12; if (b) return 15;
        }
        var css = new PointF((float)(p.X / CssScale), (float)(p.Y / CssScale));
        foreach (var rr in _noDrag) if (rr.Contains(css)) return 1; // HTCLIENT
        foreach (var rr in _drag) if (rr.Contains(css)) return 2;   // HTCAPTION: Windows moves the window
        return 1;
    }

    // ---------------------------------------------------------------- Win32
    delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    const uint WS_POPUP = 0x80000000, WS_CHILD = 0x40000000, WS_MINIMIZEBOX = 0x00020000, WS_SYSMENU = 0x00080000;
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
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hWnd, out Native.RECT rect);
    [DllImport("user32.dll")] static extern bool ScreenToClient(nint hWnd, ref Native.POINT point);
    [DllImport("user32.dll")] static extern nint GetCapture();
    [DllImport("user32.dll")] static extern nint SetCapture(nint hWnd);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] static extern nint LoadCursor(nint inst, nint name);
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
    [DllImport("user32.dll")] static extern nint SetParent(nint child, nint parent);
    /// <summary>
    /// Makes this window belong to <paramref name="owner"/> (0 = to nobody): it then always stays just above it, like
    /// one window made of two parts.
    /// </summary>
    protected void SetOwner(nint owner) => SetWindowLongPtr(Hwnd, -8 /* GWLP_HWNDPARENT */, owner);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetWindowLongPtr(nint hWnd, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(nint hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(nint hWnd, int index, int value);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, nint pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}
