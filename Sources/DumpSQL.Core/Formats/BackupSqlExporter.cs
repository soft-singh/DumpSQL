using System.IO.Compression;
using System.Text;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Core.Formats;

/// <summary>What a single SQL file does about the database itself (like HeidiSQL's "Database(s)" export option).</summary>
public enum ScriptDatabaseMode
{
    /// <summary>Nothing: the script runs in whatever database is selected.</summary>
    None,
    /// <summary>CREATE DATABASE IF NOT EXISTS + USE.</summary>
    CreateIfMissing,
    /// <summary>DROP DATABASE IF EXISTS + CREATE DATABASE + USE.</summary>
    DropAndCreate
}

public sealed class SqlExportOptions
{
    /// <summary>Create (or re-create) the database at the start of the script and switch to it. Not for SQLite.</summary>
    public ScriptDatabaseMode Database { get; set; }

    /// <summary>Name of that database; null = the source database name.</summary>
    public string? DatabaseName { get; set; }

    /// <summary>Dialect of the script. Null: the dialect of the backup (SQL format) or the source engine (binary format).
    /// SQL backups written in another dialect are converted value by value.</summary>
    public DbKind? Dialect { get; set; }

    public bool IncludeSchema { get; set; } = true;
    public bool IncludeData { get; set; } = true;

    /// <summary>Views, routines and triggers (only when the dialect is the source engine family).</summary>
    public bool IncludeObjects { get; set; } = true;

    /// <summary>Adds DROP TABLE / DROP VIEW ... before each CREATE.</summary>
    public bool DropExisting { get; set; } = true;

    /// <summary>0 = all rows. Handy for a small sample that an AI or a person can read.
    /// SQL chunks in the same dialect are copied whole, so there the limit is rounded up to the chunk size.</summary>
    public long MaxRowsPerTable { get; set; }

    /// <summary>Rows per INSERT statement when the data is converted from binary chunks.</summary>
    public int RowsPerInsert { get; set; } = 100;

    /// <summary>Only these tables (display names "schema.table" or "table"); null = all.</summary>
    public IReadOnlyCollection<string>? Tables { get; set; }
}

public sealed record SqlExportResult(int Tables, long Rows, long Bytes, DbKind Dialect);

/// <summary>
/// Combines a backup folder (SQL or binary format) into one plain .sql script that can be run
/// with HeidiSQL (File &gt; Run SQL file), mysql, sqlcmd, sqlite3 or read by a person / AI.
/// </summary>
public static class BackupSqlExporter
{
    private static readonly HashSet<string> DelimitedTypes = new(StringComparer.OrdinalIgnoreCase) { "PROCEDURE", "FUNCTION", "TRIGGER", "EVENT" };

    /// <summary>Dialects the backup can be exported to.</summary>
    public static IReadOnlyList<DbKind> AvailableDialects(BackupInfo info) =>
        [DbKind.MySql, DbKind.MariaDb, DbKind.SqlServer, DbKind.Sqlite];

    public static DbKind DefaultDialect(BackupInfo info) => info.Format == BackupFormat.Binary ? info.SourceKind : info.SqlDialect;

