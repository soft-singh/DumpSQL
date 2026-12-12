using DumpSQL.Core.Models;
using DumpSQL.Core.Storage;

namespace DumpSQL.Cli;

/// <summary>
/// Turns a connection argument into a profile. Accepted forms:
/// <list type="bullet">
/// <item>the name of a session saved in DumpSQL (its password is used)</item>
/// <item><c>mariadb://user:password@host:3306</c>, <c>mysql://…</c>, <c>sqlserver://user:password@host:1433</c>,
///   <c>sqlserver://host?integrated=true</c>; options: encrypt, trust, timeout, proxy=socks5://host:port</item>
/// <item><c>sqlite:C:\data\file.db</c> or a path to a .db / .sqlite / .sqlite3 file</item>
/// </list>
/// The password can also be given with --source-password / --target-password or the environment variables
/// DSQL_SOURCE_PASSWORD / DSQL_TARGET_PASSWORD (better: they do not appear in the process list).
/// </summary>
internal static class Connections
{
    public static ConnectionProfile Parse(string spec, string? password)
    {
        ConnectionProfile p;
        if (spec.StartsWith("sqlite:", StringComparison.OrdinalIgnoreCase) && !spec.StartsWith("sqlite://", StringComparison.OrdinalIgnoreCase))
            p = Sqlite(spec[7..]);
        else if (spec.StartsWith("sqlite://", StringComparison.OrdinalIgnoreCase))
            p = Sqlite(Uri.UnescapeDataString(spec[9..]));
        else if (spec.Contains("://", StringComparison.Ordinal))
            p = FromUri(spec);
        else if (Path.GetExtension(spec).ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3" or ".db3")
            p = Sqlite(spec);
        else
        {
            var saved = UserData.LoadProfiles();
            p = (saved.FirstOrDefault(x => x.Name.Equals(spec, StringComparison.OrdinalIgnoreCase))
                 ?? saved.FirstOrDefault(x => x.Id.ToString().Equals(spec, StringComparison.OrdinalIgnoreCase))
                 ?? throw new UsageException($"'{spec}' is not a saved session nor a connection (e.g. mariadb://user@host:3306, sqlite:file.db). Saved sessions: {(saved.Count == 0 ? "none" : string.Join(", ", saved.Select(x => x.Name)))}."))
                .Clone();
        }
        if (!string.IsNullOrEmpty(password)) p.Password = password;
        return p;
    }

    private static ConnectionProfile Sqlite(string path) => new()
    {
        Kind = DbKind.Sqlite,
        Name = Path.GetFileName(path),
        FilePath = Path.GetFullPath(path),
        Database = "main"
    };

    private static ConnectionProfile FromUri(string spec)
    {
        if (!Uri.TryCreate(spec, UriKind.Absolute, out var uri)) throw new UsageException($"'{spec}' is not a valid connection URL.");
        var kind = uri.Scheme.ToLowerInvariant() switch
        {
            "mysql" => DbKind.MySql,
            "mariadb" => DbKind.MariaDb,
            "sqlserver" or "mssql" => DbKind.SqlServer,
            _ => throw new UsageException($"Unknown engine '{uri.Scheme}' (use mysql, mariadb, sqlserver or sqlite).")
        };
        var p = new ConnectionProfile
        {
            Kind = kind,
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : ConnectionProfile.DefaultPort(kind),
            Name = uri.Host,
            ApplicationName = "DumpSQL ds"
        };
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            p.User = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1) p.Password = Uri.UnescapeDataString(parts[1]);
        }
        var db = uri.AbsolutePath.Trim('/');
        if (db.Length > 0) p.Database = Uri.UnescapeDataString(db);

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(kv[0]).ToLowerInvariant();
            var value = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "true";
            var on = value is not ("false" or "0" or "no");
            switch (key)
            {
                case "integrated" or "integratedsecurity" or "trusted": p.IntegratedSecurity = on; break;
                case "encrypt": p.Encrypt = on; break;
                case "trust" or "trustservercertificate": p.TrustServerCertificate = on; break;
                case "timeout": p.ConnectTimeout = int.Parse(value); break;
                case "commandtimeout": p.CommandTimeout = int.Parse(value); break;
                case "hideidentity": p.HideClientIdentity = on; break;
                case "proxy":
                {
                    var proxy = new Uri(value);
                    if (!proxy.Scheme.Equals("socks5", StringComparison.OrdinalIgnoreCase)) throw new UsageException("Only socks5:// proxies can be given here; use a saved session for SSH tunnels.");
                    p.Proxy = new ProxySettings { Kind = ProxyKind.Socks5, Host = proxy.Host, Port = proxy.Port > 0 ? proxy.Port : 1080 };
                    if (!string.IsNullOrEmpty(proxy.UserInfo))
                    {
                        var up = proxy.UserInfo.Split(':', 2);
                        p.Proxy.User = Uri.UnescapeDataString(up[0]);
                        if (up.Length > 1) p.Proxy.Password = Uri.UnescapeDataString(up[1]);
                    }
                    break;
                }
                default: throw new UsageException($"Unknown connection option '{key}'.");
            }
        }
        return p;
    }

    /// <summary>A safe description (no password).</summary>
    public static string Describe(ConnectionProfile p) => p.Kind == DbKind.Sqlite
        ? $"SQLite {p.FilePath}"
        : $"{p.Kind} {(string.IsNullOrEmpty(p.User) ? "" : p.User + "@")}{p.Host}:{p.EffectivePort}";
}
