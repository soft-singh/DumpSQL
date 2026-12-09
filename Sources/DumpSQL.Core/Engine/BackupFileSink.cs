using System.IO.Compression;
using System.Text;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Core.Engine;

/// <summary>Writes a backup folder: schema files plus one small file per chunk.</summary>
internal sealed class BackupFileSink(JobManifest job, BackupLayout layout, string? serverVersion, Action<string> log) : IRowSink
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
            IncludesData = Options.IncludeData
        };
        foreach (var t in job.Tables.Where(t => t.Status != TableStatus.Skipped))
        {
            t.Folder ??= BackupLayout.FolderName(t.Schema, t.Name);
            if (_info.Tables.All(e => e.Folder != t.Folder))
                _info.Tables.Add(new BackupTableEntry { Schema = t.Schema, Name = t.Name, Folder = t.Folder });
        }
        _info.Complete = false;
        layout.SaveInfo(_info);
        return Task.CompletedTask;
    }

    private string? DialectSchema(TableSchema s) =>
        DialectProvider.SupportsSchemas ? (s.SourceKind == Dialect ? s.Table.Schema : null) ?? DialectProvider.DefaultSchema : null;

    public Task PrepareTableAsync(TableSchema schema, TableState state, CancellationToken ct)
    {
        state.Folder ??= BackupLayout.FolderName(state.Schema, state.Name);
        Json.SaveAtomic(layout.SchemaJson(state.Folder), schema);

        var sb = new StringBuilder();
        if (Dialect == schema.SourceKind && !string.IsNullOrWhiteSpace(schema.NativeCreateSql))
        {
            sb.Append(schema.NativeCreateSql.TrimEnd(';')).AppendLine(";");
            foreach (var x in schema.NativeExtraSql) sb.Append(x.TrimEnd(';')).AppendLine(";");
        }
        else
        {
            sb.Append(DialectProvider.BuildCreateTable(schema, DialectSchema(schema), false)).AppendLine(";");
            foreach (var x in DialectProvider.BuildCreateIndexes(schema, DialectSchema(schema))) sb.Append(x).AppendLine(";");
            foreach (var x in DialectProvider.BuildAddForeignKeys(schema, DialectSchema(schema))) sb.Append(x).AppendLine(";");
        }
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
        var p = DialectProvider;
        var same = Dialect == schema.SourceKind || (Dialect is DbKind.MySql or DbKind.MariaDb && schema.SourceKind is DbKind.MySql or DbKind.MariaDb);
        var colIdx = Enumerable.Range(0, chunk.Columns.Count).Where(i => !(chunk.Columns[i].IsReadOnly && same)).ToArray();
        var cols = colIdx.Select(i => chunk.Columns[i]).ToList();
        var target = p.QualifiedName(DialectSchema(schema), schema.Table.Name);

        await w.WriteLineAsync($"-- DumpSQL rows: {chunk.Rows.Count}");
        var identity = cols.Any(c => c.IsIdentity) ? p.IdentityInsert(target, true) : null;
        if (identity != null) await w.WriteLineAsync(identity + ";");

        var per = Math.Max(1, Math.Min(Options.RowsPerInsert, p.MaxRowsPerInsert));
        var sb = new StringBuilder();
        for (var start = 0; start < chunk.Rows.Count; start += per)
        {
            ct.ThrowIfCancellationRequested();
            sb.Clear();
            sb.Append("INSERT INTO ").Append(target).Append(" (").Append(string.Join(", ", cols.Select(c => p.Quote(c.Name)))).Append(") VALUES");
            var end = Math.Min(chunk.Rows.Count, start + per);
            for (var r = start; r < end; r++)
            {
                var row = chunk.Rows[r];
                sb.Append(r == start ? "\n(" : ",\n(");
                for (var i = 0; i < colIdx.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    var v = same ? row[colIdx[i]] : ValueConverter.Convert(row[colIdx[i]], cols[i].Generic);
                    sb.Append(p.FormatLiteral(v, cols[i]));
                }
                sb.Append(')');
            }
            sb.Append(";\n");
            await w.WriteAsync(sb, ct);
        }
        if (identity != null) await w.WriteLineAsync(p.IdentityInsert(target, false) + ";");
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
        log($"Saved {objects.Count} views/routines/triggers");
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
internal sealed class BackupRowSource(BackupLayout layout) : IRowSource
{
    private readonly BackupInfo _info = layout.LoadInfo() ?? throw new InvalidDataException($"{layout.Root} is not a DumpSQL backup.");

    public BackupInfo Info => _info;

    public DbKind Kind => _info.SourceKind;

    public Task<TableSchema> LoadSchemaAsync(TableState table, CancellationToken ct)
    {
        table.Folder ??= _info.Tables.FirstOrDefault(t => t.Name == table.Name && (t.Schema ?? "") == (table.Schema ?? ""))?.Folder
                         ?? BackupLayout.FolderName(table.Schema, table.Name);
        return Task.FromResult(layout.LoadSchema(table.Folder));
    }

    public Task<long?> CountRowsAsync(TableSchema schema, CancellationToken ct)
    {
        var e = _info.Tables.FirstOrDefault(t => t.Name == schema.Table.Name && (t.Schema ?? "") == (schema.Table.Schema ?? ""));
        return Task.FromResult(e is { Complete: true } ? e.Rows : (long?)null);
    }

    public async Task<RowChunk> ReadChunkAsync(TableSchema schema, TableState state, int maxRows, CancellationToken ct)
    {
        var path = layout.ChunkFile(state.Folder!, state.ChunkIndex + 1, _info.Format, _info.Compression);
        if (!File.Exists(path)) return RowChunk.Empty;

        if (_info.Format == BackupFormat.Binary)
        {
            await using var fs = File.OpenRead(path);
            var (cols, rows) = BinaryChunk.Read(fs);
            var columns = cols.Select(c => schema.FindColumn(c.name) ?? new ColumnInfo { Name = c.name, Generic = c.type }).ToList();
            return new RowChunk { Columns = columns, Rows = rows, RowCount = rows.Count };
        }
        else
        {
            await using var fs = File.OpenRead(path);
            await using var payload = BinaryChunk.Decompress(fs, _info.Compression);
            var statements = new List<string>();
            var rowCount = 0;
            var splitter = new Sql.SqlStatementSplitter(payload, DbProviders.Get(_info.SqlDialect).ScriptDialect);
            while (splitter.Next() is { } st)
            {
                var text = st.Text;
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
    }

    public Task<List<DbObjectInfo>> GetObjectsAsync(CancellationToken ct) =>
        Task.FromResult(File.Exists(layout.ObjectsFile) ? Json.Load<List<DbObjectInfo>>(layout.ObjectsFile) ?? [] : []);

    public Task SuspendAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
