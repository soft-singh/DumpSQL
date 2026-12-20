using System.Data.Common;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

/// <summary>Where privileges apply: the whole server, one database or one table.</summary>
public enum PrivilegeLevel { Global, Database, Table }

/// <summary>A user account: MySQL/MariaDB 'name'@'host', or a SQL Server login (no host).</summary>
public sealed record DbUserAccount(string Name, string Host, string Kind);

/// <summary>
/// The privileges of an account on one object. On SQL Server, the global privileges are the server roles of the login
/// and a database's privileges are the database roles of the login's user in that database.
/// </summary>
public sealed class PrivilegeScope
{
    public PrivilegeScope(PrivilegeLevel level, string? database = null, string? table = null)
    {
        Level = level;
        Database = database;
        Table = table;
    }

    public PrivilegeLevel Level { get; }

    /// <summary>As stored by the server: on MySQL a database-level name is a pattern (phd\_ms\_dev).</summary>
    public string? Database { get; }

    public string? Table { get; }
    public HashSet<string> Privileges { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>SQL Server: the login's user in this database (null: the login has no user there yet).</summary>
    public string? DatabaseUser { get; set; }

    public string Key => $"{Level}|{Database}|{Table}";

    public string DisplayName => Level switch
    {
        PrivilegeLevel.Global => "Global privileges",
        PrivilegeLevel.Database => $"Database: {UserAdmin.UnescapePattern(Database!)}",
        _ => $"Table: {UserAdmin.UnescapePattern(Database!)}.{Table}"
    };

    public PrivilegeScope Clone()
    {
        var c = new PrivilegeScope(Level, Database, Table) { DatabaseUser = DatabaseUser };
        c.Privileges.UnionWith(Privileges);
        return c;
    }
}

/// <summary>The privileges that can be given at each level on this server.</summary>
public sealed record PrivilegeCatalog(IReadOnlyList<string> Global, IReadOnlyList<string> Database, IReadOnlyList<string> Table)
{
    public IReadOnlyList<string> For(PrivilegeLevel level) => level switch
    {
        PrivilegeLevel.Global => Global,
        PrivilegeLevel.Database => Database,
        _ => Table
    };
}

/// <summary>An account as it should be after Save.</summary>
public sealed class UserChange
{
    /// <summary>The account as it was loaded (null: a new account).</summary>
    public DbUserAccount? Original { get; init; }
    public List<PrivilegeScope> OriginalScopes { get; init; } = [];

    public required string Name { get; init; }
    public string Host { get; init; } = "";

    /// <summary>null: unchanged (for an existing account).</summary>
    public string? Password { get; init; }

    public List<PrivilegeScope> Scopes { get; init; } = [];
}

/// <summary>User accounts and their privileges, like HeidiSQL's user manager (MySQL, MariaDB, SQL Server).</summary>
public static class UserAdmin
{
    public static bool Supported(DbKind kind) => kind is DbKind.MySql or DbKind.MariaDb or DbKind.SqlServer;

    public static bool HasHosts(DbKind kind) => kind is DbKind.MySql or DbKind.MariaDb;

    /// <summary>Table privileges exist on MySQL/MariaDB only here (SQL Server: server and database roles).</summary>
    public static bool HasTableLevel(DbKind kind) => kind is DbKind.MySql or DbKind.MariaDb;

    // ---- MySQL / MariaDB ------------------------------------------------------------

    private static readonly string[] MySqlDatabaseLevel =
    [
        "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "GRANT OPTION", "REFERENCES", "INDEX", "ALTER",
        "CREATE TEMPORARY TABLES", "LOCK TABLES", "EXECUTE", "CREATE VIEW", "SHOW VIEW", "CREATE ROUTINE", "ALTER ROUTINE",
        "EVENT", "TRIGGER", "DELETE HISTORY", "SHOW CREATE ROUTINE"
    ];

