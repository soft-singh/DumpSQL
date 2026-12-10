using System.Text;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Core.Formats;

/// <summary>Writes INSERT statements for rows in a chosen SQL dialect.</summary>
public static class SqlScriptWriter
{
    public static bool SameFamily(DbKind a, DbKind b) =>
        a == b || (a is DbKind.MySql or DbKind.MariaDb && b is DbKind.MySql or DbKind.MariaDb);

    /// <summary>Schema of a table in the dialect (SQL Server keeps the source schema or uses dbo).</summary>
    public static string? DialectSchema(IDbProvider dialect, TableSchema s) =>
        dialect.SupportsSchemas ? (s.SourceKind == dialect.Kind ? s.Table.Schema : null) ?? dialect.DefaultSchema : null;

    public static string TargetName(IDbProvider dialect, TableSchema s) =>
        dialect.QualifiedName(DialectSchema(dialect, s), s.Table.Name);

    /// <summary>CREATE TABLE (native statement when the dialect is the source engine) without secondary indexes.</summary>
    public static string CreateTable(IDbProvider dialect, TableSchema schema) =>
        UsesNative(dialect, schema) ? schema.NativeCreateSql!.TrimEnd().TrimEnd(';') : dialect.BuildCreateTable(schema, DialectSchema(dialect, schema), false);

    public static bool UsesNative(IDbProvider dialect, TableSchema schema) =>
        dialect.Kind == schema.SourceKind && !string.IsNullOrWhiteSpace(schema.NativeCreateSql);

    /// <summary>Index statements to run after the data (native CREATE TABLE already contains them, except SQLite).</summary>
    public static IEnumerable<string> Indexes(IDbProvider dialect, TableSchema schema) =>
        UsesNative(dialect, schema) ? schema.NativeExtraSql.Select(x => x.TrimEnd().TrimEnd(';')) : dialect.BuildCreateIndexes(schema, DialectSchema(dialect, schema));

    public static IEnumerable<string> ForeignKeys(IDbProvider dialect, TableSchema schema) =>
        UsesNative(dialect, schema) ? [] : dialect.BuildAddForeignKeys(schema, DialectSchema(dialect, schema));

    /// <summary>Writes multi-row INSERT statements (with SQL Server IDENTITY_INSERT when needed).</summary>
    public static async Task WriteInsertsAsync(TextWriter w, IDbProvider p, TableSchema schema, IReadOnlyList<ColumnInfo> columns,
        IReadOnlyList<object?[]> rows, int rowsPerInsert, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var same = SameFamily(p.Kind, schema.SourceKind);
        var colIdx = Enumerable.Range(0, columns.Count).Where(i => !(columns[i].IsReadOnly && same)).ToArray();
        var cols = colIdx.Select(i => columns[i]).ToList();
        var target = TargetName(p, schema);

        var identity = cols.Any(c => c.IsIdentity) ? p.IdentityInsert(target, true) : null;
        if (identity != null) await w.WriteLineAsync(identity + ";");

        var per = Math.Max(1, Math.Min(rowsPerInsert, p.MaxRowsPerInsert));
        var sb = new StringBuilder();
        for (var start = 0; start < rows.Count; start += per)
        {
            ct.ThrowIfCancellationRequested();
            sb.Clear();
            sb.Append("INSERT INTO ").Append(target).Append(" (").Append(string.Join(", ", cols.Select(c => p.Quote(c.Name)))).Append(") VALUES");
            var end = Math.Min(rows.Count, start + per);
            for (var r = start; r < end; r++)
            {
                var row = rows[r];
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
}
