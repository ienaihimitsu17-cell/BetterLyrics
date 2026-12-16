using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Flow.Services;

// Verify the server end of the actual connection before HTTP can send any bytes.
// Pooling reuses that verified socket, never a port-number or PID verdict.
internal static class PearTransport
{
    internal sealed class Rejected(bool changed = false) : IOException("Unverified Pear connection")
    {
        public bool Changed { get; } = changed;
    }

    internal static readonly HttpRequestOptionsKey<string> OwnerPath = new("Flow.PearImage");
    static int _reported;

    public static HttpClient Create(int seconds, string? owner = null) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectCallback = (context, ct) => ConnectAsync(context, owner, ct)
    }) { Timeout = TimeSpan.FromSeconds(seconds) };

    static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, string? owner, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        if (endpoint.Host != "127.0.0.1") throw new IOException("Unexpected Pear address");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, endpoint.Port, ct).ConfigureAwait(false);
            var local = (IPEndPoint)socket.LocalEndPoint!;
            var remote = (IPEndPoint)socket.RemoteEndPoint!;
            var request = context.InitialRequestMessage;
            var verified = await VerifyAsync(local, remote, request.Headers.Authorization == null ? null :
                owner ?? PearProcess.ExecutablePath, ct).ConfigureAwait(false);
            request.Options.Set(OwnerPath, verified);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    // MIB_TCPROW_OWNER_PID has six DWORDs. The port occupies the first two bytes in network order.
    internal static int Owner(ReadOnlySpan<byte> table, int client, int server)
    {
        if (table.Length < 4) return 0;
        var count = BitConverter.ToUInt32(table);
        if (count > (table.Length - 4) / 24) return 0;
        for (int i = 0; i < count; i++)
        {
            var row = table.Slice(4 + i * 24, 24);
            if (BitConverter.ToUInt32(row) == 5 && // ESTABLISHED
                BitConverter.ToUInt32(row[4..]) == 0x0100007f && BitConverter.ToUInt32(row[12..]) == 0x0100007f &&
                (row[8] << 8 | row[9]) == server && (row[16] << 8 | row[17]) == client)
                return BitConverter.ToInt32(row[20..]);
        }
        return 0;
    }

    // The client can finish connecting just before the server row becomes
    // ESTABLISHED. Never send a bearer token on the strength of SYN_RCVD.
    internal static async Task<string> VerifyAsync(IPEndPoint local, IPEndPoint remote, string? expected,
        CancellationToken ct, Func<int, int, int>? lookup = null, Func<int, string?>? image = null)
    {
        var pid = 0;
        string? path = null;
        Rejected Reject(string reason, bool changed = false)
        {
            if (Interlocked.Exchange(ref _reported, 1) == 0)
                Log.Write($"Pear peer rejected: {reason} pid={pid} image={Path.GetFileName(path) ?? "?"}");
            return new Rejected(changed);
        }

        if (!local.Address.Equals(IPAddress.Loopback) || !remote.Address.Equals(IPAddress.Loopback))
            throw Reject("address");
        lookup ??= Lookup;
        image ??= Audio.Image;
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) await Task.Delay(5, ct).ConfigureAwait(false);
                pid = lookup(local.Port, remote.Port);
                if (pid > 0) break;
            }
            if (pid <= 0) throw Reject("no established owner");
            path = image(pid);
            if (path == null) throw Reject("image unavailable");
            var root = Audio.PearRoot(pid, PearProcess.ExecutablePath, p => p == pid ? path : image(p), Audio.Parent);
            if (root == null) throw Reject("unknown image");
            // Discovery by name is fine for portable builds. A stored token
            // belongs to the installation that issued it, not to every namesake.
            if (expected != null && !string.Equals(expected, root, StringComparison.OrdinalIgnoreCase))
                throw Reject("installation changed", changed: true);
            Interlocked.Exchange(ref _reported, 0);
            return root;
        }
        catch (Exception ex) when (ex is not (Rejected or OperationCanceledException))
        {
            throw Reject("lookup failed");
        }
    }

    static int Lookup(int client, int server)
    {
        var size = 0;
        byte[]? table = null;
        for (int i = 0; i < 4; i++)
        {
            var error = GetExtendedTcpTable(table, ref size, false, 2, 4, 0); // AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS
            if (error == 122 && size > 0) { table = new byte[size]; continue; }
            return error == 0 && table != null ? Owner(table, client, server) : 0;
        }
        return 0;
    }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sort, int family, int tableClass, int reserved);
}
