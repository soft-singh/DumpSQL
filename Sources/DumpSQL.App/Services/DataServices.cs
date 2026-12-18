using System.Data;
using System.Data.Common;
using System.Diagnostics;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;

namespace DumpSQL.App.Services;

public sealed class QueryResult
{
    public string Title { get; init; } = "";
    public DataView? Data { get; init; }
    public string Message { get; init; } = "";
}

public static class DataServices
{
    /// <summary>Reads a result set into a DataTable without schema constraints (they break editing of partial data).</summary>
    public static async Task<DataTable> ReadTableAsync(DbDataReader r, int maxRows, CancellationToken ct)
    {
        var dt = new DataTable();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < r.FieldCount; i++)
        {
            var name = r.GetName(i);
            if (string.IsNullOrEmpty(name)) name = $"Column{i + 1}";
            var unique = name;
            var n = 2;
            while (!names.Add(unique)) unique = $"{name}_{n++}";
            Type type;
            try { type = r.GetFieldType(i); }
            catch { type = typeof(object); }
            if (type == typeof(DateOnly)) type = typeof(DateTime);
            if (type == typeof(TimeOnly)) type = typeof(TimeSpan);
            dt.Columns.Add(new DataColumn(unique, type == typeof(object) || type.IsValueType || type == typeof(string) || type == typeof(byte[]) ? type : typeof(object)));
        }
        dt.BeginLoadData();
        var values = new object[r.FieldCount];
        var count = 0;
        while (count < maxRows && await r.ReadAsync(ct))
        {
            for (var i = 0; i < values.Length; i++)
            {
                object v;
                try { v = r.IsDBNull(i) ? DBNull.Value : ValueConverter.Normalize(r.GetValue(i)) ?? DBNull.Value; }
                catch (Exception ex) when (ex is OverflowException or InvalidCastException) { v = r.GetString(i); }
                if (v != DBNull.Value && !dt.Columns[i].DataType.IsInstanceOfType(v))
                {
                    try { v = Convert.ChangeType(v, dt.Columns[i].DataType, System.Globalization.CultureInfo.InvariantCulture); }
                    catch { v = DBNull.Value; }
                }
                values[i] = v;
            }
            dt.Rows.Add(values);
            count++;
        }
        dt.EndLoadData();
        dt.AcceptChanges();
        return dt;
    }

    public static async Task<DataTable> LoadPageAsync(DbSession s, string database, TableInfo table, string? where, string? orderBy, long offset, int limit, CancellationToken ct)
    {
        await s.Provider.UseDatabaseAsync(s.Connection, database, ct);
        await using var cmd = s.CreateCommand(s.Provider.BuildDataSelect(table.Schema, table.Name, where, orderBy, offset, limit));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await ReadTableAsync(r, limit, ct);
    }

    /// <summary>Writes grid edits back using the primary key. Returns the number of affected rows.</summary>
    public static async Task<int> SaveChangesAsync(DbSession s, string database, TableSchema schema, DataTable dt, CancellationToken ct)
    {
        var p = s.Provider;
        var pk = schema.PrimaryKey;
        if (pk.Count == 0) throw new InvalidOperationException("The table has no primary key; rows cannot be identified for editing.");
        await p.UseDatabaseAsync(s.Connection, database, ct);
        var table = p.QualifiedName(schema.Table.Schema, schema.Table.Name);
        var changes = dt.GetChanges();
        if (changes == null) return 0;

        var affected = 0;
        await using var tx = await s.Connection.BeginTransactionAsync(ct);
        try
        {
            foreach (DataRow row in changes.Rows)
            {
                await using var cmd = s.CreateCommand("");
                cmd.Transaction = tx;
                var n = 0;
                string Param(object? value)
                {
                    var name = p.ParameterName(n++);
                    var prm = cmd.CreateParameter();
                    prm.ParameterName = name;
                    prm.Value = value ?? DBNull.Value;
                    cmd.Parameters.Add(prm);
                    return name;
                }
                string Where() => string.Join(" AND ", pk.Select(k => $"{p.Quote(k)} = {Param(row[k, DataRowVersion.Original])}"));

                switch (row.RowState)
                {
                    case DataRowState.Deleted:
                        cmd.CommandText = $"DELETE FROM {table} WHERE {Where()}";
                        break;
                    case DataRowState.Modified:
                    {
                        var sets = new List<string>();
                        foreach (DataColumn c in changes.Columns)
                        {
                            if (Equals(row[c, DataRowVersion.Original], row[c, DataRowVersion.Current])) continue;
                            var col = schema.FindColumn(c.ColumnName);
                            if (col == null || col.IsReadOnly) continue;
                            sets.Add($"{p.Quote(col.Name)} = {Param(row[c] == DBNull.Value ? null : p.ToProviderValue(row[c], col))}");
                        }
                        if (sets.Count == 0) continue;
                        cmd.CommandText = $"UPDATE {table} SET {string.Join(", ", sets)} WHERE {Where()}";
                        break;
                    }
                    case DataRowState.Added:
                    {
                        var cols = new List<string>();
                        var vals = new List<string>();
                        foreach (DataColumn c in changes.Columns)
                        {
                            var col = schema.FindColumn(c.ColumnName);
                            if (col == null || col.IsReadOnly || row[c] == DBNull.Value) continue;
                            cols.Add(p.Quote(col.Name));
                            vals.Add(Param(p.ToProviderValue(row[c], col)));
                        }
                        cmd.CommandText = cols.Count == 0
                            ? $"INSERT INTO {table} DEFAULT VALUES"
                            : $"INSERT INTO {table} ({string.Join(", ", cols)}) VALUES ({string.Join(", ", vals)})";
                        break;
                    }
                    default:
                        continue;
                }
                affected += await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        dt.AcceptChanges();
        return affected;
    }

    /// <summary>
    /// Executes a script (one or more statements) and collects the result sets. Every statement and its outcome
    /// (rows affected, server warnings and notes, the error) is reported to <paramref name="log"/> as it happens,
    /// like HeidiSQL's message log. Stops at the first error; the results so far are kept.
    /// </summary>
    public static async Task<List<QueryResult>> ExecuteScriptAsync(DbSession s, string? database, string sql, int maxRows,
        Action<DbCommand> onCommand, Action<QueryLogLine> log, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        var results = new List<QueryResult>();
        var statements = SqlStatementSplitter.Split(sql, s.Provider.ScriptDialect).ToList();
        int index = 0, done = 0, warnings = 0, errors = 0;
        long affected = 0;
        var stopped = false;
        using var messages = ServerMessages.Capture(s.Connection);
        try
        {
            if (!string.IsNullOrEmpty(database)) await s.Provider.UseDatabaseAsync(s.Connection, database, ct);
            foreach (var st in statements)
            {
                index++;
                log(QueryLog.Statement(st));
                var sw = Stopwatch.StartNew();
                try
                {
                    await using var cmd = s.CreateCommand(st);
                    onCommand(cmd);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    var set = 0;
                    do
                    {
                        if (r.FieldCount > 0)
                        {
                            set++;
                            var dt = await ReadTableAsync(r, maxRows, ct);
                            var limited = dt.Rows.Count >= maxRows;
                            results.Add(new QueryResult
                            {
                                Title = statements.Count == 1 && set == 1 ? "Result" : $"Result {index}.{set}",
                                Data = dt.DefaultView,
                                Message = $"{dt.Rows.Count:N0} rows{(limited ? $" (limited to {maxRows:N0})" : "")} in {sw.Elapsed.TotalSeconds:N3}s"
                            });
                            log(QueryLog.ResultSet(results.Count(x => x.Data != null), dt.Rows.Count, limited, sw.Elapsed));
                        }
                    } while (await r.NextResultAsync(ct));
                    await r.DisposeAsync(); // the server's warnings arrive when the reader is finished
                    if (set == 0)
                    {
                        var n = Math.Max(0, r.RecordsAffected);
                        affected += n;
                        log(QueryLog.Affected(n, sw.Elapsed));
                    }
                    done++;
                }
                catch (OperationCanceledException)
                {
                    stopped = true;
                    break;
                }
                catch (DbException ex) when (ct.IsCancellationRequested)
                {
                    _ = ex;
                    stopped = true;
                    break;
                }
                catch (DbException ex)
                {
                    errors++;
                    log(QueryLog.Error(ex.Message));
                    break;
                }
                finally
                {
                    foreach (var m in messages.Take())
                    {
                        if (!m.Level.Equals("Note", StringComparison.OrdinalIgnoreCase)) warnings++;
                        log(QueryLog.Message(m));
                    }
                }
            }
        }
        finally
        {
            log(QueryLog.Summary(done, statements.Count, affected, warnings, errors, stopped, total.Elapsed));
        }
        return results;
    }
}
