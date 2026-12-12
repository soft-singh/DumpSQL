using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

/// <summary>
/// MySQL / MariaDB TIMESTAMP values are stored in UTC and shown in the session's time zone. Jobs read and
/// write them with the session in UTC (like HeidiSQL's and mysqldump's exports), so the same moment arrives on
/// a server, or a PC, set to another time zone. DATETIME and the other engines are not affected.
/// </summary>
public static class TimeZones
{
    public static bool HasSessionTimeZone(DbKind kind) => kind is DbKind.MySql or DbKind.MariaDb;

    /// <summary>Statement that puts the session in UTC, or null for engines without a session time zone.</summary>
    public static string? UtcSessionSql(DbKind kind) => HasSessionTimeZone(kind) ? "SET time_zone = '+00:00'" : null;

    /// <summary>True when the table has columns whose value depends on the session time zone.</summary>
    public static bool HasTimestampColumns(TableSchema schema) =>
        HasSessionTimeZone(schema.SourceKind) && schema.Columns.Any(c => string.Equals(c.BaseType, "timestamp", StringComparison.OrdinalIgnoreCase));

    public static async Task UseUtcAsync(DbSession session, CancellationToken ct)
    {
        if (UtcSessionSql(session.Profile.Kind) is { } sql) await session.ExecuteAsync(sql, ct);
    }
}
