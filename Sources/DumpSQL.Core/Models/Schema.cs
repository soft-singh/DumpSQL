using System.Text.Json.Serialization;

namespace DumpSQL.Core.Models;

/// <summary>Engine-neutral column type used to translate schemas between engines.</summary>
public enum GenericType
{
    Unknown,
    Boolean,
    Int8,
    Int16,
    Int32,
    Int64,
    Decimal,
    Single,
    Double,
    /// <summary>Variable length string with a maximum length.</summary>
    String,
    /// <summary>Fixed length string.</summary>
    FixedString,
    /// <summary>Unbounded text.</summary>
    Text,
    Binary,
    FixedBinary,
    Blob,
    Date,
    Time,
    DateTime,
    DateTimeOffset,
    Guid,
    Json,
    Xml
}

public sealed class TableInfo
{
    public string? Schema { get; set; }
    public string Name { get; set; } = "";
    public bool IsView { get; set; }
    public long? RowCount { get; set; }
    public long? SizeBytes { get; set; }
    public string? Engine { get; set; }
    public string? Comment { get; set; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";

    public override string ToString() => DisplayName;
}

public sealed class ColumnInfo
{
    public string Name { get; set; } = "";
    public int Ordinal { get; set; }

    /// <summary>Full native type declaration, e.g. <c>varchar(50)</c>.</summary>
    public string DataType { get; set; } = "";

    /// <summary>Native type name without length, e.g. <c>varchar</c>.</summary>
    public string BaseType { get; set; } = "";

    public GenericType Generic { get; set; }
    public bool IsNullable { get; set; } = true;
    public string? DefaultValue { get; set; }
    public bool IsIdentity { get; set; }
    public bool IsPrimaryKey { get; set; }

    /// <summary>Computed / generated / rowversion columns: never inserted.</summary>
    public bool IsReadOnly { get; set; }

    /// <summary>Character or byte length; -1 = max/unbounded.</summary>
    public int? MaxLength { get; set; }
    public int? Precision { get; set; }
    public int? Scale { get; set; }
    public bool IsUnsigned { get; set; }
    public string? Collation { get; set; }
    public string? Comment { get; set; }

    /// <summary>Expression of a computed / generated column (native syntax).</summary>
    public string? ComputedExpression { get; set; }
    public bool IsStoredComputed { get; set; }

    public override string ToString() => $"{Name} {DataType}";
}

public sealed class IndexInfo
{
    public string Name { get; set; } = "";
    public bool IsPrimary { get; set; }
    public bool IsUnique { get; set; }
    public List<string> Columns { get; set; } = [];
    public string? Type { get; set; }

    [JsonIgnore]
    public string ColumnList => string.Join(", ", Columns);
}

public sealed class ForeignKeyInfo
{
    public string Name { get; set; } = "";
    public List<string> Columns { get; set; } = [];
    public string? RefSchema { get; set; }
    public string RefTable { get; set; } = "";
    public List<string> RefColumns { get; set; } = [];
    public string? OnDelete { get; set; }
    public string? OnUpdate { get; set; }

    [JsonIgnore]
    public string ColumnList => string.Join(", ", Columns);

    [JsonIgnore]
    public string Reference => $"{(string.IsNullOrEmpty(RefSchema) ? "" : RefSchema + ".")}{RefTable} ({string.Join(", ", RefColumns)})";
}

public sealed class DbObjectInfo
{
    public string? Schema { get; set; }
    public string Name { get; set; } = "";

    /// <summary>VIEW, PROCEDURE, FUNCTION, TRIGGER.</summary>
    public string Type { get; set; } = "";

    /// <summary>Full CREATE statement (may be empty if not loaded).</summary>
    public string? Definition { get; set; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";
}

/// <summary>Complete description of a table, enough to re-create it on any engine.</summary>
public sealed class TableSchema
{
    public DbKind SourceKind { get; set; }
    public TableInfo Table { get; set; } = new();
    public List<ColumnInfo> Columns { get; set; } = [];
    public List<IndexInfo> Indexes { get; set; } = [];
    public List<ForeignKeyInfo> ForeignKeys { get; set; } = [];

    /// <summary>Native CREATE statement (MySQL/MariaDB/SQLite), used when restoring into the same engine.</summary>
    public string? NativeCreateSql { get; set; }

    /// <summary>Native secondary statements (SQLite indexes), run after the data is loaded.</summary>
    public List<string> NativeExtraSql { get; set; } = [];

    [JsonIgnore]
    public IReadOnlyList<string> PrimaryKey =>
        Indexes.FirstOrDefault(i => i.IsPrimary)?.Columns
        ?? Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();

    /// <summary>
    /// Columns that give a stable, unique ordering for keyset paging
    /// (primary key, otherwise a unique index on non-null columns). Empty when none.
    /// </summary>
    public IReadOnlyList<string> GetPagingKey()
    {
        var pk = PrimaryKey;
        if (pk.Count > 0) return pk;
        foreach (var ix in Indexes.Where(i => i.IsUnique && i.Columns.Count > 0))
        {
            if (ix.Columns.All(c => Columns.FirstOrDefault(x => x.Name.Equals(c, StringComparison.OrdinalIgnoreCase)) is { IsNullable: false }))
                return ix.Columns;
        }
        return [];
    }

    public ColumnInfo? FindColumn(string name) =>
        Columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
