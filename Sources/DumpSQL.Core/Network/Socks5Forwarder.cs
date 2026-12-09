using System.Net;
using System.Net.Sockets;
using System.Text;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Network;

/// <summary>
/// Local TCP listener (127.0.0.1:random) that forwards every accepted connection to
/// the database server through a SOCKS5 proxy. Database drivers connect to the local
/// endpoint, so the server only ever sees the proxy's address.
/// </summary>
public sealed class Socks5Forwarder : ITunnel
{
    private readonly ProxySettings _proxy;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public Socks5Forwarder(ProxySettings proxy, string targetHost, int targetPort)
    {
        _proxy = proxy;
        _targetHost = targetHost;
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    public string LocalHost => "127.0.0.1";

    public int LocalPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Task StartAsync(CancellationToken ct)
    {
        _listener.Start();
        _ = AcceptLoopAsync();
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var upstream = await ConnectAsync(_proxy, _targetHost, _targetPort, _cts.Token);
                var a = client.GetStream();
                var b = upstream.GetStream();
                var t1 = a.CopyToAsync(b, _cts.Token);
                var t2 = b.CopyToAsync(a, _cts.Token);
                await Task.WhenAny(t1, t2);
            }
            catch
            {
                // connection closed or proxy refused: the driver reports the failure
            }
        }
    }

    /// <summary>Opens a TCP connection to host:port through a SOCKS5 proxy (RFC 1928/1929).</summary>
    public static async Task<TcpClient> ConnectAsync(ProxySettings proxy, string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(proxy.Host, proxy.EffectivePort, ct);
            var s = tcp.GetStream();
            var withAuth = !string.IsNullOrEmpty(proxy.User);
            await s.WriteAsync(withAuth ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, ct);
            var resp = await ReadExactAsync(s, 2, ct);
            if (resp[0] != 5) throw new IOException("Invalid SOCKS5 proxy response.");
            if (resp[1] == 2)
            {
                var u = Encoding.UTF8.GetBytes(proxy.User);
                var p = Encoding.UTF8.GetBytes(proxy.Password);
                var auth = new List<byte> { 1, (byte)u.Length };
                auth.AddRange(u);
                auth.Add((byte)p.Length);
                auth.AddRange(p);
                await s.WriteAsync(auth.ToArray(), ct);
                var ar = await ReadExactAsync(s, 2, ct);
                if (ar[1] != 0) throw new IOException("SOCKS5 authentication failed.");
            }
            else if (resp[1] != 0)
            {
                throw new IOException("SOCKS5 proxy: no acceptable authentication method.");
            }

            var req = new List<byte> { 5, 1, 0 };
            if (IPAddress.TryParse(host, out var ip))
            {
                req.Add(ip.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)4 : (byte)1);
                req.AddRange(ip.GetAddressBytes());
            }
            else if (proxy.RemoteDns)
            {
                var h = Encoding.ASCII.GetBytes(host);
                req.Add(3);
                req.Add((byte)h.Length);
                req.AddRange(h);
            }
            else
            {
                var resolved = (await Dns.GetHostAddressesAsync(host, ct)).First(a => a.AddressFamily == AddressFamily.InterNetwork);
                req.Add(1);
                req.AddRange(resolved.GetAddressBytes());
            }
            req.Add((byte)(port >> 8));
            req.Add((byte)(port & 0xFF));
            await s.WriteAsync(req.ToArray(), ct);

            var head = await ReadExactAsync(s, 4, ct);
            if (head[1] != 0) throw new IOException($"SOCKS5 connect failed (code {head[1]}).");
            var skip = head[3] switch
            {
                1 => 4,
                4 => 16,
                3 => (await ReadExactAsync(s, 1, ct))[0],
                _ => throw new IOException("Invalid SOCKS5 address type.")
            };
            await ReadExactAsync(s, skip + 2, ct);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> ReadExactAsync(Stream s, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
