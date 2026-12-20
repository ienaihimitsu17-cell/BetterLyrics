using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Flow.Music;

namespace Flow.Services;

/// <summary>
/// Talks to Pear's local API server (127.0.0.1 only). The first call makes Pear ask "allow Flow?" once;
/// the token it returns is kept in Flow's settings on this PC.
/// </summary>
internal sealed class PearClient : IPearVolume
{
    public PearConnection Connection { get; } = new();

    const string ClientId = "Flow";
    HttpClient _http = PearTransport.Create(20);
    string? _owner;

    HttpClient Client()
    {
        var owner = FlowSettings.Current.PearOwner;
        if (string.Equals(owner, _owner, StringComparison.OrdinalIgnoreCase)) return _http;
        _http.Dispose(); // pooled sockets are scoped to the issuing installation
        return _http = PearTransport.Create(20, _owner = owner);
    }

    readonly SemaphoreSlim _authLock = new(1, 1);
    // Pear resolves every outstanding search listener with the first IPC reply.
    // Let an issued search finish even if its page has moved on.
    readonly SemaphoreSlim _searchLock = new(1, 1);
    DateTime _unreachableUntil;
    int _connection; // Forget may run while a request or the authorization dialog is in flight

    string BaseUrl => $"http://127.0.0.1:{FlowSettings.Current.PearPort}";

    /// <summary>Null means the request failed. A missing level means Pear answered without a volume.</summary>
    public async Task<(int? Level, bool Muted)?> GetVolumeAsync()
    {
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/volume", null);
        return await ReadVolumeAsync(r);
    }

    // Diagnostic reads must never prompt for auth, invalidate a token or trigger API backoff.
    internal async Task<(int? Level, bool Muted)?> InspectVolumeAsync()
    {
        var token = FlowSettings.Current.PearToken;
        if (string.IsNullOrEmpty(token)) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/v1/volume");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var timeout = new CancellationTokenSource(700);
        using var r = await Client().SendAsync(req, timeout.Token);
        return await ReadVolumeAsync(r);
    }

