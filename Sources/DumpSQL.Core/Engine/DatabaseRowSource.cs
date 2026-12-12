using System.Data;
using System.Data.Common;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Core.Engine;

/// <summary>Reads table data in small keyset-paged chunks (one short query per chunk, no long running cursors).</summary>
internal sealed class DatabaseRowSource(JobEndpoint endpoint, ThrottleOptions throttle, Action<string> log) : IRowSource
{
    private DbSession? _session;
    private List<TableInfo>? _tables;

    private ConnectionProfile Profile => endpoint.Profile ?? throw new InvalidOperationException("Source connection is missing.");

    public DbKind Kind => Profile.Kind;

    /// <summary>Read TIMESTAMP values in UTC (MySQL/MariaDB).</summary>
    public bool UtcTimestamps { get; init; }

    private IDbProvider Provider => DbProviders.Get(Kind);

    private string Database => endpoint.Database ?? Profile.Database;

    private async Task<DbSession> SessionAsync(CancellationToken ct)
    {
        if (_session is { Connection.State: ConnectionState.Open }) return _session;
        await SuspendAsync();
        _session = await ConnectionFactory.OpenAsync(Profile, Database, ct);
        if (UtcTimestamps) await TimeZones.UseUtcAsync(_session, ct);
        if (throttle.ReadUncommitted && _session.Provider.LowImpactReadSession() is { } sql)
        {
            try { await _session.ExecuteAsync(sql, ct); }
            catch (DbException ex) { log("Could not set low impact read mode: " + ex.Message); }
        }
        return _session;
    }

    public async Task<TableSchema> LoadSchemaAsync(TableState table, CancellationToken ct)
    {
        var s = await SessionAsync(ct);
        var tables = _tables ??= await s.Provider.GetTablesAsync(s.Connection, Database, ct);
        var info = tables.FirstOrDefault(t => t.Name == table.Name && (t.Schema ?? "") == (table.Schema ?? ""))
                   ?? tables.FirstOrDefault(t => t.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException($"Table {table.DisplayName} not found in source.");
        var schema = await s.Provider.GetTableSchemaAsync(s.Connection, Database, info, ct);
        return schema;
    }

    public async Task<long?> CountRowsAsync(TableSchema schema, CancellationToken ct)
    {
        if (schema.Table.RowCount is > 0) return schema.Table.RowCount; // engine statistics: cheap estimate
        var s = await SessionAsync(ct);
        return await s.Provider.CountRowsAsync(s.Connection, schema.Table.Schema, schema.Table.Name, ct);
    }

    public async Task<RowChunk> ReadChunkAsync(TableSchema schema, TableState state, int maxRows, CancellationToken ct)
    {
        var s = await SessionAsync(ct);
        var p = s.Provider;
        var columns = schema.Columns;
        var select = columns.Select(p.SelectExpression).ToList();

        var key = schema.GetPagingKey().ToList();
        if (key.Count == 0 && Kind == DbKind.Sqlite && !schema.Table.IsView
            && schema.NativeCreateSql?.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) != true)
            key.Add("rowid");

        // Positions of the key values in the result; keys that are not selected columns are appended.
        var keyIndex = new List<int>();
        foreach (var k in key)
        {
            var idx = columns.ToList().FindIndex(c => c.Name.Equals(k, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                select.Add($"{p.Quote(k)} AS {p.Quote("__dumpsql_" + k)}");
                idx = select.Count - 1;
            }
            keyIndex.Add(idx);
        }

        await using var cmd = s.CreateCommand("");
        if (key.Count > 0)
        {
            var hasLast = state.LastKey is { Count: > 0 } && state.LastKey.Count == key.Count;
            cmd.CommandText = p.BuildKeysetSelect(schema, select, key, hasLast, maxRows, throttle.ReadUncommitted);
            if (hasLast)
            {
                for (var i = 0; i < key.Count; i++)
                {
                    var prm = cmd.CreateParameter();
                    prm.ParameterName = p.ParameterName(i);
                    prm.Value = state.LastKey![i].ToObject() ?? DBNull.Value;
                    if (Kind == DbKind.SqlServer && schema.FindColumn(key[i])?.BaseType is "varchar" or "char")
                        prm.DbType = DbType.AnsiString; // avoid implicit conversion (index scans)
                    cmd.Parameters.Add(prm);
                }
            }
        }
        else
        {
            cmd.CommandText = p.BuildOffsetSelect(schema, select, state.Offset, maxRows, throttle.ReadUncommitted);
        }

        var rows = new List<object?[]>(Math.Min(maxRows, 100_000));
        object?[]? lastKey = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            var width = r.FieldCount;
            while (await r.ReadAsync(ct))
            {
                var all = new object?[width];
                for (var i = 0; i < width; i++) all[i] = ReadValue(r, i);
                lastKey = keyIndex.Select(i => all[i]).ToArray();
                rows.Add(width == columns.Count ? all : all[..columns.Count]);
            }
        }

        return new RowChunk
        {
            Columns = columns,
            Rows = rows,
            RowCount = rows.Count,
            LastKey = key.Count > 0 ? lastKey : null,
            IsLast = rows.Count < maxRows
        };
    }

    private static object? ReadValue(DbDataReader r, int i)
    {
        if (r.IsDBNull(i)) return null;
        try
        {
            return ValueConverter.Normalize(r.GetValue(i));
        }
        catch (Exception ex) when (ex is OverflowException or InvalidCastException or FormatException)
        {
            // e.g. MySQL DECIMAL(65,30) beyond System.Decimal: keep the exact text.
            return r.GetString(i);
        }
    }

    public async Task<List<DbObjectInfo>> GetObjectsAsync(CancellationToken ct)
    {
        var s = await SessionAsync(ct);
        return await s.Provider.GetObjectsAsync(s.Connection, Database, true, ct);
    }

    public async Task SuspendAsync()
    {
        if (_session != null)
        {
            var s = _session;
            _session = null;
            await s.DisposeAsync();
        }
    }

    public ValueTask DisposeAsync() => new(SuspendAsync());
}
