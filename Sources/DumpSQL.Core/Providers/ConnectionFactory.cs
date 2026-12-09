using System.Data.Common;
using DumpSQL.Core.Models;
using DumpSQL.Core.Network;

namespace DumpSQL.Core.Providers;

/// <summary>An open connection plus the tunnel it may run through.</summary>
public sealed class DbSession : IAsyncDisposable
{
    internal DbSession(ConnectionProfile profile, IDbProvider provider, DbConnection connection, ITunnel? tunnel)
    {
        Profile = profile;
        Provider = provider;
        Connection = connection;
        Tunnel = tunnel;
    }

    public ConnectionProfile Profile { get; }
    public IDbProvider Provider { get; }
    public DbConnection Connection { get; }
    public ITunnel? Tunnel { get; }

    public DbCommand CreateCommand(string sql, int? timeoutSeconds = null)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = timeoutSeconds ?? Profile.CommandTimeout;
        return cmd;
    }

    public async Task<int> ExecuteAsync(string sql, CancellationToken ct, DbTransaction? tx = null)
    {
        await using var cmd = CreateCommand(sql);
        cmd.Transaction = tx;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        try { await Connection.DisposeAsync(); } catch { }
        if (Tunnel != null) await Tunnel.DisposeAsync();
    }
}

public static class ConnectionFactory
{
    /// <summary>Opens a connection (through the configured proxy/tunnel) and selects the database.</summary>
    public static async Task<DbSession> OpenAsync(ConnectionProfile profile, string? database, CancellationToken ct)
    {
        var provider = DbProviders.Get(profile.Kind);
        ITunnel? tunnel = null;
        try
        {
            var host = profile.Host;
            var port = profile.EffectivePort;
            if (profile.IsServer)
            {
                tunnel = TunnelFactory.Create(profile);
                if (tunnel != null)
                {
                    await tunnel.StartAsync(ct);
                    host = tunnel.LocalHost;
                    port = tunnel.LocalPort;
                }
            }
            var db = string.IsNullOrEmpty(database) ? profile.Database : database;
            var cs = provider.BuildConnectionString(profile, provider.SupportsDatabases ? db : null, host, port);
            var conn = provider.CreateConnection(cs);
            try
            {
                await conn.OpenAsync(ct);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
            return new DbSession(profile, provider, conn, tunnel);
        }
        catch
        {
            if (tunnel != null) await tunnel.DisposeAsync();
            throw;
        }
    }

    /// <summary>Creates the database on the server when it does not exist yet.</summary>
    public static async Task<bool> EnsureDatabaseAsync(ConnectionProfile profile, string? database, CancellationToken ct)
    {
        var provider = DbProviders.Get(profile.Kind);
        if (!provider.SupportsDatabases || string.IsNullOrWhiteSpace(database)) return false;
        var noDb = profile.Clone();
        noDb.Database = "";
        await using var s = await OpenAsync(noDb, null, ct);
        var existing = await provider.GetDatabasesAsync(s.Connection, ct);
        if (existing.Contains(database, StringComparer.OrdinalIgnoreCase)) return false;
        var sql = profile.Kind == DbKind.SqlServer
            ? $"CREATE DATABASE {provider.Quote(database)}"
            : $"CREATE DATABASE IF NOT EXISTS {provider.Quote(database)} CHARACTER SET utf8mb4";
        await s.ExecuteAsync(sql, ct);
        return true;
    }

    public static async Task<string> TestAsync(ConnectionProfile profile, CancellationToken ct)
    {
        await using var s = await OpenAsync(profile, null, ct);
        return await s.Provider.GetServerVersionAsync(s.Connection, ct);
    }
}
