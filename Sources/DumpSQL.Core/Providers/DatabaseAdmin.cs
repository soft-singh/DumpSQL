using System.Data.Common;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

/// <summary>Thrown when a database cannot be changed because other connections use it (SQL Server).</summary>
public sealed class DatabaseInUseException(string message, Exception inner) : Exception(message, inner);

/// <summary>Create, rename and drop databases (servers only; a SQLite file has just one database).</summary>
public static class DatabaseAdmin
{
    private static readonly HashSet<string> SystemDatabases = new(StringComparer.OrdinalIgnoreCase)
    {
        "mysql", "information_schema", "performance_schema", "sys", "master", "model", "msdb", "tempdb"
    };

    public static bool IsSystemDatabase(string name) => SystemDatabases.Contains(name);

    public static bool Supported(DbKind kind) => kind is DbKind.SqlServer or DbKind.MySql or DbKind.MariaDb;

    public static async Task CreateAsync(DbSession s, string name, CancellationToken ct)
    {
        CheckName(name);
        var p = s.Provider;
        await s.ExecuteAsync(s.Profile.Kind == DbKind.SqlServer
            ? $"CREATE DATABASE {p.Quote(name)}"
            : $"CREATE DATABASE {p.Quote(name)} CHARACTER SET utf8mb4", ct);
    }

    /// <param name="closeOtherConnections">SQL Server: disconnect other users first (their open transactions are rolled back).</param>
    public static async Task DropAsync(DbSession s, string name, bool closeOtherConnections, CancellationToken ct)
    {
        CheckChangeable(s, name);
        var q = s.Provider.Quote(name);
        if (s.Profile.Kind == DbKind.SqlServer)
        {
            await s.ExecuteAsync("USE master", ct); // our own connection must not be in it
            try
            {
                if (closeOtherConnections) await s.ExecuteAsync($"ALTER DATABASE {q} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);
                await s.ExecuteAsync($"DROP DATABASE {q}", ct);
            }
            catch (DbException ex) when (IsInUse(ex))
            {
                throw new DatabaseInUseException($"The database {name} is in use by other connections.", ex);
            }
            return;
        }
        await s.ExecuteAsync($"DROP DATABASE {q}", ct);
    }

    /// <summary>
    /// SQL Server renames in place. MySQL/MariaDB have no RENAME DATABASE: the new database is created, all tables are
    /// moved into it with one RENAME TABLE (fast, no data is copied) and the empty old database is dropped. Views,
    /// routines, triggers and events cannot be moved that way, so a database that has them is refused.
    /// </summary>
    public static async Task RenameAsync(DbSession s, string oldName, string newName, bool closeOtherConnections, CancellationToken ct)
    {
        CheckChangeable(s, oldName);
        CheckName(newName);
        if (oldName == newName) return;
        var p = s.Provider;
        var existing = await p.GetDatabasesAsync(s.Connection, ct);
        if (existing.Contains(newName, StringComparer.OrdinalIgnoreCase) && !oldName.Equals(newName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"A database named {newName} already exists.");

        if (s.Profile.Kind == DbKind.SqlServer)
        {
            var q = p.Quote(oldName);
            await s.ExecuteAsync("USE master", ct);
            try
            {
                if (closeOtherConnections) await s.ExecuteAsync($"ALTER DATABASE {q} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);
                await s.ExecuteAsync($"ALTER DATABASE {q} MODIFY NAME = {p.Quote(newName)}", ct);
                if (closeOtherConnections) await s.ExecuteAsync($"ALTER DATABASE {p.Quote(newName)} SET MULTI_USER", ct);
            }
            catch (DbException ex) when (IsInUse(ex))
            {
                throw new DatabaseInUseException($"The database {oldName} is in use by other connections.", ex);
            }
            return;
        }

        // MySQL / MariaDB
        var lit = "'" + oldName.Replace("\\", "\\\\").Replace("'", "''") + "'";
        var others = await ScalarAsync(s, $"""
            SELECT (SELECT COUNT(*) FROM information_schema.VIEWS WHERE TABLE_SCHEMA = {lit})
                 + (SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = {lit})
                 + (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = {lit})
                 + (SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA = {lit})
            """, ct);
        if (others > 0)
            throw new InvalidOperationException(
                $"{oldName} has {others} view(s), procedure(s), function(s), trigger(s) or event(s). MySQL and MariaDB cannot rename a database, " +
                "and these objects cannot be moved to a new one automatically. Use a Transfer job to copy the database under the new name instead.");

        string? charset = null, collation = null;
        await using (var cmd = s.CreateCommand($"SELECT DEFAULT_CHARACTER_SET_NAME, DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = {lit}"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct)) { charset = r.GetString(0); collation = r.GetString(1); }

        var tables = new List<string>();
        await using (var cmd = s.CreateCommand($"SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = {lit} AND TABLE_TYPE = 'BASE TABLE'"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) tables.Add(r.GetString(0));

        await s.ExecuteAsync($"CREATE DATABASE {p.Quote(newName)}" + (charset != null ? $" CHARACTER SET {charset} COLLATE {collation}" : ""), ct);
        if (tables.Count > 0)
        {
            try
            {
                // one statement: all tables move, or none
                await s.ExecuteAsync("RENAME TABLE " + string.Join(", ", tables.Select(t => $"{p.Quote(oldName)}.{p.Quote(t)} TO {p.Quote(newName)}.{p.Quote(t)}")), ct);
            }
            catch
            {
                try { await s.ExecuteAsync($"DROP DATABASE {p.Quote(newName)}", ct); } catch (DbException) { }
                throw;
            }
        }
        var left = await ScalarAsync(s, $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = {lit}", ct);
        if (left == 0) await s.ExecuteAsync($"DROP DATABASE {p.Quote(oldName)}", ct);
    }

    private static async Task<long> ScalarAsync(DbSession s, string sql, CancellationToken ct)
    {
        await using var cmd = s.CreateCommand(sql);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private static void CheckChangeable(DbSession s, string name)
    {
        if (!Supported(s.Profile.Kind)) throw new NotSupportedException("A SQLite file has one database: delete or rename the file instead.");
        if (IsSystemDatabase(name)) throw new InvalidOperationException($"{name} is a system database and cannot be changed.");
    }

    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim()) throw new ArgumentException("Enter a database name without leading or trailing spaces.");
        if (name.Length > 64) throw new ArgumentException("A database name can have at most 64 characters.");
        if (IsSystemDatabase(name)) throw new ArgumentException($"{name} is reserved.");
    }

    /// <summary>SQL Server error 3701/5030/3702: database in use.</summary>
    private static bool IsInUse(DbException ex) =>
        ex.Message.Contains("in use", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("exclusive lock", StringComparison.OrdinalIgnoreCase);
}
