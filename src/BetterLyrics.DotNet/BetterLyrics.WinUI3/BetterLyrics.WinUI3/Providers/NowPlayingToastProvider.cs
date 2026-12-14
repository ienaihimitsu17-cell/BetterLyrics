using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models;
using BetterLyrics.WinUI3.Views;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Windowing;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Providers;

/// <summary>
/// Singleton Provider
/// </summary>
public class NowPlayingToastProvider : INowPlayingToastProvider
{
    private readonly ISettingsService _settingsService = Ioc.Default.GetRequiredService<ISettingsService>();
    private readonly IAppUIThreadProvider _appUIThreadProvider = Ioc.Default.GetRequiredService<IAppUIThreadProvider>();

    private bool _isInitialized;

    public void Initialize()
    {
        // Flow cards are created on first use (see ShowAsync).
        _isInitialized = true;
    }

    private readonly List<FlowToastWindow> _flowWindows = [];

    /// <summary>
    /// Shows the Flow song card (mockup 상세 2). During a fullscreen game it goes to another monitor's corner.
    /// </summary>
    public async Task ShowAsync(SongInfo song, byte[]? albumArtBytes)
    {
        var art = await FlowArtAsync(albumArtBytes);
        _appUIThreadProvider.Execute(() =>
        {
            var general = _settingsService.AppSettings.GeneralSettings;
            var corner = general.NowPlayingNotificationCorner;
            var displays = DisplayArea.FindAll();
            var targets = new List<DisplayArea>();
            var game = Services.AutoModeService.Instance.FullscreenMonitor;
            if (game is { } g)
            {
                for (var i = 0; i < displays.Count; i++)
                {
                    var b = displays[i].OuterBounds;
                    var overlaps = b.X < g.X + g.Width && g.X < b.X + b.Width && b.Y < g.Y + g.Height && g.Y < b.Y + b.Height;
                    if (!overlaps) { targets.Add(displays[i]); break; }
                }
                if (targets.Count == 0) return; // single monitor with a game on it: stay out of the way
            }
            else if (general.NowPlayingNotificationAllMonitors)
            {
                for (var i = 0; i < displays.Count; i++) targets.Add(displays[i]);
            }
            else
            {
                targets.Add(DisplayArea.Primary);
            }

            while (_flowWindows.Count < targets.Count) _flowWindows.Add(new FlowToastWindow());
            for (var i = 0; i < targets.Count; i++)
                _flowWindows[i].ShowCard(targets[i].WorkArea, corner, song.Title, song.Artist, art);
        });
    }

    private static async Task<Microsoft.UI.Xaml.Media.ImageSource?> FlowArtAsync(byte[]? bytes)
    {
        var tcs = new TaskCompletionSource<Microsoft.UI.Xaml.Media.ImageSource?>();
        Ioc.Default.GetRequiredService<IAppUIThreadProvider>().Execute(async () =>
        {
            try { tcs.TrySetResult(await Controls.Flow.FlowStyles.ArtAsync(bytes, 96)); }
            catch (System.Exception) { tcs.TrySetResult(null); }
        });
        return await tcs.Task;
    }
}
