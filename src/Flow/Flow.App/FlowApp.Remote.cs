using System.Text.Json;
using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// 폰으로 조작: phones on the same Wi-Fi open a remote page served by Flow (Services/RemoteServer.cs).
// Set up from the main menu's phone button. Phones send only the commands listed in RemoteCommands.
internal sealed partial class FlowApp
{
    RemoteServer? _remote;
    string? _remoteCode, _remoteError;
    readonly Dictionary<string, DateTime> _remoteSeen = [];

    /// <summary>The phones, as one page to post to.</summary>
    internal IPageSink RemoteSink => _remoteSink ??= new PhoneSink(this);
    PhoneSink? _remoteSink;

    sealed class PhoneSink(FlowApp app) : IPageSink
    {
        public void Post(object message) => app._remote?.Broadcast(message);
        public bool IsShown => app._remote?.HasClients ?? false;
        public bool IsClosed => app._remote == null;
    }

    // What a phone may ask for: playback and the music panel's requests. Nothing that opens
    // windows, changes settings, signs in or out, or touches Pear's setup.
    static readonly HashSet<string> RemoteCommands =
    [
        "toggle", "next", "prev", "seek", "volume", "mute", "like", "outputs", "output",
        "play", "openList", "queue", "queueAdd", "queuePlay", "queueMove", "queueRemove", "queueClear", "shuffle",
        "related", "library", "home", "refreshFeed", "search", "cancelSearch", "hello",
    ];

    void StartRemote()
    {
        if (_remote != null || !S.RemoteOn || _quitting) return;
        var server = new RemoteServer(FlowPaths.Ui, MediaService.ArtFolder);
        server.SetKeys(S.RemoteDevices.Select(d => (d.Id, d.KeyHash)));
        // Callbacks queued by a server that was turned off meanwhile are dropped.
        server.Message = (device, type, msg) => UiThread.Run(() => { if (_remote == server) RemoteMessage(device, type, msg); });
        server.Paired = (id, name, hash) => UiThread.Run(() => { if (_remote == server) RemotePaired(id, name, hash); });
        server.Connected = device => UiThread.Run(() => { if (_remote == server) ReplayRemote(device); });
        server.Seen = device => UiThread.Run(() => { if (_remote == server) RemoteSeen(device); });
        server.Changed = () => UiThread.Run(() => { if (_remote == server) PushRemote(); });
        if (!server.Start(S.RemotePort))
        {
            _remoteError = "리모컨을 열 수 있는 포트가 없어요";
            Log.Write("remote: no free port");
            server.Dispose();
            return;
        }
        _remote = server;
        _remoteError = null;
        if (server.Port != S.RemotePort) { S.RemotePort = server.Port; FlowSettings.Save(); }
        Log.Write($"remote: listening on port {server.Port} ({S.RemoteDevices.Count} phones)");
    }

    void StopRemote()
    {
        if (_remote == null) return;
        _remote.Dispose();
        _remote = null;
        _remoteCode = null;
        Log.Write("remote: stopped");
    }