    private static readonly string[] MySqlTableLevel =
    [
        "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "GRANT OPTION", "REFERENCES", "INDEX", "ALTER",
        "CREATE VIEW", "SHOW VIEW", "TRIGGER", "DELETE HISTORY"
    ];

    private static readonly string[] SqlServerRoles =
        ["sysadmin", "serveradmin", "securityadmin", "processadmin", "setupadmin", "bulkadmin", "diskadmin", "dbcreator"];

    private static readonly string[] SqlServerDatabaseRoles =
    [
        "db_owner", "db_datareader", "db_datawriter", "db_ddladmin", "db_securityadmin", "db_accessadmin",
        "db_backupoperator", "db_denydatareader", "db_denydatawriter"
    ];

    /// <summary>A MySQL string literal.</summary>
    public static string Literal(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "''") + "'";

    /// <summary>The account in GRANT/CREATE USER syntax: 'name'@'host'.</summary>
    public static string Account(string name, string host) => $"{Literal(name)}@{Literal(host)}";

    /// <summary>A database name as a GRANT pattern: _ and % match any character unless escaped (HeidiSQL does the same).</summary>
    public static string EscapePattern(string database) => database.Replace("\\", "\\\\").Replace("_", "\\_").Replace("%", "\\%");

    public static string UnescapePattern(string pattern) =>
        System.Text.RegularExpressions.Regex.Replace(pattern, @"\\(.)", "$1");

    private static bool IsMySql(DbSession s) => s.Profile.Kind is DbKind.MySql or DbKind.MariaDb;