    static async Task<(int? Level, bool Muted)?> ReadVolumeAsync(HttpResponseMessage? r)
    {
        if (r is not { IsSuccessStatusCode: true }) return null;
        if (r.StatusCode == HttpStatusCode.NoContent) return (null, false);
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var muted = root.TryGetProperty("isMuted", out var m) && m.ValueKind == JsonValueKind.True;
            if (!root.TryGetProperty("state", out var st) || st.ValueKind == JsonValueKind.Null) return (null, muted);
            if (st.ValueKind != JsonValueKind.Number || !st.TryGetDouble(out var v)) return null;
            // Pear's startup placeholder and a deliberately silent player both report zero.
            return ((int)Math.Round(Math.Clamp(v, 0, 100)), muted);
        }
        catch (JsonException) { return null; }
    }

    public async Task<bool> ToggleMuteAsync()
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/toggle-mute", null);
        return r is { IsSuccessStatusCode: true };
    }

    public async Task<bool> SetVolumeAsync(int volume)
    {
        volume = Math.Clamp(volume, 0, 100);
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/volume", JsonSerializer.Serialize(new { volume }));
        return r is { IsSuccessStatusCode: true };
    }

    /// <summary>Opens Pear's Flow-styled sign-in window (personal Pear). True: opened. False: this Pear
    /// has no such window (an older build). Null: Pear did not answer (try again later).</summary>
    public async Task<bool?> OpenLoginAsync(bool chooseAccount, bool light)
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/account/login", JsonSerializer.Serialize(new { chooseAccount, theme = light ? "light" : "dark" }), 10);
        if (r == null) return null;
        if (r.IsSuccessStatusCode) return true;
        return Missing(r) ? false : null;
    }

    /// <summary>Closes the sign-in window (the user chose to do it later).</summary>
    public async Task CloseLoginAsync()
    {
        using var r = await SendAsync(HttpMethod.Delete, "/api/v1/account/login", null, 5);
    }

    // 404/405: the route does not exist in this Pear (older build), as opposed to a timeout or refusal.
    static bool Missing(HttpResponseMessage r) => r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed;

    /// <summary>Whether the sign-in window is still open; null when unknown.</summary>
    public async Task<bool?> LoginWindowOpenAsync()
    {
        if (await GetJsonAsync("/api/v1/account/login") is not { } r) return null;
        return r.TryGetProperty("open", out var o) && o.ValueKind is JsonValueKind.True or JsonValueKind.False ? o.GetBoolean() : null;
    }

    public async Task<bool> LogoutAsync()
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/account/logout", null, 20);
        return r is { IsSuccessStatusCode: true };
    }

    /// <summary>YouTube Music sign-in (personal Pear only). State Unsupported: this Pear has no such
    /// endpoint. Null: Pear did not answer this time.</summary>
    public async Task<PearAccount?> GetAccountAsync()
    {
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/account", null, 10);
        if (r == null) return null;
        if (!r.IsSuccessStatusCode) return Missing(r) ? new PearAccount(AccountState.Unsupported, null, null, null) : null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var state = Str("state") switch { "signed-in" => AccountState.SignedIn, "signed-out" => AccountState.SignedOut, _ => AccountState.Unknown };
            var photo = Str("photo");
            if (photo != null && !photo.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) photo = null;
            return new PearAccount(state, Str("name"), Str("handle"), photo);
        }
        catch (Exception) { return null; }
    }

    public async Task<bool?> GetLikedAsync()
    {
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/like-state", null);
        if (r is not { IsSuccessStatusCode: true }) return null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            // Pear returns null while the player bar has no like button.
            if (!doc.RootElement.TryGetProperty("state", out var s) || s.ValueKind != JsonValueKind.String) return null;
            return s.GetString() switch { "LIKE" => true, "INDIFFERENT" or "DISLIKE" => false, _ => null };
        }
        catch (Exception) { return null; }
    }

    public async Task<bool> LikeAsync()
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/like", null);
        return r is { IsSuccessStatusCode: true };
    }

    // ---- music: what's playing, what's next, search, browse, play ----

    public sealed record SongRef(string VideoId, string Title, string Artist, string? Image, string? PlaylistId, string? Duration = null, string? MediaType = null);

    static SongRef? ReadSong(JsonElement r)
    {
        string? S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var id = S("videoId");
        if (string.IsNullOrEmpty(id)) return null;
        var duration = r.TryGetProperty("songDuration", out var seconds) && seconds.ValueKind == JsonValueKind.Number &&
            seconds.TryGetInt32(out var length) && length > 0 ? length.ToString() : YtMusicParser.FieldText(r, "lengthText");
        var title = S("alternativeTitle");
        return new SongRef(id, ExternalText.Decode(string.IsNullOrWhiteSpace(title) ? S("title") ?? "" : title),
            ExternalText.Decode(S("artist")) ?? YtMusicParser.FieldText(r, "shortBylineText") ?? "", S("imageSrc") ?? YtMusicParser.Thumbnail(r), S("playlistId"), duration, S("mediaType") ?? S("videoType"));
    }

    /// <summary>Pear's own playback clock: whole seconds played and whether it is paused.</summary>
    public async Task<(double ElapsedSeconds, bool Paused, string? Title, string? VideoId)?> ProgressAsync()
    {
        if (await GetJsonAsync("/api/v1/song-info") is not { } r) return null;
        if (!r.TryGetProperty("elapsedSeconds", out var e) || e.ValueKind != JsonValueKind.Number) return null;
        var paused = r.TryGetProperty("isPaused", out var p) && p.ValueKind == JsonValueKind.True;
        var title = r.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        return (e.GetDouble(), paused, ExternalText.Decode(title), ReadSong(r)?.VideoId);
    }

    public async Task<SongRef?> CurrentSongAsync() => await GetJsonAsync("/api/v1/song-info") is { } r ? ReadSong(r) : null;
    public async Task<SongRef?> NextSongAsync() => await GetJsonAsync("/api/v1/queue/next") is { } r ? ReadSong(r) : null;

    public Task<MusicPage?> SearchAsync(string query, string? filterParams = null, CancellationToken ct = default) =>
        SearchSerialAsync(query, filterParams, ct).WaitAsync(ct);

    // Pear broadcasts one untagged IPC result. Let a cancelled caller leave immediately,
    // but drain a search already issued before allowing the next one onto that channel.
    async Task<MusicPage?> SearchSerialAsync(string query, string? filterParams, CancellationToken ct)
    {
        var body = new Dictionary<string, string> { ["query"] = query.Trim() };
        if (!string.IsNullOrEmpty(filterParams)) body["params"] = filterParams;
        await _searchLock.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var reply = await PostJsonAsync("/api/v1/search", body, ct);
            ct.ThrowIfCancellationRequested();
            return reply is { } r ? YtMusicParser.ParsePage(r) : null;
        }
        finally { _searchLock.Release(); }
    }

    public async Task<MusicPage?> BrowseAsync(string browseId, string? browseParams = null, string? continuation = null,
        bool refresh = false, CancellationToken ct = default)
    {
        var body = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(continuation)) body["continuation"] = continuation;
        else body["browseId"] = browseId;
        if (!string.IsNullOrEmpty(browseParams)) body["params"] = browseParams;
        var reply = await PostJsonAsync("/api/v1/browse", body, ct, refresh);
        ct.ThrowIfCancellationRequested();
        return reply is { } r ? YtMusicParser.ParsePage(r, home: browseId == "FEmusic_home") : null;
    }

    /// <summary>Plays a song (with its radio) or a whole playlist/album, like clicking it in YouTube Music.</summary>
    public async Task<bool> PlayAsync(string? videoId, string? playlistId)
    {
        var body = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(videoId)) body["videoId"] = videoId;
        if (!string.IsNullOrEmpty(playlistId)) body["playlistId"] = playlistId;
        if (body.Count == 0) return false;
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/play-item", JsonSerializer.Serialize(body), 10);
        return r is { IsSuccessStatusCode: true };
    }

    // ---- queue (이어서 재생) ----

    public sealed record QueueInfo(List<MusicItem> Items, bool AutoPlaying, List<MusicItem>? Automix, string? Preview);

    public async Task<List<MusicItem>?> QueueAsync(string? videoId = null) => (await QueueInfoAsync(videoId))?.Items;

    public async Task<QueueInfo?> QueueInfoAsync(string? videoId = null)
    {
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/queue", null, 6);
        if (r?.StatusCode == HttpStatusCode.NoContent)
        {
            Log.Write("queue: empty HTTP 204");
            return new([], false, null, null);
        }
        if (r is not { IsSuccessStatusCode: true })
        {
            Log.Write($"queue: no data HTTP {(int?)r?.StatusCode}");
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var items = YtMusicParser.ParseQueue(root, videoId);
            var cur = items.FindIndex(i => i.IsCurrent);
            var enabled = root.TryGetProperty("autoPlaying", out var auto) && auto.ValueKind == JsonValueKind.True;
            var mix = enabled && root.TryGetProperty("automixItems", out var rows) && rows.ValueKind == JsonValueKind.Array
                ? YtMusicParser.QueueRows(rows, null, strict: false) : null;
            Log.Write($"queue: raw={root.GetProperty("items").GetArrayLength()} parsed={items.Count} current={cur} " +
                $"autoPlaying={enabled} " +
                $"continuation={root.TryGetProperty("continuation", out var more) && more.ValueKind == JsonValueKind.String}");
            return new(items, enabled, mix, enabled && mix == null ? YtMusicParser.AutomixId(root) : null);
        }
        catch (JsonException) { Log.Write("queue: unexpected response"); return null; }
    }

    public async Task<bool> PlayQueueIndexAsync(int index)
    {
        using var r = await SendAsync(HttpMethod.Patch, "/api/v1/queue", JsonSerializer.Serialize(new Dictionary<string, int> { ["index"] = index }));
        return r is { IsSuccessStatusCode: true };
    }

    public async Task<bool> MoveInQueueAsync(int from, int to)
    {
        using var r = await SendAsync(HttpMethod.Patch, $"/api/v1/queue/{from}", JsonSerializer.Serialize(new Dictionary<string, int> { ["toIndex"] = to }));
        return r is { IsSuccessStatusCode: true };
    }

    public async Task<bool> RemoveFromQueueAsync(int index)
    {
        using var r = await SendAsync(HttpMethod.Delete, $"/api/v1/queue/{index}", null);
        return r is { IsSuccessStatusCode: true };
    }

    public async Task<bool> ClearQueueAsync()
    {
        using var r = await SendAsync(HttpMethod.Delete, "/api/v1/queue", null);
        return r is { IsSuccessStatusCode: true };
    }

    public async Task<bool> ShuffleAsync()
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/shuffle", null);
        return r is { IsSuccessStatusCode: true };
    }

    public async Task<bool> AddToQueueAsync(string videoId)
    {
        var body = JsonSerializer.Serialize(new { videoId, insertPosition = "INSERT_AT_END" });
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/queue", body);
        return r is { IsSuccessStatusCode: true };
    }

    // Share the small fields, not the entire signed-in watch page.
    public sealed record WatchInfo(string? Related, string? Artist, string? Lyrics, string? Preview, bool Direct = false);

    public async Task<WatchInfo?> WatchNextAsync(string videoId)
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/watch-next", JsonSerializer.Serialize(new { videoId }), 15);
        if (r?.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return new(null, null, null, null, Direct: true);
        if (r is not { IsSuccessStatusCode: true }) return null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var (related, artist) = YtMusicParser.ParseWatchNext(root);
            return new(related, artist, Lyrics.YouTubeMusicSource.LyricsTab(root), YtMusicParser.AutomixId(root));
        }
        catch (JsonException) { return null; }
    }

    public async Task<List<MusicItem>> RadioAsync(string videoId, string playlistId, bool direct, CancellationToken ct)
    {
        JsonElement? next;
        if (direct) next = await Lyrics.YouTubeMusicSource.RadioAsync(videoId, playlistId, ct);
        else
        {
            var body = JsonSerializer.Serialize(new { videoId, playlistId });
            using var r = await SendAsync(HttpMethod.Post, "/api/v1/watch-next", body, 8, ct);
            if (r is not { IsSuccessStatusCode: true }) return [];
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            return YtMusicParser.RadioRows(doc.RootElement);
        }
        return next is { } root ? YtMusicParser.RadioRows(root) : [];
    }

    /// <summary>A YouTube Music page as Pear's signed-in app gets it, unparsed (used for the lyrics page).</summary>
    public Task<JsonElement?> BrowseRawAsync(string browseId) => PostJsonAsync("/api/v1/browse", new Dictionary<string, string> { ["browseId"] = browseId });

    /// <summary>The id of the song's lyrics page in YouTube Music ("MPLYt…"), or null when it has none.</summary>
    public async Task<string?> LyricsPageIdAsync(string videoId) =>
        await PostJsonAsync("/api/v1/watch-next", new Dictionary<string, string> { ["videoId"] = videoId }) is { } r ? Lyrics.YouTubeMusicSource.LyricsTab(r) : null;

    /// <summary>Asks Pear to quit (used when "Flow와 같이 켜고 끄기" is on).</summary>
    public async Task QuitAsync()
    {
        using var r = await SendAsync(HttpMethod.Post, "/api/v1/quit", null, 2);
    }

    /// <summary>Round trip time to Pear's API, or null when it doesn't answer.</summary>
    public async Task<int?> PingAsync()
    {
        _unreachableUntil = DateTime.MinValue;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var r = await SendAsync(HttpMethod.Get, "/api/v1/volume", null, 3);
        return r is { IsSuccessStatusCode: true } ? (int)sw.ElapsedMilliseconds : null;
    }

    // Explicit retries only. A valid token survives a network failure. An
    // authorization refusal must not cause three consecutive permission dialogs.
    internal async Task ReconnectAsync(Func<bool> cancelled, Func<int, Task>? delay = null)
    {
        if (Connection.Current == PearState.AccessDenied) Forget();
        var generation = _connection;
        foreach (var wait in new[] { 0, 1000, 3000 })
        {
            if (wait != 0) await (delay?.Invoke(wait) ?? Task.Delay(wait));
            if (generation != _connection || cancelled() || Connection.Current is
                PearState.Stopped or PearState.NotInstalled or PearState.ApiDisabled or PearState.AccessDenied) return;
            if (wait != 0 && Connection.Current == PearState.Connected) return;
            if (await PingAsync() != null) return;
        }
    }

    // Probe the new endpoint separately. A failed attempt must not erase
    // the working token or persist an unverified port during an auto-save.
    internal async Task<bool> ChangePortAsync(int port, Func<bool> cancelled)
    {
        if (port is < 1 or > 65535) return false;
        var generation = _connection;
        var url = $"http://127.0.0.1:{port}";
        using var auth = PearTransport.Create(120);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/auth/{ClientId}");
        using var res = await auth.SendAsync(request);
        if (!res.IsSuccessStatusCode || cancelled() || generation != _connection) return false;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("accessToken").GetString();
        if (string.IsNullOrEmpty(token) || !request.Options.TryGetValue(PearTransport.OwnerPath, out var owner)) return false;
        using var probe = PearTransport.Create(5, owner);
        probe.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var reply = await probe.GetAsync(url + "/api/v1/volume");
        if (!reply.IsSuccessStatusCode || cancelled() || generation != _connection) return false;
        ++_connection;
        _unreachableUntil = DateTime.MinValue;
        var settings = FlowSettings.Current;
        settings.PearPort = port;
        settings.PearOwner = owner;
        settings.PearToken = token;
        FlowSettings.Save();
        Connection.RefreshProcess();
        Connection.Response(reply.StatusCode, healthCheck: true);
        return true;
    }

    /// <summary>Forgets the access token so Pear asks to allow Flow again.</summary>
    public void Forget()
    {
        _connection++;
        Connection.RefreshProcess();
        FlowSettings.Current.PearToken = "";
        FlowSettings.Save();
        _unreachableUntil = DateTime.MinValue;
    }

    /// <summary>True when YouTube Music answers with the user's liked songs (signed in).</summary>
    public async Task<bool?> SignedInAsync()
    {
        var page = await BrowseAsync("VLLM");
        if (page == null) return null;
        // An empty likes playlist is also valid for a signed-in account.
        return page.Shelves.Any(s => s.Items.Count > 0) ? true : null;
    }

    async Task<JsonElement?> GetJsonAsync(string path)
    {
        using var r = await SendAsync(HttpMethod.Get, path, null, 5);
        if (r is not { IsSuccessStatusCode: true } || r.StatusCode == HttpStatusCode.NoContent) return null;
        try { using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    async Task<JsonElement?> PostJsonAsync(string path, Dictionary<string, string> body, CancellationToken beforeSend = default, bool refresh = false)
    {
        using var r = await SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body), 15,
            refresh ? beforeSend : default, beforeSend, noCache: refresh);
        if (r is not { IsSuccessStatusCode: true }) return null;
        try { using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, string? json, double timeoutSeconds = 3, CancellationToken ct = default, CancellationToken beforeSend = default, bool noCache = false)
    {
        if (DateTime.UtcNow < _unreachableUntil) return null;
        var connection = _connection;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            beforeSend.ThrowIfCancellationRequested();
            var token = await TokenAsync(connection, beforeSend).WaitAsync(beforeSend);
            beforeSend.ThrowIfCancellationRequested();
            if (ct.IsCancellationRequested || connection != _connection || token == null) return null;
            var revision = Connection.Revision;
            try
            {
                using var req = new HttpRequestMessage(method, BaseUrl + path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (noCache) req.Headers.CacheControl = new() { NoCache = true };
                if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                var sent = Environment.TickCount64;
                var res = await Client().SendAsync(req, cts.Token);
                if (connection != _connection) { res.Dispose(); return null; }
                if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    res.Dispose();
                    if (FlowSettings.Current.PearToken != token) continue;
                    FlowSettings.Current.PearToken = "";
                    FlowSettings.Save();
                    continue;
                }
                var health = path == "/api/v1/volume" && method == HttpMethod.Get;
                if (res.IsSuccessStatusCode || revision == Connection.Revision)
                    Connection.Response(res.StatusCode, health, health ? (int)(Environment.TickCount64 - sent) : null);
                return res;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (ct.IsCancellationRequested) return null;
                // A stalled search or browse IPC says nothing about playback controls.
                if (connection == _connection && revision == Connection.Revision)
                {
                    if (ex.GetBaseException() is PearTransport.Rejected rejection)
                    {
                        if (rejection.Changed && attempt == 0)
                        {
                            if (FlowSettings.Current.PearToken == token) FlowSettings.Current.PearToken = "";
                            continue; // ask the newly discovered installation for its own token
                        }
                        Connection.Response(HttpStatusCode.Forbidden);
                        _unreachableUntil = DateTime.UtcNow.AddSeconds(2);
                        return null;
                    }
                    var refused = ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError };
                    if (refused) _unreachableUntil = DateTime.UtcNow.AddSeconds(1);
                    if (refused || (path == "/api/v1/volume" && method == HttpMethod.Get)) Connection.Failed(revision);
                }
                return null;
            }
        }
        return null;
    }

    async Task<string?> TokenAsync(int connection, CancellationToken waiting)
    {
        if (FlowSettings.Current.PearToken is { Length: > 0 } saved) return saved;
        await _authLock.WaitAsync(waiting);
        var revision = Connection.Revision;
        try
        {
            if (connection != _connection) return null;
            if (FlowSettings.Current.PearToken is { Length: > 0 } again) return again;
            if (DateTime.UtcNow < _unreachableUntil) return null;
            Connection.Authorizing();
            revision = Connection.Revision;
            using var client = PearTransport.Create(120); // the user answers Pear's dialog
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/auth/{ClientId}");
            using var res = await client.SendAsync(request);
            if (connection != _connection) return null;
            if (!res.IsSuccessStatusCode)
            {
                Connection.Response(res.StatusCode, healthCheck: true);
                Log.Write($"Pear refused Flow ({(int)res.StatusCode})");
                _unreachableUntil = DateTime.UtcNow.AddMinutes(1);
                return null;
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var token = doc.RootElement.TryGetProperty("accessToken", out var t) ? t.GetString() : null;
            if (connection != _connection) return null;
            if (string.IsNullOrEmpty(token)) { Connection.Failed(revision); return null; }
            request.Options.TryGetValue(PearTransport.OwnerPath, out var owner);
            FlowSettings.Current.PearOwner = owner;
            FlowSettings.Current.PearToken = token;
            FlowSettings.Save();
            Log.Write("Pear allowed Flow");
            return token;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (connection == _connection)
            {
                if (revision == Connection.Revision && ex.GetBaseException() is PearTransport.Rejected)
                    Connection.Response(HttpStatusCode.Forbidden);
                else Connection.Failed(revision);
                _unreachableUntil = DateTime.UtcNow.AddSeconds(2);
            }
            return null;
        }
        finally { _authLock.Release(); }
    }
}

internal enum AccountState { Unknown, SignedOut, SignedIn, Unsupported }

/// <summary>Who is signed in to YouTube Music inside Pear (name, @handle and picture only).</summary>
internal sealed record PearAccount(AccountState State, string? Name, string? Handle, string? Photo);
