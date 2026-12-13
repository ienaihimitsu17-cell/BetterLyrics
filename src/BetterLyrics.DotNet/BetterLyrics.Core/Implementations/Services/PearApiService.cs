using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Music;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BetterLyrics.Core.Implementations.Services;

public class PearApiService : IPearApiService
{
    private const string ClientId = "BetterLyrics";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<PearApiService> _logger;
    private readonly SemaphoreSlim _authLock = new(1, 1);
    private DateTime _unreachableUntil = DateTime.MinValue;

    public PearApiService(IHttpClientFactory httpClientFactory, ISettingsService settingsService, ILogger<PearApiService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settingsService = settingsService;
        _logger = logger;
    }

    private string BaseUrl => $"http://127.0.0.1:{_settingsService.AppSettings.PearApiPort}";

    public bool IsPearProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return false;
        return provider.Contains("th-ch.youtube-music", StringComparison.OrdinalIgnoreCase)
            || provider.Contains("pear", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("YouTube Music.exe", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<int?> GetVolumeAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/volume", null, cancellationToken);
        if (response is not { IsSuccessStatusCode: true }) return null;

        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (doc.RootElement.TryGetProperty("state", out var state) && state.TryGetDouble(out var value))
            {
                var isMuted = doc.RootElement.TryGetProperty("isMuted", out var muted) && muted.ValueKind == JsonValueKind.True;
                if (isMuted) return 0;
                // Pear answers {state: 0} until its player has reported a volume once (e.g. the API
                // server was switched on after launch); treat that as unknown rather than silent.
                if (value <= 0) return null;
                return (int)Math.Round(Math.Clamp(value, 0, 100));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected volume response from Pear");
        }
        return null;
    }

    public async Task<bool> SetVolumeAsync(int volume, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, int> { ["volume"] = Math.Clamp(volume, 0, 100) });
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/volume", body, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<bool> LikeAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/like", null, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<List<MusicShelf>?> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var root = await PostForJsonAsync("/api/v1/search", new Dictionary<string, string> { ["query"] = query.Trim() }, cancellationToken);
        return root is { } r ? YtMusicParser.ParseShelves(r) : null;
    }

    public async Task<List<MusicShelf>?> BrowseAsync(string browseId, CancellationToken cancellationToken = default)
    {
        var root = await PostForJsonAsync("/api/v1/browse", new Dictionary<string, string> { ["browseId"] = browseId }, cancellationToken);
        return root is { } r ? YtMusicParser.ParseShelves(r) : null;
    }

