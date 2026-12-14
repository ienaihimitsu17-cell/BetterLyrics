using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Flow.Services;

/// <summary>
/// Talks to Pear's local API server (127.0.0.1 only). The first call makes Pear ask "allow Flow?" once;
/// the token it returns is kept in Flow's settings on this PC.
/// </summary>
internal sealed class PearClient
{
    const string ClientId = "Flow";
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly SemaphoreSlim _authLock = new(1, 1);
    DateTime _unreachableUntil;

    string BaseUrl => $"http://127.0.0.1:{FlowSettings.Current.PearPort}";

    public int? LastVolume { get; private set; }

    public async Task<int?> GetVolumeAsync()
    {
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/volume", null);
        if (r is not { IsSuccessStatusCode: true }) return null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("state", out var st) || !st.TryGetDouble(out var v)) return null;
            if (doc.RootElement.TryGetProperty("isMuted", out var m) && m.ValueKind == JsonValueKind.True) return LastVolume = 0;
            if (v <= 0) return null; // Pear says 0 until its player reported a volume once
            return LastVolume = (int)Math.Round(Math.Clamp(v, 0, 100));
        }
        catch (JsonException) { return null; }
    }

    public async Task<bool> SetVolumeAsync(int volume)
    {
        volume = Math.Clamp(volume, 0, 100);
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/volume", JsonSerializer.Serialize(new { volume }));
        if (r is { IsSuccessStatusCode: true }) { LastVolume = volume; return true; }
        return false;
    }

    public async Task<bool?> GetLikedAsync()
    {
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/like-state", null);
        if (r is not { IsSuccessStatusCode: true }) return null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("state", out var s) && s.GetString() == "LIKE";
        }
        catch (Exception) { return null; }
    }

    public async Task<bool> LikeAsync()
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/like", null);
        return r is { IsSuccessStatusCode: true };
    }

    async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, string? json)
    {
        if (DateTime.UtcNow < _unreachableUntil) return null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await TokenAsync();
            if (token == null) return null;
            try
            {
                using var req = new HttpRequestMessage(method, BaseUrl + path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                var res = await _http.SendAsync(req);
                if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    res.Dispose();
                    FlowSettings.Current.PearToken = "";
                    FlowSettings.Save();
                    continue;
                }
                return res;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _unreachableUntil = DateTime.UtcNow.AddSeconds(10);
                return null;
            }
        }
        return null;
    }

    async Task<string?> TokenAsync()
    {
        if (FlowSettings.Current.PearToken is { Length: > 0 } saved) return saved;
        await _authLock.WaitAsync();
        try
        {
            if (FlowSettings.Current.PearToken is { Length: > 0 } again) return again;
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) }; // the user answers Pear's dialog
            using var res = await client.PostAsync($"{BaseUrl}/auth/{ClientId}", null);
            if (!res.IsSuccessStatusCode)
            {
                Log.Write($"Pear refused Flow ({(int)res.StatusCode})");
                _unreachableUntil = DateTime.UtcNow.AddMinutes(1);
                return null;
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var token = doc.RootElement.TryGetProperty("accessToken", out var t) ? t.GetString() : null;
            if (string.IsNullOrEmpty(token)) return null;
            FlowSettings.Current.PearToken = token;
            FlowSettings.Save();
            Log.Write("Pear allowed Flow");
            return token;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _unreachableUntil = DateTime.UtcNow.AddSeconds(15);
            return null;
        }
        finally { _authLock.Release(); }
    }
}
