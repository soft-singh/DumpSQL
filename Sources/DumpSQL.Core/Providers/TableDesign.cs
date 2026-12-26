using System.Text;
using System.Text.RegularExpressions;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

/// <summary>A column in the table designer (MySQL / MariaDB).</summary>
public sealed class DesignColumn
{
    /// <summary>The name on the server (null: a new column).</summary>
    public string? OriginalName { get; init; }

    /// <summary>The definition after the name, exactly as SHOW CREATE TABLE gives it (reused when nothing changed).</summary>
    public string? OriginalDefinition { get; init; }

    public string Name { get; set; } = "";

    /// <summary>Full type, e.g. <c>varchar(150)</c>, <c>bigint(20) unsigned</c>.</summary>
    public string Type { get; set; } = "";

    public bool Nullable { get; set; } = true;

    /// <summary>The default as SQL: <c>'text'</c>, <c>0</c>, <c>NULL</c>, <c>current_timestamp()</c>; null or empty: none.</summary>
    public string? Default { get; set; }

    public bool AutoIncrement { get; set; }
    public string? Collation { get; set; }
    public string? Comment { get; set; }

    /// <summary>Kept as it is: <c>ON UPDATE current_timestamp()</c>.</summary>
    public string? OnUpdate { get; init; }

    /// <summary>A generated column (its expression cannot be edited here; it can be renamed and moved).</summary>
    public bool IsGenerated { get; init; }

    public bool IsPrimaryKey { get; init; }

    public DesignColumn Clone() => (DesignColumn)MemberwiseClone();

    /// <summary>The column definition after the name.</summary>
    public string Definition()
    {
        if (OriginalDefinition != null && (IsGenerated || SameAs(TableDesign.Parse(OriginalName!, OriginalDefinition, null))))
            return OriginalDefinition;
        var sb = new StringBuilder(Type.Trim());
        if (!string.IsNullOrWhiteSpace(Collation) && TableDesign.IsText(Type)) sb.Append(" COLLATE ").Append(Collation.Trim());
        sb.Append(Nullable ? " NULL" : " NOT NULL");
        if (!string.IsNullOrWhiteSpace(Default)) sb.Append(" DEFAULT ").Append(Default.Trim());
        if (!string.IsNullOrWhiteSpace(OnUpdate)) sb.Append(" ON UPDATE ").Append(OnUpdate);
        if (AutoIncrement) sb.Append(" AUTO_INCREMENT");
        if (!string.IsNullOrEmpty(Comment)) sb.Append(" COMMENT ").Append(TableDesign.Literal(Comment));
        return sb.ToString();
    }

