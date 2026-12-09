using System.Data.Common;
using DumpSQL.Core.Models;
using DumpSQL.Core.Sql;
using Microsoft.Data.Sqlite;

namespace DumpSQL.Core.Providers;

public sealed class SqliteProvider : DbProviderBase
{
    public override DbKind Kind => DbKind.Sqlite;
    public override bool SupportsDatabases => false;
    public override int MaxParameters => 32000;
    public override int MaxRowsPerInsert => 5000;
    public override ScriptDialect ScriptDialect => ScriptDialect.Sqlite;
    protected override string IdentityClause => "";

    public const string MainDatabase = "main";

    public override string BuildConnectionString(ConnectionProfile p, string? database, string host, int port)
    {
        var b = new SqliteConnectionStringBuilder
        {
            DataSource = p.FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = Math.Max(30, p.CommandTimeout)
        };
        if (!string.IsNullOrEmpty(p.Password)) b.Password = p.Password;
        var cs = b.ConnectionString;
        if (!string.IsNullOrWhiteSpace(p.ExtraOptions)) cs += ";" + p.ExtraOptions.Trim(';');
        return cs;
    }

    public override DbConnection CreateConnection(string connectionString) => new SqliteConnection(connectionString);

    public override string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public override async Task<string> GetServerVersionAsync(DbConnection c, CancellationToken ct) =>
        "SQLite " + Str(await ScalarAsync(c, "SELECT sqlite_version()", ct));

    public override Task<List<string>> GetDatabasesAsync(DbConnection c, CancellationToken ct) =>
        Task.FromResult(new List<string> { MainDatabase });

    public override Task UseDatabaseAsync(DbConnection c, string database, CancellationToken ct) => Task.CompletedTask;

    public override async Task<List<TableInfo>> GetTablesAsync(DbConnection c, string database, CancellationToken ct)
    {
        const string sql = "SELECT name, type FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name";
        var tables = (await QueryAsync(c, sql, ct)).Select(r => new TableInfo { Name = Str(r[0])!, IsView = Str(r[1]) == "view" }).ToList();
        try
        {
            // dbstat is optional (SQLITE_ENABLE_DBSTAT_VTAB)
            foreach (var r in await QueryAsync(c, "SELECT name, SUM(pgsize) FROM dbstat GROUP BY name", ct))
                if (tables.FirstOrDefault(t => t.Name == Str(r[0])) is { } t) t.SizeBytes = Long(r[1]);
        }
        catch (DbException) { }
        return tables;
    }