    public static async Task<List<DbUserAccount>> ListAsync(DbSession s, CancellationToken ct)
    {
        var list = new List<DbUserAccount>();
        if (IsMySql(s))
        {
            await using var cmd = s.CreateCommand("SELECT * FROM mysql.user");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            int Col(string n) { for (var i = 0; i < r.FieldCount; i++) if (r.GetName(i).Equals(n, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
            int user = Col("User"), host = Col("Host"), plugin = Col("plugin"), isRole = Col("is_role");
            while (await r.ReadAsync(ct))
            {
                if (isRole >= 0 && Text(r, isRole) == "Y") continue; // MariaDB roles are not accounts
                list.Add(new DbUserAccount(Text(r, user), Text(r, host), plugin >= 0 ? Text(r, plugin) : ""));
            }
        }
        else
        {
            await using var cmd = s.CreateCommand(
                "SELECT name, type_desc FROM sys.server_principals WHERE type IN ('S','U','G') AND name NOT LIKE '##%' AND name NOT LIKE 'NT %'");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new DbUserAccount(r.GetString(0), "", r.GetString(1) switch
                {
                    "SQL_LOGIN" => "SQL Server login",
                    "WINDOWS_LOGIN" => "Windows login",
                    "WINDOWS_GROUP" => "Windows group",
                    var t => t
                }));
        }
        return list.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Host, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Text(DbDataReader r, int i)
    {
        if (r.IsDBNull(i)) return "";
        var v = r.GetValue(i);
        return v is byte[] b ? System.Text.Encoding.UTF8.GetString(b) : Convert.ToString(v) ?? "";
    }

    public static async Task<PrivilegeCatalog> GetCatalogAsync(DbSession s, CancellationToken ct)
    {
        if (!IsMySql(s))
        {
            var roles = new List<string>(SqlServerRoles);
            await using var cmd = s.CreateCommand("SELECT name FROM sys.server_principals WHERE type = 'R' AND name <> 'public' AND is_fixed_role = 0");
            try
            {
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) roles.Add(r.GetString(0));
            }
            catch (DbException) { /* SQL Server 2008: no user-defined server roles */ }
            return new PrivilegeCatalog(roles, SqlServerDatabaseRoles, []);
        }

        var all = new List<string>();
        await using (var cmd = s.CreateCommand("SHOW PRIVILEGES"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var p = Text(r, 0).ToUpperInvariant();
                if (p is "USAGE" or "PROXY" || all.Contains(p)) continue;
                all.Add(p);
            }
        var global = all.OrderBy(p => p, StringComparer.Ordinal).ToList();
        var db = MySqlDatabaseLevel.Where(all.Contains).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var table = MySqlTableLevel.Where(all.Contains).OrderBy(p => p, StringComparer.Ordinal).ToList();
        return new PrivilegeCatalog(global, db, table);
    }

    public static async Task<List<PrivilegeScope>> GetPrivilegesAsync(DbSession s, DbUserAccount user, CancellationToken ct)
    {
        var scopes = new Dictionary<string, PrivilegeScope>();
        PrivilegeScope Scope(PrivilegeLevel level, string? db = null, string? table = null)
        {
            var sc = new PrivilegeScope(level, db, table);
            if (!scopes.TryGetValue(sc.Key, out var existing)) scopes[sc.Key] = existing = sc;
            return existing;
        }
        Scope(PrivilegeLevel.Global);

        if (IsMySql(s))
        {
            const string sql = """
                SELECT 'G', '', '', PRIVILEGE_TYPE, IS_GRANTABLE FROM information_schema.USER_PRIVILEGES WHERE GRANTEE = @g
                UNION ALL SELECT 'D', TABLE_SCHEMA, '', PRIVILEGE_TYPE, IS_GRANTABLE FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE = @g
                UNION ALL SELECT 'T', TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE, IS_GRANTABLE FROM information_schema.TABLE_PRIVILEGES WHERE GRANTEE = @g
                """;
            await using var cmd = s.CreateCommand(sql);
            var p = cmd.CreateParameter();
            p.ParameterName = "@g";
            p.Value = $"'{user.Name}'@'{user.Host}'";
            cmd.Parameters.Add(p);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sc = Text(r, 0) switch
                {
                    "G" => Scope(PrivilegeLevel.Global),
                    "D" => Scope(PrivilegeLevel.Database, Text(r, 1)),
                    _ => Scope(PrivilegeLevel.Table, Text(r, 1), Text(r, 2))
                };
                var priv = Text(r, 3).ToUpperInvariant();
                if (priv != "USAGE") sc.Privileges.Add(priv);
                if (Text(r, 4) == "YES") sc.Privileges.Add("GRANT OPTION");
            }
            return scopes.Values.OrderBy(x => x.Level).ThenBy(x => x.Database).ThenBy(x => x.Table).ToList();
        }

        // SQL Server: server roles of the login, then the login's user and roles in each database it can open
        var global = Scope(PrivilegeLevel.Global);
        await using (var cmd = s.CreateCommand("""
            SELECT r.name FROM sys.server_role_members m
            JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
            JOIN sys.server_principals l ON l.principal_id = m.member_principal_id
            WHERE l.name = @n
            """))
        {
            AddParameter(cmd, "@n", user.Name);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) global.Privileges.Add(r.GetString(0));
        }
        foreach (var db in await SqlServerDatabasesAsync(s, ct))
        {
            var q = s.Provider.Quote(db);
            await using var cmd = s.CreateCommand($"""
                SELECT u.name, r.name FROM {q}.sys.database_principals u
                LEFT JOIN {q}.sys.database_role_members m ON m.member_principal_id = u.principal_id
                LEFT JOIN {q}.sys.database_principals r ON r.principal_id = m.role_principal_id
                WHERE u.sid = SUSER_SID(@n)
                """);
            AddParameter(cmd, "@n", user.Name);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var sc = Scope(PrivilegeLevel.Database, db);
                    sc.DatabaseUser = r.GetString(0);
                    if (!r.IsDBNull(1)) sc.Privileges.Add(r.GetString(1));
                }
            }
            catch (DbException) { /* a database we may not read */ }
        }
        return scopes.Values.OrderBy(x => x.Level).ThenBy(x => x.Database).ToList();
    }

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static async Task<List<string>> SqlServerDatabasesAsync(DbSession s, CancellationToken ct)
    {
        var list = new List<string>();
        await using var cmd = s.CreateCommand("SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
        return list;
    }

    // ---- saving -----------------------------------------------------------------------

    /// <summary>The statements that turn the account as loaded into the account as edited.</summary>
    public static List<string> Script(DbKind kind, UserChange c)
    {
        if (string.IsNullOrWhiteSpace(c.Name)) throw new InvalidOperationException("Enter a user name.");
        return kind is DbKind.MySql or DbKind.MariaDb ? MySqlScript(c) : SqlServerScript(c);
    }

    private static List<string> MySqlScript(UserChange c)
    {
        var sql = new List<string>();
        var host = string.IsNullOrWhiteSpace(c.Host) ? "%" : c.Host.Trim();
        var acct = Account(c.Name, host);
        if (c.Original == null)
            sql.Add($"CREATE USER {acct}" + (string.IsNullOrEmpty(c.Password) ? "" : $" IDENTIFIED BY {Literal(c.Password)}"));
        else
        {
            if (c.Original.Name != c.Name || c.Original.Host != host)
                sql.Add($"RENAME USER {Account(c.Original.Name, c.Original.Host)} TO {acct}");
            if (c.Password != null) sql.Add($"ALTER USER {acct} IDENTIFIED BY {Literal(c.Password)}");
        }

        foreach (var (old, now) in Pair(c.OriginalScopes, c.Scopes))
        {
            var target = now ?? old!;
            var on = target.Level switch
            {
                PrivilegeLevel.Global => "*.*",
                PrivilegeLevel.Database => $"`{target.Database!.Replace("`", "``")}`.*",
                _ => $"`{target.Database!.Replace("`", "``")}`.`{target.Table!.Replace("`", "``")}`"
            };
            var before = old?.Privileges ?? [];
            var after = now?.Privileges ?? [];
            var revoke = before.Where(p => !after.Contains(p)).OrderBy(p => p).ToList();
            var grant = after.Where(p => !before.Contains(p)).OrderBy(p => p).ToList();
            if (revoke.Count > 0) sql.Add($"REVOKE {string.Join(", ", revoke)} ON {on} FROM {acct}");
            if (grant.Count > 0)
            {
                var withGrant = grant.Remove("GRANT OPTION");
                sql.Add($"GRANT {(grant.Count > 0 ? string.Join(", ", grant) : "USAGE")} ON {on} TO {acct}" + (withGrant ? " WITH GRANT OPTION" : ""));
            }
        }
        return sql;
    }

    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
    private static string NLiteral(string s) => "N'" + s.Replace("'", "''") + "'";

    private static List<string> SqlServerScript(UserChange c)
    {
        var sql = new List<string>();
        var login = Q(c.Name.Trim());
        if (c.Original == null)
        {
            if (c.Name.Contains('\\') && string.IsNullOrEmpty(c.Password)) sql.Add($"CREATE LOGIN {login} FROM WINDOWS");
            else sql.Add($"CREATE LOGIN {login} WITH PASSWORD = {NLiteral(c.Password ?? "")}");
        }
        else
        {
            if (c.Original.Name != c.Name.Trim()) sql.Add($"ALTER LOGIN {Q(c.Original.Name)} WITH NAME = {login}");
            if (c.Password != null) sql.Add($"ALTER LOGIN {login} WITH PASSWORD = {NLiteral(c.Password)}");
        }

        var databaseStatements = new List<string>();
        foreach (var (old, now) in Pair(c.OriginalScopes, c.Scopes))
        {
            var before = old?.Privileges ?? [];
            var after = now?.Privileges ?? [];
            if ((now ?? old)!.Level == PrivilegeLevel.Global)
            {
                foreach (var r in before.Where(p => !after.Contains(p)).OrderBy(p => p)) sql.Add($"ALTER SERVER ROLE {Q(r)} DROP MEMBER {login}");
                foreach (var r in after.Where(p => !before.Contains(p)).OrderBy(p => p)) sql.Add($"ALTER SERVER ROLE {Q(r)} ADD MEMBER {login}");
                continue;
            }
            var db = (now ?? old)!.Database!;
            var user = old?.DatabaseUser ?? now?.DatabaseUser;
            var changes = new List<string>();
            if (now == null)
            {
                if (user != null) changes.Add($"DROP USER {Q(user)}");
            }
            else
            {
                if (user == null)
                {
                    user = c.Name.Trim();
                    changes.Add($"CREATE USER {Q(user)} FOR LOGIN {login}");
                }
                foreach (var r in before.Where(p => !after.Contains(p)).OrderBy(p => p)) changes.Add($"ALTER ROLE {Q(r)} DROP MEMBER {Q(user)}");
                foreach (var r in after.Where(p => !before.Contains(p)).OrderBy(p => p)) changes.Add($"ALTER ROLE {Q(r)} ADD MEMBER {Q(user)}");
            }
            if (changes.Count == 0) continue;
            databaseStatements.Add($"USE {Q(db)}");
            databaseStatements.AddRange(changes);
        }
        sql.AddRange(databaseStatements);
        return sql;
    }

    private static IEnumerable<(PrivilegeScope? Old, PrivilegeScope? New)> Pair(List<PrivilegeScope> before, List<PrivilegeScope> after)
    {
        var old = before.ToDictionary(x => x.Key);
        foreach (var n in after) yield return (old.Remove(n.Key, out var o) ? o : null, n);
        foreach (var o in old.Values) yield return (o, null);
    }

    /// <summary>Runs the statements in order; on SQL Server the connection is put back in the database it was in.</summary>
    public static async Task SaveAsync(DbSession s, IReadOnlyList<string> statements, Action<string>? log, CancellationToken ct)
    {
        string? database = null;
        if (!IsMySql(s) && statements.Any(x => x.StartsWith("USE ", StringComparison.Ordinal)))
            database = Convert.ToString(await ScalarAsync(s, "SELECT DB_NAME()", ct));
        try
        {
            foreach (var sql in statements)
            {
                log?.Invoke(sql.StartsWith("CREATE USER", StringComparison.Ordinal) || sql.Contains("PASSWORD") || sql.Contains("IDENTIFIED BY")
                    ? HidePassword(sql) : sql);
                await s.ExecuteAsync(sql, ct);
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(database))
                try { await s.ExecuteAsync($"USE {Q(database)}", CancellationToken.None); } catch (DbException) { }
        }
    }

    /// <summary>For the log: the password is not written out.</summary>
    public static string HidePassword(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(sql, @"(IDENTIFIED BY|PASSWORD\s*=)\s*N?'(?:[^'\\]|''|\\.)*'", "$1 '********'",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static async Task<object?> ScalarAsync(DbSession s, string sql, CancellationToken ct)
    {
        await using var cmd = s.CreateCommand(sql);
        return await cmd.ExecuteScalarAsync(ct);
    }

    public static async Task DropAsync(DbSession s, DbUserAccount user, IReadOnlyList<PrivilegeScope> scopes, Action<string>? log, CancellationToken ct)
    {
        var sql = new List<string>();
        if (IsMySql(s)) sql.Add($"DROP USER {Account(user.Name, user.Host)}");
        else
        {
            // the login's users in the databases first, or they are left behind without a login
            foreach (var sc in scopes.Where(x => x is { Level: PrivilegeLevel.Database, DatabaseUser: not null }))
            {
                sql.Add($"USE {Q(sc.Database!)}");
                sql.Add($"DROP USER {Q(sc.DatabaseUser!)}");
            }
            sql.Add("USE [master]");
            sql.Add($"DROP LOGIN {Q(user.Name)}");
        }
        await SaveAsync(s, sql, log, ct);
    }
}
