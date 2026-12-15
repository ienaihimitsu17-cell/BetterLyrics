using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// First-run checks and the guided tour.
internal sealed partial class FlowApp
{
    async void OpenFirstRun()
    {
        if (await ReadyAsync(() => _firstRun = new FirstRunSurface(this)) is { } first)
            first.Show(new { type = "intro" });
        else OpenHome(true);
    }

    public void FirstRunEnded(bool tour)
    {
        Startup.Apply(S.StartWithWindows);
        Arrange();
        if (tour) UiThread.After(TimeSpan.FromMilliseconds(500), StartTour);
        else OpenHome(true);
    }

    /// <summary>First run, step 1: is Pear there, signed in, and lyrics ready?</summary>
    public async Task CheckSetupAsync(FirstRunSurface to)
    {
        to.Post(new { type = "checks", pear = (bool?)null, signedIn = (bool?)null, lyrics = (bool?)null });
        if (S.PearWithFlow) EnsurePear();
        bool? pear = null;
        for (var i = 0; i < 6 && pear != true; i++)
        {
            pear = await Pear.PingAsync() != null;
            if (pear != true) await Task.Delay(1500);
        }
        bool? signedIn = pear == true ? await Pear.SignedInAsync() : false;
        to.Post(new { type = "checks", pear, signedIn, lyrics = true, installed = PearProcess.Installed });
    }

    (string Mode, bool Auto)? _beforeTour;

    public async void StartTour()
    {
        var generation = Screens.Generation;
        try
        {
            if (_quitting) return;
            if (_touring)
            {
                if (_tour is { IsShown: true } running) running.BringToFront();
                return; // a second click can also arrive while waiting for the widget
            }
            _tour?.Close();
            _tour = null;
            Log.Write("tour: starting");
            // The tour points at the real widget and taskbar lyrics, so show B first (put back afterwards).
            _touring = true;
            _beforeTour = (_applied, S.AutoMode);
            if (_applied != "B" || S.HiddenAll || S.WidgetClosed) ApplyMode("B", auto: false);
            else Arrange();
            if (_widget is { IsShown: true } widget) await widget.InitAsync();
            await Task.Delay(700);
            if (!_touring || generation != Screens.Generation) return;
            _widget?.Post(new { type = "reportRects" });
            await Task.Delay(250);
            if (_quitting || !_touring || generation != Screens.Generation) return;
            if (_widget is not { IsShown: true }) { Log.Write("tour: the widget is not on screen"); TourEnded(); return; }
            var screen = _widget.AnchorScreen;
            var win = _widget.WindowRect(); // origin only: reportRects is relative to the reserve
            var strip = _strip is { IsShown: true } ? _strip.ContentRect() : (Native.RECT?)null;
            object Rel(Native.RECT r) => new[] { r.Left - screen.Bounds.Left, r.Top - screen.Bounds.Top, r.Width, r.Height };
            var targets = new
            {
                widgetWindow = Rel(win),
                widget = _widget.TourRects,
                widgetZoom = _widget.CssScale / screen.Scale,
                strip = strip is { } sr && Screens.At(sr.Left, sr.Top).Device == screen.Device ? Rel(sr) : null,
            };
            var tour = _tour = new TourSurface(this);
            await tour.InitAsync();
            if (_quitting || tour != _tour || !tour.IsReady) return;
            tour.Start(screen, targets);
            Log.Write($"tour: shown on {screen.Name}");
            // only now that the tour is really up: the windows it would cover step aside
            if (_home is { IsShown: true } h && Screens.Of(h.Hwnd).Device == screen.Device) h.Hide();
            _settings?.Hide();
        }
        catch (Exception ex)
        {
            if (generation != Screens.Generation) return;
            Log.Write($"tour failed: {ex}");
            try { _tour?.Close(); } catch (Exception) { }
            _tour = null;
            TourEnded();
        }
    }

    /// <summary>Tour over: the mode and auto switching go back to what they were.</summary>
    public void TourEnded()
    {
        if (!_touring) return;
        _touring = false;
        if (_beforeTour is { } before)
        {
            _beforeTour = null;
            if (before.Auto) { SetAuto(true); Arrange(); return; }
            if (before.Mode != _applied) { ApplyMode(before.Mode, auto: false); return; }
        }
        Arrange();
    }
}