    public override async Task<TableSchema> GetTableSchemaAsync(DbConnection c, string database, TableInfo table, CancellationToken ct)
    {
        var schema = new TableSchema { SourceKind = Kind, Table = table };
        var q = StringLiteral(table.Name);
        var createSql = Str(await ScalarAsync(c, "SELECT sql FROM sqlite_master WHERE name = @n AND type IN ('table','view')", ct, ("@n", table.Name))) ?? "";
        var pkCols = new SortedDictionary<int, string>();

        foreach (var r in await QueryAsync(c, $"PRAGMA table_xinfo({q})", ct))
        {
            var hidden = Int(r[6]) ?? 0;
            if (hidden == 1) continue; // hidden column of virtual table
            var declared = Str(r[2]) ?? "";
            var (baseType, a, b) = ParseType(declared);
            var col = new ColumnInfo
            {
                Ordinal = (Int(r[0]) ?? 0) + 1,
                Name = Str(r[1])!,
                DataType = declared,
                BaseType = baseType,
                IsNullable = !Bool(r[3]),
                DefaultValue = Str(r[4]),
                IsReadOnly = hidden is 2 or 3,
                IsStoredComputed = hidden == 3
            };
            var pk = Int(r[5]) ?? 0;
            if (pk > 0)
            {
                col.IsPrimaryKey = true;
                pkCols[pk] = col.Name;
            }
            ApplyGeneric(col, a, b);
            schema.Columns.Add(col);
        }

        if (pkCols.Count > 0)
        {
            schema.Indexes.Add(new IndexInfo { Name = "PRIMARY", IsPrimary = true, IsUnique = true, Columns = pkCols.Values.ToList() });
            if (pkCols.Count == 1 && schema.FindColumn(pkCols.Values.First()) is { } pc
                && pc.DataType.Equals("INTEGER", StringComparison.OrdinalIgnoreCase)
                && !createSql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
            {
                pc.IsIdentity = true; // rowid alias
            }
        }

        if (!table.IsView)
        {
            foreach (var r in await QueryAsync(c, $"PRAGMA index_list({q})", ct))
            {
                var name = Str(r[1])!;
                var origin = Str(r[3]);
                if (origin == "pk") continue;
                var ix = new IndexInfo { Name = name, IsUnique = Bool(r[2]) };
                foreach (var ic in await QueryAsync(c, $"PRAGMA index_info({StringLiteral(name)})", ct))
                    if (Str(ic[2]) is { } colName) ix.Columns.Add(colName);
                if (ix.Columns.Count > 0) schema.Indexes.Add(ix);
            }

            foreach (var r in await QueryAsync(c, $"PRAGMA foreign_key_list({q})", ct))
            {
                var id = Str(r[0])!;
                var fk = schema.ForeignKeys.FirstOrDefault(f => f.Name == "fk_" + table.Name + "_" + id);
                if (fk == null)
                {
                    fk = new ForeignKeyInfo { Name = "fk_" + table.Name + "_" + id, RefTable = Str(r[2])!, OnUpdate = Str(r[5]), OnDelete = Str(r[6]) };
                    schema.ForeignKeys.Add(fk);
                }
                fk.Columns.Add(Str(r[3])!);
                fk.RefColumns.Add(Str(r[4]) ?? Str(r[3])!);
            }

            schema.NativeCreateSql = createSql;
            foreach (var r in await QueryAsync(c, "SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = @n AND sql IS NOT NULL", ct, ("@n", table.Name)))
                if (Str(r[0]) is { } s) schema.NativeExtraSql.Add(s);
        }
        return schema;
    }

    private static void ApplyGeneric(ColumnInfo c, int? a, int? b)
    {
        var t = c.BaseType.ToUpperInvariant();
        c.MaxLength = null;
        c.Generic = t switch
        {
            "" => GenericType.Blob,
            "BOOL" or "BOOLEAN" or "BIT" => GenericType.Boolean,
            "TINYINT" => GenericType.Int8,
            "SMALLINT" or "INT2" => GenericType.Int16,
            "INT" or "MEDIUMINT" => GenericType.Int32,
            "INTEGER" or "BIGINT" or "INT8" or "UNSIGNED BIG INT" => GenericType.Int64,
            "DECIMAL" or "NUMERIC" or "MONEY" => GenericType.Decimal,
            "FLOAT" or "REAL" when a is > 0 and <= 24 => GenericType.Single,
            "DATE" => GenericType.Date,
            "TIME" => GenericType.Time,
            "DATETIME" or "TIMESTAMP" or "DATETIME2" => GenericType.DateTime,
            "DATETIMEOFFSET" => GenericType.DateTimeOffset,
            "GUID" or "UUID" or "UNIQUEIDENTIFIER" => GenericType.Guid,
            "JSON" => GenericType.Json,
            "XML" => GenericType.Xml,
            _ when t.Contains("INT") => GenericType.Int64,
            _ when t.Contains("CHAR") && a is > 0 => t.StartsWith("CHAR") || t.StartsWith("NCHAR") ? GenericType.FixedString : GenericType.String,
            _ when t.Contains("CHAR") || t.Contains("CLOB") || t.Contains("TEXT") => GenericType.Text,
            _ when t.Contains("BLOB") || t.Contains("BINARY") => a is > 0 ? GenericType.Binary : GenericType.Blob,
            _ when t.Contains("REAL") || t.Contains("FLOA") || t.Contains("DOUB") => GenericType.Double,
            _ => GenericType.Decimal
        };
        if (c.Generic is GenericType.String or GenericType.FixedString or GenericType.Binary) c.MaxLength = a;
        if (c.Generic == GenericType.Decimal)
        {
            c.Precision = a ?? 38;
            c.Scale = b ?? (a is null ? 10 : 0);
        }
    }

    protected override string FromGeneric(ColumnInfo c) => c.Generic switch
    {
        GenericType.Boolean => "BOOLEAN",
        GenericType.Int8 => "TINYINT",
        GenericType.Int16 => "SMALLINT",
        GenericType.Int32 => "INT",
        GenericType.Int64 => "BIGINT",
        GenericType.Decimal => $"DECIMAL({c.Precision ?? 18},{c.Scale ?? 0})",
        GenericType.Single => "FLOAT",
        GenericType.Double => "DOUBLE",
        GenericType.String => c.MaxLength is > 0 ? $"VARCHAR({c.MaxLength})" : "TEXT",
        GenericType.FixedString => c.MaxLength is > 0 ? $"CHAR({c.MaxLength})" : "TEXT",
        GenericType.Text => "TEXT",
        GenericType.Binary => c.MaxLength is > 0 ? $"VARBINARY({c.MaxLength})" : "BLOB",
        GenericType.FixedBinary => c.MaxLength is > 0 ? $"BINARY({c.MaxLength})" : "BLOB",
        GenericType.Blob => "BLOB",
        GenericType.Date => "DATE",
        GenericType.Time => "TIME",
        GenericType.DateTime => "DATETIME",
        GenericType.DateTimeOffset => "DATETIMEOFFSET",
        GenericType.Guid => "GUID",
        GenericType.Json => "JSON",
        GenericType.Xml => "XML",
        _ => "TEXT"
    };

    private static bool IsRowIdAlias(TableSchema schema, ColumnInfo c) =>
        c.IsIdentity && schema.PrimaryKey.Count == 1 && schema.PrimaryKey[0].Equals(c.Name, StringComparison.OrdinalIgnoreCase);

    protected override string ColumnDefinition(TableSchema schema, ColumnInfo c, bool inlinePrimaryKey)
    {
        if (IsRowIdAlias(schema, c))
            return $"{Quote(c.Name)} INTEGER PRIMARY KEY AUTOINCREMENT";
        var sb = new System.Text.StringBuilder();
        sb.Append(Quote(c.Name)).Append(' ').Append(MapType(c, schema.SourceKind));
        if (!c.IsNullable || c.IsPrimaryKey) sb.Append(" NOT NULL");
        var def = TranslateDefault(c, schema.SourceKind);
        if (def != null) sb.Append(" DEFAULT ").Append(def.StartsWith('(') || def.StartsWith('\'') || def.All(ch => char.IsDigit(ch) || ch is '.' or '-') ? def : "(" + def + ")");
        return sb.ToString();
    }

    public override string BuildCreateTable(TableSchema schema, string? targetSchema, bool ifNotExists)
    {
        var name = Quote(schema.Table.Name);
        var defs = schema.Columns.Select(c => "  " + ColumnDefinition(schema, c, false)).ToList();
        var pk = schema.PrimaryKey;
        if (pk.Count > 0 && !schema.Columns.Any(c => IsRowIdAlias(schema, c)))
            defs.Add($"  PRIMARY KEY ({string.Join(", ", pk.Select(Quote))})");
        // SQLite cannot add foreign keys later: declare them inline (enforced only with PRAGMA foreign_keys=ON).
        defs.AddRange(schema.ForeignKeys.Select(fk => "  " + ForeignKeyClause(schema, fk, null)));
        return $"CREATE TABLE {(ifNotExists ? "IF NOT EXISTS " : "")}{name} (\n{string.Join(",\n", defs)}\n)";
    }

    public override IEnumerable<string> BuildAddForeignKeys(TableSchema schema, string? targetSchema) => [];

    protected override string IndexName(TableSchema schema, IndexInfo ix) =>
        ix.Name.StartsWith(schema.Table.Name + "_", StringComparison.OrdinalIgnoreCase) ? ix.Name : schema.Table.Name + "_" + ix.Name;

    public override async Task<bool> TableExistsAsync(DbConnection c, string? schema, string name, CancellationToken ct) =>
        await ScalarAsync(c, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @n", ct, ("@n", name)) != null;

    public override async Task<List<DbObjectInfo>> GetObjectsAsync(DbConnection c, string database, bool withDefinition, CancellationToken ct) =>
        (await QueryAsync(c, "SELECT name, type, sql FROM sqlite_master WHERE type IN ('view','trigger') ORDER BY type DESC, name", ct))
        .Select(r => new DbObjectInfo { Name = Str(r[0])!, Type = Str(r[1])!.ToUpperInvariant(), Definition = withDefinition ? Str(r[2]) : null })
        .ToList();

    public override async Task<string> GetCreateScriptAsync(DbConnection c, string database, TableInfo table, CancellationToken ct)
    {
        var rows = await QueryAsync(c, "SELECT sql FROM sqlite_master WHERE tbl_name = @n AND sql IS NOT NULL ORDER BY type = 'table' DESC, type = 'view' DESC", ct, ("@n", table.Name));
        return string.Join(";\n\n", rows.Select(r => Str(r[0]))) + ";";
    }

    protected override string StringLiteral(string s) => "'" + s.Replace("'", "''") + "'";

    protected override string FormatDateTime(DateTime dt, ColumnInfo? column) =>
        dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", Inv);

    public override object? ToProviderValue(object? value, ColumnInfo targetColumn)
    {
        var v = base.ToProviderValue(value, targetColumn);
        return v switch
        {
            Guid g => g.ToString().ToUpperInvariant(),
            DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", Inv),
            DateTime d => FormatDateTime(d, null),
            TimeSpan t => FormatTime(t),
            ulong u when u > long.MaxValue => u.ToString(Inv),
            decimal d => d,
            _ => v
        };
    }

    public override IEnumerable<string> BeginBulkLoad() => ["PRAGMA foreign_keys = OFF", "PRAGMA synchronous = NORMAL", "PRAGMA journal_mode = WAL"];

    public override IEnumerable<string> EndBulkLoad() => ["PRAGMA wal_checkpoint(TRUNCATE)", "PRAGMA journal_mode = DELETE"];
}
