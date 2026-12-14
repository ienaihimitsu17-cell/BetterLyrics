using BetterLyrics.Core.Interfaces.Services;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Controls.Flow;

/// <summary>
/// What every Flow surface (widget, mode menu, settings preview) shows about the playing song:
/// cover, blurred cover, album colours, next song, like state and volume. One shared instance so
/// the album art is decoded once and all surfaces change together.
/// </summary>
internal sealed class FlowState
{
    private static FlowState? _instance;
    public static FlowState Instance => _instance ??= new FlowState();

    private readonly IGsmtcService _gsmtc = Ioc.Default.GetRequiredService<IGsmtcService>();
    private readonly IPearApiService _pear = Ioc.Default.GetRequiredService<IPearApiService>();
    private readonly ISettingsService _settings = Ioc.Default.GetRequiredService<ISettingsService>();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    private byte[]? _artBytes;
    private string _songKey = "\u0002";
    private int _blur = -1;
    private int _users;

    /// <summary>Song, art, palette, next song or like state changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Style, blur, transparency or corner radius setting changed.</summary>
    public event EventHandler? StyleChanged;

    public ImageSource? Art { get; private set; }
    public ImageSource? BlurredArt { get; private set; }
    public AlbumPalette Palette { get; private set; } = AlbumPalette.Default;
    public string NextSong { get; private set; } = string.Empty;
    public bool Liked { get; private set; }
    public int Volume { get; private set; } = 66;

    public string Title => _gsmtc.CurrentSongInfo?.Title ?? string.Empty;
    public string Artist => _gsmtc.CurrentSongInfo?.Artist ?? string.Empty;
    public bool IsPlaying => _gsmtc.CurrentIsPlaying;
    public double Duration => _gsmtc.CurrentSongInfo?.Duration ?? 0;
    public double Position => _gsmtc.EstimatedPosition.TotalSeconds;

    public FlowStyleKind Style => FlowStyles.Kind(_settings.AppSettings.FlowStyle);
    public FlowTokens Tokens => FlowStyles.Tokens(Style, Palette);
    public double Radius => Math.Clamp(_settings.AppSettings.FlowCornerRadius, 0, 40);
    public double BackgroundOpacity => 1 - Math.Clamp(_settings.AppSettings.FlowTransparencyPercent, 0, 90) / 100.0;

    private FlowState()
    {
        _timer.Tick += (_, _) => Tick();
        _settings.AppSettings.PropertyChanged += OnSettingsChanged;
    }

    /// <summary>Starts updates while at least one surface is shown.</summary>
    public void Attach()
    {
        _users++;
        if (_users == 1)
        {
            _timer.Start();
            Tick();
            _ = RefreshVolumeAsync();
        }
    }

    public void Detach()
    {
        _users = Math.Max(0, _users - 1);
        if (_users == 0) _timer.Stop();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(_settings.AppSettings.FlowBlurPercent):
                _blur = -1;
                _ = RefreshArtAsync(force: true);
                StyleChanged?.Invoke(this, EventArgs.Empty);
                break;
            case nameof(_settings.AppSettings.FlowStyle):
            case nameof(_settings.AppSettings.FlowTransparencyPercent):
            case nameof(_settings.AppSettings.FlowCornerRadius):
                StyleChanged?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void Tick()
    {
        var song = _gsmtc.CurrentSongInfo;
        var key = song == null ? string.Empty : $"{song.Title}\u0001{song.Artist}";
        if (key != _songKey)
        {
            _songKey = key;
            NextSong = string.Empty;
            Liked = false;
            Changed?.Invoke(this, EventArgs.Empty);
            _ = RefreshSongExtrasAsync(key);
        }
        if (!ReferenceEquals(_gsmtc.AlbumArtBytes, _artBytes)) _ = RefreshArtAsync(force: false);
    }

    private async Task RefreshArtAsync(bool force)
    {
        var bytes = _gsmtc.AlbumArtBytes;
        if (!force && ReferenceEquals(bytes, _artBytes)) return;
        var artChanged = !ReferenceEquals(bytes, _artBytes);
        _artBytes = bytes;
        var blur = _settings.AppSettings.FlowBlurPercent;

        if (artChanged || Art == null)
        {
            var art = await FlowStyles.ArtAsync(bytes, 256);
            var palette = await AlbumPalette.FromImageAsync(bytes);
            if (!ReferenceEquals(bytes, _artBytes)) return;
            Art = art;
            Palette = palette;
        }
        if (artChanged || blur != _blur)
        {
            var blurred = await FlowStyles.BlurredArtAsync(bytes, blur);
            if (!ReferenceEquals(bytes, _artBytes)) return;
            BlurredArt = blurred;
            _blur = blur;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task RefreshSongExtrasAsync(string key)
    {
        try
        {
            var likeTask = _pear.GetLikeStateAsync();
            var queueTask = _pear.GetQueueAsync();
            var like = await likeTask;
            var queue = await queueTask;
            if (key != _songKey) return;
            Liked = like == "LIKE";
            var index = queue?.FindIndex(q => q.IsCurrent) ?? -1;
            var next = queue != null && index >= 0 && index + 1 < queue.Count ? queue[index + 1] : null;
            NextSong = next == null ? string.Empty
                : string.IsNullOrEmpty(next.Artist) ? next.Title : $"{next.Title} · {next.Artist}";
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // Pear not running: the widget simply shows no next song.
        }
    }

    public async Task ToggleLikeAsync()
    {
        if (!await _pear.LikeAsync()) return;
        var state = await _pear.GetLikeStateAsync();
        Liked = state == "LIKE";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshVolumeAsync()
    {
        if (await _pear.GetVolumeAsync() is int volume)
        {
            Volume = Math.Clamp(volume, 0, 100);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private int _pendingVolume = -1;
    private bool _sendingVolume;

    /// <summary>Changes Pear's volume (wheel). Shown at once; sent to Pear without piling up requests.</summary>
    public void NudgeVolume(int delta)
    {
        Volume = Math.Clamp(Volume + delta, 0, 100);
        Changed?.Invoke(this, EventArgs.Empty);
        _pendingVolume = Volume;
        if (!_sendingVolume) _ = SendVolumeAsync();
    }

    private async Task SendVolumeAsync()
    {
        _sendingVolume = true;
        try
        {
            while (_pendingVolume >= 0)
            {
                var value = _pendingVolume;
                _pendingVolume = -1;
                await _pear.SetVolumeAsync(value);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            _sendingVolume = false;
        }
    }

    public Task TogglePlayAsync() => IsPlaying ? _gsmtc.PauseAsync() : _gsmtc.PlayAsync();
    public Task PreviousAsync() => _gsmtc.PreviousAsync();
    public Task NextAsync() => _gsmtc.NextAsync();
    public Task SeekAsync(double seconds) => _gsmtc.ChangePositionAsync(seconds);

    public System.Collections.Generic.IList<global::BetterLyrics.Core.Models.Lyrics.LyricsLine>? Lines => _gsmtc.CurrentLyricsData?.LyricsLines;

    public static string Clock(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }
}
