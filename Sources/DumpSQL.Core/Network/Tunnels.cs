using System.Net;
using System.Net.Sockets;
using DumpSQL.Core.Models;
using Renci.SshNet;

namespace DumpSQL.Core.Network;

/// <summary>A local endpoint that forwards to the database server.</summary>
public interface ITunnel : IAsyncDisposable
{
    string LocalHost { get; }
    int LocalPort { get; }
    Task StartAsync(CancellationToken ct);
}

/// <summary>SSH local port forwarding (like HeidiSQL's "SSH tunnel").</summary>
public sealed class SshTunnel(ProxySettings ssh, string targetHost, int targetPort) : ITunnel
{
    private SshClient? _client;
    private ForwardedPortLocal? _port;

    public string LocalHost => "127.0.0.1";
    public int LocalPort { get; private set; }

    public async Task StartAsync(CancellationToken ct)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(ssh.PrivateKeyFile))
        {
            var key = string.IsNullOrEmpty(ssh.PrivateKeyPassphrase)
                ? new PrivateKeyFile(ssh.PrivateKeyFile)
                : new PrivateKeyFile(ssh.PrivateKeyFile, ssh.PrivateKeyPassphrase);
            methods.Add(new PrivateKeyAuthenticationMethod(ssh.User, key));
        }
        if (!string.IsNullOrEmpty(ssh.Password))
            methods.Add(new PasswordAuthenticationMethod(ssh.User, ssh.Password));
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(ssh.User));

        var info = new Renci.SshNet.ConnectionInfo(ssh.Host, ssh.EffectivePort, ssh.User, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        await _client.ConnectAsync(ct);

        LocalPort = FreePort();
        _port = new ForwardedPortLocal("127.0.0.1", (uint)LocalPort, targetHost, (uint)targetPort);
        _client.AddForwardedPort(_port);
        _port.Start();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public ValueTask DisposeAsync()
    {
        try { _port?.Stop(); } catch { }
        try { _client?.Disconnect(); } catch { }
        _port?.Dispose();
        _client?.Dispose();
        return ValueTask.CompletedTask;
    }
}

public static class TunnelFactory
{
    public static ITunnel? Create(ConnectionProfile profile) => profile.Proxy.Kind switch
    {
        ProxyKind.Socks5 => new Socks5Forwarder(profile.Proxy, profile.Host, profile.EffectivePort),
        ProxyKind.SshTunnel => new SshTunnel(profile.Proxy, profile.Host, profile.EffectivePort),
        _ => null
    };
}
