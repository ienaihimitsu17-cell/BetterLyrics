using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Flow.Services;

/// <summary>
/// 폰으로 조작: a small HTTP/1.1 server on the home network for the phone page (ui/remote.html).
/// Only phones on a private network can reach it, only a paired phone (its key in an HttpOnly,
/// SameSite=Strict cookie) can use it, and it accepts only the commands Flow hands it
/// (<see cref="Message"/> is filtered by FlowApp). Pear itself stays on 127.0.0.1.
/// </summary>
internal sealed class RemoteServer : IDisposable
{
    const int MaxHeader = 16 * 1024, MaxBody = 64 * 1024, MaxConnections = 48, MaxClients = 8;
    const string Cookie = "flowkey";

    readonly string _ui, _art;
    readonly CancellationTokenSource _cts = new();
    volatile Dictionary<string, string> _keys = new(); // key hash → device id (swapped whole, never edited)
    readonly ConcurrentDictionary<Client, byte> _clients = new();
    readonly ConcurrentDictionary<string, (int Count, DateTime Since)> _pairTries = new();
    TcpListener? _listener;
    int _connections;
    volatile string? _pairCode;
    DateTime _pairUntil;

    public int Port { get; private set; }

    /// <summary>A phone sent a command (device id, type, message). Raised on a worker thread.</summary>
    public Action<string, string, JsonElement>? Message;
    /// <summary>A phone paired (id, name, key hash); a phone that was already paired keeps its id. Raised on a worker thread.</summary>
    public Action<string, string, string>? Paired;
    /// <summary>How many phones may be paired at once.</summary>
    public const int MaxDevices = 12;
    /// <summary>A phone connected for live updates: send it the current state. Raised on a worker thread.</summary>
    public Action<string>? Connected;
    /// <summary>A paired phone was seen (id).</summary>
    public Action<string>? Seen;

    /// <summary>A phone connected or left (for the list in the main menu).</summary>
    public Action? Changed;

    public RemoteServer(string uiFolder, string artFolder) { _ui = uiFolder; _art = artFolder; }

    public bool HasClients => !_clients.IsEmpty;
    public IEnumerable<string> ConnectedDevices => _clients.Keys.Select(c => c.Device).Distinct();

