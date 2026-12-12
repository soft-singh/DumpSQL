using System.IO.Compression;
using System.Text;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Core.Engine;

/// <summary>Writes a backup folder: schema files plus one small file per chunk.</summary>
internal sealed class BackupFileSink(JobManifest job, BackupLayout layout, string? serverVersion, Action<string> log,
    string? databaseCharset = null, string? databaseCollation = null) : IRowSink
{
    private BackupInfo _info = new();
    private JobOptions Options => job.Options;
    private DbKind SourceKind => job.Source.Profile?.Kind ?? DbKind.MySql;
    private DbKind Dialect => Options.SqlDialect ?? SourceKind;
    private IDbProvider DialectProvider => DbProviders.Get(Dialect);

    public Task OpenAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(layout.SchemaDir);
        Directory.CreateDirectory(layout.DataDir);
        _info = layout.LoadInfo() ?? new BackupInfo
        {
            SourceKind = SourceKind,
            SourceDatabase = job.Source.Database ?? job.Source.Profile?.Database,
            ServerVersion = serverVersion,
            Format = Options.Format,
            Compression = Options.Compression,
            SqlDialect = Dialect,
            IncludesData = Options.IncludeData,
            TimestampsUtc = Options.UtcTimestamps == true && TimeZones.HasSessionTimeZone(SourceKind)
        };
        if (job.Tables.All(t => t.RowsDone == 0))
            _info.TimestampsUtc = Options.UtcTimestamps == true && TimeZones.HasSessionTimeZone(SourceKind); // nothing written yet: this run decides
        _info.DatabaseCharset ??= databaseCharset;
        _info.DatabaseCollation ??= databaseCollation;
        foreach (var t in job.Tables.Where(t => t.Status != TableStatus.Skipped))
        {
            t.Folder ??= BackupLayout.FolderName(t.Schema, t.Name);
            if (_info.Tables.All(e => e.Folder != t.Folder))
                _info.Tables.Add(new BackupTableEntry { Schema = t.Schema, Name = t.Name, Folder = t.Folder });
        }
        _info.Complete = false;
        if (_info.ChunksRemoved && job.Tables.Any(t => t.Status != TableStatus.Done))
        {
            // the backup runs again (restarted): chunks are written again, the old single file is replaced at the end
            _info.ChunksRemoved = false;
            _info.SingleFile = null;
        }
        layout.SaveInfo(_info);
        return Task.CompletedTask;
    }

    public Task PrepareTableAsync(TableSchema schema, TableState state, CancellationToken ct)
    {
        state.Folder ??= BackupLayout.FolderName(state.Schema, state.Name);
        Json.SaveAtomic(layout.SchemaJson(state.Folder), schema);

        var sb = new StringBuilder();
        sb.Append(SqlScriptWriter.CreateTable(DialectProvider, schema)).AppendLine(";");
        foreach (var x in SqlScriptWriter.Indexes(DialectProvider, schema)) sb.Append(x).AppendLine(";");
        foreach (var x in SqlScriptWriter.ForeignKeys(DialectProvider, schema)) sb.Append(x).AppendLine(";");
        File.WriteAllText(layout.SchemaSql(state.Folder), sb.ToString(), new UTF8Encoding(false));

        Directory.CreateDirectory(layout.TableDataDir(state.Folder));
        if (state.ChunkIndex == 0)
        {
            // Fresh start: remove chunks from an earlier aborted run.
            foreach (var f in Directory.EnumerateFiles(layout.TableDataDir(state.Folder))) File.Delete(f);
        }
        state.Prepared = true;
        return Task.CompletedTask;
    }

    public async Task<long> WriteChunkAsync(TableSchema schema, TableState state, RowChunk chunk, int chunkIndex, CancellationToken ct)
    {
        var path = layout.ChunkFile(state.Folder!, chunkIndex, Options.Format, Options.Compression);
        var tmp = path + ".tmp";
        await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            if (Options.Format == BackupFormat.Binary)
            {
                BinaryChunk.Write(fs, Options.Compression, chunk.Columns, chunk.Rows);
            }
            else
            {
                await using var payload = BinaryChunk.Compress(fs, Options.Compression);
                await using var w = new StreamWriter(payload, new UTF8Encoding(false), 1 << 16);
                await WriteSqlChunkAsync(w, schema, chunk, ct);
            }
            await fs.FlushAsync(ct);
        }
        File.Move(tmp, path, overwrite: true);
        return new FileInfo(path).Length;
    }

    private async Task WriteSqlChunkAsync(StreamWriter w, TableSchema schema, RowChunk chunk, CancellationToken ct)
    {
        await w.WriteLineAsync($"-- DumpSQL rows: {chunk.Rows.Count}");
        await SqlScriptWriter.WriteInsertsAsync(w, DialectProvider, schema, chunk.Columns, chunk.Rows, Options.RowsPerInsert, ct);
    }

    public Task FinalizeTableAsync(TableSchema schema, TableState state, CancellationToken ct)
    {
        var e = _info.Tables.FirstOrDefault(x => x.Folder == state.Folder);
        if (e != null)
        {
            e.Rows = state.RowsDone;
            e.Chunks = state.ChunkIndex;
            e.Complete = true;
            layout.SaveInfo(_info);
        }
        return Task.CompletedTask;
    }

    public Task FinalizeAllAsync(IReadOnlyList<TableState> tables, CancellationToken ct) => Task.CompletedTask;

    public Task WriteObjectsAsync(List<DbObjectInfo> objects, DbKind sourceKind, CancellationToken ct)
    {
        Json.SaveAtomic(layout.ObjectsFile, objects);
        var sb = new StringBuilder();
        foreach (var o in objects.Where(o => !string.IsNullOrWhiteSpace(o.Definition)))
        {
            sb.AppendLine($"-- {o.Type} {o.DisplayName}");
            sb.AppendLine(sourceKind == DbKind.SqlServer ? o.Definition!.TrimEnd() + "\nGO" : o.Definition!.TrimEnd().TrimEnd(';') + ";");
            sb.AppendLine();
        }
        File.WriteAllText(Path.Combine(layout.SchemaDir, "objects.sql"), sb.ToString(), new UTF8Encoding(false));
        if (objects.Count > 0) log($"Saved {objects.Count} views/routines/triggers");
        return Task.CompletedTask;
    }

    public Task CompleteAsync(CancellationToken ct)
    {
        // Combined schema script for convenience.
        var all = new StringBuilder();
        foreach (var e in _info.Tables)
        {
            var f = layout.SchemaSql(e.Folder);
            if (File.Exists(f)) all.AppendLine(File.ReadAllText(f));
        }
        File.WriteAllText(Path.Combine(layout.SchemaDir, "_all_tables.sql"), all.ToString(), new UTF8Encoding(false));
        _info.Complete = true;
        _info.CompletedUtc = DateTime.UtcNow;
        layout.SaveInfo(_info);
        return Task.CompletedTask;
    }

    public Task SuspendAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Reads table data back from a backup folder.</summary>
