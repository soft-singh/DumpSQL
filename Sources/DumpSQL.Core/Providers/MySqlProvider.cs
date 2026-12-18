using System.Data.Common;
using DumpSQL.Core.Models;
using DumpSQL.Core.Sql;
using MySqlConnector;

namespace DumpSQL.Core.Providers;

/// <summary>MySQL and MariaDB.</summary>
public sealed class MySqlProvider(DbKind kind) : DbProviderBase
{
    public override DbKind Kind { get; } = kind;
    public override int MaxParameters => 60000;
    public override int MaxRowsPerInsert => 5000;
    public override ScriptDialect ScriptDialect => ScriptDialect.MySql;
    protected override string IdentityClause => "AUTO_INCREMENT";

    protected override bool IsSameFamily(DbKind sourceKind) => sourceKind is DbKind.MySql or DbKind.MariaDb;

    public override string BuildConnectionString(ConnectionProfile p, string? database, string host, int port)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = host,
            Port = (uint)port,
            UserID = p.User,
            Password = p.Password,
            Database = database ?? "",
            SslMode = p.Encrypt ? MySqlSslMode.Required : MySqlSslMode.Preferred,
            ConnectionTimeout = (uint)Math.Max(1, p.ConnectTimeout),
            DefaultCommandTimeout = (uint)Math.Max(0, p.CommandTimeout),
            ConvertZeroDateTime = true,
            AllowUserVariables = true,
            AllowLoadLocalInfile = false,
            GuidFormat = MySqlGuidFormat.None,
            CharacterSet = "utf8mb4",
            Pooling = true,
            AllowPublicKeyRetrieval = true
        };
        if (!p.HideClientIdentity && !string.IsNullOrWhiteSpace(p.ApplicationName)) b.ApplicationName = p.ApplicationName;
        var cs = b.ConnectionString;
        if (!string.IsNullOrWhiteSpace(p.ExtraOptions)) cs += ";" + p.ExtraOptions.Trim(';');
        return cs;
    }

    public override DbConnection CreateConnection(string connectionString) => new MySqlConnection(connectionString);

    public override string Quote(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    public override async Task<string> GetServerVersionAsync(DbConnection c, CancellationToken ct) =>
        Str(await ScalarAsync(c, "SELECT VERSION()", ct)) ?? "";

    public override async Task<List<string>> GetDatabasesAsync(DbConnection c, CancellationToken ct) =>
        (await QueryAsync(c, "SHOW DATABASES", ct)).Select(r => Str(r[0])!).ToList();

    public override Task<Dictionary<string, long>> GetDatabaseSizesAsync(DbConnection c, CancellationToken ct) =>
        SizesAsync(c, "SELECT TABLE_SCHEMA, SUM(DATA_LENGTH + INDEX_LENGTH) FROM information_schema.TABLES GROUP BY TABLE_SCHEMA", ct);

    public override async Task UseDatabaseAsync(DbConnection c, string database, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(database) || c.Database == database) return;
        await c.ChangeDatabaseAsync(database, ct);
    }

    public override async Task<List<TableInfo>> GetTablesAsync(DbConnection c, string database, CancellationToken ct)
    {
        const string sql = """
            SELECT TABLE_NAME, TABLE_TYPE, TABLE_ROWS, DATA_LENGTH + INDEX_LENGTH, ENGINE, TABLE_COMMENT
            FROM information_schema.TABLES WHERE TABLE_SCHEMA = @db ORDER BY TABLE_NAME
            """;
        return (await QueryAsync(c, sql, ct, ("@db", database))).Select(r => new TableInfo
        {
            Name = Str(r[0])!,
            IsView = Str(r[1])?.Contains("VIEW", StringComparison.OrdinalIgnoreCase) == true,
            RowCount = Long(r[2]),
            SizeBytes = Long(r[3]),
            Engine = Str(r[4]),
            Comment = Str(r[5])
        }).ToList();
    }

    public override async Task<TableSchema> GetTableSchemaAsync(DbConnection c, string database, TableInfo table, CancellationToken ct)
    {
        await UseDatabaseAsync(c, database, ct);
        var schema = new TableSchema { SourceKind = Kind, Table = table };
        const string colSql = """
            SELECT COLUMN_NAME, ORDINAL_POSITION, COLUMN_TYPE, DATA_TYPE, IS_NULLABLE, COLUMN_DEFAULT, EXTRA,
                   CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, COLUMN_KEY, COLLATION_NAME, COLUMN_COMMENT
            FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION
            """;
        foreach (var r in await QueryAsync(c, colSql, ct, ("@db", database), ("@t", table.Name)))
        {
            var columnType = Str(r[2])!;
            var dataType = Str(r[3])!.ToLowerInvariant();
            var extra = Str(r[6]) ?? "";
            var col = new ColumnInfo
            {
                Name = Str(r[0])!,
                Ordinal = Int(r[1]) ?? 0,
                DataType = columnType,
                BaseType = dataType,
                IsNullable = Str(r[4]) == "YES",
                IsIdentity = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
                IsReadOnly = extra.Contains("GENERATED", StringComparison.OrdinalIgnoreCase) && !extra.Contains("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase),
                MaxLength = r[7] is null ? null : (int)Math.Min(int.MaxValue, Convert.ToInt64(r[7], Inv)),
                Precision = Int(r[8]),
                Scale = Int(r[9]),
                IsPrimaryKey = Str(r[10]) == "PRI",
                Collation = Str(r[11]),
                Comment = Str(r[12]),
                IsUnsigned = columnType.Contains("unsigned", StringComparison.OrdinalIgnoreCase)
            };
            col.DefaultValue = NormalizeDefault(Str(r[5]), col, extra);
            col.Generic = ToGeneric(col);
            schema.Columns.Add(col);
        }

        const string ixSql = """
            SELECT INDEX_NAME, NON_UNIQUE, COLUMN_NAME, INDEX_TYPE
            FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY INDEX_NAME = 'PRIMARY' DESC, INDEX_NAME, SEQ_IN_INDEX
            """;
        foreach (var r in await QueryAsync(c, ixSql, ct, ("@db", database), ("@t", table.Name)))
        {
            var name = Str(r[0])!;
            var ix = schema.Indexes.FirstOrDefault(i => i.Name == name);
            if (ix == null)
            {
                ix = new IndexInfo { Name = name, IsPrimary = name == "PRIMARY", IsUnique = !Bool(r[1]), Type = Str(r[3]) };
                schema.Indexes.Add(ix);
            }
            ix.Columns.Add(Str(r[2])!);
        }

        const string fkSql = """
            SELECT k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_TABLE_SCHEMA, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME, rc.DELETE_RULE, rc.UPDATE_RULE
            FROM information_schema.KEY_COLUMN_USAGE k
            JOIN information_schema.REFERENTIAL_CONSTRAINTS rc ON rc.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND rc.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND rc.TABLE_NAME = k.TABLE_NAME
            WHERE k.TABLE_SCHEMA = @db AND k.TABLE_NAME = @t AND k.REFERENCED_TABLE_NAME IS NOT NULL
            ORDER BY k.CONSTRAINT_NAME, k.ORDINAL_POSITION
            """;
        foreach (var r in await QueryAsync(c, fkSql, ct, ("@db", database), ("@t", table.Name)))
        {
            var name = Str(r[0])!;
            var fk = schema.ForeignKeys.FirstOrDefault(f => f.Name == name);
            if (fk == null)
            {
                fk = new ForeignKeyInfo { Name = name, RefTable = Str(r[3])!, OnDelete = Str(r[5]), OnUpdate = Str(r[6]) };
                schema.ForeignKeys.Add(fk);
            }
            fk.Columns.Add(Str(r[1])!);
            fk.RefColumns.Add(Str(r[4])!);
        }

        if (!table.IsView)
        {
            var rows = await QueryAsync(c, $"SHOW CREATE TABLE {Quote(database)}.{Quote(table.Name)}", ct);
            schema.NativeCreateSql = rows.Count > 0 ? Str(rows[0][1]) : null;
        }
        return schema;
    }

    /// <summary>Returns the default as a SQL expression (MySQL returns unquoted literals, MariaDB quoted ones).</summary>
    private string? NormalizeDefault(string? raw, ColumnInfo col, string extra)
    {
        if (raw is null) return null;
        if (Kind == DbKind.MariaDb) return raw.Equals("NULL", StringComparison.OrdinalIgnoreCase) ? null : raw;
        if (extra.Contains("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase))
            return raw.StartsWith("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ? raw : "(" + raw + ")";
        if (col.BaseType is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal" or "float" or "double" or "bit" or "year")
            return raw;
        return StringLiteral(raw);
    }

    private static GenericType ToGeneric(ColumnInfo c) => c.BaseType switch
    {
        "tinyint" when c.DataType.StartsWith("tinyint(1)", StringComparison.OrdinalIgnoreCase) => GenericType.Boolean,
        "bool" or "boolean" => GenericType.Boolean,
        "bit" => c.Precision is null or 1 ? GenericType.Boolean : GenericType.Int64,
        "tinyint" => GenericType.Int8,
        "smallint" or "year" => GenericType.Int16,
        "mediumint" or "int" or "integer" => GenericType.Int32,
        "bigint" => GenericType.Int64,
        "decimal" or "numeric" => GenericType.Decimal,
        "float" => GenericType.Single,
        "double" or "real" => GenericType.Double,
        "char" => GenericType.FixedString,
        "varchar" or "enum" or "set" => GenericType.String,
        "tinytext" or "text" or "mediumtext" or "longtext" => GenericType.Text,
        "binary" => GenericType.FixedBinary,
        "varbinary" => GenericType.Binary,
        "tinyblob" or "blob" or "mediumblob" or "longblob" => GenericType.Blob,
        "date" => GenericType.Date,
        "time" => GenericType.Time,
        "datetime" or "timestamp" => GenericType.DateTime,
        "json" => GenericType.Json,
        "uuid" => GenericType.Guid,
        "geometry" or "point" or "linestring" or "polygon" or "multipoint" or "multilinestring" or "multipolygon" or "geometrycollection" => GenericType.Blob,
        _ => GenericType.Unknown
    };

    protected override string FromGeneric(ColumnInfo c)
    {
        var len = c.MaxLength;
        var u = c.IsUnsigned ? " unsigned" : "";
        return c.Generic switch
        {
            GenericType.Boolean => "tinyint(1)",
            GenericType.Int8 => "tinyint" + u,
            GenericType.Int16 => "smallint" + u,
            GenericType.Int32 => "int" + u,
            GenericType.Int64 => "bigint" + u,
            GenericType.Decimal => $"decimal({Math.Clamp(c.Precision ?? 18, 1, 65)},{Math.Clamp(c.Scale ?? 0, 0, 30)})",
            GenericType.Single => "float",
            GenericType.Double => "double",
            GenericType.String => len is > 0 and <= 16383 ? $"varchar({len})" : len is null ? "varchar(255)" : "longtext",
            GenericType.FixedString => len is > 0 and <= 255 ? $"char({len})" : len is > 0 and <= 16383 ? $"varchar({len})" : "longtext",
            GenericType.Binary => len is > 0 and <= 65535 ? $"varbinary({len})" : "longblob",
            GenericType.FixedBinary => len is > 0 and <= 255 ? $"binary({len})" : "longblob",
            GenericType.Blob => "longblob",
            GenericType.Date => "date",
            GenericType.Time => "time(6)",
            GenericType.DateTime => "datetime(6)",
            GenericType.DateTimeOffset => "datetime(6)",
            GenericType.Guid => "char(36)",
            GenericType.Json => "json",
            _ => "longtext"
        };
    }

    protected override string ColumnDefinition(TableSchema schema, ColumnInfo c, bool inlinePrimaryKey)
    {
        var def = base.ColumnDefinition(schema, c, inlinePrimaryKey);
        if (!string.IsNullOrEmpty(c.Comment) && IsSameFamily(schema.SourceKind)) def += " COMMENT " + StringLiteral(c.Comment);
        return def;
    }

    public override string BuildCreateTable(TableSchema schema, string? targetSchema, bool ifNotExists) =>
        base.BuildCreateTable(schema, null, ifNotExists) + " DEFAULT CHARSET=utf8mb4";

    protected override Func<string, string> IndexColumn(TableSchema schema) => name =>
    {
        // Text/blob columns need a prefix length in MySQL indexes.
        var col = schema.FindColumn(name);
        var type = col is null ? "" : MapType(col, schema.SourceKind).ToLowerInvariant();
        return type.Contains("text") || type.Contains("blob") ? $"{Quote(name)}(191)" : Quote(name);
    };

    public override IEnumerable<string> BuildAddForeignKeys(TableSchema schema, string? targetSchema) =>
        base.BuildAddForeignKeys(schema, null);

    public override IEnumerable<string> BuildCreateIndexes(TableSchema schema, string? targetSchema) =>
        base.BuildCreateIndexes(schema, null);

    public override string BuildTruncate(string? schema, string name) => $"TRUNCATE TABLE {Quote(name)}";

    public override string QualifiedName(string? schema, string name) => Quote(name);

    public override async Task<bool> TableExistsAsync(DbConnection c, string? schema, string name, CancellationToken ct) =>
        await ScalarAsync(c, "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t", ct, ("@t", name)) is { } v
        && Convert.ToInt64(v, Inv) > 0;

    public override async Task<List<DbObjectInfo>> GetObjectsAsync(DbConnection c, string database, bool withDefinition, CancellationToken ct)
    {
        var list = new List<DbObjectInfo>();
        foreach (var r in await QueryAsync(c, "SELECT TABLE_NAME FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @db ORDER BY TABLE_NAME", ct, ("@db", database)))
            list.Add(new DbObjectInfo { Name = Str(r[0])!, Type = "VIEW" });
        foreach (var r in await QueryAsync(c, "SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @db ORDER BY ROUTINE_TYPE, ROUTINE_NAME", ct, ("@db", database)))
            list.Add(new DbObjectInfo { Name = Str(r[0])!, Type = Str(r[1])!.ToUpperInvariant() });
        foreach (var r in await QueryAsync(c, "SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @db ORDER BY TRIGGER_NAME", ct, ("@db", database)))
            list.Add(new DbObjectInfo { Name = Str(r[0])!, Type = "TRIGGER" });

        if (withDefinition)
        {
            await UseDatabaseAsync(c, database, ct);
            foreach (var o in list)
            {
                try
                {
                    var rows = await QueryAsync(c, $"SHOW CREATE {o.Type} {Quote(database)}.{Quote(o.Name)}", ct);
                    if (rows.Count == 0) continue;
                    // SHOW CREATE VIEW: col 1; PROCEDURE/FUNCTION/TRIGGER: col 2.
                    o.Definition = o.Type == "VIEW" ? Str(rows[0][1]) : Str(rows[0][2]);
                    if (o.Definition != null) o.Definition = StripDefiner(o.Definition);
                }
                catch (DbException)
                {
                    // insufficient privileges: skip definition
                }
            }
        }
        return list;
    }

    /// <summary>Removes DEFINER=`user`@`host` so objects can be created by another account.</summary>
    private static string StripDefiner(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(sql, @"\s+DEFINER\s*=\s*(`[^`]*`|'[^']*'|\S+)@(`[^`]*`|'[^']*'|\S+)", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public override async Task<string> GetCreateScriptAsync(DbConnection c, string database, TableInfo table, CancellationToken ct)
    {
        var rows = await QueryAsync(c, $"SHOW CREATE {(table.IsView ? "VIEW" : "TABLE")} {Quote(database)}.{Quote(table.Name)}", ct);
        return rows.Count > 0 ? Str(rows[0][1]) + ";" : "";
    }

    protected override string StringLiteral(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        sb.Append('\'');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '\0': sb.Append("\\0"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\u001a': sb.Append("\\Z"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.Append('\'').ToString();
    }

    protected override string BinaryLiteral(byte[] bytes) => bytes.Length == 0 ? "''" : "0x" + Convert.ToHexString(bytes);

    protected override string FormatDateTime(DateTime dt, ColumnInfo? column) =>
        column?.BaseType == "date" ? dt.ToString("yyyy-MM-dd", Inv) :
        dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff", Inv);

    protected override string FormatDateTimeOffset(DateTimeOffset dto) => FormatDateTime(dto.UtcDateTime, null);

    protected override string FormatTime(TimeSpan ts)
    {
        var s = base.FormatTime(ts);
        var dot = s.IndexOf('.');
        return dot > 0 && s.Length - dot > 7 ? s[..(dot + 7)] : s;
    }

    public override string FormatLiteral(object? value, ColumnInfo? column) => value switch
    {
        bool b => b ? "1" : "0",
        _ => base.FormatLiteral(value, column)
    };

    public override object? ToProviderValue(object? value, ColumnInfo targetColumn)
    {
        var v = base.ToProviderValue(value, targetColumn);
        return v switch
        {
            DateTimeOffset o => o.UtcDateTime,
            Guid g => g.ToString(),
            _ => v
        };
    }

    public override IEnumerable<string> BeginBulkLoad() =>
    [
        "SET @OLD_FOREIGN_KEY_CHECKS = @@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS = 0",
        "SET @OLD_UNIQUE_CHECKS = @@UNIQUE_CHECKS, UNIQUE_CHECKS = 0",
        "SET @OLD_SQL_MODE = @@SQL_MODE, SQL_MODE = 'NO_AUTO_VALUE_ON_ZERO'",
        "SET NAMES utf8mb4"
    ];

    public override IEnumerable<string> EndBulkLoad() =>
    [
        "SET FOREIGN_KEY_CHECKS = IFNULL(@OLD_FOREIGN_KEY_CHECKS, 1)",
        "SET UNIQUE_CHECKS = IFNULL(@OLD_UNIQUE_CHECKS, 1)",
        "SET SQL_MODE = IFNULL(@OLD_SQL_MODE, @@SQL_MODE)"
    ];

    public override string? LowImpactReadSession() => "SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED";
}