    void RemoteMessage(string device, string type, JsonElement msg)
    {
        if (_quitting || _remote == null || !RemoteCommands.Contains(type)) return;
        if (S.RemoteDevices.All(d => d.Id != device)) return; // removed meanwhile
        switch (type)
        {
            case "hello": ReplayRemote(device); return;
            case "search":
            case "cancelSearch":
                var q = msg.TryGetProperty("q", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                if (type == "search") _ = SearchAsync(q.Length > 200 ? q[..200] : q,
                    msg.TryGetProperty("requestId", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null, "remote");
                else CancelSearch("remote");
                return;
        }
        if (HandleMusic(RemoteSink, type, msg)) return;
        HandlePlayback(type, msg);
    }

    void RemotePaired(string id, string name, string hash)
    {
        if (_quitting) return;
        var now = DateTime.UtcNow;
        var i = S.RemoteDevices.FindIndex(d => d.Id == id);
        if (i >= 0) S.RemoteDevices[i] = S.RemoteDevices[i] with { KeyHash = hash, LastSeen = now }; // the same phone again
        else S.RemoteDevices.Add(new RemoteDevice(id, name, hash, now, now));
        FlowSettings.Save();
        Log.Write($"remote: paired a phone ({S.RemoteDevices.Count} now)");
        PushRemote();
    }

    void RemoteSeen(string device)
    {
        var now = DateTime.UtcNow;
        if (_remoteSeen.TryGetValue(device, out var last) && now - last < TimeSpan.FromMinutes(5)) return;
        _remoteSeen[device] = now;
        var i = S.RemoteDevices.FindIndex(d => d.Id == device);
        if (i < 0) return;
        S.RemoteDevices[i] = S.RemoteDevices[i] with { LastSeen = now };
        FlowSettings.Save();
    }

    /// <summary>A phone opened the page: everything it shows, as the music panel gets it.</summary>
    void ReplayRemote(string device)
    {
        if (_remote is not { } server) return;
        // Phones keep their own clock: positions are "at" PC time, so they need the difference.
        server.SendTo(device, new { type = "clock", now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        server.SendTo(device, ThemeMessage());
        if (_lastSongMessage != null) server.SendTo(device, _lastSongMessage);
        if (_lyrics != null) server.SendTo(device, _lastLyricsMessage ??= LyricsMessage(_lyrics));
        if (_lastVolumeMessage != null) server.SendTo(device, _lastVolumeMessage);
        if (_lastLikedMessage != null) server.SendTo(device, _lastLikedMessage);
        server.SendTo(device, OutputState());
        server.SendTo(device, new
        {
            type = "remoteHello",
            pc = Environment.MachineName,
            name = S.RemoteDevices.FirstOrDefault(d => d.Id == device)?.Name,
        });
        PushRemote();
    }

    // ------------------------------------------------------------------ main menu: 폰으로 조작
    public void HandleRemoteSetup(string type, JsonElement msg)
    {
        switch (type)
        {
            case "remoteOpen": // the bubble opened: a fresh code for the QR
                if (_remote != null) _remoteCode = _remote.NewPairCode();
                break;
            case "remoteClose":
                _remote?.EndPairing();
                _remoteCode = null;
                break;
            case "remoteOn":
                S.RemoteOn = msg.TryGetProperty("value", out var on) && on.ValueKind == JsonValueKind.True;
                FlowSettings.Save();
                if (S.RemoteOn)
                {
                    StartRemote();
                    if (_remote != null) _remoteCode = _remote.NewPairCode();
                }
                else StopRemote();
                break;
            case "remoteNewCode":
                if (_remote != null) _remoteCode = _remote.NewPairCode();
                break;
            case "remoteForget" when msg.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String:
                var id = idv.GetString();
                S.RemoteDevices.RemoveAll(d => d.Id == id);
                FlowSettings.Save();
                _remote?.SetKeys(S.RemoteDevices.Select(d => (d.Id, d.KeyHash)));
                Log.Write($"remote: forgot a phone ({S.RemoteDevices.Count} left)");
                break;
            default: return;
        }
        PushRemote();
    }

    public void PushRemoteTo(WebSurface to) => to.Post(RemoteState());

    void PushRemote()
    {
        if (_home is { IsShown: true } home) home.Post(RemoteState());
    }

    object RemoteState()
    {
        var address = RemoteServer.LocalAddress();
        var connected = _remote?.ConnectedDevices.ToHashSet() ?? [];
        var url = _remote != null && address != null ? $"http://{address}:{_remote.Port}/" : null;
        return new
        {
            type = "remote",
            on = S.RemoteOn,
            running = _remote != null,
            error = _remoteError ?? (S.RemoteOn && address == null ? "와이파이나 유선 인터넷에 연결돼 있지 않아요" : null),
            url,
            pair = url != null && _remoteCode != null ? url + "#p=" + _remoteCode : null,
            devices = S.RemoteDevices.OrderByDescending(d => connected.Contains(d.Id)).ThenByDescending(d => d.LastSeen).Select(d => new
            {
                id = d.Id, name = d.Name, connected = connected.Contains(d.Id),
                seen = Ago(d.LastSeen),
            }).ToArray(),
        };

        static string Ago(DateTime utc)
        {
            var span = DateTime.UtcNow - utc;
            if (span < TimeSpan.FromMinutes(2)) return "방금";
            if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes}분 전";
            if (span < TimeSpan.FromDays(1)) return $"{(int)span.TotalHours}시간 전";
            return utc.ToLocalTime().ToString("M월 d일");
        }
    }
}