internal sealed class BackupRowSource(BackupLayout layout, Action<string>? warn = null) : IRowSource
{
    private readonly BackupInfo _info = layout.LoadInfo() ?? throw new InvalidDataException($"{layout.Root} is not a DumpSQL backup.");

    public BackupInfo Info => _info;

    /// <summary>Read SQL chunks back into typed rows (restore into another engine than the SQL dialect).</summary>
    public bool ParseSqlRows { get; set; }

    public DbKind Kind => _info.SourceKind;

    public BackupTableEntry? Find(TableState table) =>
        _info.Tables.FirstOrDefault(t => t.Name == table.Name && (t.Schema ?? "") == (table.Schema ?? ""));

    private string FolderOf(TableState table) => table.Folder ??= Find(table)?.Folder ?? BackupLayout.FolderName(table.Schema, table.Name);

    /// <summary>False when the backup stopped before it reached the table.</summary>
    public bool HasSchema(TableState table) => File.Exists(layout.SchemaJson(FolderOf(table)));

    /// <summary>Number of consecutive chunk files present (leftover *.tmp files of an interrupted write are ignored).</summary>
    public int CountChunks(TableState table)
    {
        var folder = FolderOf(table);
        var n = 0;
        while (File.Exists(layout.ChunkFile(folder, n + 1, _info.Format, _info.Compression))) n++;
        return n;
    }

