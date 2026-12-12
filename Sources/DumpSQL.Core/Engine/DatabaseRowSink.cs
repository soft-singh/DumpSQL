using System.Data;
using System.Data.Common;
using System.Text;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Core.Engine;

/// <summary>Writes chunks into a database; each chunk is one transaction.</summary>
internal sealed class DatabaseRowSink(JobEndpoint endpoint, JobOptions options, Action<string> log) : IRowSink
{
    private DbSession? _session;

    private ConnectionProfile Profile => endpoint.Profile ?? throw new InvalidOperationException("Target connection is missing.");

    private IDbProvider Provider => DbProviders.Get(Profile.Kind);

    private string Database => endpoint.Database ?? Profile.Database;

    /// <summary>The rows hold MySQL/MariaDB TIMESTAMP values in UTC (see <see cref="TimeZones"/>).</summary>
    public bool TimestampsAreUtc { get; init; }

    private bool _utcNoteShown;

    private bool SameFamily(TableSchema s) =>
        s.SourceKind == Profile.Kind || (s.SourceKind is DbKind.MySql or DbKind.MariaDb && Profile.Kind is DbKind.MySql or DbKind.MariaDb);

    private string? TargetSchema(TableSchema s) =>
        !Provider.SupportsSchemas ? null : options.TargetSchema ?? (s.SourceKind == Profile.Kind ? s.Table.Schema : null) ?? Provider.DefaultSchema;

    private string TargetName(TableSchema s) => Provider.QualifiedName(TargetSchema(s), s.Table.Name);