    /// <summary>Same definition (the name and position aside).</summary>
    public bool SameAs(DesignColumn o) =>
        string.Equals(Type.Trim(), o.Type.Trim(), StringComparison.OrdinalIgnoreCase) && Nullable == o.Nullable
        && string.Equals((Default ?? "").Trim(), (o.Default ?? "").Trim(), StringComparison.Ordinal) && AutoIncrement == o.AutoIncrement
        && string.Equals((Collation ?? "").Trim(), (o.Collation ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
        && (Comment ?? "") == (o.Comment ?? "");
}

/// <summary>
/// Table designer for MySQL / MariaDB, like HeidiSQL's: the columns are read from SHOW CREATE TABLE, edited, and saved
/// with one ALTER TABLE (CHANGE / ADD / DROP COLUMN with FIRST / AFTER for the order).
/// </summary>
public static partial class TableDesign
{
    public static bool Supported(DbKind kind) => kind is DbKind.MySql or DbKind.MariaDb;

    public static string Q(string name) => "`" + name.Replace("`", "``") + "`";

    public static string Literal(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "''") + "'";

    public static bool IsText(string type) =>
        TextTypeRegex().IsMatch(type.TrimStart());

    [GeneratedRegex(@"^(var)?char|^(tiny|medium|long)?text|^enum|^set\b", RegexOptions.IgnoreCase)]
    private static partial Regex TextTypeRegex();

    // `name` <definition>,
    [GeneratedRegex(@"^\s*`((?:[^`]|``)+)`\s+(.*?),?\s*$")]
    private static partial Regex ColumnLineRegex();

    /// <summary>The columns of a CREATE TABLE statement as SHOW CREATE TABLE writes it.</summary>
    public static List<DesignColumn> FromCreateTable(string createSql, TableSchema? schema)
    {
        var list = new List<DesignColumn>();
        foreach (var line in createSql.Replace("\r", "").Split('\n').Skip(1))
        {
            var m = ColumnLineRegex().Match(line);
            if (!m.Success) continue; // keys, constraints, the closing line
            var name = m.Groups[1].Value.Replace("``", "`");
            list.Add(Parse(name, m.Groups[2].Value, schema?.Columns.FirstOrDefault(c => c.Name == name)));
        }
        return list;
    }

    /// <summary>One column definition (the text after its name).</summary>
    public static DesignColumn Parse(string name, string definition, ColumnInfo? info)
    {
        var tokens = Tokenize(definition);
        var i = 0;
        // the type: up to the first keyword (varchar(10), bigint(20) unsigned zerofill, enum('a','b'))
        var type = new StringBuilder();
        while (i < tokens.Count && !IsKeyword(tokens[i]))
        {
            if (type.Length > 0 && !tokens[i].StartsWith('(')) type.Append(' ');
            type.Append(tokens[i++]);
        }
        bool nullable = true, auto = false, generated = false;
        string? def = null, collation = null, comment = null, onUpdate = null;
        while (i < tokens.Count)
        {
            var t = tokens[i].ToUpperInvariant();
            string? Next() => i + 1 < tokens.Count ? tokens[++i] : null;
            switch (t)
            {
                case "NOT" when i + 1 < tokens.Count && tokens[i + 1].Equals("NULL", StringComparison.OrdinalIgnoreCase): nullable = false; i++; break;
                case "NULL": nullable = true; break;
                case "DEFAULT": def = Next(); break;
                case "AUTO_INCREMENT": auto = true; break;
                case "COLLATE": collation = Next(); break;
                case "CHARACTER" when i + 1 < tokens.Count && tokens[i + 1].Equals("SET", StringComparison.OrdinalIgnoreCase): i++; Next(); break;
                case "CHARSET": Next(); break;
                case "COMMENT": comment = Unquote(Next()); break;
                case "ON" when i + 1 < tokens.Count && tokens[i + 1].Equals("UPDATE", StringComparison.OrdinalIgnoreCase): i++; onUpdate = Next(); break;
                case "GENERATED" or "AS": generated = true; break;
            }
            i++;
        }
        return new DesignColumn
        {
            OriginalName = name,
            OriginalDefinition = definition,
            Name = name,
            Type = type.ToString(),
            Nullable = nullable,
            Default = def,
            AutoIncrement = auto,
            Collation = collation, // only an explicit COLLATE: empty means the table's default
            Comment = comment ?? "",
            OnUpdate = onUpdate,
            IsGenerated = generated,
            IsPrimaryKey = info?.IsPrimaryKey ?? false
        };
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "NOT", "NULL", "DEFAULT", "AUTO_INCREMENT", "COLLATE", "CHARACTER", "CHARSET", "COMMENT", "ON", "GENERATED", "AS",
        "INVISIBLE", "PRIMARY", "UNIQUE", "KEY", "CHECK", "REFERENCES", "STORAGE", "COLUMN_FORMAT", "SRID"
    };

    private static bool IsKeyword(string token) => Keywords.Contains(token);

    private static string? Unquote(string? s) =>
        s is { Length: >= 2 } && s[0] == '\'' && s[^1] == '\''
            ? s[1..^1].Replace("''", "'").Replace("\\'", "'").Replace("\\\\", "\\").Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
            : s;

    /// <summary>Words, 'strings' (with '' and \' inside) and (bracketed groups) as one token each.</summary>
    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            var start = i;
            if (s[i] == '\'')
            {
                i++;
                while (i < s.Length)
                {
                    if (s[i] == '\\') { i += 2; continue; }
                    if (s[i] == '\'' && i + 1 < s.Length && s[i + 1] == '\'') { i += 2; continue; }
                    if (s[i] == '\'') { i++; break; }
                    i++;
                }
            }
            else
            {
                var depth = 0;
                while (i < s.Length && (depth > 0 || !char.IsWhiteSpace(s[i])))
                {
                    if (s[i] == '\'')
                    {
                        // a string inside brackets: enum('a b', 'c)')
                        i++;
                        while (i < s.Length && s[i] != '\'') { if (s[i] == '\\') i++; i++; }
                    }
                    else if (s[i] == '(') depth++;
                    else if (s[i] == ')') depth--;
                    i++;
                }
            }
            tokens.Add(s[start..Math.Min(i, s.Length)]);
        }
        return tokens;
    }

