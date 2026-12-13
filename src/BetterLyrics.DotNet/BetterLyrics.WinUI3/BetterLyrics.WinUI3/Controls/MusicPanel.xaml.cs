using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Music;
using BetterLyrics.WinUI3.Controls.Flow;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Extensions.Logging;
using System.Numerics;
using Vanara.PInvoke;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Controls;

/// <summary>
/// In-app YouTube Music, laid out exactly like the approved "흐름 v2" mockup:
/// 지금 (+ 다음 곡 전체) · 둘러보기 (+ 기분) · 내 음악 (+ 재생목록 상세), and a search palette (Ctrl K).
/// Everything plays in Pear (hidden) through its API server.
/// </summary>
public sealed partial class MusicPanel : UserControl
{
    private enum Screen { Now, Queue, Browse, Mood, Library, Detail, More }
    private enum Tab { Now, Browse, Library }

    private sealed record Nav(Screen Screen, string BackLabel, string? BrowseId = null, string? Params = null, string? Title = null, int Index = 0);

    private const string ShuffleParams = "wAEB8gECKAE%3D";
    private static readonly HttpClient Http = new();
    private static readonly (string Label, string BrowseId)[] LibraryChips =
    [
        ("재생목록", "FEmusic_liked_playlists"), ("앨범", "FEmusic_liked_albums"),
        ("아티스트", "FEmusic_library_corpus_track_artists"), ("최근", "FEmusic_history"),
    ];

    private readonly IPearApiService _pear = Ioc.Default.GetRequiredService<IPearApiService>();
    private readonly IGsmtcService _gsmtc = Ioc.Default.GetRequiredService<IGsmtcService>();
    private readonly ISettingsService _settings = Ioc.Default.GetRequiredService<ISettingsService>();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly List<Nav> _stack = [];
    private Tab _tab = Tab.Now;
    private int _generation;

    // Data
    private MusicPage? _home;
    private List<MusicItem>? _queue;
    private bool? _autoPlaying;
    private List<QueueChip>? _queueChips;
    private MusicPage? _liked;
    private readonly Dictionary<int, MusicPage?> _library = [];
    private int _libraryChip;
    private List<RelatedPill>? _pills;
    private string? _pillsFor;
    private string? _likeState;

    // Now playing
    private string? _songKey;
    private byte[]? _artBytes;
    private ImageSource? _art;
    private bool _lastPlaying;

    // Live parts of the 지금 screen and the mini player
    private Border? _progressFill;
    private Grid? _progressTrack;
    private TextBlock? _elapsed, _total;
    private Run? _sung, _rest;
    private Grid? _nowPlayIcon, _miniPlayIcon;

    private sealed record RelatedPill(string Label, string? Thumb, bool UseArt, Func<Task> Run);

    // Persistent bottom area: mini player + menu with a sliding selection
    private Border? _mini, _navPill, _navIndicator;
    private Grid? _navGrid, _miniCover;
    private TextBlock? _miniTitle, _miniArtist;
    private readonly SolidColorBrush[] _navBrushes = new SolidColorBrush[3];
    private readonly List<(Grid Host, double Radius)> _artHosts = [];
    private bool _rendering;
    private static bool _fontsLogged;

    // Dragging by the top (the host window moves; the panel itself never jumps between windows)
    private bool _dragPressed, _dragActive;
    private POINT _dragStart;
    private uint _dragPointer;

    public event EventHandler? CloseRequested;

    /// <summary>The top was grabbed and moved past the drag threshold.</summary>
    public event EventHandler? DragStarted;

    /// <summary>Cursor movement since the drag started, in physical screen pixels.</summary>
    public event EventHandler<Windows.Graphics.PointInt32>? Dragged;

    /// <summary>The drag ended (released or capture lost).</summary>
    public event EventHandler? DragEnded;

    /// <summary>The draggable top area or the buttons in it moved (re-read <see cref="GetDragRegions"/>).</summary>
    public event EventHandler? DragRegionsChanged;

