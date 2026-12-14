using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flow.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;

namespace Flow.Surfaces;

/// <summary>
/// A borderless, see-through window that shows one Flow screen (an HTML file from ui\).
/// Created once at startup and afterwards only shown or hidden, so switching is instant.
/// C# sends state as JSON messages; the page animates on its own and sends commands back.
/// </summary>
internal abstract partial class WebSurface : Window
{
    static Task<CoreWebView2Environment>? _environment;

    // Fully transparent page background (must be set before the first WebView2 starts).
    static WebSurface() => System.Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "00000000");

    /// <summary>One shared browser engine for every Flow screen (one set of helper processes).</summary>
    public static Task<CoreWebView2Environment> Environment => _environment ??= CoreWebView2Environment.CreateWithOptionsAsync(
        null, FlowPaths.WebData, new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = "--disable-features=msSmartScreenProtection,msWebOOUI,msPdfOOUI --force-color-profile=srgb",
        }).AsTask();

    protected static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    readonly string _page;
    readonly TaskCompletionSource _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool _activatedOnce;

    protected WebView2 View { get; }
    public nint Hwnd { get; }
    public bool IsShown { get; private set; }
    public double Scale => Native.GetDpiForWindow(Hwnd) / 96.0;

    protected WebSurface(string page, bool topmost)
    {
        _page = page;
        SystemBackdrop = new TransparentTintBackdrop();
        View = new WebView2();
        Content = new Grid { Children = { View } };
        Hwnd = WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = topmost;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false; // no taskbar button, not in Alt+Tab
        AppWindow.Title = "Flow";

        // Square corners and no system border: the page draws its own card, corners and shadow.
        var noRound = 1; // DWMWCP_DONOTROUND
        DwmSetWindowAttribute(Hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref noRound, sizeof(int));
        var noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(Hwnd, 34 /* DWMWA_BORDER_COLOR */, ref noBorder, sizeof(int));

        Closed += (_, e) => { e.Handled = true; Hide(); }; // Alt+F4 hides; only Flow's own exit closes
    }

    public async Task InitAsync()
    {
        await View.EnsureCoreWebView2Async(await Environment);
        var core = View.CoreWebView2;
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
                if (type == "ready") _pageReady.TrySetResult();
                else OnMessage(type, root);
            }
            catch (Exception ex) { Log.Write($"{_page}: bad message {ex.Message}"); }
        };
        core.ProcessFailed += (_, e) =>
        {
            Log.Write($"{_page}: web process failed ({e.ProcessFailedKind}), reloading");
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                core.Reload();
        };
        core.Navigate($"https://flow.ui/{_page}");
        await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
        OnPageReady();
    }

    protected abstract void OnMessage(string type, JsonElement msg);
    protected virtual void OnPageReady() { }

    public void Post(object message)
    {
        try { View.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json)); }
        catch (Exception ex) { Log.Write($"{_page}: post failed {ex.Message}"); }
    }

    int _visibilityVersion;

    /// <summary>First time: plays Flow's launch intro. Afterwards: a short rise-in.</summary>
    public void Show()
    {
        _visibilityVersion++;
        IsShown = true;
        if (!_activatedOnce)
        {
            _activatedOnce = true;
            Activate(); // first time: lets XAML start rendering
            Post(new { type = "visible", value = true });
            Post(new { type = "intro" });
        }
        else
        {
            AppWindow.Show(false);
            Post(new { type = "visible", value = true, animate = true });
        }
    }

    /// <summary>The page fades out first, then the window goes away.</summary>
    public async void Hide()
    {
        var version = ++_visibilityVersion;
        IsShown = false;
        Post(new { type = "visible", value = false, animate = true });
        await Task.Delay(230);
        if (version == _visibilityVersion) AppWindow.Hide(); // not shown again meanwhile
    }

    /// <summary>Moves the window so its bottom-right corner is at (right, bottom), size in CSS px.</summary>
    protected void PlaceBottomRight(int right, int bottom, double cssWidth, double cssHeight)
    {
        var w = (int)Math.Round(cssWidth * Scale);
        var h = (int)Math.Round(cssHeight * Scale);
        AppWindow.MoveAndResize(new RectInt32(right - w, bottom - h, w, h));
    }

    /// <summary>Lets the user drag the window by the page (sent on mouse down from the page).</summary>
    protected void BeginDrag()
    {
        Native.ReleaseCapture();
        Native.SendMessage(Hwnd, Native.WM_NCLBUTTONDOWN, Native.HTCAPTION, 0); // returns when the mouse is released
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
