using System.Globalization;
using System.Text;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

/// <summary>One choice of a foreign key drop-down: the key and the name shown for it.</summary>
public sealed record LookupItem(object Key, string? Display)
{
    public string KeyText => Convert.ToString(Key, CultureInfo.InvariantCulture) ?? "";

    /// <summary>"Aarti Kakkar (1)", like HeidiSQL; only the key when the table has no name column.</summary>
    public string Text => string.IsNullOrEmpty(Display) ? KeyText : $"{Display} ({KeyText})";

    public override string ToString() => Text;
}

/// <summary>
/// Values for a column that references another table (single column foreign key): the referenced keys with
/// a readable name column, searched on the server as the user types, so it also works for large tables.
/// </summary>
public sealed class ForeignKeyLookup
{
    private static readonly string[] PreferredNames = ["name", "title", "caption", "label", "description", "code"];

    public ForeignKeyLookup(IDbProvider provider, string database, string column, ForeignKeyInfo fk, TableSchema refSchema)
    {
        Provider = provider;
        Database = database;
        Column = column;
        RefSchema = fk.RefSchema;
        RefTable = fk.RefTable;
        KeyColumn = fk.RefColumns[fk.Columns.FindIndex(c => string.Equals(c, column, StringComparison.OrdinalIgnoreCase))];
        KeyInfo = refSchema.Columns.FirstOrDefault(c => string.Equals(c.Name, KeyColumn, StringComparison.OrdinalIgnoreCase));
        DisplayColumn = PickDisplayColumn(refSchema, KeyColumn);
    }

    public IDbProvider Provider { get; }
    public string Database { get; }
    public string Column { get; }
    public string? RefSchema { get; }
    public string RefTable { get; }
    public string KeyColumn { get; }
    public ColumnInfo? KeyInfo { get; }
    public string? DisplayColumn { get; }

    /// <summary>The single column foreign key on <paramref name="column"/>, if there is one.</summary>
    public static ForeignKeyInfo? Find(TableSchema schema, string column) =>
        schema.ForeignKeys.FirstOrDefault(f => f.Columns.Count == 1 && f.RefColumns.Count == 1
                                               && string.Equals(f.Columns[0], column, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The column shown next to the key: a text column called name / title / … (also student_name, full_name),
    /// otherwise the first short text column. Null when the table has none.
    /// </summary>
    public static string? PickDisplayColumn(TableSchema refSchema, string keyColumn)
    {
        var texts = refSchema.Columns
            .Where(c => !string.Equals(c.Name, keyColumn, StringComparison.OrdinalIgnoreCase)
                        && c.Generic is GenericType.String or GenericType.FixedString or GenericType.Text)
            .ToList();
        foreach (var word in PreferredNames)
        {
            var hit = texts.FirstOrDefault(c => string.Equals(c.Name, word, StringComparison.OrdinalIgnoreCase))
                      ?? texts.FirstOrDefault(c => c.Name.EndsWith("_" + word, StringComparison.OrdinalIgnoreCase)
                                                   || c.Name.EndsWith(word, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Name;
        }
        return texts.FirstOrDefault(c => c.Generic != GenericType.Text)?.Name ?? texts.FirstOrDefault()?.Name;
    }

    /// <summary>
    /// SQL and parameters for one search. <paramref name="pinned"/> (the current value, or the key typed)
    /// is listed first. Without <paramref name="search"/> the first <paramref name="limit"/> names are listed.
    /// </summary>
    public (string Sql, List<KeyValuePair<string, object>> Parameters) BuildQuery(string? search, object? pinned, int limit)
    {
        var p = Provider;
        var key = p.Quote(KeyColumn);
        var display = DisplayColumn == null ? null : p.Quote(DisplayColumn);
        var parameters = new List<KeyValuePair<string, object>>();
        var where = new List<string>();
        search = search?.Trim();

        var typedKey = string.IsNullOrEmpty(search) ? null : ParseKey(search);
        var pin = typedKey ?? (pinned is null or DBNull ? null : ParseKey(Convert.ToString(pinned, CultureInfo.InvariantCulture) ?? ""));
        if (pin != null) parameters.Add(new("@pin", pin));

        if (!string.IsNullOrEmpty(search))
        {
            var like = "%" + search.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            var keyIsText = KeyInfo?.Generic is GenericType.String or GenericType.FixedString or GenericType.Text;
            if (display != null) where.Add($"{display} LIKE @like ESCAPE '!'");
            if (keyIsText || display == null && typedKey == null) where.Add($"{key} LIKE @like ESCAPE '!'");
            if (typedKey != null) where.Add($"{key} = @pin");
            if (where.Count > 0) parameters.Add(new("@like", like));
        }

        var order = new List<string>();
        if (pin != null) order.Add($"CASE WHEN {key} = @pin THEN 0 ELSE 1 END");
        if (display != null) order.Add(display);
        order.Add(key);

        var columns = display == null ? key : $"{key}, {display}";
        var table = p.QualifiedName(RefSchema, RefTable);
        var sb = new StringBuilder("SELECT ");
        if (p.Kind == DbKind.SqlServer) sb.Append("TOP (").Append(limit.ToString(CultureInfo.InvariantCulture)).Append(") ");
        sb.Append(columns).Append(" FROM ").Append(table);
        if (where.Count > 0) sb.Append(" WHERE ").Append(string.Join(" OR ", where));
        sb.Append(" ORDER BY ").Append(string.Join(", ", order));
        if (p.Kind != DbKind.SqlServer) sb.Append(" LIMIT ").Append(limit.ToString(CultureInfo.InvariantCulture));
        return (sb.ToString(), parameters);
    }

    public async Task<List<LookupItem>> SearchAsync(DbSession session, string? search, object? pinned, int limit, CancellationToken ct)
    {
        await session.Provider.UseDatabaseAsync(session.Connection, Database, ct);
        var (sql, parameters) = BuildQuery(search, pinned, limit);
        await using var cmd = session.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            var prm = cmd.CreateParameter();
            prm.ParameterName = name;
            prm.Value = value;
            cmd.Parameters.Add(prm);
        }
        var items = new List<LookupItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (r.IsDBNull(0)) continue;
            var k = ValueConverter.Normalize(r.GetValue(0)) ?? r.GetValue(0);
            string? text = null;
            if (DisplayColumn != null && !r.IsDBNull(1))
            {
                text = Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture);
                if (text is { Length: > 256 }) text = text[..256] + "…";
                text = text?.Replace('\r', ' ').Replace('\n', ' ');
            }
            items.Add(new LookupItem(k, text));
        }
        return items;
    }

    /// <summary>The typed text as a key value of the referenced column's type, or null when it cannot be one.</summary>
    public object? ParseKey(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        var inv = CultureInfo.InvariantCulture;
        switch (KeyInfo?.Generic)
        {
            case GenericType.Int8 or GenericType.Int16 or GenericType.Int32 or GenericType.Int64 or GenericType.Boolean:
                return long.TryParse(text, NumberStyles.Integer, inv, out var l) ? l : null;
            case GenericType.Decimal:
                return decimal.TryParse(text, NumberStyles.Number, inv, out var m) ? m : null;
            case GenericType.Single or GenericType.Double:
                return double.TryParse(text, NumberStyles.Float, inv, out var d) ? d : null;
            case GenericType.Guid:
                return Guid.TryParse(text, out var g) ? g : null;
            case GenericType.String or GenericType.FixedString or GenericType.Text or null:
                return text;
            default:
                return null;
        }
    }
}
