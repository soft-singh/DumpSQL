using DumpSQL.Core.Models;

namespace DumpSQL.Core.Engine;

/// <summary>A block of rows (or SQL statements for SQL backups) moved in one step.</summary>
public sealed class RowChunk
{
    public static readonly RowChunk Empty = new();

    /// <summary>Columns of <see cref="Rows"/>, in order.</summary>
    public IReadOnlyList<ColumnInfo> Columns { get; init; } = [];

    public List<object?[]> Rows { get; init; } = [];

    /// <summary>SQL statements (restore of SQL backups).</summary>
    public List<string>? Statements { get; init; }

    /// <summary>Rows represented by this chunk.</summary>
    public int RowCount { get; init; }

    /// <summary>Key of the last row (keyset paging), or null.</summary>
    public object?[]? LastKey { get; init; }

    /// <summary>True when the source has no more rows after this chunk.</summary>
    public bool IsLast { get; init; }

    public bool IsEmpty => RowCount == 0 && (Statements is null || Statements.Count == 0);
}

internal interface IRowSource : IAsyncDisposable
{
    DbKind Kind { get; }

    Task<TableSchema> LoadSchemaAsync(TableState table, CancellationToken ct);

    Task<long?> CountRowsAsync(TableSchema schema, CancellationToken ct);

    Task<RowChunk> ReadChunkAsync(TableSchema schema, TableState state, int maxRows, CancellationToken ct);

    Task<List<DbObjectInfo>> GetObjectsAsync(CancellationToken ct);

    Task SuspendAsync();
}

internal interface IRowSink : IAsyncDisposable
{
    Task OpenAsync(CancellationToken ct);

    Task PrepareTableAsync(TableSchema schema, TableState state, CancellationToken ct);

    /// <summary>Writes a chunk atomically; returns bytes written (files) or 0.</summary>
    Task<long> WriteChunkAsync(TableSchema schema, TableState state, RowChunk chunk, int chunkIndex, CancellationToken ct);

    Task FinalizeTableAsync(TableSchema schema, TableState state, CancellationToken ct);

    /// <summary>Runs after all tables (foreign keys).</summary>
    Task FinalizeAllAsync(IReadOnlyList<TableState> tables, CancellationToken ct);

    Task WriteObjectsAsync(List<DbObjectInfo> objects, DbKind sourceKind, CancellationToken ct);

    Task CompleteAsync(CancellationToken ct);

    Task SuspendAsync();
}