    public static async Task<SqlExportResult> ExportAsync(string backupFolder, string outputFile, SqlExportOptions? options = null,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        options ??= new SqlExportOptions();
        var layout = new BackupLayout(backupFolder);
        var info = layout.LoadInfo() ?? throw new InvalidDataException($"{layout.Root} is not a DumpSQL backup folder (backup.json is missing).");
        if (info.ChunksRemoved)
            throw new InvalidDataException($"This backup is already the single SQL file {Path.Combine(layout.Root, info.SingleFile ?? "")}.");
        var dialect = options.Dialect ?? DefaultDialect(info);
        var p = DbProviders.Get(dialect);

        var outPath = Path.GetFullPath(outputFile);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var tmp = outPath + ".tmp";
        int tables = 0;
        long totalRows = 0;
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                Stream body = outPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                    ? new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true)
                    : fs;
                // a UTF-8 byte order mark, so that Windows tools (HeidiSQL, SSMS, Notepad) never read the file as ANSI;
                // mysql, mariadb, sqlcmd and DumpSQL skip it. Not for SQLite: the sqlite3 shell does not.
                var bom = dialect != DbKind.Sqlite;
                await using (var w = new StreamWriter(body, new UTF8Encoding(bom), 1 << 16) { NewLine = "\n" })
                {
                    (tables, totalRows) = await WriteScriptAsync(w, layout, info, p, options, progress, ct);
                }
                if (!ReferenceEquals(body, fs)) await body.DisposeAsync();
            }
            File.Move(tmp, outPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { }
            throw;
        }
        var bytes = new FileInfo(outPath).Length;
        progress?.Report($"Done: {tables} tables, {totalRows:N0} rows, {bytes:N0} bytes written to {outPath}");
        return new SqlExportResult(tables, totalRows, bytes, dialect);
    }

    private static async Task<(int tables, long rows)> WriteScriptAsync(StreamWriter w, BackupLayout layout, BackupInfo info, IDbProvider p,
        SqlExportOptions o, IProgress<string>? progress, CancellationToken ct)
    {
        var dialect = p.Kind;
        var mssql = dialect == DbKind.SqlServer;
        var sqlite = dialect == DbKind.Sqlite;
        var mysql = dialect is DbKind.MySql or DbKind.MariaDb;

        // Tables that can be exported (schema present).
        var entries = new List<(BackupTableEntry entry, TableSchema schema)>();
        foreach (var e in info.Tables)
        {
            var display = string.IsNullOrEmpty(e.Schema) ? e.Name : e.Schema + "." + e.Name;
            if (o.Tables != null && !o.Tables.Contains(display, StringComparer.OrdinalIgnoreCase) && !o.Tables.Contains(e.Name, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!File.Exists(layout.SchemaJson(e.Folder))) { progress?.Report($"Skipped {display}: its schema was not saved (backup incomplete)."); continue; }
            entries.Add((e, layout.LoadSchema(e.Folder)));
        }

        // Header: readable summary (useful for people and AI tools).
        await w.WriteLineAsync("-- --------------------------------------------------------------");
        await w.WriteLineAsync("-- DumpSQL single file export");
        await w.WriteLineAsync($"-- Source engine   : {info.SourceKind}{(string.IsNullOrEmpty(info.ServerVersion) ? "" : " " + info.ServerVersion)}");
        if (!string.IsNullOrEmpty(info.SourceDatabase)) await w.WriteLineAsync($"-- Source database : {info.SourceDatabase}");
        await w.WriteLineAsync($"-- Backup created  : {info.CreatedUtc:yyyy-MM-dd HH:mm:ss} UTC{(info.Complete ? "" : "  (backup NOT complete)")}");
        await w.WriteLineAsync($"-- Exported        : {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        await w.WriteLineAsync($"-- SQL dialect     : {dialect}");
        if (o.MaxRowsPerTable > 0) await w.WriteLineAsync($"-- Rows per table  : at most about {o.MaxRowsPerTable:N0} (sample)");
        var dbName = o.Database == ScriptDatabaseMode.None || sqlite ? null : o.DatabaseName ?? info.SourceDatabase;
        await w.WriteLineAsync(dbName != null
            ? $"-- Database        : {dbName} ({(o.Database == ScriptDatabaseMode.DropAndCreate ? "dropped and created again" : "created if it does not exist")})"
            : "-- Run it inside the target (empty) database.");
        await w.WriteLineAsync("--");
        await w.WriteLineAsync("-- Tables:");
        foreach (var (e, s) in entries)
            await w.WriteLineAsync($"--   {TableTitle(s)}  ({s.Columns.Count} columns{(e.Complete ? $", {e.Rows:N0} rows" : "")})");
        await w.WriteLineAsync("-- --------------------------------------------------------------");
        await w.WriteLineAsync();

        // Prologue
        if (mysql)
        {
            await w.WriteLineAsync("/*!40101 SET NAMES utf8mb4 */;");
            await w.WriteLineAsync("SET @OLD_FOREIGN_KEY_CHECKS = @@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS = 0;");
            await w.WriteLineAsync("SET @OLD_UNIQUE_CHECKS = @@UNIQUE_CHECKS, UNIQUE_CHECKS = 0;");
            await w.WriteLineAsync("SET @OLD_SQL_MODE = @@SQL_MODE, SQL_MODE = 'NO_AUTO_VALUE_ON_ZERO';");
            if (info.TimestampsUtc)
            {
                // TIMESTAMP values are in UTC (like HeidiSQL / mysqldump): the same moments on any server time zone
                await w.WriteLineAsync("/*!40103 SET @OLD_TIME_ZONE = @@TIME_ZONE */;");
                await w.WriteLineAsync("/*!40103 SET TIME_ZONE = '+00:00' */;");
            }
        }
        else if (mssql)
        {
            await w.WriteLineAsync("SET NOCOUNT ON;");
            await w.WriteLineAsync("GO");
        }
        if (dbName != null)
        {
            await w.WriteLineAsync();
            await w.WriteLineAsync(DatabaseStatements(p, dbName, o.Database == ScriptDatabaseMode.DropAndCreate, info));
        }
        else if (sqlite)
        {
            await w.WriteLineAsync("PRAGMA foreign_keys = OFF;");
            await w.WriteLineAsync("BEGIN TRANSACTION;");
        }
        await w.WriteLineAsync();

        var go = mssql ? "GO\n" : "";
        long total = 0;
        var done = 0;
        foreach (var (e, schema) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var target = SqlScriptWriter.TargetName(p, schema);
            progress?.Report($"Writing {TableTitle(schema)} ({++done}/{entries.Count})");
            await w.WriteLineAsync($"-- ==============================================================");
            await w.WriteLineAsync($"-- Table {target}");
            await w.WriteLineAsync($"-- ==============================================================");

            if (o.IncludeSchema)
            {
                if (o.DropExisting) await w.WriteAsync(p.BuildDropTable(SqlScriptWriter.DialectSchema(p, schema), schema.Table.Name).TrimEnd().TrimEnd(';') + ";\n" + go);
                await w.WriteAsync(SqlScriptWriter.CreateTable(p, schema) + ";\n" + go);
                await w.WriteLineAsync();
            }

            if (o.IncludeData && info.IncludesData)
            {
                var rows = await WriteDataAsync(w, layout, info, p, schema, e, o, go, ct);
                total += rows;
                await w.WriteLineAsync($"-- {rows:N0} rows");
                await w.WriteLineAsync();
            }

            if (o.IncludeSchema)
            {
                var any = false;
                foreach (var x in SqlScriptWriter.Indexes(p, schema)) { await w.WriteAsync(x + ";\n" + go); any = true; }
                if (any) await w.WriteLineAsync();
            }
        }

        if (o.IncludeSchema && !sqlite)
        {
            var fks = entries.SelectMany(t => SqlScriptWriter.ForeignKeys(p, t.schema)).ToList();
            if (fks.Count > 0)
            {
                await w.WriteLineAsync("-- Foreign keys");
                foreach (var x in fks) await w.WriteAsync(x + ";\n" + go);
                await w.WriteLineAsync();
            }
        }

        if (o.IncludeObjects && o.IncludeSchema && File.Exists(layout.ObjectsFile))
        {
            var objects = (Json.Load<List<DbObjectInfo>>(layout.ObjectsFile) ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Definition)).ToList();
            if (objects.Count > 0 && o.Tables == null)
            {
                if (mysql && info.SourceKind == DbKind.SqlServer)
                {
                    await WriteTranslatedObjectsAsync(w, objects, entries.Select(e => e.schema), o);
                }
                else if (!SqlScriptWriter.SameFamily(dialect, info.SourceKind))
                {
                    await w.WriteLineAsync($"-- {objects.Count} views/routines/triggers were not included: they are written in {info.SourceKind} SQL");
                    await w.WriteLineAsync($"-- and cannot be translated automatically to {dialect}. See schema/objects.sql in the backup folder.");
                    await w.WriteLineAsync();
                }
                else
                {
                    await w.WriteLineAsync("-- Views, routines and triggers");
                    foreach (var obj in objects)
                    {
                        await w.WriteLineAsync($"-- {obj.Type} {obj.DisplayName}");
                        var drop = DropObject(p, obj);
                        if (o.DropExisting && drop != null) await w.WriteAsync(drop + ";\n" + go);
                        var def = obj.Definition!.Trim();
                        if (mssql) await w.WriteAsync(def + "\nGO\n");
                        else if (mysql && DelimitedTypes.Contains(obj.Type))
                            await w.WriteAsync("DELIMITER ;;\n" + def.TrimEnd(';').TrimEnd() + ";;\nDELIMITER ;\n");
                        else await w.WriteAsync(def.TrimEnd(';').TrimEnd() + ";\n");
                        await w.WriteLineAsync();
                    }
                }
            }
        }

        // Epilogue
        if (mysql)
        {
            await w.WriteLineAsync("SET FOREIGN_KEY_CHECKS = IFNULL(@OLD_FOREIGN_KEY_CHECKS, 1);");
            await w.WriteLineAsync("SET UNIQUE_CHECKS = IFNULL(@OLD_UNIQUE_CHECKS, 1);");
            await w.WriteLineAsync("SET SQL_MODE = IFNULL(@OLD_SQL_MODE, @@SQL_MODE);");
            if (info.TimestampsUtc) await w.WriteLineAsync("/*!40103 SET TIME_ZONE = IFNULL(@OLD_TIME_ZONE, 'SYSTEM') */;");
        }
        else if (sqlite)
        {
            await w.WriteLineAsync("COMMIT;");
            await w.WriteLineAsync("PRAGMA foreign_keys = ON;");
        }
        await w.WriteLineAsync("-- End of DumpSQL export");
        return (entries.Count, total);
    }

    private static async Task<long> WriteDataAsync(StreamWriter w, BackupLayout layout, BackupInfo info, IDbProvider p, TableSchema schema,
        BackupTableEntry e, SqlExportOptions o, string go, CancellationToken ct)
    {
        long rows = 0;
        for (var index = 1; ; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (o.MaxRowsPerTable > 0 && rows >= o.MaxRowsPerTable) break;
            if (e.Complete && index > e.Chunks) break;
            var path = layout.ChunkFile(e.Folder, index, info.Format, info.Compression);
            if (!File.Exists(path)) break;

            try
            {
                var verify = !info.Complete && !File.Exists(layout.ChunkFile(e.Folder, index + 1, info.Format, info.Compression));
                rows += await WriteChunkAsync(w, path, info, p, schema, o, rows, go, verify, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException && ex is not FileNotFoundException
                                       && !File.Exists(layout.ChunkFile(e.Folder, index + 1, info.Format, info.Compression)))
            {
                // damaged last chunk of an interrupted backup: keep what came before
                await w.WriteLineAsync($"-- {Path.GetFileName(path)} is damaged and was skipped: {ex.Message.Replace('\n', ' ')}");
                break;
            }
        }
        return rows;
    }

    private static async Task<long> WriteChunkAsync(StreamWriter w, string path, BackupInfo info, IDbProvider p, TableSchema schema,
        SqlExportOptions o, long rowsBefore, string go, bool verify, CancellationToken ct)
    {
        {
            var convertSql = info.Format == BackupFormat.Sql && !SqlScriptWriter.SameFamily(p.Kind, info.SqlDialect);
            if (info.Format == BackupFormat.Binary || convertSql)
            {
                List<object?[]> data;
                List<ColumnInfo> columns;
                await using (var fs = File.OpenRead(path))
                {
                    if (convertSql)
                    {
                        // SQL written for another engine: read the values back and write them in the target dialect.
                        await using var payload = BinaryChunk.Decompress(fs, info.Compression);
                        using var r = new StreamReader(payload, new UTF8Encoding(false));
                        var sql = await r.ReadToEndAsync(ct);
                        if (verify) SqlInsertParser.VerifyChunk(sql, info.SqlDialect);
                        (columns, data) = SqlInsertParser.ParseTyped(sql, info.SqlDialect, schema);
                    }
                    else
                    {
                        var (cols, list) = BinaryChunk.Read(fs);
                        columns = cols.Select(c => schema.FindColumn(c.name) ?? new ColumnInfo { Name = c.name, Generic = c.type }).ToList();
                        data = list;
                    }
                }
                if (o.MaxRowsPerTable > 0 && rowsBefore + data.Count > o.MaxRowsPerTable)
                    data = data.Take((int)(o.MaxRowsPerTable - rowsBefore)).ToList();
                await SqlScriptWriter.WriteInsertsAsync(w, p, schema, columns, data, o.RowsPerInsert, ct);
                if (data.Count > 0) await w.WriteAsync(go);
                return data.Count;
            }
            else
            {
                string text;
                await using (var fs = File.OpenRead(path))
                await using (var payload = BinaryChunk.Decompress(fs, info.Compression))
                using (var r = new StreamReader(payload, new UTF8Encoding(false)))
                    text = await r.ReadToEndAsync(ct);
                if (verify) SqlInsertParser.VerifyChunk(text, info.SqlDialect);
                var count = 0L;
                if (text.StartsWith("-- DumpSQL rows:", StringComparison.Ordinal))
                {
                    var nl = text.IndexOf('\n');
                    long.TryParse(text["-- DumpSQL rows:".Length..(nl < 0 ? text.Length : nl)].Trim(), out count);
                    text = nl < 0 ? "" : text[(nl + 1)..];
                }
                text = text.TrimEnd();
                if (text.Length == 0) return 0;
                await w.WriteAsync(text);
                await w.WriteAsync("\n" + go);
                return count;
            }
        }
    }

    /// <summary>SQL Server views/functions/procedures converted to MySQL; the ones that cannot be converted are kept as comments.</summary>
    private static async Task WriteTranslatedObjectsAsync(StreamWriter w, List<DbObjectInfo> objects, IEnumerable<TableSchema> tables, SqlExportOptions o)
    {
        var translated = Sql.TSqlToMySqlTranslator.ForTables(tables).TranslateAll(objects);
        var ok = translated.Count(t => t.Success);
        await w.WriteLineAsync($"-- Views, routines and triggers: converted from SQL Server ({ok} of {translated.Count}).");
        await w.WriteLineAsync("-- Check converted routines before relying on them.");
        await w.WriteLineAsync();
        foreach (var t in translated.Where(t => t.Success))
        {
            await w.WriteLineAsync($"-- {t.Source.Type} {t.Source.DisplayName} (converted from SQL Server)");
            if (o.DropExisting && Sql.TSqlToMySqlTranslator.DropStatement(t.Source) is { } drop) await w.WriteAsync(drop + ";\n");
            if (DelimitedTypes.Contains(t.Source.Type)) await w.WriteAsync("DELIMITER ;;\n" + t.Sql!.TrimEnd().TrimEnd(';') + ";;\nDELIMITER ;\n");
            else await w.WriteAsync(t.Sql!.TrimEnd().TrimEnd(';') + ";\n");
            await w.WriteLineAsync();
        }
        foreach (var t in translated.Where(t => !t.Success))
        {
            await w.WriteLineAsync($"-- {t.Source.Type} {t.Source.DisplayName} NOT converted: {t.Error}");
            await w.WriteLineAsync("-- Original SQL Server definition:");
            foreach (var line in t.Source.Definition!.Replace("\r\n", "\n").Split('\n'))
                await w.WriteLineAsync("--   " + line.TrimEnd());
            await w.WriteLineAsync();
        }
    }

    /// <summary>Statements that create the database and switch to it, in the script's dialect.</summary>
    internal static string DatabaseStatements(IDbProvider p, string name, bool drop, BackupInfo? source = null)
    {
        var q = p.Quote(name);
        if (p.Kind == DbKind.SqlServer)
        {
            var lit = "N'" + name.Replace("'", "''") + "'";
            return (drop ? $"IF DB_ID({lit}) IS NOT NULL DROP DATABASE {q};\nGO\n" : "")
                   + $"IF DB_ID({lit}) IS NULL CREATE DATABASE {q};\nGO\nUSE {q};\nGO\n";
        }
        return (drop ? $"DROP DATABASE IF EXISTS {q};\n" : "")
               + $"CREATE DATABASE IF NOT EXISTS {q} /*!40100 {DatabaseDefaults(p, source)} */;\nUSE {q};\n";
    }

    /// <summary>
    /// The source database's character set, and its collation when the file is for the same engine
    /// (MySQL and MariaDB have different collations, e.g. utf8mb4_0900_ai_ci / utf8mb4_uca1400_ai_ci).
    /// </summary>
    internal static string DatabaseDefaults(IDbProvider p, BackupInfo? source)
    {
        static bool Safe(string? s) => !string.IsNullOrEmpty(s) && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        var charset = Safe(source?.DatabaseCharset) ? source!.DatabaseCharset! : "utf8mb4";
        var sql = "DEFAULT CHARACTER SET " + charset;
        if (source != null && source.SourceKind == p.Kind && Safe(source.DatabaseCollation)
            && source.DatabaseCollation!.StartsWith(charset + "_", StringComparison.OrdinalIgnoreCase))
            sql += " COLLATE " + source.DatabaseCollation;
        return sql;
    }

    private static string? DropObject(IDbProvider p, DbObjectInfo obj)
    {
        var type = obj.Type.ToUpperInvariant();
        if (type is not ("VIEW" or "PROCEDURE" or "FUNCTION" or "TRIGGER" or "EVENT")) return null;
        if (p.Kind == DbKind.Sqlite && type is not ("VIEW" or "TRIGGER")) return null;
        if (p.Kind == DbKind.SqlServer && type == "EVENT") return null;
        return $"DROP {type} IF EXISTS {p.QualifiedName(p.SupportsSchemas ? obj.Schema : null, obj.Name)}";
    }

    private static string TableTitle(TableSchema s) =>
        string.IsNullOrEmpty(s.Table.Schema) ? s.Table.Name : s.Table.Schema + "." + s.Table.Name;
}
