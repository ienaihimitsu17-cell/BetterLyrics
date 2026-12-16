using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Flow.Services;

// Verify the server end of the actual connection before HTTP can send any bytes.
// Pooling reuses that verified socket, never a port-number or PID verdict.
internal static class PearTransport
{
    public static HttpClient Create(int seconds) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectCallback = ConnectAsync
    }) { Timeout = TimeSpan.FromSeconds(seconds) };

    static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        if (endpoint.Host != "127.0.0.1") throw new IOException("Unexpected Pear address");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, endpoint.Port, ct).ConfigureAwait(false);
            var local = (IPEndPoint)socket.LocalEndPoint!;
            var remote = (IPEndPoint)socket.RemoteEndPoint!;
            if (!Verified(local, remote)) throw new IOException("Unverified Pear connection");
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

    static bool Verified(IPEndPoint local, IPEndPoint remote)
    {
        if (!local.Address.Equals(IPAddress.Loopback) || !remote.Address.Equals(IPAddress.Loopback)) return false;
        try
        {
            var size = 0;
            byte[]? table = null;
            for (int i = 0; i < 4; i++)
            {
                var error = GetExtendedTcpTable(table, ref size, false, 2, 4, 0); // AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS
                if (error == 122 && size > 0) { table = new byte[size]; continue; }
                if (error != 0 || table == null) break;
                var pid = Owner(table, local.Port, remote.Port);
                if (pid <= 0) break;
                using var process = Process.GetProcessById(pid);
                return !process.HasExited && string.Equals(process.MainModule?.FileName, PearProcess.ExecutablePath,
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) { Log.Trace($"Pear identity check failed ({ex.GetType().Name})"); }
        return false;
    }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sort, int family, int tableClass, int reserved);
}