    private async Task<DbSession> SessionAsync(CancellationToken ct)
    {
        if (_session is { Connection.State: ConnectionState.Open }) return _session;
        await SuspendAsync();
        if (Profile.Kind == DbKind.Sqlite && !string.IsNullOrEmpty(Profile.FilePath))
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Profile.FilePath))!);
        _session = await ConnectionFactory.OpenAsync(Profile, Database, ct);
        // UTC values into a UTC session: the server stores exactly the same moments as the source
        if (TimestampsAreUtc) await TimeZones.UseUtcAsync(_session, ct);
        foreach (var sql in Provider.BeginBulkLoad())
        {
            try { await _session.ExecuteAsync(sql, ct); }
            catch (DbException ex) { log($"Warning: {sql}: {ex.Message}"); }
        }
        return _session;
    }

    public async Task OpenAsync(CancellationToken ct)
    {
        if (options.CreateDatabase && await ConnectionFactory.EnsureDatabaseAsync(Profile, Database, ct))
            log($"Created database {Database}");
        var s = await SessionAsync(ct);
        await EnsureSchemaAsync(s, options.TargetSchema, ct);
    }

    private readonly HashSet<string> _schemas = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a SQL Server schema when it does not exist.</summary>
    private async Task EnsureSchemaAsync(DbSession s, string? schema, CancellationToken ct)
    {
        if (Profile.Kind != DbKind.SqlServer || string.IsNullOrEmpty(schema) || schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) || !_schemas.Add(schema)) return;
        var lit = schema.Replace("'", "''");
        await s.ExecuteAsync($"IF SCHEMA_ID(N'{lit}') IS NULL EXEC(N'CREATE SCHEMA {Provider.Quote(schema).Replace("'", "''")}')", ct);
    }

    /// <summary>Source table definitions seen in this run (used to convert SQL Server views/routines).</summary>
    private readonly HashSet<TableSchema> _allTables = [];

    public async Task PrepareTableAsync(TableSchema schema, TableState state, CancellationToken ct)
    {
        _allTables.Add(schema);
        if (TimestampsAreUtc && !_utcNoteShown && !TimeZones.HasSessionTimeZone(Profile.Kind) && TimeZones.HasTimestampColumns(schema))
        {
            _utcNoteShown = true;
            log($"Note: TIMESTAMP columns (e.g. in {schema.Table.DisplayName}) are written as UTC times: {Profile.Kind} has no session time zone.");
        }
        if (state.Prepared) return;
        var s = await SessionAsync(ct);
        var tSchema = TargetSchema(schema);
        if (options.IncludeSchema) await EnsureSchemaAsync(s, tSchema, ct);
        var exists = await Provider.TableExistsAsync(s.Connection, tSchema, schema.Table.Name, ct);

        if (options.IncludeSchema)
        {
            switch (options.TableMode)
            {
                case TableMode.DropAndCreate:
                    if (exists) await s.ExecuteAsync(Provider.BuildDropTable(tSchema, schema.Table.Name), ct);
                    await CreateAsync(s, schema, ct);
                    state.Created = true;
                    break;
                case TableMode.Truncate:
                    if (exists) await s.ExecuteAsync(Provider.BuildTruncate(tSchema, schema.Table.Name), ct);
                    else { await CreateAsync(s, schema, ct); state.Created = true; }
                    break;
                case TableMode.CreateIfMissing:
                    if (!exists) { await CreateAsync(s, schema, ct); state.Created = true; }
                    break;
                case TableMode.Append:
                    if (!exists) throw new InvalidOperationException($"Target table {TargetName(schema)} does not exist.");
                    break;
            }
        }
        else if (options.TableMode == TableMode.Truncate && exists)
        {
            await s.ExecuteAsync(Provider.BuildTruncate(tSchema, schema.Table.Name), ct);
        }
        state.Prepared = true;
    }

    private bool UseNative(TableSchema schema) =>
        schema.SourceKind == Profile.Kind && !string.IsNullOrWhiteSpace(schema.NativeCreateSql) && string.IsNullOrEmpty(options.TargetSchema);

    private async Task CreateAsync(DbSession s, TableSchema schema, CancellationToken ct)
    {
        var sql = UseNative(schema) ? schema.NativeCreateSql! : Provider.BuildCreateTable(schema, TargetSchema(schema), false);
        log($"Creating table {TargetName(schema)}");
        await s.ExecuteAsync(sql, ct);
    }

    /// <summary>Columns that receive data (generated/rowversion columns are skipped when the target computes them).</summary>
    private List<ColumnInfo> InsertColumns(TableSchema schema) =>
        schema.Columns.Where(c => !(c.IsReadOnly && SameFamily(schema))).ToList();

    public async Task<long> WriteChunkAsync(TableSchema schema, TableState state, RowChunk chunk, int chunkIndex, CancellationToken ct)
    {
        var s = await SessionAsync(ct);
        await using var tx = await s.Connection.BeginTransactionAsync(ct);
        try
        {
            if (chunk.Statements != null)
            {
                foreach (var sql in chunk.Statements)
                    await s.ExecuteAsync(sql, ct, tx);
            }
            else if (chunk.Rows.Count > 0)
            {
                await InsertRowsAsync(s, tx, schema, chunk, ct);
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            throw;
        }
        return 0;
    }

    private async Task InsertRowsAsync(DbSession s, DbTransaction tx, TableSchema schema, RowChunk chunk, CancellationToken ct)
    {
        var p = Provider;
        var target = TargetName(schema);
        var cols = InsertColumns(schema);

        // map chunk columns → insert columns
        var map = cols.Select(c => chunk.Columns.ToList().FindIndex(x => x.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase))).ToArray();
        var present = Enumerable.Range(0, cols.Count).Where(i => map[i] >= 0).ToArray();
        cols = present.Select(i => cols[i]).ToList();
        map = present.Select(i => map[i]).ToArray();
        if (cols.Count == 0) return;

        var identity = cols.Any(c => c.IsIdentity) ? p.IdentityInsert(target, true) : null;
        if (identity != null) await s.ExecuteAsync(identity, ct, tx);

        var perStatement = Math.Max(1, Math.Min(Math.Min(options.RowsPerInsert, p.MaxRowsPerInsert), p.MaxParameters / cols.Count));
        DbCommand? full = null;
        try
        {
            for (var start = 0; start < chunk.Rows.Count; start += perStatement)
            {
                var count = Math.Min(perStatement, chunk.Rows.Count - start);
                DbCommand cmd;
                if (count == perStatement)
                {
                    full ??= BuildInsertCommand(s, tx, target, cols, count);
                    cmd = full;
                }
                else
                {
                    cmd = BuildInsertCommand(s, tx, target, cols, count);
                }
                var n = 0;
                for (var r = 0; r < count; r++)
                {
                    var row = chunk.Rows[start + r];
                    for (var c = 0; c < cols.Count; c++)
                        cmd.Parameters[n++].Value = p.ToProviderValue(row[map[c]], cols[c]) ?? DBNull.Value;
                }
                await cmd.ExecuteNonQueryAsync(ct);
                if (!ReferenceEquals(cmd, full)) await cmd.DisposeAsync();
            }
        }
        finally
        {
            if (full != null) await full.DisposeAsync();
        }

        if (identity != null) await s.ExecuteAsync(p.IdentityInsert(target, false)!, ct, tx);
    }

    private DbCommand BuildInsertCommand(DbSession s, DbTransaction tx, string target, List<ColumnInfo> cols, int rows)
    {
        var p = Provider;
        var sb = new StringBuilder();
        sb.Append("INSERT INTO ").Append(target).Append(" (").Append(string.Join(", ", cols.Select(c => p.Quote(c.Name)))).Append(") VALUES ");
        var cmd = s.CreateCommand("");
        cmd.Transaction = tx;
        var n = 0;
        for (var r = 0; r < rows; r++)
        {
            if (r > 0) sb.Append(',');
            sb.Append('(');
            for (var c = 0; c < cols.Count; c++)
            {
                if (c > 0) sb.Append(',');
                var name = p.ParameterName(n++);
                sb.Append(name);
                var prm = cmd.CreateParameter();
                prm.ParameterName = name;
                cmd.Parameters.Add(prm);
            }
            sb.Append(')');
        }
        cmd.CommandText = sb.ToString();
        return cmd;
    }

    public async Task FinalizeTableAsync(TableSchema schema, TableState state, CancellationToken ct)
    {
        if (!state.Created || !options.CreateIndexes) return;
        var s = await SessionAsync(ct);
        IEnumerable<string> statements = UseNative(schema)
            ? schema.NativeExtraSql
            : Provider.BuildCreateIndexes(schema, TargetSchema(schema));
        foreach (var sql in statements)
        {
            try { await s.ExecuteAsync(sql, ct); }
            catch (DbException ex) { log($"Warning: index on {TargetName(schema)} not created: {ex.Message}"); }
        }
    }


    public async Task FinalizeAllAsync(IReadOnlyList<TableState> tables, CancellationToken ct)
    {
        foreach (var d in tables.Select(t => t.Definition).OfType<TableSchema>()) _allTables.Add(d);
        if (!options.CreateForeignKeys) return;
        var s = await SessionAsync(ct);
        foreach (var t in tables.Where(t => t.Created && t.Definition != null))
        {
            if (UseNative(t.Definition!)) continue; // native DDL already contains the foreign keys
            foreach (var sql in Provider.BuildAddForeignKeys(t.Definition!, TargetSchema(t.Definition!)))
            {
                try { await s.ExecuteAsync(sql, ct); }
                catch (DbException ex) { log($"Warning: foreign key on {t.DisplayName} not created: {ex.Message}"); }
            }
        }
    }

    public async Task WriteObjectsAsync(List<DbObjectInfo> objects, DbKind sourceKind, CancellationToken ct)
    {
        var same = sourceKind == Profile.Kind || (sourceKind is DbKind.MySql or DbKind.MariaDb && Profile.Kind is DbKind.MySql or DbKind.MariaDb);
        if (!same && sourceKind == DbKind.SqlServer && Profile.Kind is DbKind.MySql or DbKind.MariaDb)
        {
            await WriteTranslatedObjectsAsync(objects, ct);
            return;
        }
        if (!same)
        {
            if (objects.Count > 0) log($"Skipped {objects.Count} views/routines/triggers: they cannot be translated from {sourceKind} to {Profile.Kind}.");
            return;
        }
        var s = await SessionAsync(ct);
        foreach (var o in objects.Where(o => !string.IsNullOrWhiteSpace(o.Definition)))
        {
            try
            {
                await s.ExecuteAsync(o.Definition!, ct);
                log($"Created {o.Type.ToLowerInvariant()} {o.DisplayName}");
            }
            catch (DbException ex)
            {
                log($"Warning: {o.Type.ToLowerInvariant()} {o.DisplayName} not created: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// SQL Server views, functions and procedures → MySQL/MariaDB. Objects that cannot be converted, or that fail
    /// (e.g. a view on another object that failed), are reported with the reason; the job goes on.
    /// </summary>
    private async Task WriteTranslatedObjectsAsync(List<DbObjectInfo> objects, CancellationToken ct)
    {
        var s = await SessionAsync(ct);
        var translated = Sql.TSqlToMySqlTranslator.ForTables(_allTables).TranslateAll(objects.Where(o => !string.IsNullOrWhiteSpace(o.Definition)));
        foreach (var t in translated.Where(t => !t.Success))
            log($"Warning: {t.Source.Type.ToLowerInvariant()} {t.Source.DisplayName} not converted: {t.Error}");

        // several passes: an object that depends on one created later succeeds in the next pass
        var pending = translated.Where(t => t.Success).ToList();
        var errors = new Dictionary<Sql.ObjectTranslation, string>();
        var created = 0;
        while (pending.Count > 0)
        {
            var failed = new List<Sql.ObjectTranslation>();
            foreach (var t in pending)
            {
                try
                {
                    if (Sql.TSqlToMySqlTranslator.DropStatement(t.Source) is { } drop && options.TableMode == TableMode.DropAndCreate)
                        await s.ExecuteAsync(drop, ct);
                    await s.ExecuteAsync(t.Sql!, ct);
                    created++;
                    log($"Created {t.Source.Type.ToLowerInvariant()} {t.Source.DisplayName} (converted from SQL Server)");
                }
                catch (DbException ex)
                {
                    errors[t] = ex.Message;
                    failed.Add(t);
                }
            }
            if (failed.Count == pending.Count) break;
            pending = failed;
        }
        foreach (var t in pending)
            log($"Warning: {t.Source.Type.ToLowerInvariant()} {t.Source.DisplayName} converted but not created: {errors[t]}");
        log($"Views/routines converted from SQL Server: {created} created, {objects.Count - created} skipped (see warnings).");
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        if (_session == null) return;
        foreach (var sql in Provider.EndBulkLoad())
        {
            try { await _session.ExecuteAsync(sql, ct); }
            catch (DbException) { }
        }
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
