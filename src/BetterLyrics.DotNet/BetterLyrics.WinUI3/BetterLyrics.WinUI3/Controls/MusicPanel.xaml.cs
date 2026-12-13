using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Music;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI;

namespace BetterLyrics.WinUI3.Controls;

/// <summary>
/// In-app YouTube Music browser backed by Pear's API server: search, up next (queue),
/// home feed, liked songs and library playlists. Songs play in Pear.
/// </summary>
public sealed partial class MusicPanel : UserControl
{
    private enum Tab { Search, Queue, Home, Liked, Playlists }

    private static readonly (Tab Tab, string Label)[] Tabs =
    [
        (Tab.Search, "검색"), (Tab.Queue, "다음 곡"), (Tab.Home, "홈"), (Tab.Liked, "좋아요"), (Tab.Playlists, "재생목록"),
    ];

    private readonly IPearApiService _pear = Ioc.Default.GetRequiredService<IPearApiService>();
    private readonly Stack<(string Title, string BrowseId)> _opened = new();
    private readonly Dictionary<Tab, Button> _tabButtons = [];
    private Tab _tab = Tab.Queue;
    private CancellationTokenSource? _loadCts;
    private List<MusicShelf>? _lastSearch;

    public event EventHandler? CloseRequested;

    public MusicPanel()
    {
        InitializeComponent();
        foreach (var (tab, label) in Tabs)
        {
            var button = new Button
            {
                Content = label,
                Padding = new Thickness(12, 4, 12, 4),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(0),
                FontSize = 12,
            };
            button.Click += (_, _) => SelectTab(tab);
            _tabButtons[tab] = button;
            TabsPanel.Children.Add(button);
        }
        UpdateTabStyles();
    }