    public async Task<List<MusicItem>?> GetQueueAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/queue", null, cancellationToken);
        if (response is null) return null;
        if (response.StatusCode == HttpStatusCode.NoContent) return [];
        if (!response.IsSuccessStatusCode) return null;

        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return YtMusicParser.ParseQueue(doc.RootElement);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Unexpected queue response from Pear");
            return null;
        }
    }

    public async Task<bool> PlayItemAsync(MusicItem item, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, string>();
        if (item.VideoId != null) body["videoId"] = item.VideoId;
        if (item.PlaylistId != null) body["playlistId"] = item.PlaylistId;
        if (body.Count == 0) return false;

        using var response = await SendAsync(HttpMethod.Post, "/api/v1/play-item", JsonSerializer.Serialize(body), cancellationToken);
        if (response is { IsSuccessStatusCode: true }) return true;

        // Older (upstream) Pear without play-item: queue the song right after the current one and skip to it.
        if (item.VideoId != null && response is { StatusCode: HttpStatusCode.NotFound })
        {
            if (!await AddToQueueAsync(item.VideoId, true, cancellationToken)) return false;
            using var next = await SendAsync(HttpMethod.Post, "/api/v1/next", null, cancellationToken);
            return next is { IsSuccessStatusCode: true };
        }
        return false;
    }

    public async Task<bool> AddToQueueAsync(string videoId, bool playNext, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["videoId"] = videoId,
            ["insertPosition"] = playNext ? "INSERT_AFTER_CURRENT_VIDEO" : "INSERT_AT_END",
        });
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/queue", body, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<bool> PlayQueueIndexAsync(int index, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, int> { ["index"] = index });
        using var response = await SendAsync(HttpMethod.Patch, "/api/v1/queue", body, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<MusicPage?> SearchPageAsync(string query, string? filterParams = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return new MusicPage();
        var body = new Dictionary<string, string> { ["query"] = query.Trim() };
        if (!string.IsNullOrEmpty(filterParams)) body["params"] = filterParams;
        var root = await PostForJsonAsync("/api/v1/search", body, cancellationToken);
        return root is { } r ? YtMusicParser.ParsePage(r) : null;
    }

    public async Task<MusicPage?> BrowsePageAsync(string browseId, string? browseParams = null, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, string> { ["browseId"] = browseId };
        if (!string.IsNullOrEmpty(browseParams)) body["params"] = browseParams;
        var root = await PostForJsonAsync("/api/v1/browse", body, cancellationToken);
        return root is { } r ? YtMusicParser.ParsePage(r) : null;
    }

    public async Task<MusicPage?> BrowseContinuationAsync(string continuation, CancellationToken cancellationToken = default)
    {
        var root = await PostForJsonAsync("/api/v1/browse", new Dictionary<string, string> { ["continuation"] = continuation }, cancellationToken);
        return root is { } r ? YtMusicParser.ParsePage(r) : null;
    }

    public async Task<(string? RelatedBrowseId, string? ArtistBrowseId)?> WatchNextAsync(string videoId, CancellationToken cancellationToken = default)
    {
        var root = await PostForJsonAsync("/api/v1/watch-next", new Dictionary<string, string> { ["videoId"] = videoId }, cancellationToken);
        return root is { } r ? YtMusicParser.ParseWatchNext(r) : null;
    }

    public async Task<bool> RunAsync(MusicAction action, CancellationToken cancellationToken = default)
    {
        if (!action.CanRun) return false;
        var body = new Dictionary<string, string>();
        if (action.VideoId != null) body["videoId"] = action.VideoId;
        if (action.PlaylistId != null) body["playlistId"] = action.PlaylistId;
        if (action.Params != null) body["params"] = action.Params;
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/play-item", JsonSerializer.Serialize(body), cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<bool> MoveInQueueAsync(int fromIndex, int toIndex, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, int> { ["toIndex"] = toIndex });
        using var response = await SendAsync(HttpMethod.Patch, $"/api/v1/queue/{fromIndex}", body, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<bool?> GetAutoPlayingAsync(CancellationToken cancellationToken = default)
    {
        var root = await GetForJsonAsync("/api/v1/queue", cancellationToken);
        return root is { } r && r.TryGetProperty("autoPlaying", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? a.GetBoolean() : null;
    }

    public async Task<List<QueueChip>?> GetQueueChipsAsync(CancellationToken cancellationToken = default)
    {
        var root = await GetForJsonAsync("/api/v1/queue-chips", cancellationToken);
        if (root is not { } r || !r.TryGetProperty("chips", out var chips) || chips.ValueKind != JsonValueKind.Array) return null;
        var result = new List<QueueChip>();
        foreach (var c in chips.EnumerateArray())
        {
            var text = c.TryGetProperty("text", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(text)) continue;
            result.Add(new QueueChip(text, c.TryGetProperty("selected", out var sel) && sel.ValueKind == JsonValueKind.True));
        }
        return result;
    }

    public async Task<bool> SelectQueueChipAsync(int index, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, int> { ["index"] = index });
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/queue-chips", body, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public Task<bool> PreviousAsync(CancellationToken cancellationToken = default) => PostAsync("/api/v1/previous", cancellationToken);

    public Task<bool> NextAsync(CancellationToken cancellationToken = default) => PostAsync("/api/v1/next", cancellationToken);

    public Task<bool> TogglePlayAsync(CancellationToken cancellationToken = default) => PostAsync("/api/v1/toggle-play", cancellationToken);

    public Task<bool> ShuffleAsync(CancellationToken cancellationToken = default) => PostAsync("/api/v1/shuffle", cancellationToken);

    public async Task<bool> SeekAsync(double seconds, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, double> { ["seconds"] = Math.Max(0, seconds) });
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/seek-to", body, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<string?> GetLikeStateAsync(CancellationToken cancellationToken = default)
    {
        var root = await GetForJsonAsync("/api/v1/like-state", cancellationToken);
        return root is { } r && r.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
    }

    public async Task<string?> GetCurrentVideoIdAsync(CancellationToken cancellationToken = default)
    {
        var root = await GetForJsonAsync("/api/v1/song", cancellationToken);
        return root is { } r && r.TryGetProperty("videoId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
    }

    private async Task<bool> PostAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, null, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    private async Task<JsonElement?> GetForJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response is not { IsSuccessStatusCode: true } || response.StatusCode == HttpStatusCode.NoContent) return null;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Unexpected response from Pear for {Path}", path);
            return null;
        }
    }

    public async Task<bool> QuitAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/quit", null, cancellationToken).ConfigureAwait(false);
        return response is { IsSuccessStatusCode: true };
    }

    private async Task<JsonElement?> PostForJsonAsync(string path, Dictionary<string, string> body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body), cancellationToken, TimeSpan.FromSeconds(15));
        if (response is not { IsSuccessStatusCode: true }) return null;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Unexpected response from Pear for {Path}", path);
            return null;
        }
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, string? jsonBody, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        // Don't hammer a closed port (Pear not running / plugin off) on every volume refresh.
        if (DateTime.UtcNow < _unreachableUntil) return null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetTokenAsync(cancellationToken);
            if (token == null) return null;

            try
            {
                using var request = new HttpRequestMessage(method, BaseUrl + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (jsonBody != null) request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                var response = await CreateClient(timeout).SendAsync(request, cancellationToken);
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    response.Dispose();
                    _settingsService.AppSettings.PearApiToken = string.Empty; // secret changed in Pear; ask again
                    continue;
                }
                return response;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _unreachableUntil = DateTime.UtcNow.AddSeconds(15);
                _logger.LogDebug(ex, "Pear API server not reachable at {Url}", BaseUrl);
                return null;
            }
        }
        return null;
    }

    private async Task<string?> GetTokenAsync(CancellationToken cancellationToken)
    {
        var saved = _settingsService.AppSettings.PearApiToken;
        if (!string.IsNullOrEmpty(saved)) return saved;

        await _authLock.WaitAsync(cancellationToken);
        try
        {
            saved = _settingsService.AppSettings.PearApiToken;
            if (!string.IsNullOrEmpty(saved)) return saved;

            // The first request makes Pear show an "allow BetterLyrics?" dialog; after that it's remembered.
            using var client = CreateClient(TimeSpan.FromMinutes(2));
            using var response = await client.PostAsync($"{BaseUrl}/auth/{ClientId}", null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Pear API authorization was refused ({Status})", response.StatusCode);
                _unreachableUntil = DateTime.UtcNow.AddMinutes(1);
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var token = doc.RootElement.TryGetProperty("accessToken", out var t) ? t.GetString() : null;
            if (string.IsNullOrEmpty(token)) return null;

            _settingsService.AppSettings.PearApiToken = token;
            return token;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _unreachableUntil = DateTime.UtcNow.AddSeconds(15);
            _logger.LogDebug(ex, "Pear API authorization failed");
            return null;
        }
        finally
        {
            _authLock.Release();
        }
    }

    private HttpClient CreateClient(TimeSpan? timeout = null)
    {
        var client = _httpClientFactory.CreateClient(nameof(PearApiService));
        client.Timeout = timeout ?? TimeSpan.FromSeconds(3);
        return client;
    }
}