    /// <summary>Listens on <paramref name="port"/>, or a nearby free one. False if nothing could be opened.</summary>
    public bool Start(int port)
    {
        foreach (var p in new[] { port }.Concat(Enumerable.Range(47213, 40)).Distinct())
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, p);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start(64);
                _listener = listener;
                Port = p;
                _ = AcceptLoopAsync(listener, _cts.Token);
                return true;
            }
            catch (SocketException) { }
        }
        return false;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var c in _clients.Keys) c.Close();
        _clients.Clear();
    }

    // ------------------------------------------------------------------ keys and pairing
    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    readonly object _keyGate = new();

    public void SetKeys(IEnumerable<(string Id, string KeyHash)> devices)
    {
        lock (_keyGate)
        {
            var keys = new Dictionary<string, string>();
            foreach (var (id, hash) in devices) keys[hash] = id;
            _keys = keys;
        }
        // A removed phone stops at once.
        var ids = _keys.Values.ToHashSet();
        foreach (var c in _clients.Keys.Where(c => !ids.Contains(c.Device))) c.Close();
    }

    void AddKey(string hash, string id, string? replaces)
    {
        lock (_keyGate)
        {
            var keys = new Dictionary<string, string>(_keys);
            if (replaces != null) foreach (var old in keys.Where(k => k.Value == replaces).Select(k => k.Key).ToList()) keys.Remove(old);
            keys[hash] = id;
            _keys = keys;
        }
    }

    /// <summary>A new one-time code for the QR (10 minutes; any number of phones meanwhile).</summary>
    public string NewPairCode()
    {
        const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var code = string.Concat(Enumerable.Range(0, 10).Select(_ => letters[RandomNumberGenerator.GetInt32(letters.Length)]));
        _pairUntil = DateTime.UtcNow.AddMinutes(10);
        _pairCode = code;
        return code;
    }

    public void EndPairing() => _pairCode = null;

    /// <summary>The address phones use: this PC's IPv4 on its home network (the adapter with a gateway).</summary>
    static string? _address;
    static bool _addressKnown, _watching;

    public static string? LocalAddress()
    {
        if (!_watching)
        {
            _watching = true;
            NetworkChange.NetworkAddressChanged += (_, _) => _addressKnown = false;
        }
        if (_addressKnown) return _address;
        _address = FindAddress();
        _addressKnown = true;
        return _address;
    }

    static string? FindAddress()
    {
        try
        {
            var found = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => (n, p: n.GetIPProperties()))
                .Select(x => (x.n, x.p, ip: x.p.UnicastAddresses.Select(u => u.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && Private(a) && !a.ToString().StartsWith("169.254."))))
                .Where(x => x.ip != null)
                // A VPN or virtual switch can have a gateway too: the real Wi-Fi/Ethernet adapter first.
                .OrderBy(x => Virtual(x.n.Description) || Virtual(x.n.Name))
                .ThenByDescending(x => x.p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .ThenByDescending(x => x.n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
                .FirstOrDefault();
            return found.ip?.ToString();
        }
        catch (Exception) { return null; }
    }

    static bool Virtual(string d) =>
        d.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || d.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
        d.Contains("VMware", StringComparison.OrdinalIgnoreCase) || d.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
        d.Contains("VPN", StringComparison.OrdinalIgnoreCase) || d.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
        d.Contains("TAP-", StringComparison.OrdinalIgnoreCase) || d.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
        d.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) || d.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
        d.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase) || d.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
        d.Contains("Loopback", StringComparison.OrdinalIgnoreCase) || d.Contains("vEthernet", StringComparison.OrdinalIgnoreCase);

    /// <summary>Home networks only: 10/8, 172.16/12, 192.168/16, link-local, loopback, IPv6 ULA/link-local.</summary>
    public static bool Private(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
    }

    // ------------------------------------------------------------------ live updates
    /// <summary>Sends a message (as Flow's pages get it) to every connected phone.</summary>
    public void Broadcast(object message)
    {
        if (_clients.IsEmpty) return;
        string json;
        try { json = JsonSerializer.Serialize(message, WebJson); }
        catch (Exception) { return; }
        foreach (var c in _clients.Keys) c.Send(json);
    }

    /// <summary>To one phone (its state when it connects).</summary>
    public void SendTo(string device, object message)
    {
        string json;
        try { json = JsonSerializer.Serialize(message, WebJson); }
        catch (Exception) { return; }
        foreach (var c in _clients.Keys.Where(c => c.Device == device)) c.Send(json);
    }

    // The same shape as WebSurface.Post, so the phone page reads Flow's messages unchanged.
    static readonly JsonSerializerOptions WebJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    sealed class Client(string device, Stream stream)
    {
        readonly Channel<string> _out = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        public string Device { get; } = device;
        public DateTime Since { get; } = DateTime.UtcNow;
        public void Send(string json) => _out.Writer.TryWrite(json);
        public void Close() { _out.Writer.TryComplete(); try { stream.Close(); } catch { } }

        // A phone that stops reading gives up its stream after 20 s instead of holding it.
        async Task WriteAsync(byte[] bytes, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await stream.WriteAsync(bytes, limit.Token);
                await stream.FlushAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("stalled"); }
        }

        public async Task PumpAsync(CancellationToken ct)
        {
            var ping = Encoding.UTF8.GetBytes(": ping\n\n");
            while (!ct.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (!await _out.Reader.WaitToReadAsync(wait.Token)) return;
                    var sb = new StringBuilder();
                    while (_out.Reader.TryRead(out var json)) sb.Append("data: ").Append(json).Append("\n\n");
                    await WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && wait.IsCancellationRequested)
                {
                    await WriteAsync(ping, ct); // keeps phones and routers from closing an idle stream
                }
            }
        }
    }

    // ------------------------------------------------------------------ HTTP
    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(ct); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { Log.Write($"remote: accept failed {ex.Message}"); await Task.Delay(500, CancellationToken.None); continue; }
            if (tcp.Client.RemoteEndPoint is not IPEndPoint ep || !Private(ep.Address)) { tcp.Dispose(); continue; }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                tcp.Dispose();
                continue;
            }
            // A phone that vanishes (Wi-Fi off, asleep) is noticed by the stack instead of holding its slot.
            try { tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch (SocketException) { }
            _ = Task.Run(async () =>
            {
                try { await ServeAsync(tcp, ep.Address, ct); }
                catch (Exception) { }
                finally { Interlocked.Decrement(ref _connections); tcp.Dispose(); }
            }, CancellationToken.None);
        }
    }

    sealed record Request(string Method, string Path, string Query, Dictionary<string, string> Headers, byte[] Body);

    static async Task<Request?> ReadAsync(Stream s, CancellationToken ct)
    {
        var buf = new byte[MaxHeader];
        var n = 0;
        int end;
        while ((end = Find(buf, n)) < 0)
        {
            if (n == buf.Length) return null;
            var r = await s.ReadAsync(buf.AsMemory(n), ct);
            if (r == 0) return null;
            n += r;
        }
        var head = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
        var first = head[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.")) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        var length = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var len) ? len : 0;
        if (length is < 0 or > MaxBody || headers.ContainsKey("Transfer-Encoding")) return null;
        var body = new byte[length];
        var have = Math.Min(length, n - end - 4);
        Array.Copy(buf, end + 4, body, 0, have);
        while (have < length)
        {
            var r = await s.ReadAsync(body.AsMemory(have), ct);
            if (r == 0) return null;
            have += r;
        }
        var target = first[1];
        var q = target.IndexOf('?');
        return new Request(first[0], q < 0 ? target : target[..q], q < 0 ? "" : target[(q + 1)..], headers, body);

        static int Find(byte[] b, int n)
        {
            for (var i = 3; i < n; i++)
                if (b[i] == '\n' && b[i - 1] == '\r' && b[i - 2] == '\n' && b[i - 3] == '\r') return i - 3;
            return -1;
        }
    }

    async Task ServeAsync(TcpClient tcp, IPAddress from, CancellationToken ct)
    {
        tcp.NoDelay = true;
        var stream = tcp.GetStream();
        Request? req;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { req = await ReadAsync(stream, timeout.Token); }
            catch (OperationCanceledException) { return; }
        }
        if (req == null) { await RespondAsync(stream, 400, "text/plain", "bad request"u8.ToArray(), ct); return; }

        // Only http://<this PC's IP>:<port>: a name in Host would let a web page rebind its domain to this PC.
        if (!req.Headers.TryGetValue("Host", out var host) || !HostOk(host))
        {
            await RespondAsync(stream, 421, "text/plain", "wrong host"u8.ToArray(), ct);
            return;
        }

        // A browser always names the page that sent a POST: it must be this server's own page.
        if (req.Method == "POST" && req.Headers.TryGetValue("Origin", out var origin) && origin != "http://" + host)
        {
            await RespondAsync(stream, 403, "text/plain", "wrong origin"u8.ToArray(), ct);
            return;
        }
        var device = Device(req);
        if (device != null) Seen?.Invoke(device);
        switch (req.Method, req.Path)
        {
            case ("GET", "/") or ("GET", "/index.html"):
                await FileAsync(stream, "remote.html", ct);
                return;
            case ("GET", "/manifest.webmanifest"):
                await RespondAsync(stream, 200, "application/manifest+json", Encoding.UTF8.GetBytes(Manifest), ct);
                return;
            case ("GET", "/api/hello"):
                await JsonAsync(stream, device != null ? 200 : 401, new { paired = device != null }, ct);
                return;
            case ("POST", "/api/pair"):
                await PairAsync(stream, req, from, ct);
                return;
            case ("POST", "/api/m"):
                if (device == null) { await JsonAsync(stream, 401, new { paired = false }, ct); return; }
                // A page on another site cannot send this header without a CORS preflight, which this server never allows.
                if (!req.Headers.TryGetValue("X-Flow", out var xf) || xf != "1") { await JsonAsync(stream, 403, new { }, ct); return; }
                try
                {
                    using var doc = JsonDocument.Parse(req.Body);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                        Message?.Invoke(device, t.GetString()!, root.Clone());
                }
                catch (JsonException) { await JsonAsync(stream, 400, new { }, ct); return; }
                await JsonAsync(stream, 200, new { ok = true }, ct);
                return;
            case ("GET", "/api/events"):
                if (device == null) { await JsonAsync(stream, 401, new { paired = false }, ct); return; }
                await EventsAsync(stream, device, ct);
                return;
            case ("GET", _) when Static.TryGetValue(req.Path, out var file):
                await FileAsync(stream, file, ct);
                return;
            // Album art Flow saved on this PC (https://flow.art/<name> on the PC's pages).
            case ("GET", _) when req.Path.StartsWith("/art/", StringComparison.Ordinal) && device != null:
                var name = Uri.UnescapeDataString(req.Path[5..]);
                if (name.Length is > 0 and < 200 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Contains(".."))
                {
                    await FileAsync(stream, Path.Combine(_art, name), ct, absolute: true);
                    return;
                }
                break;
        }
        await RespondAsync(stream, 404, "text/plain", "not found"u8.ToArray(), ct);
    }

    bool HostOk(string host)
    {
        var colon = host.LastIndexOf(':');
        if (colon < 0 || !int.TryParse(host[(colon + 1)..], out var port) || port != Port) return false;
        var name = host[..colon].Trim('[', ']');
        return IPAddress.TryParse(name, out var ip) && Private(ip);
    }

    string? Device(Request req)
    {
        if (!req.Headers.TryGetValue("Cookie", out var cookies)) return null;
        foreach (var part in cookies.Split(';'))
        {
            var kv = part.Trim();
            if (kv.StartsWith(Cookie + "=", StringComparison.Ordinal) && _keys.TryGetValue(Hash(kv[(Cookie.Length + 1)..]), out var id)) return id;
        }
        return null;
    }

    async Task PairAsync(Stream stream, Request req, IPAddress from, CancellationToken ct)
    {
        // 5 tries a minute per address: the code can't be guessed.
        var who = from.ToString();
        if (_pairTries.Count > 256)
            foreach (var old in _pairTries.Where(t => DateTime.UtcNow - t.Value.Since > TimeSpan.FromMinutes(1)).Select(t => t.Key).ToList()) _pairTries.TryRemove(old, out _);
        var tries = _pairTries.AddOrUpdate(who, _ => (1, DateTime.UtcNow),
            (_, t) => DateTime.UtcNow - t.Since > TimeSpan.FromMinutes(1) ? (1, DateTime.UtcNow) : (t.Count + 1, t.Since));
        if (tries.Count > 5) { await JsonAsync(stream, 429, new { error = "busy" }, ct); return; }
        string? code = null, name = null;
        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                if (doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString();
            }
        }
        catch (JsonException) { }
        var expected = _pairCode;
        if (expected == null || DateTime.UtcNow > _pairUntil || code == null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(code.ToUpperInvariant()), Encoding.ASCII.GetBytes(expected)))
        {
            await JsonAsync(stream, 403, new { error = expected == null || DateTime.UtcNow > _pairUntil ? "expired" : "wrong" }, ct);
            return;
        }
        var known = Device(req); // scanned again: the same phone, a new key
        if (known == null && _keys.Values.Distinct().Count() >= MaxDevices)
        {
            await JsonAsync(stream, 403, new { error = "full" }, ct);
            return;
        }
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = known ?? Guid.NewGuid().ToString("N")[..12];
        var hash = Hash(key);
        AddKey(hash, id, known);
        name = string.IsNullOrWhiteSpace(name) ? "폰" : new string(name.Where(ch => !char.IsControl(ch)).Take(40).ToArray());
        Paired?.Invoke(id, name, hash);
        await RespondAsync(stream, 200, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { paired = true }, WebJson), ct,
            $"Set-Cookie: {Cookie}={key}; Path=/; Max-Age=31536000; HttpOnly; SameSite=Strict\r\n");
    }

    async Task EventsAsync(Stream stream, string device, CancellationToken ct)
    {
        if (_clients.Count >= MaxClients)
        {
            // The oldest stream of this phone gives way (a reloaded page).
            if (_clients.Keys.Where(c => c.Device == device).OrderBy(c => c.Since).FirstOrDefault() is { } old) { old.Close(); _clients.TryRemove(old, out _); }
            else { await JsonAsync(stream, 503, new { }, ct); return; }
        }
        var head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-store\r\n" +
                   "X-Content-Type-Options: nosniff\r\nConnection: keep-alive\r\n\r\n: hi\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(head), ct);
        await stream.FlushAsync(ct);
        var client = new Client(device, stream);
        _clients[client] = 0;
        try
        {
            Connected?.Invoke(device);
            await client.PumpAsync(ct);
        }
        catch (Exception) { }
        finally
        {
            _clients.TryRemove(client, out _);
            client.Close();
            if (!ct.IsCancellationRequested) Changed?.Invoke();
        }
    }

    static readonly Dictionary<string, string> Static = new()
    {
        ["/flow.js"] = "flow.js", ["/player.js"] = "player.js", ["/lyrics.js"] = "lyrics.js", ["/common.css"] = "common.css",
        ["/NotoSansKR.woff2"] = "NotoSansKR.woff2", ["/logo.svg"] = "logo.svg", ["/icon.png"] = "../Assets/Flow.png",
    };

    async Task FileAsync(Stream stream, string file, CancellationToken ct, bool absolute = false)
    {
        var path = absolute ? file : Path.GetFullPath(Path.Combine(_ui, file));
        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path, ct); }
        catch (Exception) { await RespondAsync(stream, 404, "text/plain", "not found"u8.ToArray(), ct); return; }
        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
            ".woff2" => "font/woff2", _ => Sniff(bytes),
        };
        // The font and pictures don't change between Flow versions; the page and scripts are checked each time.
        var cache = type.StartsWith("font/") || type.StartsWith("image/") ? "max-age=604800" : "no-cache";
        await RespondAsync(stream, 200, type, bytes, ct, cache: cache);
    }

    // Saved album art may have no telling extension.
    static string Sniff(byte[] b) =>
        b.Length > 12 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg" :
        b.Length > 12 && b[0] == 0x89 && b[1] == (byte)'P' ? "image/png" :
        b.Length > 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[8] == (byte)'W' && b[9] == (byte)'E' ? "image/webp" :
        b.Length > 12 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' ? "image/gif" : "application/octet-stream";

    static Task JsonAsync(Stream stream, int status, object body, CancellationToken ct) =>
        RespondAsync(stream, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(body, WebJson), ct);

    static async Task RespondAsync(Stream stream, int status, string type, byte[] body, CancellationToken outer, string extra = "", string cache = "no-store")
    {
        // A client that stops reading is dropped after 30 s.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(outer);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 421 => "Misdirected Request", 429 => "Too Many Requests", _ => "Service Unavailable" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
                   $"Cache-Control: {cache}\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n" +
                   "Content-Security-Policy: default-src 'self'; img-src 'self' https: data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'\r\n" +
                   extra + "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    const string Manifest = """
        {"name":"Flow 리모컨","short_name":"Flow","start_url":"/","display":"standalone","background_color":"#120D18","theme_color":"#120D18",
         "icons":[{"src":"/icon.png","sizes":"256x256","type":"image/png"},{"src":"/logo.svg","sizes":"any","type":"image/svg+xml"}]}
        """;
}
