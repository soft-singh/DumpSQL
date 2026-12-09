using System.Text.Json.Serialization;

namespace DumpSQL.Core.Models;

/// <summary>Supported database engines.</summary>
public enum DbKind
{
    SqlServer,
    MySql,
    MariaDb,
    Sqlite
}

/// <summary>How the TCP connection to the server is routed.</summary>
public enum ProxyKind
{
    /// <summary>Connect directly.</summary>
    None,
    /// <summary>Route through a SOCKS5 proxy (e.g. a VPN gateway or Tor at 127.0.0.1:9050).</summary>
    Socks5,
    /// <summary>Route through an SSH tunnel (local port forwarding).</summary>
    SshTunnel
}

public sealed class ProxySettings
{
    public ProxyKind Kind { get; set; } = ProxyKind.None;
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string User { get; set; } = "";
    [JsonIgnore]
    public string Password { get; set; } = "";

    [JsonPropertyName("Password")]
    public string? ProtectedPassword
    {
        get => SecretProtection.Protect(Password);
        set => Password = SecretProtection.Unprotect(value);
    }

    public string PrivateKeyFile { get; set; } = "";
    [JsonIgnore]
    public string PrivateKeyPassphrase { get; set; } = "";

    [JsonPropertyName("PrivateKeyPassphrase")]
    public string? ProtectedPassphrase
    {
        get => SecretProtection.Protect(PrivateKeyPassphrase);
        set => PrivateKeyPassphrase = SecretProtection.Unprotect(value);
    }

    /// <summary>Let the proxy resolve the database host name (prevents local DNS lookups).</summary>
    public bool RemoteDns { get; set; } = true;

    public int EffectivePort => Port > 0 ? Port : Kind switch
    {
        ProxyKind.Socks5 => 1080,
        ProxyKind.SshTunnel => 22,
        _ => 0
    };

    public ProxySettings Clone() => (ProxySettings)MemberwiseClone();
}

/// <summary>A saved connection ("session" in HeidiSQL terms).</summary>
public sealed class ConnectionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New session";
    public DbKind Kind { get; set; } = DbKind.MySql;
    public string Host { get; set; } = "localhost";
    public int Port { get; set; }
    public string User { get; set; } = "";

    [JsonIgnore]
    public string Password { get; set; } = "";

    public bool SavePassword { get; set; } = true;

    [JsonPropertyName("Password")]
    public string? ProtectedPassword
    {
        get => SecretProtection.Protect(Password, SavePassword);
        set => Password = SecretProtection.Unprotect(value);
    }
    public bool IntegratedSecurity { get; set; }

    /// <summary>Default database. Empty = list all databases.</summary>
    public string Database { get; set; } = "";

    /// <summary>Database file for SQLite.</summary>
    public string FilePath { get; set; } = "";

    public bool Encrypt { get; set; }
    public bool TrustServerCertificate { get; set; } = true;
    public int ConnectTimeout { get; set; } = 15;
    public int CommandTimeout { get; set; } = 600;

    /// <summary>
    /// Do not send the local machine name / application name to the server
    /// (SQL Server "Workstation ID", MySQL connection attributes).
    /// </summary>
    public bool HideClientIdentity { get; set; }

    /// <summary>Application name reported to the server (when not hidden).</summary>
    public string ApplicationName { get; set; } = "DumpSQL";

    /// <summary>Additional raw connection string options appended at the end.</summary>
    public string ExtraOptions { get; set; } = "";

    public ProxySettings Proxy { get; set; } = new();

    [JsonIgnore]
    public bool IsServer => Kind != DbKind.Sqlite;

    [JsonIgnore]
    public int EffectivePort => Port > 0 ? Port : DefaultPort(Kind);

    public static int DefaultPort(DbKind kind) => kind switch
    {
        DbKind.SqlServer => 1433,
        DbKind.MySql or DbKind.MariaDb => 3306,
        _ => 0
    };

    public ConnectionProfile Clone()
    {
        var c = (ConnectionProfile)MemberwiseClone();
        c.Proxy = Proxy.Clone();
        return c;
    }

    public override string ToString() => Kind == DbKind.Sqlite
        ? $"{Name} (SQLite: {Path.GetFileName(FilePath)})"
        : $"{Name} ({Kind}: {Host}:{EffectivePort})";
}
