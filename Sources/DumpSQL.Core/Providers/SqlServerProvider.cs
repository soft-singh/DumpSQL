using System.Data.Common;
using System.Text;
using DumpSQL.Core.Models;
using DumpSQL.Core.Sql;
using Microsoft.Data.SqlClient;

namespace DumpSQL.Core.Providers;

public sealed class SqlServerProvider : DbProviderBase
{
    public override DbKind Kind => DbKind.SqlServer;
    public override bool SupportsSchemas => true;
    public override string? DefaultSchema => "dbo";
    public override int MaxParameters => 2000;
    public override int MaxRowsPerInsert => 1000;
    public override ScriptDialect ScriptDialect => ScriptDialect.SqlServer;
    protected override string IdentityClause => "IDENTITY(1,1)";
    protected override string CurrentTimestampExpression => "GETDATE()";

    private static readonly HashSet<string> ClrTypes = new(StringComparer.OrdinalIgnoreCase) { "geography", "geometry", "hierarchyid" };

    public override string BuildConnectionString(ConnectionProfile p, string? database, string host, int port)
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = port > 0 && port != 1433 || host is "127.0.0.1" ? $"{host},{port}" : host,
            InitialCatalog = database ?? "",
            IntegratedSecurity = p.IntegratedSecurity,
            Encrypt = p.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = p.TrustServerCertificate,
            ConnectTimeout = p.ConnectTimeout,
            CommandTimeout = p.CommandTimeout,
            MultipleActiveResultSets = false,
            Pooling = true,
            ApplicationName = p.HideClientIdentity ? "Client" : p.ApplicationName
        };
        if (p.HideClientIdentity) b.WorkstationID = "client";
        if (!p.IntegratedSecurity)
        {
            b.UserID = p.User;
            b.Password = p.Password;
        }
        var cs = b.ConnectionString;
        if (!string.IsNullOrWhiteSpace(p.ExtraOptions)) cs += ";" + p.ExtraOptions.Trim(';');
        return cs;
    }

    public override DbConnection CreateConnection(string connectionString) => new SqlConnection(connectionString);

    public override string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    public override async Task<string> GetServerVersionAsync(DbConnection c, CancellationToken ct) =>
        Str(await ScalarAsync(c, "SELECT @@VERSION", ct))?.Split('\n')[0].Trim() ?? "";

    public override async Task<List<string>> GetDatabasesAsync(DbConnection c, CancellationToken ct) =>
        (await QueryAsync(c, "SELECT name FROM sys.databases WHERE HAS_DBACCESS(name) = 1 AND state = 0 ORDER BY name", ct))
        .Select(r => Str(r[0])!).ToList();

    public override Task<Dictionary<string, long>> GetDatabaseSizesAsync(DbConnection c, CancellationToken ct) =>
        SizesAsync(c, "SELECT DB_NAME(database_id), SUM(CAST(size AS bigint)) * 8192 FROM sys.master_files GROUP BY database_id", ct);

    public override Task UseDatabaseAsync(DbConnection c, string database, CancellationToken ct) =>
        string.IsNullOrEmpty(database) || c.Database == database ? Task.CompletedTask : c.ChangeDatabaseAsync(database, ct);

    public override async Task<List<TableInfo>> GetTablesAsync(DbConnection c, string database, CancellationToken ct)
    {
        await UseDatabaseAsync(c, database, ct);
        const string sql = """
            SELECT s.name, o.name, o.type,
              (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id IN (0,1)),
              (SELECT SUM(a.total_pages) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = o.object_id)
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('U','V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name
            """;
        return (await QueryAsync(c, sql, ct)).Select(r => new TableInfo
        {
            Schema = Str(r[0]),
            Name = Str(r[1])!,
            IsView = Str(r[2])!.Trim() == "V",
            RowCount = Long(r[3]),
            SizeBytes = Long(r[4])
        }).ToList();
    }

    public override async Task<TableSchema> GetTableSchemaAsync(DbConnection c, string database, TableInfo table, CancellationToken ct)
    {
        await UseDatabaseAsync(c, database, ct);
        var full = QualifiedName(table.Schema ?? "dbo", table.Name);
        var schema = new TableSchema { SourceKind = Kind, Table = table };

        const string colSql = """
            SELECT c.name, c.column_id,
              CASE WHEN t.is_assembly_type = 1 THEN t.name ELSE TYPE_NAME(c.system_type_id) END,
              c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed,
              dc.definition, c.collation_name, cc.definition, cc.is_persisted
            FROM sys.columns c
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            WHERE c.object_id = OBJECT_ID(@n)
            ORDER BY c.column_id
            """;
        foreach (var r in await QueryAsync(c, colSql, ct, ("@n", full)))
        {
            var baseType = Str(r[2])!.ToLowerInvariant();
            var maxLen = Int(r[3]);
            if (maxLen > 0 && baseType is "nvarchar" or "nchar") maxLen /= 2;
            var col = new ColumnInfo
            {
                Name = Str(r[0])!,
                Ordinal = Int(r[1]) ?? 0,
                BaseType = baseType,
                MaxLength = maxLen,
                Precision = Int(r[4]),
                Scale = Int(r[5]),
                IsNullable = Bool(r[6]),
                IsIdentity = Bool(r[7]),
                IsReadOnly = Bool(r[8]) || baseType is "timestamp" or "rowversion",
                DefaultValue = Str(r[9]),
                Collation = Str(r[10]),
                ComputedExpression = Str(r[11]),
                IsStoredComputed = Bool(r[12])
            };
            col.IsUnsigned = baseType == "tinyint";
            col.DataType = DeclaredType(col);
            col.Generic = ToGeneric(col);
            schema.Columns.Add(col);
        }

        const string ixSql = """
            SELECT i.name, i.is_primary_key, i.is_unique, i.type_desc, col.name
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID(@n) AND i.type > 0 AND ic.is_included_column = 0 AND i.is_hypothetical = 0
            ORDER BY i.index_id, ic.key_ordinal
            """;
        foreach (var r in await QueryAsync(c, ixSql, ct, ("@n", full)))
        {
            var name = Str(r[0]) ?? "";
            var ix = schema.Indexes.FirstOrDefault(i => i.Name == name);
            if (ix == null)
            {
                ix = new IndexInfo { Name = name, IsPrimary = Bool(r[1]), IsUnique = Bool(r[2]), Type = Str(r[3]) };
                schema.Indexes.Add(ix);
            }
            ix.Columns.Add(Str(r[4])!);
        }
        foreach (var pkCol in schema.Indexes.Where(i => i.IsPrimary).SelectMany(i => i.Columns))
            if (schema.FindColumn(pkCol) is { } pc) pc.IsPrimaryKey = true;

        const string fkSql = """
            SELECT fk.name, pc.name, rs.name, rt.name, rc.name, fk.delete_referential_action_desc, fk.update_referential_action_desc
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.tables rt ON rt.object_id = fkc.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE fk.parent_object_id = OBJECT_ID(@n)
            ORDER BY fk.name, fkc.constraint_column_id
            """;
        foreach (var r in await QueryAsync(c, fkSql, ct, ("@n", full)))
        {
            var name = Str(r[0])!;
            var fk = schema.ForeignKeys.FirstOrDefault(f => f.Name == name);
            if (fk == null)
            {
                fk = new ForeignKeyInfo { Name = name, RefSchema = Str(r[2]), RefTable = Str(r[3])!, OnDelete = Str(r[5]), OnUpdate = Str(r[6]) };
                schema.ForeignKeys.Add(fk);
            }
            fk.Columns.Add(Str(r[1])!);
            fk.RefColumns.Add(Str(r[4])!);
        }
        return schema;
    }

    private static string DeclaredType(ColumnInfo c)
    {
        string Len(int? l) => l is null or -1 ? "max" : l.Value.ToString(Inv);
        return c.BaseType switch
        {
            "varchar" or "nvarchar" or "char" or "nchar" or "varbinary" or "binary" => $"{c.BaseType}({Len(c.MaxLength)})",
            "decimal" or "numeric" => $"{c.BaseType}({c.Precision},{c.Scale})",
            "datetime2" or "time" or "datetimeoffset" => $"{c.BaseType}({c.Scale})",
            "float" when c.Precision is > 0 and < 53 => $"float({c.Precision})",
            _ => c.BaseType
        };
    }

    private static GenericType ToGeneric(ColumnInfo c) => c.BaseType switch
    {
        "bit" => GenericType.Boolean,
        "tinyint" => GenericType.Int8,
        "smallint" => GenericType.Int16,
        "int" => GenericType.Int32,
        "bigint" => GenericType.Int64,
        "decimal" or "numeric" or "money" or "smallmoney" => GenericType.Decimal,
        "real" => GenericType.Single,
        "float" => c.Precision is > 0 and <= 24 ? GenericType.Single : GenericType.Double,
        "char" or "nchar" => GenericType.FixedString,
        "varchar" or "nvarchar" => c.MaxLength == -1 ? GenericType.Text : GenericType.String,
        "text" or "ntext" or "sql_variant" or "sysname" => GenericType.Text,
        "binary" or "timestamp" or "rowversion" => GenericType.FixedBinary,
        "varbinary" => c.MaxLength == -1 ? GenericType.Blob : GenericType.Binary,
        "image" or "geography" or "geometry" or "hierarchyid" => GenericType.Blob,
        "date" => GenericType.Date,
        "time" => GenericType.Time,
        "datetime" or "datetime2" or "smalldatetime" => GenericType.DateTime,
        "datetimeoffset" => GenericType.DateTimeOffset,
        "uniqueidentifier" => GenericType.Guid,
        "xml" => GenericType.Xml,
        _ => GenericType.Unknown
    };

    protected override string FromGeneric(ColumnInfo c)
    {
        int? len = c.MaxLength;
        return c.Generic switch
        {
            GenericType.Boolean => "bit",
            GenericType.Int8 => c.IsUnsigned ? "tinyint" : "smallint",
            GenericType.Int16 => c.IsUnsigned ? "int" : "smallint",
            GenericType.Int32 => c.IsUnsigned ? "bigint" : "int",
            GenericType.Int64 => c.IsUnsigned ? "decimal(20,0)" : "bigint",
            GenericType.Decimal => $"decimal({Math.Clamp(c.Precision ?? 18, 1, 38)},{Math.Clamp(c.Scale ?? 0, 0, Math.Clamp(c.Precision ?? 18, 1, 38))})",
            GenericType.Single => "real",
            GenericType.Double => "float",
            GenericType.String => len is > 0 and <= 4000 ? $"nvarchar({len})" : len is null ? "nvarchar(255)" : "nvarchar(max)",
            GenericType.FixedString => len is > 0 and <= 4000 ? $"nchar({len})" : "nvarchar(max)",
            GenericType.Binary => len is > 0 and <= 8000 ? $"varbinary({len})" : "varbinary(max)",
            GenericType.FixedBinary => len is > 0 and <= 8000 ? $"binary({len})" : "varbinary(max)",
            GenericType.Blob => "varbinary(max)",
            GenericType.Date => "date",
            GenericType.Time => "time",
            GenericType.DateTime => "datetime2",
            GenericType.DateTimeOffset => "datetimeoffset",
            GenericType.Guid => "uniqueidentifier",
            GenericType.Xml => "xml",
            _ => "nvarchar(max)"
        };
    }

    protected override string ColumnDefinition(TableSchema schema, ColumnInfo c, bool inlinePrimaryKey)
    {
        if (IsSameFamily(schema.SourceKind) && !string.IsNullOrEmpty(c.ComputedExpression))
            return $"{Quote(c.Name)} AS {c.ComputedExpression}{(c.IsStoredComputed ? " PERSISTED" : "")}";
        if (IsSameFamily(schema.SourceKind) && c.BaseType is "timestamp" or "rowversion")
            return $"{Quote(c.Name)} rowversion";
        return base.ColumnDefinition(schema, c, inlinePrimaryKey);
    }

    protected override string WrapDefault(string expression) =>
        expression.StartsWith('(') ? expression : "(" + expression + ")";

    public override string BuildCreateTable(TableSchema schema, string? targetSchema, bool ifNotExists)
    {
        var create = base.BuildCreateTable(schema, targetSchema, false);
        var pkName = schema.Indexes.FirstOrDefault(i => i.IsPrimary)?.Name;
        if (!string.IsNullOrEmpty(pkName) && IsSameFamily(schema.SourceKind))
            create = create.Replace("  PRIMARY KEY (", $"  CONSTRAINT {Quote(pkName)} PRIMARY KEY (");
        if (!ifNotExists) return create;
        var name = QualifiedName(targetSchema ?? DefaultSchemaFor(schema), schema.Table.Name);
        return $"IF OBJECT_ID(N'{name.Replace("'", "''")}', N'U') IS NULL\n{create}";
    }

    public override string BuildDropTable(string? schema, string name)
    {
        var q = QualifiedName(schema ?? "dbo", name).Replace("'", "''");
        return $"""
            IF OBJECT_ID(N'{q}', N'U') IS NOT NULL
            BEGIN
              DECLARE @sql nvarchar(max) = N'';
              SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';'
              FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID(N'{q}');
              EXEC sp_executesql @sql;
              DROP TABLE {q.Replace("''", "'")};
            END
            """;
    }

    public override string BuildTruncate(string? schema, string name)
    {
        var q = QualifiedName(schema ?? "dbo", name);
        var lit = q.Replace("'", "''");
        return $"IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID(N'{lit}')) DELETE FROM {q} ELSE TRUNCATE TABLE {q}";
    }

    public override async Task<bool> TableExistsAsync(DbConnection c, string? schema, string name, CancellationToken ct) =>
        await ScalarAsync(c, "SELECT OBJECT_ID(@n, N'U')", ct, ("@n", QualifiedName(schema ?? "dbo", name))) != null;

    public override async Task<List<DbObjectInfo>> GetObjectsAsync(DbConnection c, string database, bool withDefinition, CancellationToken ct)
    {
        await UseDatabaseAsync(c, database, ct);
        var sql = $"""
            SELECT s.name, o.name, o.type, {(withDefinition ? "m.definition" : "NULL")}
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.type IN ('V','P','FN','IF','TF','TR') AND o.is_ms_shipped = 0
            ORDER BY CASE o.type WHEN 'V' THEN 1 WHEN 'FN' THEN 2 WHEN 'IF' THEN 2 WHEN 'TF' THEN 2 WHEN 'P' THEN 3 ELSE 4 END, s.name, o.name
            """;
        return (await QueryAsync(c, sql, ct)).Select(r => new DbObjectInfo
        {
            Schema = Str(r[0]),
            Name = Str(r[1])!,
            Type = Str(r[2])!.Trim() switch { "V" => "VIEW", "P" => "PROCEDURE", "TR" => "TRIGGER", _ => "FUNCTION" },
            Definition = Str(r[3])
        }).ToList();
    }

    public override string SelectExpression(ColumnInfo column) =>
        ClrTypes.Contains(column.BaseType) ? $"CONVERT(varbinary(max), {Quote(column.Name)}) AS {Quote(column.Name)}" : Quote(column.Name);

    protected override string ReadHint(bool readUncommitted) => readUncommitted ? " WITH (NOLOCK)" : "";

    protected override string LimitPrefix(int limit) => $"TOP ({limit.ToString(Inv)}) ";

    protected override string LimitSuffix(int limit) => "";

    public override string BuildOffsetSelect(TableSchema schema, IReadOnlyList<string> selectExpressions, long offset, int limit, bool readUncommitted) =>
        $"SELECT {string.Join(", ", selectExpressions)} FROM {QualifiedName(schema.Table.Schema, schema.Table.Name)}{ReadHint(readUncommitted)} ORDER BY (SELECT NULL) OFFSET {offset.ToString(Inv)} ROWS FETCH NEXT {limit.ToString(Inv)} ROWS ONLY";

    public override string BuildDataSelect(string? schema, string table, string? where, string? orderBy, long offset, int limit)
    {
        var sb = new StringBuilder($"SELECT * FROM {QualifiedName(schema, table)}");
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        sb.Append(" ORDER BY ").Append(string.IsNullOrWhiteSpace(orderBy) ? "(SELECT NULL)" : orderBy);
        sb.Append($" OFFSET {offset.ToString(Inv)} ROWS FETCH NEXT {limit.ToString(Inv)} ROWS ONLY");
        return sb.ToString();
    }

    protected override string StringLiteral(string s) => "N'" + s.Replace("'", "''") + "'";

    protected override string BinaryLiteral(byte[] bytes) => "0x" + Convert.ToHexString(bytes);

    public override string FormatLiteral(object? value, ColumnInfo? column) => value switch
    {
        string s when column?.Generic is GenericType.Binary or GenericType.Blob or GenericType.FixedBinary => BinaryLiteral(System.Text.Encoding.UTF8.GetBytes(s)),
        _ => base.FormatLiteral(value, column)
    };

    protected override string FormatDateTime(DateTime dt, ColumnInfo? column)
    {
        if (column?.BaseType is "datetime" or "smalldatetime")
            return dt.ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv);
        if (column?.BaseType is "date") return dt.ToString("yyyy-MM-dd", Inv);
        return dt.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", Inv);
    }

    protected override string FormatDateTimeOffset(DateTimeOffset dto) => dto.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", Inv);

    public override object? ToProviderValue(object? value, ColumnInfo targetColumn)
    {
        var v = base.ToProviderValue(value, targetColumn);
        return v switch
        {
            ulong u when targetColumn.Generic is GenericType.Int64 => (decimal)u,
            DateTime d when targetColumn.BaseType is "datetime" && d < new DateTime(1753, 1, 1) => new DateTime(1753, 1, 1),
            _ => v
        };
    }

    public override string? IdentityInsert(string qualifiedTable, bool on) =>
        $"SET IDENTITY_INSERT {qualifiedTable} {(on ? "ON" : "OFF")}";

    public override string? LowImpactReadSession() =>
        "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET DEADLOCK_PRIORITY LOW; SET LOCK_TIMEOUT 30000;";
}