    /// <summary>
    /// The statements that turn the table as loaded into the table as edited: one ALTER TABLE for the columns (only
    /// those that changed or moved), then the comment and a rename.
    /// </summary>
    public static List<string> AlterScript(string database, string table, IReadOnlyList<DesignColumn> before, IReadOnlyList<DesignColumn> after,
        string? newName = null, string? oldComment = null, string? newComment = null)
    {
        foreach (var c in after)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) throw new InvalidOperationException("Every column needs a name.");
            if (string.IsNullOrWhiteSpace(c.Type) && !c.IsGenerated) throw new InvalidOperationException($"The column {c.Name} needs a type.");
        }
        var duplicate = after.GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null) throw new InvalidOperationException($"Two columns are named {duplicate.Key}.");
        if (after.Count == 0) throw new InvalidOperationException("A table needs at least one column.");

        var target = $"{Q(database)}.{Q(table)}";
        var clauses = new List<string>();
        var kept = after.Where(c => c.OriginalName != null).Select(c => c.OriginalName!).ToHashSet();
        foreach (var c in before.Where(c => !kept.Contains(c.OriginalName!)))
            clauses.Add($"DROP COLUMN {Q(c.OriginalName!)}");

        // the order the server has while the clauses are applied one after the other
        var order = before.Where(c => kept.Contains(c.OriginalName!)).Select(c => (object)c.OriginalName!).ToList();
        for (var i = 0; i < after.Count; i++)
        {
            var c = after[i];
            var key = (object?)c.OriginalName ?? c;
            var position = i == 0 ? " FIRST" : $" AFTER {Q(after[i - 1].Name.Trim())}";
            if (c.OriginalName == null)
            {
                clauses.Add($"ADD COLUMN {Q(c.Name.Trim())} {c.Definition()}{position}");
                order.Insert(i, key);
                continue;
            }
            var original = before.First(b => b.OriginalName == c.OriginalName);
            var moved = order.IndexOf(key) != i;
            var changed = c.Name.Trim() != c.OriginalName || !c.SameAs(original);
            if (!moved && !changed) continue;
            clauses.Add($"CHANGE COLUMN {Q(c.OriginalName)} {Q(c.Name.Trim())} {c.Definition()}{(moved ? position : "")}");
            if (moved)
            {
                order.Remove(key);
                order.Insert(i, key);
            }
        }

        var sql = new List<string>();
        if (clauses.Count > 0) sql.Add($"ALTER TABLE {target}\n  " + string.Join(",\n  ", clauses));
        if ((newComment ?? "") != (oldComment ?? "")) sql.Add($"ALTER TABLE {target} COMMENT = {Literal(newComment ?? "")}");
        if (!string.IsNullOrWhiteSpace(newName) && newName.Trim() != table)
            sql.Add($"RENAME TABLE {target} TO {Q(database)}.{Q(newName.Trim())}");
        return sql;
    }
}