    private void NotifyDragRegionsLater(int ms)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(ms);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => NotifyDragRegions();
        timer.Start();
    }

    private void NotifyDragRegions() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
        () => DragRegionsChanged?.Invoke(this, EventArgs.Empty));

    /// <summary>
    /// The top of the panel (64px, shrinking as the page scrolls) is where the window can be grabbed,
    /// except for the buttons on it. Rects are in DIPs relative to <paramref name="root"/>.
    /// </summary>
    public (List<Rect> Caption, List<Rect> Passthrough) GetDragRegions(UIElement root)
    {
        var caption = new List<Rect>();
        var passthrough = new List<Rect>();
        if (Overlay.Visibility == Visibility.Visible || Frame.ActualWidth <= 0) return (caption, passthrough);
        var height = GrabHeight - Scroller.VerticalOffset;
        if (height <= 4) return (caption, passthrough);

        var origin = Frame.TransformToVisual(root).TransformPoint(new Point(0, 0));
        caption.Add(new Rect(origin.X, origin.Y, Frame.ActualWidth, height));
        if (Body.Children.Count > 0) CollectClickables(Body.Children[0], root, passthrough);
        return (caption, passthrough);
    }

    private static void CollectClickables(DependencyObject element, UIElement root, List<Rect> into)
    {
        if (element is FrameworkElement fe && IsClickable(fe) && fe.ActualWidth > 0)
        {
            into.Add(fe.TransformToVisual(root).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight)));
            return;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            CollectClickables(VisualTreeHelper.GetChild(element, i), root, into);
    }

    public MusicPanel()
    {
        InitializeComponent();
        PanelBackground(Layers);
        BottomFade.Background = Flow.Flow.BottomFade();
        DropShadow(Frame, 30, 60, 0x8C000000, 30);
        _timer.Tick += (_, _) => Tick();
        Unloaded += (_, _) => { _timer.Stop(); StopFrames(); };
        Frame.AddHandler(PointerPressedEvent, new PointerEventHandler(Frame_PointerPressed), true);
        Frame.PointerMoved += Frame_PointerMoved;
        Frame.PointerReleased += Frame_PointerReleased;
        Frame.PointerCaptureLost += (_, _) => EndDrag();
        Scroller.ViewChanged += (_, _) => NotifyDragRegions();
        Frame.SizeChanged += (_, _) => NotifyDragRegions();
        Body.LayoutUpdated += (_, _) => { if (_regionsDirty) { _regionsDirty = false; NotifyDragRegions(); } };

        // Ctrl K inside the panel window too.
        var search = new KeyboardAccelerator { Key = Windows.System.VirtualKey.K, Modifiers = Windows.System.VirtualKeyModifiers.Control };
        search.Invoked += (_, e) => { e.Handled = true; ShowSearch(); };
        KeyboardAccelerators.Add(search);
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    /// <summary>Closes with the exit animation, then raises <see cref="CloseRequested"/>.</summary>
    public void RequestClose() => Close();

    /// <summary>Carries screens, caches and the current page over from another panel (tear-off / dock back).</summary>
    public void CopyStateFrom(MusicPanel other)
    {
        _stack.Clear();
        _stack.AddRange(other._stack);
        _tab = other._tab;
        _home = other._home;
        _queue = other._queue;
        _liked = other._liked;
        foreach (var (k, v) in other._library) _library[k] = v;
        _libraryChip = other._libraryChip;
        _pills = other._pills;
        _pillsFor = other._pillsFor;
        _art = other._art;
        _artBytes = other._artBytes;
    }

    /// <summary>Called when the panel is shown.</summary>
    public void Open()
    {
        if (_stack.Count == 0) _stack.Add(new Nav(Screen.Now, string.Empty));
        _timer.Start();
        StartFrames();
        _songKey = SongKey();
        _ = RefreshArtAsync();
        Render(0, animate: false);
        Enter(Frame, 0, 14, 0.98, 360);
        LogFonts();
        // After the opening motion settles, the top bar is where it will stay.
        var settle = DispatcherQueue.CreateTimer();
        settle.Interval = TimeSpan.FromMilliseconds(420);
        settle.IsRepeating = false;
        settle.Tick += (_, _) => NotifyDragRegions();
        settle.Start();
    }

    private static void LogFonts()
    {
        if (_fontsLogged) return;
        _fontsLogged = true;
        _ = Font(400); _ = Font(500); _ = Font(600); _ = Font(700); _ = Font(800); _ = Font(900);
        Ioc.Default.GetService<ILogger<MusicPanel>>()?.LogInformation("Music panel fonts: {Fonts}", string.Join(" | ", FontStatus.Values));
    }

    private void StartFrames()
    {
        if (_rendering) return;
        _rendering = true;
        CompositionTarget.Rendering += OnFrame;
    }

    private void StopFrames()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    /// <summary>Every display frame: progress bar and karaoke line stay smooth (60 fps+).</summary>
    private void OnFrame(object? sender, object e)
    {
        if (Visibility != Visibility.Visible) { StopFrames(); _timer.Stop(); return; }
        UpdateProgress();
    }

    /// <summary>Ctrl K: opens the search palette over the current screen.</summary>
    public void OpenSearch()
    {
        if (_stack.Count == 0) Open();
        ShowSearch();
    }

    private void Close()
    {
        CloseSearch(animate: false);
        _timer.Stop();
        StopFrames();
        Exit(Frame, 0, 10, 0.98, 170, () => CloseRequested?.Invoke(this, EventArgs.Empty));
    }

    // ---- Navigation ----------------------------------------------------------------------------

    private Nav Current => _stack[^1];

    private void Go(Nav nav)
    {
        _stack.Add(nav);
        Render(1);
    }

    private void GoBack()
    {
        if (_stack.Count > 1) _stack.RemoveAt(_stack.Count - 1);
        Render(-1);
    }

    private void SwitchTab(Tab tab)
    {
        var from = (int)_tab;
        _tab = tab;
        _stack.Clear();
        _stack.Add(new Nav(tab switch { Tab.Browse => Screen.Browse, Tab.Library => Screen.Library, _ => Screen.Now }, string.Empty));
        Render((int)tab > from ? 2 : (int)tab < from ? -2 : 0);
    }

    private string TabName => _tab switch { Tab.Browse => "둘러보기", Tab.Library => "내 음악", _ => "지금" };

    /// <summary>
    /// Rebuilds the current screen. direction: 1 = deeper (slides in from the right), -1 = back,
    /// ±2 = another tab (short slide that way), 0 = refresh (soft fade).
    /// </summary>
    private bool _regionsDirty;

    private void Render(int direction = 0, bool animate = true)
    {
        var generation = ++_generation;
        _regionsDirty = true;
        Body.Children.Clear();
        Backdrop.Children.Clear();
        _artHosts.Clear();
        _progressFill = null; _progressTrack = null; _elapsed = null; _total = null; _sung = null; _rest = null;
        _nowPlayIcon = null;
        Scroller.ChangeView(null, 0, null, true);

        var nav = Current;
        var showMini = nav.Screen != Screen.Now;
        var showMenu = nav.Screen != Screen.Queue;
        EnsureBottomArea();
        _mini!.Visibility = showMini ? Visibility.Visible : Visibility.Collapsed;
        _navPill!.Visibility = showMenu ? Visibility.Visible : Visibility.Collapsed;
        UpdateMini();
        MoveIndicator(animate: true);
        Body.Padding = new Thickness(20, 20, 20, (showMini ? 62 : 0) + (showMenu ? 44 : 0) + 40);

        if (animate)
        {
            var (dx, dy, ms) = direction switch
            {
                1 => (28.0, 0.0, 380),
                -1 => (-28.0, 0.0, 380),
                2 => (16.0, 0.0, 320),
                -2 => (-16.0, 0.0, 320),
                _ => (0.0, 8.0, 260),
            };
            Enter(Body, dx, dy, 1, ms);
            NotifyDragRegionsLater(ms + 40);
        }

        switch (nav.Screen)
        {
            case Screen.Now: _ = BuildNowAsync(generation); break;
            case Screen.Queue: _ = BuildQueueAsync(generation); break;
            case Screen.Browse: _ = BuildBrowseAsync(generation); break;
            case Screen.Mood: _ = BuildMoodAsync(generation, nav); break;
            case Screen.Library: _ = BuildLibraryAsync(generation); break;
            case Screen.Detail: _ = BuildDetailAsync(generation, nav); break;
            case Screen.More: _ = BuildMoreAsync(generation, nav); break;
        }
    }

    private bool Stale(int generation) => generation != _generation;

    private void Loading(string text = "불러오는 중…") => Body.Children.Add(Muted(text));

    private void Unreachable() => Body.Children.Add(Muted("Pear에 연결할 수 없어요. Pear가 켜져 있고 API 서버가 켜졌는지 확인하세요."));

    // ---- Shared bars ---------------------------------------------------------------------------

    /// <summary>Title on the left, search + close on the right.</summary>
    private Grid TopBar(UIElement title)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ((FrameworkElement)title).VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(title);
        var right = Row(8, SearchTrigger(ShowSearch), CloseButton(Close));
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    /// <summary>"‹ back" on the left, close on the right.</summary>
    private Grid BackBar(string label, uint color = T2)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var back = Back(label, color, GoBack);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(back);
        var close = CloseButton(Close);
        Grid.SetColumn(close, 1);
        grid.Children.Add(close);
        return grid;
    }

    private void EnsureBottomArea()
    {
        if (_mini != null) return;
        _mini = BuildMini();
        _navPill = BuildNavPill();
        BottomArea.Children.Add(_mini);
        BottomArea.Children.Add(_navPill);
    }

    private Border BuildNavPill()
    {
        _navGrid = new Grid { ColumnSpacing = 4 };
        _navIndicator = new Border
        {
            Height = 36,
            CornerRadius = new CornerRadius(18),
            Background = B(0xFFFFFFFF),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _navGrid.Children.Add(_navIndicator);
        (string Label, string Icon, Tab Tab)[] items = [("지금", "music", Tab.Now), ("둘러보기", "home", Tab.Browse), ("내 음악", "lib", Tab.Library)];
        for (var i = 0; i < items.Length; i++)
        {
            _navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (label, icon, tab) = items[i];
            var brush = B(tab == _tab ? Dark : T2);
            _navBrushes[i] = brush;
            var text = Text(label, 12, 800, T2);
            text.Foreground = brush;
            var cell = new Border { Height = 36, Child = Centered(Row(6, Icon(icon, brush, 14), text)) };
            Grid.SetColumn(cell, i);
            _navGrid.Children.Add(Click(cell, () => { if (_tab != tab || _stack.Count > 1) SwitchTab(tab); }));
        }
        _navGrid.SizeChanged += (_, _) => MoveIndicator(animate: false);
        var pill = new Border
        {
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(22),
            Background = B(0xC70C0710),
            BorderBrush = B(Line12),
            BorderThickness = new Thickness(1),
            Child = _navGrid,
        };
        Pill(pill);
        DropShadow(pill, 10, 30, 0x73000000, 22);
        return pill;
    }

    /// <summary>Slides the white selection under the current tab and eases the label colours.</summary>
    private void MoveIndicator(bool animate)
    {
        if (_navIndicator == null || _navGrid == null || _navGrid.ActualWidth <= 0) return;
        var index = (int)_tab;
        var cell = (_navGrid.ActualWidth - 8) / 3;
        _navIndicator.Width = cell;
        _navIndicator.HorizontalAlignment = HorizontalAlignment.Left;
        var x = (cell + 4) * index;
        if (animate) MoveTo(_navIndicator, x, 0, 420);
        else Transform(_navIndicator).TranslateX = x;
        for (var i = 0; i < _navBrushes.Length; i++)
        {
            var to = i == index ? Dark : T2;
            if (_navBrushes[i] is { } brush && brush.Color != C(to))
            {
                if (animate) AnimateColor(brush, to, 320);
                else brush.Color = C(to);
            }
        }
    }

    private Border BuildMini()
    {
        _miniPlayIcon = new Grid { Children = { Icon(_gsmtc.CurrentIsPlaying ? "pause" : "play", W, 15, 2.4) } };
        var controls = Row(14,
            Click(new Grid { Children = { Icon("prev", W, 14) } }, () => _ = _gsmtc.PreviousAsync(), "이전 곡"),
            Click(_miniPlayIcon, TogglePlay, "재생/일시정지"),
            Click(new Grid { Children = { Icon("next", W, 14) } }, () => _ = _gsmtc.NextAsync(), "다음 곡"));
        _miniTitle = Text(string.Empty, 12, 800);
        _miniArtist = Text(string.Empty, 11, 500, T2);
        var texts = Click(Column(2, _miniTitle, _miniArtist), () => SwitchTab(Tab.Now));
        texts.VerticalAlignment = VerticalAlignment.Center;
        _miniCover = Cover(null, 36, 8, 0, _art);
        var glass = Glass(16);
        glass.Height = 52;
        glass.Padding = new Thickness(10, 0, 10, 0);
        glass.Child = Bar(12, _miniCover, texts, controls);
        _lastPlaying = _gsmtc.CurrentIsPlaying;
        return glass;
    }

    private void UpdateMini()
    {
        if (_miniTitle == null || _miniArtist == null || _miniCover == null) return;
        var song = _gsmtc.CurrentSongInfo;
        _miniTitle.Text = song?.Title ?? string.Empty;
        _miniArtist.Text = song?.Artist ?? string.Empty;
        SetCover(_miniCover, _art, 8);
    }

    /// <summary>A cover that shows the playing song's art, kept up to date when the art arrives.</summary>
    private Grid ArtCover(double size, double radius)
    {
        var cover = Cover(null, size, radius, 0, _art);
        _artHosts.Add((cover, radius));
        return cover;
    }

    // ---- 지금 ------------------------------------------------------------------------------------

    private async Task BuildNowAsync(int generation)
    {
        var song = _gsmtc.CurrentSongInfo;

        Body.Children.Add(TopBar(Text("지금 재생 중", 11, 800, T2, 0.1)));

        // Cover + title + lyric line
        var coverWrap = new Grid { Width = 148, Height = 148, VerticalAlignment = VerticalAlignment.Bottom };
        var cover = ArtCover(148, 20);
        if (_art == null) ((Border)cover.Children[0]).Background = Linear(180, 148, 148, (0xFFFF7A59, 0), (0xFFC23B6F, 0.55), (0xFF3B1E6E, 1));
        coverWrap.Children.Add(cover);
        DropShadow(coverWrap, 0, 60, 0x40FF8C5A, 20);
        DropShadow(cover, 20, 40, 0x80000000, 20);

        var lyric = new TextBlock
        {
            FontSize = 12,
            FontFamily = Font(700),
            FontWeight = Weight(700),
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _sung = new Run { Foreground = B(W) };
        _rest = new Run { Foreground = B(T3) };
        lyric.Inlines.Add(_sung);
        lyric.Inlines.Add(_rest);

        var info = Column(6, Text(song?.Title ?? "재생 중인 곡 없음", 22, 900), Text(song?.Artist ?? string.Empty, 13, 600, T2), lyric);
        info.VerticalAlignment = VerticalAlignment.Bottom;
        info.Padding = new Thickness(0, 0, 0, 4);
        Body.Children.Add(Bar(16, coverWrap, info, null));

        // Progress
        _progressTrack = new Grid { Height = 4, CornerRadius = new CornerRadius(2), Background = B(0x2EFFFFFF) };
        _progressFill = new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = B(W),
            RenderTransform = new ScaleTransform { ScaleX = 0 },
            RenderTransformOrigin = new Point(0, 0.5),
        };
        _progressTrack.Children.Add(_progressFill);
        var seekArea = new Grid { Padding = new Thickness(0, 6, 0, 6), Margin = new Thickness(0, -6, 0, -6), Background = B(0x00000000) };
        seekArea.Children.Add(_progressTrack);
        seekArea.Tapped += (_, e) =>
        {
            var duration = _gsmtc.CurrentSongInfo?.Duration ?? 0;
            if (duration <= 0 || _progressTrack.ActualWidth <= 0) return;
            var x = e.GetPosition(_progressTrack).X;
            _ = _gsmtc.ChangePositionAsync(Math.Clamp(x / _progressTrack.ActualWidth, 0, 1) * duration);
        };
        _elapsed = Text("0:00", 10, 400, T3);
        _total = Text("0:00", 10, 400, T3);
        _total.HorizontalAlignment = HorizontalAlignment.Right;
        var times = new Grid { Children = { _elapsed, _total } };
        Body.Children.Add(Column(6, seekArea, times));

        // Controls
        _nowPlayIcon = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _nowPlayIcon.Children.Add(Icon(_gsmtc.CurrentIsPlaying ? "pause" : "play", Dark, 20, 2.4));
        var playButton = Click(new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(26), Background = B(0xFFFFFFFF), Child = _nowPlayIcon }, TogglePlay, "재생/일시정지");
        var heartHost = new Grid();
        heartHost.Children.Add(Icon("heart", _likeState == "LIKE" ? Heart : T2, 19));
        var controls = new Grid { Padding = new Thickness(12, 0, 12, 0) };
        UIElement[] buttons =
        [
            Click(new Grid { Children = { Icon("shuffle", T2, 17) } }, () => _ = ShuffleAsync(), "셔플"),
            Click(new Grid { Children = { Icon("prev", W, 22) } }, () => _ = _gsmtc.PreviousAsync(), "이전 곡"),
            playButton,
            Click(new Grid { Children = { Icon("next", W, 22) } }, () => _ = _gsmtc.NextAsync(), "다음 곡"),
            Click(heartHost, () => _ = ToggleLikeAsync(heartHost), "좋아요"),
        ];
        for (var i = 0; i < buttons.Length; i++)
        {
            if (i > 0) controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)buttons[i], i * 2);
            ((FrameworkElement)buttons[i]).VerticalAlignment = VerticalAlignment.Center;
            controls.Children.Add(buttons[i]);
        }
        Body.Children.Add(controls);
        UpdateLive();

        // 이어서 재생
        var upNext = Column(8, Head("이어서 재생", "전체 보기", () => Go(new Nav(Screen.Queue, "지금"))));
        Body.Children.Add(upNext);
        // 이 곡에서 이어지는
        var pillsRow = Row(8);
        Body.Children.Add(Column(12, Head("이 곡에서 이어지는"), HorizontalScroll(pillsRow)));

        _ = RefreshLikeAsync(heartHost, generation);

        _queue = await _pear.GetQueueAsync();
        if (Stale(generation)) return;
        if (_queue == null) upNext.Children.Add(Muted("Pear에 연결할 수 없어요."));
        else
        {
            var next = Upcoming().Take(2).ToList();
            if (next.Count == 0) upNext.Children.Add(Muted("다음 곡이 없어요. 검색하거나 둘러보기에서 곡을 틀어 보세요."));
            for (var i = 0; i < next.Count; i++) upNext.Children.Add(SongRow(next[i], RowRight.Time, i, cover: 40, onTap: JumpTo(next[i])));
        }

        await LoadPillsAsync();
        if (Stale(generation) || _pills == null) return;
        foreach (var pill in _pills)
        {
            var glass = Glass(20);
            glass.Height = 40;
            glass.Padding = new Thickness(6, 0, 14, 0);
            glass.Child = Row(8, Cover(pill.Thumb, 28, 999, pillsRow.Children.Count + 2, pill.UseArt ? _art : null), Text(pill.Label, 12, 700));
            pillsRow.Children.Add(Click(glass, () => _ = pill.Run()));
        }
    }

    private IEnumerable<MusicItem> Upcoming()
    {
        if (_queue == null) return [];
        var current = _queue.FindIndex(q => q.IsCurrent);
        return _queue.Skip(current + 1);
    }

    private MusicItem? CurrentQueueItem => _queue?.FirstOrDefault(q => q.IsCurrent);

    private Action JumpTo(MusicItem item) => () => _ = JumpToAsync(item);

    private async Task JumpToAsync(MusicItem item)
    {
        if (item.QueueIndex < 0) return;
        await _pear.PlayQueueIndexAsync(item.QueueIndex);
    }

    private async Task LoadPillsAsync()
    {
        var current = CurrentQueueItem;
        var videoId = current?.VideoId ?? await _pear.GetCurrentVideoIdAsync();
        if (videoId == null) { _pills = []; return; }
        if (_pillsFor == videoId && _pills != null) return;

        var pills = new List<RelatedPill>
        {
            new("비슷한 곡 라디오", null, true, () => _pear.RunAsync(new MusicAction("라디오", videoId, "RDAMVM" + videoId, null))),
        };

        var watch = await _pear.WatchNextAsync(videoId);
        var artistId = watch?.ArtistBrowseId ?? current?.ArtistBrowseId;
        if (artistId != null && await _pear.BrowsePageAsync(artistId) is { Header: { } artist } && artist.Radio != null)
        {
            var radio = artist.Radio;
            pills.Add(new RelatedPill($"{artist.Title} 믹스", artist.ThumbnailUrl, false, () => _pear.RunAsync(radio)));
        }
        if (watch?.RelatedBrowseId is { } relatedId && await _pear.BrowsePageAsync(relatedId) is { } related)
        {
            foreach (var item in related.Shelves.Where(s => s.Layout == MusicShelfLayout.Cards)
                         .SelectMany(s => s.Items).Where(i => i.Kind is MusicItemKind.Playlist or MusicItemKind.Album && i.CanPlay).Take(2))
            {
                pills.Add(new RelatedPill(item.Title, item.ThumbnailUrl, false, () => _pear.PlayItemAsync(item)));
            }
        }
        _pills = pills;
        _pillsFor = videoId;
    }

    private async Task RefreshLikeAsync(Grid heartHost, int generation)
    {
        _likeState = await _pear.GetLikeStateAsync();
        if (Stale(generation)) return;
        heartHost.Children.Clear();
        heartHost.Children.Add(Icon("heart", _likeState == "LIKE" ? Heart : T2, 19));
    }

    private async Task ToggleLikeAsync(Grid heartHost)
    {
        if (!await _pear.LikeAsync()) return;
        await Task.Delay(400);
        await RefreshLikeAsync(heartHost, _generation);
    }

    private async Task ShuffleAsync()
    {
        if (!await _pear.ShuffleAsync()) return;
        await Task.Delay(500);
        _queue = null;
        if (Current.Screen is Screen.Now or Screen.Queue) Render();
    }

    private void TogglePlay()
    {
        if (_gsmtc.CurrentIsPlaying) _ = _gsmtc.PauseAsync();
        else _ = _gsmtc.PlayAsync();
    }

    // ---- 다음 곡 전체 -----------------------------------------------------------------------------

    private async Task BuildQueueAsync(int generation)
    {
        var song = _gsmtc.CurrentSongInfo;
        Body.Children.Add(BackBar("지금"));

        var card = Glass(18);
        card.Padding = new Thickness(14);
        card.Child = Bar(14, ArtCover(64, 12),
            Column(3, Text("지금 재생 중", 11, 700, T2), Text(song?.Title ?? string.Empty, 16, 900), Text(song?.Artist ?? string.Empty, 12, 500, T2)), null);
        ((FrameworkElement)((Grid)card.Child).Children[1]).VerticalAlignment = VerticalAlignment.Center;
        Body.Children.Add(card);

        var autoText = Text(string.Empty, 11, 700, T2);
        var chipHost = new Grid { Visibility = Visibility.Collapsed };
        var queueHead = Head("다음 곡");
        Grid.SetColumn(autoText, 2);
        queueHead.Children.Add(autoText);
        Body.Children.Add(Column(12, queueHead, chipHost));

        var listHost = new Grid();
        Body.Children.Add(listHost);
        listHost.Children.Add(Muted("불러오는 중…"));

        var queueTask = _pear.GetQueueAsync();
        var chipsTask = _pear.GetQueueChipsAsync();
        var autoTask = _pear.GetAutoPlayingAsync();
        _queue = await queueTask;
        _queueChips = await chipsTask;
        _autoPlaying = await autoTask;
        if (Stale(generation)) return;

        autoText.Text = _autoPlaying switch { true => "자동 재생 켜짐", false => "자동 재생 꺼짐", _ => string.Empty };
        if (_queueChips is { Count: > 0 } chips)
        {
            chipHost.Visibility = Visibility.Visible;
            chipHost.Children.Add(Chips(chips.Select(c => c.Text).ToList(), Math.Max(0, chips.FindIndex(c => c.Selected)), i => _ = SelectChipAsync(i)));
        }

        listHost.Children.Clear();
        if (_queue == null) { listHost.Children.Add(Muted("Pear에 연결할 수 없어요.")); return; }
        var upcoming = Upcoming().ToList();
        if (upcoming.Count == 0) { listHost.Children.Add(Muted("다음 곡이 없어요.")); return; }

        var rows = new ObservableCollection<FrameworkElement>();
        foreach (var item in upcoming)
        {
            var row = SongRow(item, RowRight.Grip, upcoming.IndexOf(item), cover: 40, onTap: JumpTo(item));
            row.Tag = item;
            rows.Add(row);
        }

        var list = new ListView
        {
            ItemsSource = rows,
            SelectionMode = ListViewSelectionMode.None,
            CanDragItems = true,
            CanReorderItems = true,
            AllowDrop = true,
            Padding = new Thickness(0),
        };
        ScrollViewer.SetVerticalScrollMode(list, ScrollMode.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var style = new Style(typeof(ListViewItem));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 4)));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(Control.UseSystemFocusVisualsProperty, false));
        list.ItemContainerStyle = style;
        foreach (var key in new[] { "ListViewItemBackgroundPointerOver", "ListViewItemBackgroundPressed", "ListViewItemBackgroundSelected", "ListViewItemBackgroundSelectedPointerOver" })
            list.Resources[key] = B(0x0FFFFFFF);

        var currentIndex = _queue.FindIndex(q => q.IsCurrent);
        MusicItem? dragged = null;
        list.DragItemsStarting += (_, e) => dragged = (e.Items.FirstOrDefault() as FrameworkElement)?.Tag as MusicItem;
        list.DragItemsCompleted += async (_, _) =>
        {
            if (dragged == null) return;
            var newPosition = rows.IndexOf(rows.First(r => ReferenceEquals(r.Tag, dragged)));
            var target = currentIndex + 1 + newPosition;
            if (target != dragged.QueueIndex && await _pear.MoveInQueueAsync(dragged.QueueIndex, target))
            {
                await Task.Delay(400);
                if (!Stale(generation)) Render();
            }
            dragged = null;
        };
        listHost.Children.Add(list);
    }

    private async Task SelectChipAsync(int index)
    {
        if (!await _pear.SelectQueueChipAsync(index)) return;
        await Task.Delay(900);
        if (Current.Screen == Screen.Queue) Render();
    }

    // ---- 둘러보기 --------------------------------------------------------------------------------

    private async Task BuildBrowseAsync(int generation)
    {
        Body.Children.Add(TopBar(Text("둘러보기", 22, 900)));
        if (_home == null)
        {
            Loading();
            _home = await LoadHomeAsync();
            if (Stale(generation)) return;
            Body.Children.RemoveAt(Body.Children.Count - 1);
            if (_home == null) { Unreachable(); return; }
        }

        if (_home.Chips.Count > 0)
            Body.Children.Add(Chips(_home.Chips.Select((c, i) => (c.Text, false, (Action)(() => Go(new Nav(Screen.Mood, "둘러보기", c.BrowseId ?? "FEmusic_home", c.Params, c.Text, i)))))));

        var quick = QuickPicks(_home);
        var mixes = Mixes(_home);

        // 오늘의 믹스
        if (mixes?.Items.FirstOrDefault() is { } hero) Body.Children.Add(HeroCard(hero));

        // 빠른 선곡
        if (quick != null)
        {
            var grid = new Grid { ColumnSpacing = 16, RowSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var items = quick.Items.Take(4).ToList();
            for (var i = 0; i < items.Count; i++)
            {
                if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var item = items[i];
                var cell = Bar(10, Cover(item.ThumbnailUrl, 40, 8, i), Column(2, Text(item.Title, 12, 700), Text(item.Byline, 11, 500, T2)), null);
                cell.Height = 48;
                ((FrameworkElement)cell.Children[1]).VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(cell, i / 2);
                Grid.SetColumn(cell, i % 2);
                grid.Children.Add(Click(cell, () => _ = _pear.PlayItemAsync(item)));
            }
            var playAll = quick.PlayAll;
            Body.Children.Add(Column(12, Head(quick.Title, playAll != null ? "모두 재생" : null, () => { if (playAll != null) _ = _pear.RunAsync(playAll); }), grid));
        }

        // 나를 위한 믹스
        if (mixes != null && mixes.Items.Count > 1)
        {
            var row = Row(12);
            foreach (var (item, i) in mixes.Items.Skip(1).Select((x, i) => (x, i))) row.Children.Add(MixCard(item, i + 1));
            var shelf = mixes;
            Body.Children.Add(Column(12,
                Head(mixes.Title, mixes.MoreBrowseId != null ? "전체 보기" : null,
                    () => Go(new Nav(Screen.More, "둘러보기", shelf.MoreBrowseId, shelf.MoreBrowseParams, shelf.Title))),
                HorizontalScroll(row)));
        }
    }

    private static MusicShelf? QuickPicks(MusicPage page) =>
        page.Shelves.FirstOrDefault(s => s.Layout == MusicShelfLayout.List && s.Items.Count(i => i.Kind == MusicItemKind.Song) * 2 > s.Items.Count);

    private static bool IsMix(MusicItem i) => i.Title.Contains("믹스") || i.Title.Contains("Mix", StringComparison.OrdinalIgnoreCase);

    /// <summary>"나를 위한 믹스": a card shelf of playlists, preferring one named or filled with mixes.</summary>
    private static MusicShelf? Mixes(MusicPage page)
    {
        var playlists = page.Shelves.Where(s => s.Layout == MusicShelfLayout.Cards
            && s.Items.Count(i => i.Kind == MusicItemKind.Playlist) * 2 > s.Items.Count).ToList();
        return playlists.FirstOrDefault(s => s.Title.Contains("믹스") || s.Title.Contains("Mix", StringComparison.OrdinalIgnoreCase))
            ?? playlists.FirstOrDefault(s => s.Items.Count(IsMix) * 2 > s.Items.Count)
            ?? playlists.FirstOrDefault();
    }

    /// <summary>The home feed comes in parts; keep reading until quick picks and mixes are in.</summary>
    private async Task<MusicPage?> LoadHomeAsync()
    {
        var first = await _pear.BrowsePageAsync("FEmusic_home");
        if (first == null) return null;
        var shelves = new List<MusicShelf>(first.Shelves);
        var token = first.Continuation;
        for (var part = 0; part < 5 && token != null; part++)
        {
            var sofar = new MusicPage { Shelves = shelves };
            if (QuickPicks(sofar) != null && Mixes(sofar) is { } m && m.Items.Any(IsMix)) break;
            var next = await _pear.BrowseContinuationAsync(token);
            if (next == null || next.Shelves.Count == 0) break;
            shelves.AddRange(next.Shelves);
            token = next.Continuation;
        }
        return new MusicPage { Chips = first.Chips, Shelves = shelves };
    }

    private FrameworkElement HeroCard(MusicItem item)
    {
        var card = new Grid { Height = 124, CornerRadius = new CornerRadius(22) };
        var under = new Border { CornerRadius = new CornerRadius(22) };
        LinearFill(under, CardArt[0]);
        card.Children.Add(under);
        if (Uri.TryCreate(item.ThumbnailUrl, UriKind.Absolute, out var uri))
            card.Children.Add(new Border { CornerRadius = new CornerRadius(22), Background = new ImageBrush { ImageSource = new BitmapImage(uri) { DecodePixelWidth = 800, DecodePixelType = DecodePixelType.Logical }, Stretch = Stretch.UniformToFill } });
        var shade = new Border { CornerRadius = new CornerRadius(22) };
        LinearFill(shade, (90, [(0x8C000000, 0), (0x00000000, 0.7)]));
        card.Children.Add(shade);

        var texts = Column(4, Text("오늘의 믹스", 11, 800, Text85), Text(item.Title, 20, 900), Text(item.Subtitle, 12, 500, Text85));
        texts.VerticalAlignment = VerticalAlignment.Bottom;
        var play = PillButton("재생", "play", true, () => _ = _pear.PlayItemAsync(item));
        play.VerticalAlignment = VerticalAlignment.Bottom;
        var content = Bar(12, null, texts, play);
        content.Margin = new Thickness(18, 16, 18, 16);
        card.Children.Add(content);
        return Click(card, () => Open(item));
    }

    private FrameworkElement MixCard(MusicItem item, int art, double size = 108)
    {
        var art2 = CardCover(item.ThumbnailUrl, size, size, 16, art);
        DropShadow(art2, 12, 24, 0x59000000, 16);
        var playDot = Click(new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            Background = B(0x8C000000),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8),
            Child = Centered(Icon("play", W, 13)),
        }, () => _ = _pear.PlayItemAsync(item), "재생");
        art2.Children.Add(playDot);
        var card = Column(8, art2, Column(2, Text(item.Title, 12, 800), Text(item.Subtitle, 11, 500, T2)));
        card.Width = size;
        return Click(card, () => Open(item));
    }

    // ---- 기분 ------------------------------------------------------------------------------------

    private static (uint From, uint To) MoodColors(string mood, int index)
    {
        string[][] keys = [["집중", "Focus", "공부", "Study"], ["휴식", "Relax", "잠", "Sleep", "편안"], ["운동", "Workout", "에너지", "Energy"], ["기분", "Feel", "파티", "Party", "행복"], ["새벽", "슬픔", "Sad", "감성", "로맨스", "Romance"]];
        (uint, uint)[] colors = [(0xFF4568DC, 0xFF1B1440), (0xFF43C6AC, 0xFF191654), (0xFFF7971E, 0xFFB91D73), (0xFFFF7A59, 0xFF6A3093), (0xFF6A3093, 0xFF0F2027)];
        for (var i = 0; i < keys.Length; i++)
            if (keys[i].Any(k => mood.Contains(k, StringComparison.OrdinalIgnoreCase))) return colors[i];
        return colors[index % colors.Length];
    }

    private async Task BuildMoodAsync(int generation, Nav nav)
    {
        Body.Children.Add(BackBar(nav.BackLabel));
        var mood = nav.Title ?? string.Empty;
        var (from, to) = MoodColors(mood, nav.Index);

        var title = Text(mood, 30, 900);
        var desc = Text(string.Empty, 12, 500, Text85);
        var buttons = Row(8);
        var card = new Border
        {
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(22),
            Child = Column(12, Text("기분", 11, 800, Text85), title, desc, buttons),
        };
        LinearFill(card, (135, [(from, 0), (to, 1)]));
        DropShadow(card, 20, 40, (from & 0x00FFFFFF) | 0x4D000000, 22);
        Body.Children.Add(card);

        Loading();
        var page = await _pear.BrowsePageAsync(nav.BrowseId ?? "FEmusic_home", nav.Params);
        if (Stale(generation)) return;
        Body.Children.RemoveAt(Body.Children.Count - 1);
        if (page == null) { Unreachable(); return; }

        // Like the mockup: the mood's recommended playlists, not "listen again" songs.
        var playlistShelves = page.Shelves.Where(s => s.Items.Any(i => i.Kind is MusicItemKind.Playlist or MusicItemKind.Album)).ToList();
        var listShelf = playlistShelves.FirstOrDefault() ?? page.Shelves.FirstOrDefault();
        var items = (playlistShelves.Count > 0
                ? playlistShelves.SelectMany(s => s.Items).Where(i => i.Kind is MusicItemKind.Playlist or MusicItemKind.Album)
                : page.Shelves.SelectMany(s => s.Items))
            .Where(i => i.CanPlay || i.CanOpen).Take(12).ToList();
        desc.Text = playlistShelves.Count > 1 ? playlistShelves[1].Title : "유튜브 뮤직이 고른 재생목록";
        if (items.FirstOrDefault(i => i.CanPlay) is { } first)
        {
            buttons.Children.Add(PillButton("바로 재생", "play", true, () => _ = _pear.PlayItemAsync(first)));
            if (first.PlaylistId != null)
                buttons.Children.Add(PillButton("셔플", "shuffle", false, () => _ = _pear.RunAsync(new MusicAction("셔플", null, first.PlaylistId, ShuffleParams))));
        }

        var list = Column(8, Head(listShelf?.Title ?? $"{mood} 추천"));
        for (var i = 0; i < items.Count; i++) list.Children.Add(ListRow(items[i], i));
        Body.Children.Add(list);
    }

    /// <summary>Playlist/album row: 48px cover, title, subtitle, play (mockup mood list).</summary>
    private FrameworkElement ListRow(MusicItem item, int index)
    {
        var round = item.Kind == MusicItemKind.Artist;
        var play = item.CanPlay ? Click(new Grid { Children = { Icon("play", W, 14) } }, () => _ = _pear.PlayItemAsync(item), "재생") : null;
        var row = Bar(12, Cover(item.ThumbnailUrl, 48, round ? 999 : 10, index + 2),
            Column(2, Text(item.Title, 13, 700), Text(item.Subtitle, 11, 500, T2)), play);
        ((FrameworkElement)row.Children[1]).VerticalAlignment = VerticalAlignment.Center;
        row.Height = 60;
        row.Padding = new Thickness(8, 0, 8, 0);
        return Click(row, () => Open(item));
    }

    // ---- 내 음악 ---------------------------------------------------------------------------------

    private async Task BuildLibraryAsync(int generation)
    {
        Body.Children.Add(TopBar(Text("내 음악", 22, 900)));

        // 좋아요 카드
        var likedSub = Text("불러오는 중…", 12, 500, Text88);
        var iconBox = new Border { Width = 64, Height = 64, CornerRadius = new CornerRadius(16), Background = B(0x2EFFFFFF), Child = Centered(Icon("heart", W, 30)) };
        var likedCard = new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(22),
            Child = Bar(16, iconBox, Column(3, Text("좋아요 표시한 음악", 17, 900), likedSub),
                RoundPlay(40, 15, () => _ = _pear.RunAsync(new MusicAction("좋아요", null, "LM", null)))),
        };
        ((FrameworkElement)((Grid)likedCard.Child).Children[1]).VerticalAlignment = VerticalAlignment.Center;
        LinearFill(likedCard, Flow.Flow.Liked);
        DropShadow(likedCard, 16, 36, 0x4DFF5A7A, 22);
        Body.Children.Add(Click(likedCard, () => Go(new Nav(Screen.Detail, "내 음악", "VLLM"))));

        var chipsHost = new Grid();
        Body.Children.Add(chipsHost);
        var listHost = Column(4);
        Body.Children.Add(listHost);
        BuildLibraryChips(chipsHost, listHost, generation);

        if (_liked == null)
        {
            _liked = await _pear.BrowsePageAsync("VLLM");
            if (Stale(generation)) return;
        }
        likedSub.Text = LikedSummary();
    }

    private string LikedSummary()
    {
        if (_liked == null) return "불러오지 못했어요";
        var count = (_liked.Header?.SecondSubtitle ?? _liked.Header?.Subtitle ?? string.Empty)
            .Split(" • ").FirstOrDefault(s => s.Contains('곡') || s.Contains("song", StringComparison.OrdinalIgnoreCase));
        var first = _liked.Shelves.FirstOrDefault()?.Items.FirstOrDefault()?.Title;
        return string.Join(" · ", new[] { count, first == null ? null : $"최근 추가: {first}" }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private void BuildLibraryChips(Grid chipsHost, StackPanel listHost, int generation)
    {
        chipsHost.Children.Clear();
        chipsHost.Children.Add(Chips(LibraryChips.Select(c => c.Label).ToList(), _libraryChip, i =>
        {
            _libraryChip = i;
            _ = FillLibraryAsync(listHost, i, generation);
        }));
        _ = FillLibraryAsync(listHost, _libraryChip, generation);
    }

    private async Task FillLibraryAsync(StackPanel listHost, int chip, int generation)
    {
        listHost.Children.Clear();
        if (!_library.TryGetValue(chip, out var page) || page == null)
        {
            listHost.Children.Add(Muted("불러오는 중…"));
            page = await _pear.BrowsePageAsync(LibraryChips[chip].BrowseId);
            _library[chip] = page;
            if (Stale(generation) || chip != _libraryChip) return;
            listHost.Children.Clear();
        }
        if (page == null) { listHost.Children.Add(Muted("Pear에 연결할 수 없어요.")); return; }

        var items = page.Shelves.SelectMany(s => s.Items)
            .Where(i => (i.CanPlay || i.CanOpen) && i.BrowseId != "VLLM" && i.PlaylistId != "LM")
            .Take(60).ToList();
        if (items.Count == 0) listHost.Children.Add(Muted("아직 없어요."));
        for (var i = 0; i < items.Count; i++) listHost.Children.Add(LibraryRow(items[i], i));
        Enter(listHost, 0, 8, 1, 260);
    }

    /// <summary>Row with a stacked cover (mockup 내 음악 list).</summary>
    private FrameworkElement LibraryRow(MusicItem item, int index)
    {
        var round = item.Kind == MusicItemKind.Artist;
        var stack = new Grid { Width = 52, Height = 52 };
        if (item.Kind is MusicItemKind.Playlist or MusicItemKind.Album)
        {
            var behind = Cover(item.ThumbnailUrl, 44, 10, index);
            behind.HorizontalAlignment = HorizontalAlignment.Left;
            behind.VerticalAlignment = VerticalAlignment.Top;
            behind.Margin = new Thickness(6, -4, 0, 0);
            behind.Opacity = 0.45;
            stack.Children.Add(behind);
        }
        stack.Children.Add(Cover(item.ThumbnailUrl, 52, round ? 999 : 12, index));
        var play = item.CanPlay ? Click(new Grid { Children = { Icon("play", W, 14) } }, () => _ = _pear.PlayItemAsync(item), "재생") : null;
        var row = Bar(12, stack, Column(2, Text(item.Title, 14, 800), Text(item.Subtitle, 11, 500, T2)), play);
        ((FrameworkElement)row.Children[1]).VerticalAlignment = VerticalAlignment.Center;
        row.Height = 64;
        row.Padding = new Thickness(8, 0, 8, 0);
        return Click(row, () => Open(item));
    }

    // ---- 상세 (재생목록 · 앨범 · 아티스트) ------------------------------------------------------------

    private async Task BuildDetailAsync(int generation, Nav nav)
    {
        var isLiked = nav.BrowseId == "VLLM";
        Body.Children.Add(BackBar(nav.BackLabel, W));
        Loading();

        var page = isLiked && _liked != null ? _liked : await _pear.BrowsePageAsync(nav.BrowseId!, nav.Params);
        if (isLiked && page != null) _liked = page;
        if (Stale(generation)) return;
        Body.Children.RemoveAt(Body.Children.Count - 1);
        if (page == null) { Unreachable(); return; }

        var header = page.Header;
        var thumb = header?.ThumbnailUrl;
        if (!isLiked) _ = TintBackdropAsync(thumb, generation);
        else TintBackdrop(0xFFFF5A7A);

        // Cover, title, buttons
        Grid cover;
        if (isLiked)
        {
            cover = new Grid { Width = 156, Height = 156 };
            var g = new Border { CornerRadius = new CornerRadius(22), Background = Linear(Flow.Flow.Liked, 156, 156), Child = Centered(Icon("heart", W, 64)) };
            cover.Children.Add(g);
        }
        else cover = Cover(thumb, 156, header?.Title != null && nav.BrowseId?.StartsWith("UC", StringComparison.Ordinal) == true ? 999 : 22, 3);
        cover.HorizontalAlignment = HorizontalAlignment.Center;
        DropShadow(cover, 20, 44, 0x80000000, 22);

        var title = Text(header?.Title ?? nav.Title ?? string.Empty, 22, 900);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.TextAlignment = TextAlignment.Center;
        var subText = string.Join(" · ", new[] { header?.Subtitle, header?.SecondSubtitle }
            .Where(s => !string.IsNullOrWhiteSpace(s)).SelectMany(s => s!.Split(" • ")).Distinct());
        var sub = Text(subText, 12, 500, T2);
        sub.HorizontalAlignment = HorizontalAlignment.Center;
        sub.TextAlignment = TextAlignment.Center;

        var tracks = page.Shelves.FirstOrDefault(s => s.Layout == MusicShelfLayout.List)?.Items ?? [];
        var playlistId = header?.Play?.PlaylistId ?? tracks.FirstOrDefault()?.PlaylistId
            ?? (nav.BrowseId?.StartsWith("VL", StringComparison.Ordinal) == true ? nav.BrowseId[2..] : null);
        var buttons = Row(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        var primary = header?.Play ?? header?.Radio ?? (playlistId != null ? new MusicAction("재생", null, playlistId, null) : null);
        var shuffle = header?.Shuffle ?? (playlistId != null ? new MusicAction("셔플", null, playlistId, ShuffleParams) : null);
        if (primary != null) buttons.Children.Add(PillButton("재생", "play", true, () => _ = _pear.RunAsync(primary)));
        if (shuffle != null && shuffle != primary) buttons.Children.Add(PillButton("셔플", "shuffle", false, () => _ = _pear.RunAsync(shuffle)));

        var top = Column(12, cover, Column(4, title, sub), buttons);
        top.HorizontalAlignment = HorizontalAlignment.Stretch;
        Body.Children.Add(top);

        var list = Column(2);
        for (var i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            var track = t.ThumbnailUrl == null && thumb != null
                ? new MusicItem { Title = t.Title, Subtitle = t.Subtitle, Artist = t.Artist, Duration = t.Duration, ThumbnailUrl = thumb, VideoId = t.VideoId, PlaylistId = t.PlaylistId ?? playlistId, Kind = t.Kind }
                : t;
            list.Children.Add(SongRow(track, RowRight.Time, i, index: i + 1, cover: 40, onTap: () => _ = _pear.PlayItemAsync(track)));
        }
        if (tracks.Count == 0) list.Children.Add(Muted("곡이 없어요."));
        Body.Children.Add(list);
    }

    private async Task TintBackdropAsync(string? url, int generation)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        try
        {
            var bytes = await Http.GetByteArrayAsync(uri);
            using var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform { ScaledWidth = 1, ScaledHeight = 1, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var p = pixels.DetachPixelData();
            if (Stale(generation) || p.Length < 3) return;
            TintBackdrop(0xFF000000 | ((uint)p[2] << 16) | ((uint)p[1] << 8) | p[0]);
        }
        catch (Exception)
        {
            // No tint; the plain panel background stays.
        }
    }

    /// <summary>Cover-coloured glow behind the top of a detail page (mockup: blurred cover at 55%).</summary>
    private void TintBackdrop(uint color)
    {
        Backdrop.Children.Clear();
        var glow = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = new Point(0.5, 0.3),
            GradientOrigin = new Point(0.5, 0.3),
            RadiusX = 0.9,
            RadiusY = 0.85,
        };
        glow.GradientStops.Add(new GradientStop { Color = C((color & 0x00FFFFFF) | 0x8C000000), Offset = 0 });
        glow.GradientStops.Add(new GradientStop { Color = C(color & 0x00FFFFFF), Offset = 1 });
        Backdrop.Children.Add(new Border { Height = 300, VerticalAlignment = VerticalAlignment.Top, Background = glow });
    }

    // ---- 전체 보기 / 신곡 / 차트 / 장르 -------------------------------------------------------------

    private async Task BuildMoreAsync(int generation, Nav nav)
    {
        Body.Children.Add(BackBar(nav.BackLabel));
        Body.Children.Add(Text(nav.Title ?? string.Empty, 22, 900));
        Loading();
        var page = nav.BrowseId == null ? null : await _pear.BrowsePageAsync(nav.BrowseId, nav.Params);
        if (Stale(generation)) return;
        Body.Children.RemoveAt(Body.Children.Count - 1);
        if (page == null) { Unreachable(); return; }
        if (page.Header != null)
        {
            // It is a playlist/album/artist after all.
            _stack[^1] = nav with { Screen = Screen.Detail };
            Render();
            return;
        }

        var art = 0;
        foreach (var shelf in page.Shelves.Take(12))
        {
            var section = Column(8);
            if (!string.IsNullOrWhiteSpace(shelf.Title)) section.Children.Add(Head(shelf.Title));
            var buttons = shelf.Items.Where(i => i.Kind == MusicItemKind.Other && i.BrowseId != null).ToList();
            if (buttons.Count > 0)
            {
                var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (var i = 0; i < buttons.Count; i++)
                {
                    if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var target = buttons[i];
                    var tile = Tile(target.Title, art++, () => Open(target));
                    Grid.SetRow(tile, i / 2);
                    Grid.SetColumn(tile, i % 2);
                    grid.Children.Add(tile);
                }
                section.Children.Add(grid);
            }
            var items = shelf.Items.Where(i => i.CanPlay || i.CanOpen).ToList();
            for (var i = 0; i < items.Count; i++)
                section.Children.Add(items[i].Kind == MusicItemKind.Song
                    ? SongRow(items[i], RowRight.Actions, i, cover: 44, onTap: () => { })
                    : ListRow(items[i], i));
            Body.Children.Add(section);
        }
    }

    /// <summary>Gradient shortcut tile (mockup 바로가기).</summary>
    private static Border Tile(string label, int art, Action onClick)
    {
        var tile = new Border { Height = 56, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 0, 14, 0), Child = Text(label, 14, 900) };
        LinearFill(tile, CardArt[art % CardArt.Length]);
        return Click(tile, onClick);
    }

    /// <summary>Opens what an item points to: playlist/album/artist page, a browse page, or plays a song.</summary>
    private void Open(MusicItem item)
    {
        var back = Current.Screen switch
        {
            Screen.Detail or Screen.More or Screen.Mood => Current.Title ?? TabName,
            _ => TabName,
        };
        if (item.Kind is MusicItemKind.Playlist or MusicItemKind.Album or MusicItemKind.Artist && item.BrowseId != null)
            Go(new Nav(Screen.Detail, back, item.BrowseId, item.BrowseParams, item.Title));
        else if (item.Kind == MusicItemKind.Other && item.BrowseId != null)
            Go(new Nav(Screen.More, back, item.BrowseId, item.BrowseParams, item.Title));
        else if (item.CanPlay)
            _ = _pear.PlayItemAsync(item);
    }

    // ---- Song row (mockup song_row) --------------------------------------------------------------

    private enum RowRight { Actions, Grip, Time }

    private FrameworkElement SongRow(MusicItem item, RowRight right, int placeholder, int? index = null, double cover = 44, bool current = false, Action? onTap = null)
    {
        var grid = new Grid { ColumnSpacing = 12, Height = cover + 12, Padding = new Thickness(8, 0, 8, 0) };
        var col = 0;
        void Add(UIElement e, GridLength width)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            Grid.SetColumn((FrameworkElement)e, col++);
            grid.Children.Add(e);
        }

        if (index is { } n)
        {
            var number = Text(n.ToString(), 12, 700, T3);
            number.Width = 18;
            number.TextAlignment = TextAlignment.Center;
            Add(number, GridLength.Auto);
        }
        Add(Cover(item.ThumbnailUrl, cover, 8, placeholder), GridLength.Auto);
        var texts = Column(2, Text(item.Title, 13, 700), Text(item.Byline, 11, 500, T2));
        texts.VerticalAlignment = VerticalAlignment.Center;
        Add(texts, new GridLength(1, GridUnitType.Star));

        switch (right)
        {
            case RowRight.Actions:
                Add(Row(14,
                    Click(new Grid { Children = { Icon("play", W, 14) } }, () => _ = _pear.PlayItemAsync(item), "지금 재생"),
                    Click(new Grid { Children = { Icon("addnext", T2, 16) } }, () => _ = QueueNextAsync(item), "다음에 재생")), GridLength.Auto);
                break;
            case RowRight.Grip:
                Add(Text(item.Duration, 11, 400, T3), GridLength.Auto);
                Add(Icon("grip", T2, 14), GridLength.Auto);
                break;
            default:
                Add(Text(item.Duration, 11, 400, T3), GridLength.Auto);
                break;
        }

        if (current)
        {
            grid.Background = B(Line12);
            grid.CornerRadius = new CornerRadius(12);
        }
        return Click(grid, onTap ?? (() => _ = _pear.PlayItemAsync(item)));
    }

    private async Task QueueNextAsync(MusicItem item)
    {
        if (item.VideoId != null) await _pear.AddToQueueAsync(item.VideoId, playNext: true);
    }

    // ---- Live updates ----------------------------------------------------------------------------

    private string SongKey()
    {
        var s = _gsmtc.CurrentSongInfo;
        return s == null ? string.Empty : $"{s.Title}\u0001{s.Artist}";
    }

    private void Tick()
    {
        if (Visibility != Visibility.Visible) return;

        var key = SongKey();
        if (key != _songKey)
        {
            _songKey = key;
            _queue = null;
            _pills = null;
            _likeState = null;
            _ = RefreshArtAsync();
            if (Current.Screen is Screen.Now or Screen.Queue) Render(0);
            else UpdateMini();
            return;
        }

        if (!ReferenceEquals(_gsmtc.AlbumArtBytes, _artBytes)) _ = RefreshArtAsync();
        UpdateLive();
    }

    private void RefreshMiniPlayer() => UpdateMini();

    private async Task RefreshArtAsync()
    {
        var bytes = _gsmtc.AlbumArtBytes;
        _artBytes = bytes;
        if (bytes == null || bytes.Length == 0) { _art = null; return; }
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = 320, DecodePixelType = DecodePixelType.Logical };
            await bitmap.SetSourceAsync(stream);
            if (!ReferenceEquals(bytes, _artBytes)) return;
            _art = bitmap;
            foreach (var (host, radius) in _artHosts) SetCover(host, _art, radius);
            UpdateMini();
        }
        catch (Exception)
        {
            _art = null;
        }
    }

    private void UpdateLive()
    {
        var playing = _gsmtc.CurrentIsPlaying;
        if (playing != _lastPlaying)
        {
            _lastPlaying = playing;
            if (_nowPlayIcon != null) { _nowPlayIcon.Children.Clear(); _nowPlayIcon.Children.Add(Icon(playing ? "pause" : "play", Dark, 20, 2.4)); }
            if (_miniPlayIcon != null) { _miniPlayIcon.Children.Clear(); _miniPlayIcon.Children.Add(Icon(playing ? "pause" : "play", W, 15, 2.4)); }
        }

        UpdateProgress();
    }

    private void UpdateProgress()
    {
        if (_progressFill == null || _progressTrack == null) return;
        var duration = _gsmtc.CurrentSongInfo?.Duration ?? 0;
        var position = _gsmtc.EstimatedPosition.TotalSeconds;
        var fraction = duration > 0 ? Math.Clamp(position / duration, 0, 1) : 0;
        if (_progressFill.RenderTransform is ScaleTransform scale) scale.ScaleX = fraction;
        if (_elapsed != null) _elapsed.Text = Clock(position);
        if (_total != null) _total.Text = Clock(duration);

        if (_sung == null || _rest == null) return;
        var (sung, rest) = LyricParts(position * 1000);
        if (_sung.Text != sung) _sung.Text = sung;
        if (_rest.Text != rest) _rest.Text = rest;
    }

    private static string Clock(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    /// <summary>The current lyric line split into the part already sung and the rest.</summary>
    private (string Sung, string Remaining) LyricParts(double ms)
    {
        var lines = _gsmtc.CurrentLyricsData?.LyricsLines;
        if (lines == null || lines.Count == 0) return (string.Empty, string.Empty);
        var index = lines.FindLastIndex(l => l.StartMs <= ms);
        if (index < 0) return (string.Empty, lines[0].PrimaryText);
        var line = lines[index];
        var text = line.PrimaryText ?? string.Empty;
        if (text.Length == 0) return (string.Empty, string.Empty);

        int count;
        if (line.IsPrimaryHasRealSyllableInfo && line.PrimarySyllables.Count > 0)
        {
            count = line.PrimarySyllables.Where(s => s.StartMs <= ms).Sum(s => s.Text.Length);
        }
        else
        {
            var end = line.EndMs ?? (index + 1 < lines.Count ? lines[index + 1].StartMs : line.StartMs + 4000);
            var span = Math.Max(1, end - line.StartMs);
            count = (int)Math.Round(Math.Clamp((ms - line.StartMs) / span, 0, 1) * text.Length);
        }
        count = Math.Clamp(count, 0, text.Length);
        return (text[..count], text[count..]);
    }

    // ---- Search palette --------------------------------------------------------------------------

    private TextBox? _searchBox;
    private TextBlock? _searchPlaceholder;
    private StackPanel? _searchBody;
    private DispatcherTimer? _searchDebounce;
    private MusicPage? _searchPage;
    private string _searchQuery = string.Empty;
    private int _searchFilter;
    private readonly List<(Grid Row, MusicItem? Item, Action Activate, Border? Hint)> _selectable = [];
    private int _selected = -1;
    private int _searchGeneration;

    private void ShowSearch()
    {
        Overlay.Children.Clear();
        var scrim = new Border { Background = B(0xB808050A) };
        scrim.Tapped += (_, e) => { e.Handled = true; CloseSearch(); };
        Overlay.Children.Add(scrim);

        // Search box row
        _searchBox = new TextBox
        {
            FontSize = 17,
            FontFamily = Font(700),
            FontWeight = Weight(700),
            Foreground = B(W),
            Background = B(0x00000000),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            RequestedTheme = ElementTheme.Dark,
            IsSpellCheckEnabled = false,
        };
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            _searchBox.Resources[key] = B(0x00000000);
        foreach (var key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused" })
            _searchBox.Resources[key] = B(W);
        _searchBox.Loaded += (_, _) => HideClearButton(_searchBox);
        _searchBox.TextChanged += (_, _) => OnSearchTextChanged();
        _searchBox.KeyDown += SearchBox_KeyDown;

        _searchPlaceholder = Text("곡, 아티스트, 내 재생목록", 15, 400, T3);
        _searchPlaceholder.IsHitTestVisible = false;
        var field = new Grid { Children = { _searchPlaceholder, _searchBox } };

        var esc = Click(Kbd("Esc"), () => CloseSearch(), "닫기");
        var boxRow = Bar(10, Icon("search", W, 18), field, esc);
        var boxBorder = new Border
        {
            Height = 44,
            Padding = new Thickness(6, 0, 6, 12),
            BorderBrush = B(Line12),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = boxRow,
        };

        _searchBody = new StackPanel { Spacing = 20 };
        var scroller = new ScrollViewer { Content = _searchBody, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        var layout = new Grid { RowSpacing = 20 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(boxBorder);
        Grid.SetRow(scroller, 1);
        layout.Children.Add(scroller);

        var palette = new Border
        {
            Margin = new Thickness(14),
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(24),
            Background = B(0xFF170E1B),
            BorderBrush = B(Line14),
            BorderThickness = new Thickness(1),
            Child = layout,
        };
        palette.Tapped += (_, e) => e.Handled = true;
        DropShadow(palette, 30, 60, 0x99000000, 24);
        Overlay.Children.Add(palette);
        Overlay.Visibility = Visibility.Visible;
        Enter(scrim, 0, 0, 1, 200);
        Enter(palette, 0, -10, 0.97, 300);
        NotifyDragRegions();

        _searchQuery = string.Empty;
        _searchPage = null;
        _searchFilter = 0;
        RenderSearchEmpty();
        _searchBox.Focus(FocusState.Programmatic);
    }

    private static void HideClearButton(DependencyObject root)
    {
        // The TextBox's own "X" isn't part of the design; Esc and the Esc badge clear/close instead.
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { Name: "DeleteButton" } delete)
            {
                delete.Opacity = 0;
                delete.Width = 0;
                delete.IsHitTestVisible = false;
                delete.IsTabStop = false;
                return;
            }
            HideClearButton(child);
        }
    }

    private void CloseSearch(bool animate = true)
    {
        _searchDebounce?.Stop();
        _searchBox = null;
        _selectable.Clear();
        if (Overlay.Visibility != Visibility.Visible) return;
        if (!animate || Overlay.Children.Count < 2)
        {
            Overlay.Visibility = Visibility.Collapsed;
            Overlay.Children.Clear();
            NotifyDragRegions();
            return;
        }
        var shown = Overlay.Children.ToList();
        Exit(shown[0], 0, 0, 1, 160, () => { });
        Exit(shown[1], 0, -6, 0.98, 160, () =>
        {
            if (_searchBox != null) return; // reopened meanwhile
            Overlay.Visibility = Visibility.Collapsed;
            Overlay.Children.Clear();
            NotifyDragRegions();
        });
    }

    private void OnSearchTextChanged()
    {
        if (_searchBox == null || _searchPlaceholder == null) return;
        _searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _searchDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchDebounce.Stop();
        _searchDebounce.Tick -= SearchDebounce_Tick;
        _searchDebounce.Tick += SearchDebounce_Tick;
        _searchDebounce.Start();
    }

    private void SearchDebounce_Tick(object? sender, object e)
    {
        _searchDebounce?.Stop();
        _ = RunSearchAsync(_searchBox?.Text ?? string.Empty);
    }

    private async Task RunSearchAsync(string query)
    {
        query = query.Trim();
        _searchQuery = query;
        var generation = ++_searchGeneration;
        if (query.Length == 0) { RenderSearchEmpty(); return; }

        string? filter = null;
        if (_searchFilter is 1 or 2 or 3 && _searchPage != null)
        {
            string[] words = _searchFilter switch { 1 => ["노래", "Songs"], 2 => ["앨범", "Albums"], _ => ["아티스트", "Artists"] };
            filter = _searchPage.Chips.FirstOrDefault(c => words.Any(w => c.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))?.Params;
        }

        var page = _searchFilter == 4 ? new MusicPage() : await _pear.SearchPageAsync(query, filter);
        if (generation != _searchGeneration || _searchBox == null) return;
        if (filter == null && _searchFilter != 4) _searchPage = page;
        await EnsureMyMusicAsync();
        if (generation != _searchGeneration || _searchBox == null) return;
        RenderSearchResults(page, filter != null);
    }

    private async Task EnsureMyMusicAsync()
    {
        _liked ??= await _pear.BrowsePageAsync("VLLM");
        if (!_library.TryGetValue(0, out var playlists) || playlists == null)
            _library[0] = await _pear.BrowsePageAsync(LibraryChips[0].BrowseId);
    }

    private StackPanel Group(string title)
    {
        var label = Text(title, 11, 800, T3, 0.06);
        label.Margin = new Thickness(8, 0, 8, 4);
        return Column(4, label);
    }

    private void RenderSearchEmpty()
    {
        if (_searchBody == null) return;
        _searchBody.Children.Clear();
        _selectable.Clear();
        _selected = -1;

        var recent = _settings.AppSettings.MusicRecentSearches ?? [];
        if (recent.Count > 0)
        {
            var group = Group("최근 검색");
            foreach (var q in recent.Take(6))
            {
                var remove = Click(new Grid { Children = { Icon("close", T3, 12) } }, () =>
                {
                    _settings.AppSettings.MusicRecentSearches = recent.Where(r => r != q).ToList();
                    RenderSearchEmpty();
                }, "지우기");
                var row = Bar(12, Icon("search", T3, 14), Text(q, 13, 400, W), remove);
                row.Height = 40;
                row.Padding = new Thickness(8, 0, 8, 0);
                group.Children.Add(Click(row, () => { if (_searchBox != null) { _searchBox.Text = q; _searchBox.SelectionStart = q.Length; } }));
            }
            _searchBody.Children.Add(group);
        }

        var shortcuts = Group("바로가기");
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8, Padding = new Thickness(8, 0, 8, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        (string Label, Action Open)[] tiles =
        [
            ("신곡", () => FromSearch(new Nav(Screen.More, TabName, "FEmusic_new_releases", null, "신곡"))),
            ("차트", () => FromSearch(new Nav(Screen.More, TabName, "FEmusic_charts", null, "차트"))),
            ("분위기·장르", () => FromSearch(new Nav(Screen.More, TabName, "FEmusic_moods_and_genres", null, "분위기·장르"))),
            ("좋아요", () => FromSearch(new Nav(Screen.Detail, TabName, "VLLM", null, "좋아요 표시한 음악"))),
        ];
        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = Tile(tiles[i].Label, i, tiles[i].Open);
            Grid.SetRow(tile, i / 2);
            Grid.SetColumn(tile, i % 2);
            grid.Children.Add(tile);
        }
        shortcuts.Children.Add(grid);
        _searchBody.Children.Add(shortcuts);
    }

    private void FromSearch(Nav nav)
    {
        CloseSearch();
        Go(nav);
    }

    private void RememberSearch()
    {
        var q = _searchQuery.Trim();
        if (q.Length == 0) return;
        var list = (_settings.AppSettings.MusicRecentSearches ?? []).Where(r => !string.Equals(r, q, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Insert(0, q);
        _settings.AppSettings.MusicRecentSearches = list.Take(8).ToList();
    }

    private void RenderSearchResults(MusicPage? page, bool filtered)
    {
        if (_searchBody == null) return;
        _searchBody.Children.Clear();
        _selectable.Clear();
        _selected = -1;

        string[] filters = ["전체", "노래", "앨범", "아티스트", "내 음악"];
        _searchBody.Children.Add(Chips(filters, _searchFilter, i =>
        {
            _searchFilter = i;
            _ = RunSearchAsync(_searchQuery);
        }));

        if (page == null) { _searchBody.Children.Add(Muted("Pear에 연결할 수 없어요.")); return; }

        if (filtered)
        {
            var group = Group(filters[_searchFilter]);
            foreach (var item in page.Shelves.SelectMany(s => s.Items).Where(i => i.CanPlay || i.CanOpen).Take(30)) group.Children.Add(PaletteRow(item));
            _searchBody.Children.Add(group);
        }
        else if (_searchFilter == 0)
        {
            var best = page.Shelves.Select(s => s.Items.FirstOrDefault()).FirstOrDefault(i => i is { Actions.Count: > 0 })
                ?? page.Shelves.FirstOrDefault()?.Items.FirstOrDefault();
            if (best != null)
            {
                var group = Group("가장 잘 맞는 결과");
                group.Children.Add(BestResult(best));
                _searchBody.Children.Add(group);
            }
            foreach (var kind in new[] { MusicItemKind.Song, MusicItemKind.Album, MusicItemKind.Artist })
            {
                var shelf = page.Shelves.FirstOrDefault(s => s.Items.Count > 0 && s.Items.Count(i => i.Kind == kind) * 2 > s.Items.Count && !(s.Items.Count == 1 && s.Items[0] == best));
                if (shelf == null) continue;
                var fallback = kind switch { MusicItemKind.Song => "노래", MusicItemKind.Album => "앨범", _ => "아티스트" };
                var group = Group(string.IsNullOrWhiteSpace(shelf.Title) || shelf.Title.Contains("검색결과") ? fallback : shelf.Title);
                foreach (var item in shelf.Items.Where(i => i != best && i.Kind == kind).Take(3)) group.Children.Add(PaletteRow(item));
                if (group.Children.Count > 1) _searchBody.Children.Add(group);
            }
        }

        if (_searchFilter is 0 or 4) AddMyMusicGroup();
        if (_selectable.Count > 0) Select(0);
        if (_searchBody.Children.Count == 1) _searchBody.Children.Add(Muted("결과가 없어요."));
    }

    private void AddMyMusicGroup()
    {
        if (_searchBody == null) return;
        var q = _searchQuery;
        var group = Group("내 음악");

        foreach (var playlist in (_library.GetValueOrDefault(0)?.Shelves.SelectMany(s => s.Items) ?? [])
                     .Where(p => p.BrowseId != "VLLM" && p.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(3))
            group.Children.Add(PaletteRow(playlist, subtitle: $"내 재생목록 · {playlist.Subtitle}", radius: 10));

        var likedMatches = (_liked?.Shelves.SelectMany(s => s.Items) ?? [])
            .Where(t => t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (likedMatches.Count > 0)
        {
            var who = likedMatches.FirstOrDefault(t => t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase))?.Artist ?? q;
            var liked = new MusicItem { Title = "좋아요 표시한 음악", Subtitle = $"{who} 곡 {likedMatches.Count}개", BrowseId = "VLLM", Kind = MusicItemKind.Playlist, PlaylistId = "LM" };
            group.Children.Add(PaletteRow(liked, radius: 10, liked: true));
        }
        if (group.Children.Count > 1) _searchBody.Children.Add(group);
    }

    private FrameworkElement BestResult(MusicItem item)
    {
        var round = item.Kind == MusicItemKind.Artist;
        var buttons = Row(8);
        var actions = item.Actions.Take(2).ToList();
        if (actions.Count == 0)
        {
            if (item.CanPlay) actions.Add(new MusicAction("재생", item.VideoId, item.PlaylistId, null));
            if (item.PlaylistId != null && item.Kind != MusicItemKind.Song) actions.Add(new MusicAction("셔플", null, item.PlaylistId, ShuffleParams));
        }
        for (var i = 0; i < actions.Count; i++)
        {
            var a = actions[i];
            var icon = a.Text.Contains("셔플") || a.Text.Contains("Shuffle", StringComparison.OrdinalIgnoreCase) ? "shuffle"
                : a.Text.Contains("라디오") || a.Text.Contains("Radio", StringComparison.OrdinalIgnoreCase) ? "radio" : "play";
            buttons.Children.Add(PillButton(a.Text, icon, i == 0, () => { RememberSearch(); CloseSearch(); _ = _pear.RunAsync(a); }));
        }
        var card = Glass(16);
        card.Padding = new Thickness(12);
        var bar = Bar(14, Cover(item.ThumbnailUrl, 64, round ? 999 : 12, 1), Column(8, Text(item.Title, 17, 900), buttons), null);
        ((FrameworkElement)bar.Children[1]).VerticalAlignment = VerticalAlignment.Center;
        card.Child = bar;
        return Click(card, () => Activate(item));
    }

    /// <summary>Palette result row (mockup prow), selectable with the arrow keys.</summary>
    private FrameworkElement PaletteRow(MusicItem item, string? subtitle = null, double radius = 8, bool liked = false)
    {
        var round = item.Kind == MusicItemKind.Artist;
        Grid cover;
        if (liked)
        {
            cover = new Grid { Width = 36, Height = 36 };
            cover.Children.Add(new Border { CornerRadius = new CornerRadius(radius), Background = Linear(Flow.Flow.Liked, 36, 36) });
        }
        else cover = Cover(item.ThumbnailUrl, 36, round ? 999 : radius, _selectable.Count + 1);

        var sub = subtitle ?? (item.Kind == MusicItemKind.Song
            ? string.Join(" · ", new[] { item.Artist, item.Duration }.Where(s => !string.IsNullOrWhiteSpace(s)))
            : item.Subtitle);
        var hint = new Border
        {
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(6),
            BorderBrush = B(Line22),
            BorderThickness = new Thickness(1),
            Child = Text(item.Kind == MusicItemKind.Song ? "Enter 재생" : "Enter 열기", 10, 400, T2),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var row = Bar(12, cover, Column(2, Text(item.Title, 13, 700), Text(sub, 11, 500, T2)), hint);
        ((FrameworkElement)row.Children[1]).VerticalAlignment = VerticalAlignment.Center;
        row.Height = 52;
        row.Padding = new Thickness(8, 0, 8, 0);
        row.CornerRadius = new CornerRadius(12);
        var index = _selectable.Count;
        _selectable.Add((row, item, () => Activate(item), hint));
        row.PointerEntered += (_, _) => Select(index);
        return Click(row, () => Activate(item));
    }

    private void Select(int index)
    {
        if (_selectable.Count == 0) return;
        index = Math.Clamp(index, 0, _selectable.Count - 1);
        if (_selected >= 0 && _selected < _selectable.Count)
        {
            var old = _selectable[_selected];
            old.Row.Background = B(0x00000000);
            if (old.Hint != null) old.Hint.Visibility = Visibility.Collapsed;
        }
        _selected = index;
        var now = _selectable[index];
        now.Row.Background = B(Line12);
        if (now.Hint != null) now.Hint.Visibility = Visibility.Visible;
        now.Row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    private void Activate(MusicItem item, bool playNext = false)
    {
        RememberSearch();
        if (playNext && item.VideoId != null) { _ = QueueNextAsync(item); return; }
        if (item.Kind == MusicItemKind.Song) { CloseSearch(); _ = _pear.PlayItemAsync(item); return; }
        CloseSearch();
        if (item.BrowseId == "VLLM") Go(new Nav(Screen.Detail, TabName, "VLLM", null, item.Title));
        else Open(item);
    }

    private void SearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Escape:
                e.Handled = true;
                CloseSearch();
                break;
            case Windows.System.VirtualKey.Down:
                e.Handled = true;
                Select(_selected + 1);
                break;
            case Windows.System.VirtualKey.Up:
                e.Handled = true;
                Select(_selected - 1);
                break;
            case Windows.System.VirtualKey.Enter:
                e.Handled = true;
                var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                if (_selected >= 0 && _selected < _selectable.Count && _selectable[_selected].Item is { } item) Activate(item, shift);
                else _ = RunSearchAsync(_searchBox?.Text ?? string.Empty);
                break;
        }
    }

    // ---- Drag by the top: the host window follows the cursor -----------------------------------

    private const double GrabHeight = 64;

    private void Frame_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Frame);
        if (!point.Properties.IsLeftButtonPressed || point.Position.Y > GrabHeight) return;
        if (Overlay.Visibility == Visibility.Visible) return;
        if (IsInsideClickable(e.OriginalSource as DependencyObject, Frame)) return;
        User32.GetCursorPos(out _dragStart);
        _dragPressed = true;
        _dragActive = false;
        _dragPointer = e.Pointer.PointerId;
        Frame.CapturePointer(e.Pointer);
    }

    private double DpiScale => XamlRoot?.RasterizationScale ?? 1.0;

    private void Frame_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragPressed || e.Pointer.PointerId != _dragPointer) return;
        User32.GetCursorPos(out var now);
        var dx = now.X - _dragStart.X;
        var dy = now.Y - _dragStart.Y;
        if (!_dragActive)
        {
            var threshold = 4 * DpiScale;
            if (Math.Abs(dx) < threshold && Math.Abs(dy) < threshold) return;
            _dragActive = true;
            DragStarted?.Invoke(this, EventArgs.Empty);
        }
        Dragged?.Invoke(this, new Windows.Graphics.PointInt32(dx, dy));
    }

    private void Frame_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragPressed) return;
        EndDrag();
        Frame.ReleasePointerCaptures();
    }

    private void EndDrag()
    {
        if (!_dragPressed && !_dragActive) return;
        var wasActive = _dragActive;
        _dragPressed = false;
        _dragActive = false;
        if (wasActive) DragEnded?.Invoke(this, EventArgs.Empty);
    }
}
