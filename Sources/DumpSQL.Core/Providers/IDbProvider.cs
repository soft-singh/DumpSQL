using System.Data.Common;
using DumpSQL.Core.Models;
using DumpSQL.Core.Sql;

namespace DumpSQL.Core.Providers;

/// <summary>Engine specific behavior: connection, schema discovery, DDL/DML generation.</summary>
public interface IDbProvider
{
    DbKind Kind { get; }

    /// <summary>Engine supports multiple databases on a server (false for SQLite).</summary>
    bool SupportsDatabases { get; }

    /// <summary>Engine uses schemas inside a database (SQL Server).</summary>
    bool SupportsSchemas { get; }

    string? DefaultSchema { get; }

    /// <summary>Max parameters per command.</summary>
    int MaxParameters { get; }

    /// <summary>Max rows in a single multi-row INSERT.</summary>
    int MaxRowsPerInsert { get; }

    ScriptDialect ScriptDialect { get; }

    string BuildConnectionString(ConnectionProfile profile, string? database, string host, int port);

    DbConnection CreateConnection(string connectionString);

    string Quote(string identifier);

    string QualifiedName(string? schema, string name);

    Task<string> GetServerVersionAsync(DbConnection connection, CancellationToken ct);

    Task<List<string>> GetDatabasesAsync(DbConnection connection, CancellationToken ct);

    /// <summary>Size in bytes of each database, where the server can tell cheaply (empty when it cannot).</summary>
    Task<Dictionary<string, long>> GetDatabaseSizesAsync(DbConnection connection, CancellationToken ct);

    Task UseDatabaseAsync(DbConnection connection, string database, CancellationToken ct);

    Task<List<TableInfo>> GetTablesAsync(DbConnection connection, string database, CancellationToken ct);

    Task<TableSchema> GetTableSchemaAsync(DbConnection connection, string database, TableInfo table, CancellationToken ct);

    /// <summary>Views, procedures, functions and triggers.</summary>
    Task<List<DbObjectInfo>> GetObjectsAsync(DbConnection connection, string database, bool withDefinition, CancellationToken ct);

    /// <summary>Native CREATE statement(s) of a table or view, for display.</summary>
    Task<string> GetCreateScriptAsync(DbConnection connection, string database, TableInfo table, CancellationToken ct);

    Task<long> CountRowsAsync(DbConnection connection, string? schema, string table, CancellationToken ct);

    // ---- DDL -----------------------------------------------------------------

    /// <summary>Column type for this engine (native type when the schema comes from the same engine family).</summary>
    string MapType(ColumnInfo column, DbKind sourceKind);

    /// <summary>CREATE TABLE with primary key only (secondary indexes / FKs come later).</summary>
    string BuildCreateTable(TableSchema schema, string? targetSchema, bool ifNotExists);

    IEnumerable<string> BuildCreateIndexes(TableSchema schema, string? targetSchema);

    IEnumerable<string> BuildAddForeignKeys(TableSchema schema, string? targetSchema);

    string BuildDropTable(string? schema, string name);

    string BuildTruncate(string? schema, string name);

    Task<bool> TableExistsAsync(DbConnection connection, string? schema, string name, CancellationToken ct);

    // ---- DML -----------------------------------------------------------------

    /// <summary>Expression used to read a column (e.g. converting CLR UDTs to binary).</summary>
    string SelectExpression(ColumnInfo column);

    /// <summary>
    /// Keyset paged select. Key values are bound as parameters named <c>ParameterName(0..n)</c>.
    /// </summary>
    string BuildKeysetSelect(TableSchema schema, IReadOnlyList<string> selectExpressions, IReadOnlyList<string> keyColumns, bool hasLastKey, int limit, bool readUncommitted);

    string BuildOffsetSelect(TableSchema schema, IReadOnlyList<string> selectExpressions, long offset, int limit, bool readUncommitted);

    /// <summary>Select for the data grid.</summary>
    string BuildDataSelect(string? schema, string table, string? where, string? orderBy, long offset, int limit);

    string ParameterName(int index);

    string FormatLiteral(object? value, ColumnInfo? column);

    /// <summary>Multi-row INSERT with literal values.</summary>
    string BuildInsertLiteral(string qualifiedTable, IReadOnlyList<ColumnInfo> columns, IEnumerable<object?[]> rows);

    /// <summary>Converts a CLR value into what this engine's driver stores best for the column.</summary>
    object? ToProviderValue(object? value, ColumnInfo targetColumn);

    /// <summary>Statements run once per session before bulk loading.</summary>
    IEnumerable<string> BeginBulkLoad();

    IEnumerable<string> EndBulkLoad();

    /// <summary>Statement enabling/disabling explicit identity values (SQL Server only).</summary>
    string? IdentityInsert(string qualifiedTable, bool on);

    /// <summary>Statement that makes reads of the current session as light as possible.</summary>
    string? LowImpactReadSession();
}