    public Task<TableSchema> LoadSchemaAsync(TableState table, CancellationToken ct) =>
        Task.FromResult(layout.LoadSchema(FolderOf(table)));

    public Task<long?> CountRowsAsync(TableSchema schema, CancellationToken ct)
    {
        var e = _info.Tables.FirstOrDefault(t => t.Name == schema.Table.Name && (t.Schema ?? "") == (schema.Table.Schema ?? ""));
        return Task.FromResult(e is { Complete: true } ? e.Rows : (long?)null);
    }

    public async Task<RowChunk> ReadChunkAsync(TableSchema schema, TableState state, int maxRows, CancellationToken ct)
    {
        var path = layout.ChunkFile(state.Folder!, state.ChunkIndex + 1, _info.Format, _info.Compression);
        if (!File.Exists(path)) return RowChunk.Empty;
        // Only the last chunk of an unfinished backup can be damaged (chunks are written atomically).
        var isLast = !_info.Complete && !File.Exists(layout.ChunkFile(state.Folder!, state.ChunkIndex + 2, _info.Format, _info.Compression));
        try
        {
            return await ReadChunkFileAsync(path, schema, isLast, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException && ex is not FileNotFoundException
                                   && !File.Exists(layout.ChunkFile(state.Folder!, state.ChunkIndex + 2, _info.Format, _info.Compression)))
        {
            // The last chunk of a table is damaged (e.g. cut off while copying the folder from a failing machine):
            // keep everything before it.
            warn?.Invoke($"{state.DisplayName}: the last chunk ({Path.GetFileName(path)}) is damaged and was skipped: {ex.Message}");
            return RowChunk.Empty;
        }
    }

    private async Task<RowChunk> ReadChunkFileAsync(string path, TableSchema schema, bool verify, CancellationToken ct)
    {
        if (_info.Format == BackupFormat.Binary)
        {
            await using var fs = File.OpenRead(path);
            var (cols, rows) = BinaryChunk.Read(fs);
            var columns = cols.Select(c => schema.FindColumn(c.name) ?? new ColumnInfo { Name = c.name, Generic = c.type }).ToList();
            return new RowChunk { Columns = columns, Rows = rows, RowCount = rows.Count };
        }

        string sql;
        await using (var fs = File.OpenRead(path))
        await using (var payload = BinaryChunk.Decompress(fs, _info.Compression))
        using (var reader = new StreamReader(payload, new System.Text.UTF8Encoding(false)))
            sql = await reader.ReadToEndAsync(ct);
        if (verify) SqlInsertParser.VerifyChunk(sql, _info.SqlDialect);

        if (ParseSqlRows)
        {
            var (columns, rows) = SqlInsertParser.ParseTyped(sql, _info.SqlDialect, schema);
            return new RowChunk { Columns = columns, Rows = rows, RowCount = Math.Max(rows.Count, 1) };
        }
        var statements = new List<string>();
        var rowCount = 0;
        foreach (var statement in Sql.SqlStatementSplitter.Split(sql, DbProviders.Get(_info.SqlDialect).ScriptDialect))
        {
            var text = statement;
            if (text.StartsWith("-- DumpSQL rows:", StringComparison.Ordinal))
            {
                var nl = text.IndexOf('\n');
                int.TryParse(text["-- DumpSQL rows:".Length..(nl < 0 ? text.Length : nl)].Trim(), out rowCount);
                if (nl < 0) continue;
                text = text[(nl + 1)..];
            }
            statements.Add(text);
        }
        return new RowChunk { Statements = statements, RowCount = Math.Max(rowCount, 1) };
    }

    public Task<List<DbObjectInfo>> GetObjectsAsync(CancellationToken ct) =>
        Task.FromResult(File.Exists(layout.ObjectsFile) ? Json.Load<List<DbObjectInfo>>(layout.ObjectsFile) ?? [] : []);

    public Task SuspendAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