    /// <summary>Called when the panel is shown.</summary>
    public void Open()
    {
        SelectTab(_tab);
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void SelectTab(Tab tab)
    {
        _tab = tab;
        _opened.Clear();
        UpdateTabStyles();
        _ = LoadAsync();
    }

    private void UpdateTabStyles()
    {
        foreach (var (tab, button) in _tabButtons)
        {
            var active = tab == _tab;
            button.Background = new SolidColorBrush(active ? Colors.White : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            button.Foreground = new SolidColorBrush(active ? Color.FromArgb(0xFF, 0x1A, 0x10, 0x20) : Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF));
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private async Task LoadAsync()
    {
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        BackButton.Visibility = _opened.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ContentPanel.Children.Clear();

        if (_opened.Count > 0)
        {
            var (title, browseId) = _opened.Peek();
            SetStatus($"{title} 불러오는 중…");
            ShowShelves(await _pear.BrowseAsync(browseId, cts.Token), cts, browseOnly: true, header: title);
            return;
        }

        switch (_tab)
        {
            case Tab.Search:
                if (_lastSearch == null) { SetStatus("위 검색창에 곡이나 아티스트를 입력하고 Enter를 누르세요."); return; }
                ShowShelves(_lastSearch, cts, browseOnly: false, header: null);
                break;
            case Tab.Queue:
                SetStatus("다음 곡 불러오는 중…");
                var queue = await _pear.GetQueueAsync(cts.Token);
                if (cts.IsCancellationRequested) return;
                if (queue == null) { SetStatus(NotReachable); return; }
                if (queue.Count == 0) { SetStatus("대기열이 비어 있어요. 검색해서 곡을 틀어 보세요."); return; }
                SetStatus("유튜브 뮤직이 이어 붙인 추천 흐름이에요. 누르면 그 곡으로 넘어가요.");
                foreach (var item in queue) ContentPanel.Children.Add(BuildRow(item, isQueue: true));
                break;
            case Tab.Home:
                SetStatus("홈 추천 불러오는 중…");
                ShowShelves(await _pear.BrowseAsync("FEmusic_home", cts.Token), cts, browseOnly: true, header: null);
                break;
            case Tab.Liked:
                SetStatus("좋아요 표시한 곡 불러오는 중…");
                ShowShelves(await _pear.BrowseAsync("VLLM", cts.Token), cts, browseOnly: true, header: null);
                break;
            case Tab.Playlists:
                SetStatus("재생목록 불러오는 중…");
                ShowShelves(await _pear.BrowseAsync("FEmusic_liked_playlists", cts.Token), cts, browseOnly: true, header: null);
                break;
        }
    }

    private const string NotReachable = "Pear에 연결할 수 없어요. Pear가 켜져 있고 API 서버가 켜졌는지 확인하세요.";

    private void ShowShelves(List<MusicShelf>? shelves, CancellationTokenSource cts, bool browseOnly, string? header)
    {
        if (cts.IsCancellationRequested) return;
        if (shelves == null)
        {
            SetStatus(browseOnly ? "불러오지 못했어요. 홈·좋아요·재생목록은 개인용 Pear 빌드가 필요해요. " + NotReachable : NotReachable);
            return;
        }
        if (shelves.Count == 0) { SetStatus("결과가 없어요."); return; }

        SetStatus(header ?? string.Empty);
        foreach (var shelf in shelves)
        {
            if (!string.IsNullOrWhiteSpace(shelf.Title))
            {
                ContentPanel.Children.Add(new TextBlock
                {
                    Text = shelf.Title,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                    Margin = new Thickness(6, 10, 0, 4),
                });
            }
            foreach (var item in shelf.Items) ContentPanel.Children.Add(BuildRow(item, isQueue: false));
        }
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private UIElement BuildRow(MusicItem item, bool isQueue)
    {
        var thumb = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(item.Kind == MusicItemKind.Artist ? 22 : 6),
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
        };
        if (Uri.TryCreate(item.ThumbnailUrl, UriKind.Absolute, out var uri))
            thumb.Background = new ImageBrush { ImageSource = new BitmapImage(uri) { DecodePixelWidth = 88 }, Stretch = Stretch.UniformToFill };

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        texts.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            texts.Children.Add(new TextBlock
            {
                Text = item.Subtitle,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF)),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (isQueue)
        {
            if (item.IsCurrent)
                actions.Children.Add(new TextBlock { Text = "재생 중", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)), VerticalAlignment = VerticalAlignment.Center });
        }
        else
        {
            if (item.CanPlay) actions.Children.Add(IconButton("", item.Kind == MusicItemKind.Song ? "지금 재생" : "전체 재생", () => _ = PlayAsync(item)));
            if (item.Kind == MusicItemKind.Song && item.VideoId != null)
                actions.Children.Add(IconButton("", "다음에 재생", () => _ = QueueNextAsync(item)));
        }

        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(6), CornerRadius = new CornerRadius(10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(thumb);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        var idle = new SolidColorBrush(item.IsCurrent ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Colors.Transparent);
        grid.Background = idle;
        grid.PointerEntered += (_, _) => grid.Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        grid.PointerExited += (_, _) => grid.Background = idle;

        // Row click: queue entry → jump to it; album/playlist/artist → open it; song → play it.
        grid.Tapped += (_, e) =>
        {
            if (e.OriginalSource is FrameworkElement fe && IsInsideButton(fe)) return;
            if (isQueue) _ = JumpToAsync(item);
            else if (item.CanOpen && item.BrowseId != null) { _opened.Push((item.Title, item.BrowseId)); _ = LoadAsync(); }
            else if (item.CanPlay) _ = PlayAsync(item);
        };
        return grid;
    }

    private static bool IsInsideButton(FrameworkElement element)
    {
        DependencyObject? current = element;
        while (current != null)
        {
            if (current is Button) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static Button IconButton(string glyph, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8),
            Content = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = new SolidColorBrush(Colors.White) },
        };
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private async Task PlayAsync(MusicItem item)
    {
        SetStatus($"재생: {item.Title}");
        if (!await _pear.PlayItemAsync(item)) SetStatus("재생하지 못했어요. " + NotReachable);
    }

    private async Task QueueNextAsync(MusicItem item)
    {
        if (item.VideoId == null) return;
        SetStatus(await _pear.AddToQueueAsync(item.VideoId, playNext: true) ? $"다음 곡으로 넣었어요: {item.Title}" : NotReachable);
    }

    private async Task JumpToAsync(MusicItem item)
    {
        if (item.QueueIndex < 0) return;
        if (await _pear.PlayQueueIndexAsync(item.QueueIndex))
        {
            await Task.Delay(700);
            if (_tab == Tab.Queue && _opened.Count == 0) await LoadAsync();
        }
        else SetStatus(NotReachable);
    }

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        var query = SearchBox.Text;
        if (string.IsNullOrWhiteSpace(query)) return;

        _tab = Tab.Search;
        _opened.Clear();
        UpdateTabStyles();
        ContentPanel.Children.Clear();
        BackButton.Visibility = Visibility.Collapsed;
        SetStatus($"'{query}' 검색 중…");

        _lastSearch = await _pear.SearchAsync(query);
        if (_tab != Tab.Search) return;
        if (_lastSearch == null) { SetStatus(NotReachable); return; }
        await LoadAsync();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_opened.Count > 0) _opened.Pop();
        _ = LoadAsync();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
