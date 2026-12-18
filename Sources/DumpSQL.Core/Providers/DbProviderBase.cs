using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DumpSQL.Core.Models;
using DumpSQL.Core.Sql;

namespace DumpSQL.Core.Providers;

public abstract partial class DbProviderBase : IDbProvider
{
    protected static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public abstract DbKind Kind { get; }
    public virtual bool SupportsDatabases => true;
    public virtual bool SupportsSchemas => false;
    public virtual string? DefaultSchema => null;
    public abstract int MaxParameters { get; }
    public virtual int MaxRowsPerInsert => 1000;
    public abstract ScriptDialect ScriptDialect { get; }

    public abstract string BuildConnectionString(ConnectionProfile profile, string? database, string host, int port);
    public abstract DbConnection CreateConnection(string connectionString);
    public abstract string Quote(string identifier);

    public virtual string QualifiedName(string? schema, string name) =>
        SupportsSchemas && !string.IsNullOrEmpty(schema) ? $"{Quote(schema)}.{Quote(name)}" : Quote(name);

    public abstract Task<string> GetServerVersionAsync(DbConnection connection, CancellationToken ct);
    public abstract Task<List<string>> GetDatabasesAsync(DbConnection connection, CancellationToken ct);

    public virtual Task<Dictionary<string, long>> GetDatabaseSizesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult(new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Reads (name, bytes) rows; a server that refuses the query just gives no sizes.</summary>
    protected static async Task<Dictionary<string, long>> SizesAsync(DbConnection c, string sql, CancellationToken ct)
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var r in await QueryAsync(c, sql, ct))
                if (Str(r[0]) is { } name && Long(r[1]) is { } bytes) sizes[name] = bytes;
        }
        catch (DbException)
        {
        }
        return sizes;
    }
    public abstract Task UseDatabaseAsync(DbConnection connection, string database, CancellationToken ct);
    public abstract Task<List<TableInfo>> GetTablesAsync(DbConnection connection, string database, CancellationToken ct);
    public abstract Task<TableSchema> GetTableSchemaAsync(DbConnection connection, string database, TableInfo table, CancellationToken ct);
    public abstract Task<List<DbObjectInfo>> GetObjectsAsync(DbConnection connection, string database, bool withDefinition, CancellationToken ct);

    public virtual async Task<string> GetCreateScriptAsync(DbConnection connection, string database, TableInfo table, CancellationToken ct)
    {
        if (table.IsView)
        {
            var objs = await GetObjectsAsync(connection, database, true, ct);
            return objs.FirstOrDefault(o => o.Type == "VIEW" && o.Name == table.Name && (o.Schema ?? "") == (table.Schema ?? ""))?.Definition ?? "";
        }
        var schema = await GetTableSchemaAsync(connection, database, table, ct);
        var sb = new StringBuilder();
        sb.Append(BuildCreateTable(schema, table.Schema, false)).AppendLine(";");
        foreach (var s in BuildCreateIndexes(schema, table.Schema)) sb.AppendLine(s + ";");
        foreach (var s in BuildAddForeignKeys(schema, table.Schema)) sb.AppendLine(s + ";");
        return sb.ToString();
    }

    public virtual async Task<long> CountRowsAsync(DbConnection connection, string? schema, string table, CancellationToken ct)
    {
        var v = await ScalarAsync(connection, $"SELECT COUNT(*) FROM {QualifiedName(schema, table)}", ct);
        return System.Convert.ToInt64(v, Inv);
    }

    // ---- DDL -----------------------------------------------------------------

    /// <summary>True when column types of <paramref name="sourceKind"/> can be used verbatim.</summary>
    protected virtual bool IsSameFamily(DbKind sourceKind) => sourceKind == Kind;

    public string MapType(ColumnInfo column, DbKind sourceKind) =>
        IsSameFamily(sourceKind) && !string.IsNullOrWhiteSpace(column.DataType) ? column.DataType : FromGeneric(column);

    /// <summary>Native type for a generic type.</summary>
    protected abstract string FromGeneric(ColumnInfo column);

    protected abstract string IdentityClause { get; }

    protected virtual string CurrentTimestampExpression => "CURRENT_TIMESTAMP";

    /// <summary>Default expression for the target, or null when it cannot be translated.</summary>
    protected virtual string? TranslateDefault(ColumnInfo c, DbKind sourceKind)
    {
        if (string.IsNullOrWhiteSpace(c.DefaultValue)) return null;
        var d = c.DefaultValue.Trim();
        if (IsSameFamily(sourceKind)) return d;

        // Strip SQL Server style wrapping parentheses: ((0)), ('abc'), (getdate())
        while (d.Length > 1 && d[0] == '(' && d[^1] == ')') d = d[1..^1].Trim();
        if (d.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return null;
        if (NumberRegex().IsMatch(d))
        {
            if (c.Generic == GenericType.Boolean && Kind == DbKind.SqlServer) return d is "0" or "1" ? d : null;
            return d;
        }
        if (d.StartsWith("N'", StringComparison.OrdinalIgnoreCase)) d = d[1..];
        if (d.Length >= 2 && d[0] == '\'' && d[^1] == '\'')
            return FormatLiteral(d[1..^1].Replace("''", "'"), null);
        if (d.Equals("b'0'", StringComparison.OrdinalIgnoreCase)) return "0";
        if (d.Equals("b'1'", StringComparison.OrdinalIgnoreCase)) return "1";
        if (TimestampRegex().IsMatch(d) && c.Generic is GenericType.DateTime or GenericType.DateTimeOffset)
            return CurrentTimestampExpression;
        if (c.Generic is GenericType.String or GenericType.FixedString && !d.Contains('('))
            return FormatLiteral(d, null); // MySQL stores literal defaults unquoted
        return null;
    }

    [GeneratedRegex(@"^-?\d+(\.\d+)?$")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"^(current_timestamp(\(\d*\))?|now\(\d*\)|getdate\(\)|sysdatetime\(\)|getutcdate\(\)|sysutcdatetime\(\)|datetime\('now'\)|localtimestamp)$", RegexOptions.IgnoreCase)]
    private static partial Regex TimestampRegex();

    protected virtual string ColumnDefinition(TableSchema schema, ColumnInfo c, bool inlinePrimaryKey)
    {
        var sb = new StringBuilder();
        sb.Append(Quote(c.Name)).Append(' ').Append(MapType(c, schema.SourceKind));
        if (c.IsIdentity) sb.Append(' ').Append(IdentityClause);
        if (IsRequired(schema, c)) sb.Append(" NOT NULL");
        var def = c.IsIdentity ? null : TranslateDefault(c, schema.SourceKind);
        if (def != null) sb.Append(" DEFAULT ").Append(WrapDefault(def));
        return sb.ToString();
    }

    protected virtual string WrapDefault(string expression) => expression;

    /// <summary>
    /// NOT NULL? Computed / rowversion columns copied to another engine become plain value columns:
    /// they stay nullable so new rows can be inserted without them.
    /// </summary>
    protected bool IsRequired(TableSchema schema, ColumnInfo c) =>
        c.IsPrimaryKey || (!c.IsNullable && !(c.IsReadOnly && !IsSameFamily(schema.SourceKind)));

    public virtual string BuildCreateTable(TableSchema schema, string? targetSchema, bool ifNotExists)
    {
        var name = QualifiedName(targetSchema ?? DefaultSchemaFor(schema), schema.Table.Name);
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ");
        if (ifNotExists) sb.Append("IF NOT EXISTS ");
        sb.Append(name).AppendLine(" (");
        var defs = schema.Columns.Select(c => "  " + ColumnDefinition(schema, c, false)).ToList();
        var pk = schema.PrimaryKey;
        if (pk.Count > 0)
            defs.Add($"  PRIMARY KEY ({string.Join(", ", pk.Select(Quote))})");
        sb.AppendLine(string.Join("," + Environment.NewLine, defs));
        sb.Append(')');
        return sb.ToString();
    }

    protected string? DefaultSchemaFor(TableSchema schema) =>
        SupportsSchemas ? (schema.SourceKind == Kind ? schema.Table.Schema : null) ?? DefaultSchema : null;

    public virtual IEnumerable<string> BuildCreateIndexes(TableSchema schema, string? targetSchema)
    {
        var table = QualifiedName(targetSchema ?? DefaultSchemaFor(schema), schema.Table.Name);
        foreach (var ix in schema.Indexes.Where(i => !i.IsPrimary && i.Columns.Count > 0))
        {
            var name = IndexName(schema, ix);
            yield return $"CREATE {(ix.IsUnique ? "UNIQUE " : "")}INDEX {Quote(name)} ON {table} ({string.Join(", ", ix.Columns.Select(IndexColumn(schema)))})";
        }
    }

    /// <summary>Index names are global in some engines (SQLite): make them unique per table.</summary>
    protected virtual string IndexName(TableSchema schema, IndexInfo ix) => ix.Name;

    protected virtual Func<string, string> IndexColumn(TableSchema schema) => Quote;

    public virtual IEnumerable<string> BuildAddForeignKeys(TableSchema schema, string? targetSchema)
    {
        var table = QualifiedName(targetSchema ?? DefaultSchemaFor(schema), schema.Table.Name);
        foreach (var fk in schema.ForeignKeys)
            yield return $"ALTER TABLE {table} ADD {ForeignKeyClause(schema, fk, targetSchema)}";
    }

    protected string ForeignKeyClause(TableSchema schema, ForeignKeyInfo fk, string? targetSchema)
    {
        var refSchema = SupportsSchemas ? (schema.SourceKind == Kind ? fk.RefSchema : null) ?? targetSchema ?? DefaultSchema : null;
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(fk.Name)) sb.Append("CONSTRAINT ").Append(Quote(fk.Name)).Append(' ');
        sb.Append("FOREIGN KEY (").Append(string.Join(", ", fk.Columns.Select(Quote))).Append(") REFERENCES ")
          .Append(QualifiedName(refSchema, fk.RefTable))
          .Append(" (").Append(string.Join(", ", fk.RefColumns.Select(Quote))).Append(')');
        var del = NormalizeAction(fk.OnDelete);
        var upd = NormalizeAction(fk.OnUpdate);
        if (del != null) sb.Append(" ON DELETE ").Append(del);
        if (upd != null) sb.Append(" ON UPDATE ").Append(upd);
        return sb.ToString();
    }

    protected virtual string? NormalizeAction(string? action)
    {
        if (string.IsNullOrWhiteSpace(action)) return null;
        var a = action.Replace('_', ' ').Trim().ToUpperInvariant();
        return a is "CASCADE" or "SET NULL" or "SET DEFAULT" ? a : null;
    }

    public virtual string BuildDropTable(string? schema, string name) => $"DROP TABLE IF EXISTS {QualifiedName(schema, name)}";

    public virtual string BuildTruncate(string? schema, string name) => $"DELETE FROM {QualifiedName(schema, name)}";

    public abstract Task<bool> TableExistsAsync(DbConnection connection, string? schema, string name, CancellationToken ct);

    // ---- DML -----------------------------------------------------------------

    public virtual string SelectExpression(ColumnInfo column) => Quote(column.Name);

    public virtual string ParameterName(int index) => "@p" + index.ToString(Inv);

    protected virtual string ReadHint(bool readUncommitted) => "";

    protected virtual string LimitPrefix(int limit) => "";

    protected virtual string LimitSuffix(int limit) => " LIMIT " + limit.ToString(Inv);

    public virtual string BuildKeysetSelect(TableSchema schema, IReadOnlyList<string> selectExpressions, IReadOnlyList<string> keyColumns, bool hasLastKey, int limit, bool readUncommitted)
    {
        var sb = new StringBuilder("SELECT ");
        sb.Append(LimitPrefix(limit));
        sb.Append(string.Join(", ", selectExpressions));
        sb.Append(" FROM ").Append(QualifiedName(schema.Table.Schema, schema.Table.Name)).Append(ReadHint(readUncommitted));
        if (hasLastKey)
        {
            sb.Append(" WHERE ");
            var ors = new List<string>();
            for (var i = 0; i < keyColumns.Count; i++)
            {
                var parts = new List<string>();
                for (var j = 0; j < i; j++) parts.Add($"{Quote(keyColumns[j])} = {ParameterName(j)}");
                parts.Add($"{Quote(keyColumns[i])} > {ParameterName(i)}");
                ors.Add("(" + string.Join(" AND ", parts) + ")");
            }
            sb.Append(string.Join(" OR ", ors));
        }
        sb.Append(" ORDER BY ").Append(string.Join(", ", keyColumns.Select(Quote)));
        sb.Append(LimitSuffix(limit));
        return sb.ToString();
    }

    public virtual string BuildOffsetSelect(TableSchema schema, IReadOnlyList<string> selectExpressions, long offset, int limit, bool readUncommitted) =>
        $"SELECT {string.Join(", ", selectExpressions)} FROM {QualifiedName(schema.Table.Schema, schema.Table.Name)}{ReadHint(readUncommitted)} LIMIT {limit.ToString(Inv)} OFFSET {offset.ToString(Inv)}";

    public virtual string BuildDataSelect(string? schema, string table, string? where, string? orderBy, long offset, int limit)
    {
        var sb = new StringBuilder($"SELECT * FROM {QualifiedName(schema, table)}");
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
        sb.Append(" LIMIT ").Append(limit.ToString(Inv));
        if (offset > 0) sb.Append(" OFFSET ").Append(offset.ToString(Inv));
        return sb.ToString();
    }

    public virtual string FormatLiteral(object? value, ColumnInfo? column)
    {
        switch (value)
        {
            case null or DBNull: return "NULL";
            case bool b: return b ? "1" : "0";
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                return ((IFormattable)value).ToString(null, Inv);
            case decimal d: return d.ToString(Inv);
            case double d: return double.IsFinite(d) ? d.ToString("R", Inv) : "NULL";
            case float f: return float.IsFinite(f) ? f.ToString("R", Inv) : "NULL";
            case byte[] bytes: return BinaryLiteral(bytes);
            case string s: return StringLiteral(s);
            case DateTime dt: return StringLiteral(FormatDateTime(dt, column));
            case DateTimeOffset dto: return StringLiteral(FormatDateTimeOffset(dto));
            case DateOnly d: return StringLiteral(d.ToString("yyyy-MM-dd", Inv));
            case TimeOnly t: return StringLiteral(FormatTime(t.ToTimeSpan()));
            case TimeSpan ts: return StringLiteral(FormatTime(ts));
            case Guid g: return StringLiteral(g.ToString());
            case IFormattable f: return StringLiteral(f.ToString(null, Inv));
            default: return StringLiteral(value.ToString() ?? "");
        }
    }

    protected abstract string StringLiteral(string s);

    protected virtual string BinaryLiteral(byte[] bytes) => "X'" + System.Convert.ToHexString(bytes) + "'";

    protected virtual string FormatDateTime(DateTime dt, ColumnInfo? column) =>
        dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fffffff", Inv);

    protected virtual string FormatDateTimeOffset(DateTimeOffset dto) => dto.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz", Inv);

    protected virtual string FormatTime(TimeSpan ts)
    {
        var sign = ts < TimeSpan.Zero ? "-" : "";
        ts = ts.Duration();
        var s = $"{sign}{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        var frac = ts.Ticks % TimeSpan.TicksPerSecond;
        return frac == 0 ? s : s + "." + frac.ToString("0000000", Inv);
    }

    public virtual string BuildInsertLiteral(string qualifiedTable, IReadOnlyList<ColumnInfo> columns, IEnumerable<object?[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append("INSERT INTO ").Append(qualifiedTable).Append(" (")
          .Append(string.Join(", ", columns.Select(c => Quote(c.Name)))).Append(") VALUES");
        var first = true;
        foreach (var row in rows)
        {
            sb.Append(first ? "\n(" : ",\n(");
            first = false;
            for (var i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(FormatLiteral(row[i], columns[i]));
            }
            sb.Append(')');
        }
        return sb.ToString();
    }

    public virtual object? ToProviderValue(object? value, ColumnInfo targetColumn) =>
        ValueConverter.Convert(value, targetColumn.Generic);

    public virtual IEnumerable<string> BeginBulkLoad() => [];

    public virtual IEnumerable<string> EndBulkLoad() => [];

    public virtual string? IdentityInsert(string qualifiedTable, bool on) => null;

    public virtual string? LowImpactReadSession() => null;

    // ---- helpers ---------------------------------------------------------------

    protected static DbCommand Command(DbConnection c, string sql, params (string name, object? value)[] parameters)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    protected static async Task<List<object?[]>> QueryAsync(DbConnection c, string sql, CancellationToken ct, params (string name, object? value)[] parameters)
    {
        await using var cmd = Command(c, sql, parameters);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<object?[]>();
        while (await r.ReadAsync(ct))
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    protected static async Task<object?> ScalarAsync(DbConnection c, string sql, CancellationToken ct, params (string name, object? value)[] parameters)
    {
        await using var cmd = Command(c, sql, parameters);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
    }

    protected static string? Str(object? v) => v switch
    {
        null => null,
        byte[] b => System.Text.Encoding.UTF8.GetString(b),
        _ => System.Convert.ToString(v, Inv)
    };

    protected static long? Long(object? v) => v is null ? null : System.Convert.ToInt64(v, Inv);

    protected static int? Int(object? v) => v is null ? null : System.Convert.ToInt32(v, Inv);

    protected static bool Bool(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s is "1" or "YES" or "yes" or "true" or "True",
        _ => System.Convert.ToInt64(v, Inv) != 0
    };

    /// <summary>Parses "varchar(50)", "decimal(10,2)" into base type and arguments.</summary>
    protected static (string baseType, int? a, int? b) ParseType(string declared)
    {
        var t = declared.Trim();
        var open = t.IndexOf('(');
        if (open < 0) return (t.ToLowerInvariant(), null, null);
        var close = t.IndexOf(')', open);
        var baseType = (t[..open] + (close > 0 && close + 1 < t.Length ? t[(close + 1)..] : "")).Trim().ToLowerInvariant();
        var args = t[(open + 1)..(close > 0 ? close : t.Length)].Split(',');
        int? a = int.TryParse(args[0].Trim(), out var x) ? x : null;
        int? b = args.Length > 1 && int.TryParse(args[1].Trim(), out var y) ? y : null;
        if (args[0].Trim().Equals("max", StringComparison.OrdinalIgnoreCase)) a = -1;
        return (baseType, a, b);
    }
}
