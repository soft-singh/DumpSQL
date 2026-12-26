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
    /// <param name="implicitCollation">
    /// For a text column without its own collation: the collation it has now (the table's default), written out when the
    /// same ALTER changes the table's default; a column re-declared without one would take the new default.
    /// </param>
    public string Definition(string? implicitCollation = null)
    {
        var extra = string.IsNullOrWhiteSpace(Collation) && !string.IsNullOrWhiteSpace(implicitCollation) && !IsGenerated && TableDesign.IsText(Type)
            ? " COLLATE " + implicitCollation.Trim() : "";
        if (OriginalDefinition != null && (IsGenerated || SameAs(TableDesign.Parse(OriginalName!, OriginalDefinition, null))))
        {
            if (extra.Length == 0) return OriginalDefinition;
            var type = Type.Trim();
            return OriginalDefinition.StartsWith(type, StringComparison.OrdinalIgnoreCase)
                ? type + extra + OriginalDefinition[type.Length..] : OriginalDefinition + extra;
        }
        var sb = new StringBuilder(Type.Trim());
        if (!string.IsNullOrWhiteSpace(Collation) && TableDesign.IsText(Type)) sb.Append(" COLLATE ").Append(Collation.Trim());
        sb.Append(extra);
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
                case "COMMENT": comment = UnquoteLiteral(Next()); break;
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

    private static string? UnquoteLiteral(string? s) =>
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
    /// The statements that turn the table as loaded into the table as edited (columns only: see the
    /// <see cref="DesignTable"/> overload for indexes, foreign keys and options).
    /// </summary>
    public static List<string> AlterScript(string database, string table, IReadOnlyList<DesignColumn> before, IReadOnlyList<DesignColumn> after,
        string? newName = null, string? oldComment = null, string? newComment = null) =>
        AlterScript(database,
            new DesignTable { Name = table, Comment = oldComment ?? "", Columns = [.. before] },
            new DesignTable { Name = string.IsNullOrWhiteSpace(newName) ? table : newName, Comment = newComment ?? oldComment ?? "", Columns = [.. after] });

    /// <summary>
    /// The statements that turn the table as loaded into the table as edited:
    /// 1. drop the foreign keys that were removed or changed;
    /// 2. one ALTER TABLE for the columns (only those that changed or moved), the indexes and the table options;
    /// 3. add the new and changed foreign keys; 4. the comment, 5. a rename.
    /// </summary>
    public static List<string> AlterScript(string database, DesignTable before, DesignTable after, IReadOnlyDictionary<string, string>? charsets = null)
    {
        var table = before.Name;
        var columnsBefore = before.Columns;
        var columnsAfter = after.Columns;
        foreach (var c in columnsAfter)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) throw new InvalidOperationException("Every column needs a name.");
            if (string.IsNullOrWhiteSpace(c.Type) && !c.IsGenerated) throw new InvalidOperationException($"The column {c.Name} needs a type.");
        }
        var duplicate = columnsAfter.GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null) throw new InvalidOperationException($"Two columns are named {duplicate.Key}.");
        if (columnsAfter.Count == 0) throw new InvalidOperationException("A table needs at least one column.");
        foreach (var ix in after.Indexes)
        {
            if (ix.ColumnParts().Count == 0) throw new InvalidOperationException($"The index {ix.DisplayName} needs at least one column.");
            if (ix.Kind != "PRIMARY" && string.IsNullOrWhiteSpace(ix.Name)) throw new InvalidOperationException("Every index needs a name.");
        }
        if (after.Indexes.Count(i => i.Kind == "PRIMARY") > 1) throw new InvalidOperationException("A table can have only one primary key.");
        var dupIndex = after.Indexes.Where(i => i.Kind != "PRIMARY").GroupBy(i => i.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dupIndex != null) throw new InvalidOperationException($"Two indexes are named {dupIndex.Key}.");
        foreach (var fk in after.ForeignKeys)
        {
            if (Split(fk.Columns).Count == 0 || Split(fk.RefColumns).Count == 0 || string.IsNullOrWhiteSpace(fk.RefTable))
                throw new InvalidOperationException($"The foreign key {fk.Name} needs its columns, the referenced table and its columns.");
            if (Split(fk.Columns).Count != Split(fk.RefColumns).Count)
                throw new InvalidOperationException($"The foreign key {fk.Name} needs as many referenced columns as columns.");
        }

        var target = $"{Q(database)}.{Q(table)}";
        var sql = new List<string>();

        // 1. foreign keys that go or change
        var fkKept = after.ForeignKeys.Where(f => f.OriginalName != null).ToDictionary(f => f.OriginalName!);
        var fkDrops = before.ForeignKeys.Where(f => !fkKept.TryGetValue(f.OriginalName!, out var a) || !a.SameAs(f)).ToList();
        if (fkDrops.Count > 0)
            sql.Add($"ALTER TABLE {target}\n  " + string.Join(",\n  ", fkDrops.Select(f => $"DROP FOREIGN KEY {Q(f.OriginalName!)}")));

        // 2. columns
        var clauses = new List<string>();
        var kept = columnsAfter.Where(c => c.OriginalName != null).Select(c => c.OriginalName!).ToHashSet();
        foreach (var c in columnsBefore.Where(c => !kept.Contains(c.OriginalName!)))
            clauses.Add($"DROP COLUMN {Q(c.OriginalName!)}");

        // the table's default collation changes (without converting the columns): re-declared text columns keep theirs
        var keepCollation = !after.Options.ConvertData && !string.IsNullOrWhiteSpace(after.Options.Collation)
                            && !string.Equals(after.Options.Collation.Trim(), before.Options.Collation.Trim(), StringComparison.OrdinalIgnoreCase)
            ? before.Options.Collation : null;

        // the order the server has while the clauses are applied one after the other
        var order = columnsBefore.Where(c => kept.Contains(c.OriginalName!)).Select(c => (object)c.OriginalName!).ToList();
        for (var i = 0; i < columnsAfter.Count; i++)
        {
            var c = columnsAfter[i];
            var key = (object?)c.OriginalName ?? c;
            var position = i == 0 ? " FIRST" : $" AFTER {Q(columnsAfter[i - 1].Name.Trim())}";
            if (c.OriginalName == null)
            {
                clauses.Add($"ADD COLUMN {Q(c.Name.Trim())} {c.Definition()}{position}");
                order.Insert(i, key);
                continue;
            }
            var original = columnsBefore.First(b => b.OriginalName == c.OriginalName);
            var moved = order.IndexOf(key) != i;
            var changed = c.Name.Trim() != c.OriginalName || !c.SameAs(original);
            if (!moved && !changed) continue;
            clauses.Add($"CHANGE COLUMN {Q(c.OriginalName)} {Q(c.Name.Trim())} {c.Definition(keepCollation)}{(moved ? position : "")}");
            if (moved)
            {
                order.Remove(key);
                order.Insert(i, key);
            }
        }

        //    indexes: drop what went or changed, add what is new or changed
        var ixKept = after.Indexes.Where(i => i.OriginalName != null).ToDictionary(i => i.OriginalName!);
        var ixChanged = new List<DesignIndex>();
        foreach (var ix in before.Indexes)
        {
            if (ixKept.TryGetValue(ix.OriginalName!, out var a) && a.SameAs(ix)) continue;
            clauses.Add(ix.Kind == "PRIMARY" ? "DROP PRIMARY KEY" : $"DROP INDEX {Q(ix.OriginalName!)}");
        }
        foreach (var ix in after.Indexes)
        {
            var original = ix.OriginalName == null ? null : before.Indexes.FirstOrDefault(b => b.OriginalName == ix.OriginalName);
            if (original != null && ix.SameAs(original)) continue;
            clauses.Add("ADD " + ix.Definition());
        }

        //    table options
        clauses.AddRange(after.Options.Clauses(before.Options, charsets));

        if (clauses.Count > 0) sql.Add($"ALTER TABLE {target}\n  " + string.Join(",\n  ", clauses));

        // 3. foreign keys that are new or changed
        var fkAdds = after.ForeignKeys.Where(f => f.OriginalName == null || fkDrops.Any(d => d.OriginalName == f.OriginalName)).ToList();
        if (fkAdds.Count > 0)
            sql.Add($"ALTER TABLE {target}\n  " + string.Join(",\n  ", fkAdds.Select(f => "ADD " + f.Definition())));

        // 4. comment, 5. name
        if ((after.Comment ?? "") != (before.Comment ?? "")) sql.Add($"ALTER TABLE {target} COMMENT = {Literal(after.Comment ?? "")}");
        if (!string.IsNullOrWhiteSpace(after.Name) && after.Name.Trim() != table)
            sql.Add($"RENAME TABLE {target} TO {Q(database)}.{Q(after.Name.Trim())}");
        return sql;
    }

    // ---- indexes, foreign keys, table options -------------------------------------------------------

    /// <summary>The engines the server offers and its collations (collation → character set), for the Options tab.</summary>
    public static async Task<(List<string> Engines, Dictionary<string, string> Charsets)> ServerListsAsync(DbSession s, CancellationToken ct)
    {
        var engines = new List<string>();
        await using (var cmd = s.CreateCommand("SELECT ENGINE FROM information_schema.ENGINES WHERE SUPPORT IN ('YES','DEFAULT') ORDER BY ENGINE"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) engines.Add(r.GetString(0));
        var charsets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // MariaDB 10.10+: FULL_COLLATION_NAME (utf8mb4_uca1400_ai_ci); MySQL and older MariaDB: COLLATION_NAME
        foreach (var sql in new[]
                 {
                     "SELECT FULL_COLLATION_NAME, CHARACTER_SET_NAME FROM information_schema.COLLATION_CHARACTER_SET_APPLICABILITY",
                     "SELECT COLLATION_NAME, CHARACTER_SET_NAME FROM information_schema.COLLATIONS"
                 })
        {
            try
            {
                await using var cmd = s.CreateCommand(sql);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    if (!r.IsDBNull(0) && !r.IsDBNull(1)) charsets[r.GetString(0)] = r.GetString(1);
                if (charsets.Count > 0) break;
            }
            catch (System.Data.Common.DbException) { }
        }
        return (engines, charsets);
    }

    /// <summary>The table's default collation.</summary>
    public static async Task<string?> TableCollationAsync(DbSession s, string database, string table, CancellationToken ct)
    {
        await using var cmd = s.CreateCommand(
            $"SELECT TABLE_COLLATION FROM information_schema.TABLES WHERE TABLE_SCHEMA = {Literal(database)} AND TABLE_NAME = {Literal(table)}");
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>The whole table as SHOW CREATE TABLE writes it: columns, indexes, foreign keys and options.</summary>
    public static DesignTable TableFromCreate(string name, string createSql, TableSchema? schema, string? tableCollation = null)
    {
        var t = new DesignTable { Name = name, Columns = FromCreateTable(createSql, schema) };
        var lines = createSql.Replace("\r", "").Split('\n');
        foreach (var raw in lines.Skip(1))
        {
            var line = raw.Trim().TrimEnd(',');
            if (DesignIndex.TryParse(line) is { } ix) t.Indexes.Add(ix);
            else if (DesignForeignKey.TryParse(line) is { } fk) t.ForeignKeys.Add(fk);
        }
        var last = lines.LastOrDefault(l => l.StartsWith(')')) ?? "";
        t.Options = DesignOptions.Parse(last.TrimStart(')').TrimEnd(';'), tableCollation);
        t.Comment = t.Options.Comment;
        return t;
    }

    /// <summary>Splits "a, b(10) DESC" at the commas outside brackets.</summary>
    public static List<string> Split(string? list)
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(list)) return parts;
        int depth = 0, start = 0;
        var quoted = false;
        for (var i = 0; i <= list.Length; i++)
        {
            if (i < list.Length)
            {
                var ch = list[i];
                if (ch == '`') quoted = !quoted;
                if (quoted) continue;
                if (ch == '(') depth++;
                else if (ch == ')') depth--;
                if (ch != ',' || depth > 0) continue;
            }
            var part = list[start..i].Trim();
            if (part.Length > 0) parts.Add(part);
            start = i + 1;
        }
        return parts;
    }

    /// <summary>"`a`" → "a" (for display).</summary>
    public static string Unquote(string part) => QuotedNameRegex().Replace(part, m => m.Groups[1].Value.Replace("``", "`"));

    [GeneratedRegex(@"`((?:[^`]|``)*)`")]
    private static partial Regex QuotedNameRegex();

    /// <summary>A name as typed ("a", "`a`", "db.t") quoted for SQL.</summary>
    public static string QuoteName(string name)
    {
        name = name.Trim();
        if (name.StartsWith('`')) return name;
        return string.Join(".", name.Split('.').Select(p => Q(p.Trim())));
    }

    /// <summary>The definition between the brackets after the given position (the brackets themselves not included).</summary>
    internal static (string inner, string rest)? Bracketed(string s, int from)
    {
        var open = s.IndexOf('(', from);
        if (open < 0) return null;
        int depth = 0;
        var quoted = false;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '`') quoted = !quoted;
            if (quoted) continue;
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return (s[(open + 1)..i], s[(i + 1)..].Trim());
        }
        return null;
    }

    internal static string? TokenUnquote(string? s) => UnquoteLiteral(s);

    internal static List<string> Tokens(string s) => Tokenize(s);
}

/// <summary>Everything the designer edits.</summary>
public sealed class DesignTable
{
    public string Name { get; set; } = "";
    public string Comment { get; set; } = "";
    public List<DesignColumn> Columns { get; set; } = [];
    public List<DesignIndex> Indexes { get; set; } = [];
    public List<DesignForeignKey> ForeignKeys { get; set; } = [];
    public DesignOptions Options { get; set; } = new();
}

/// <summary>An index (MySQL / MariaDB): PRIMARY, UNIQUE, INDEX, FULLTEXT or SPATIAL on a list of columns.</summary>
public sealed class DesignIndex
{
    public static IReadOnlyList<string> Kinds { get; } = ["PRIMARY", "UNIQUE", "INDEX", "FULLTEXT", "SPATIAL"];

    public string? OriginalName { get; init; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "INDEX";

    /// <summary>The columns as shown and typed: <c>a, b(10), c DESC</c>.</summary>
    public string Columns { get; set; } = "";

    /// <summary>Kept: <c>USING BTREE</c>, <c>COMMENT '…'</c>.</summary>
    public string Tail { get; init; } = "";

    public string DisplayName => Kind == "PRIMARY" ? "PRIMARY" : Name;

    public DesignIndex Clone() => (DesignIndex)MemberwiseClone();

    public List<string> ColumnParts() => TableDesign.Split(Columns);

    private static readonly Regex PartRegex = new(@"^\s*(`(?:[^`]|``)+`|[^\s(`]+)\s*(\(\s*\d+\s*\))?\s*(ASC|DESC)?\s*$", RegexOptions.IgnoreCase);

    public string ColumnSql() => string.Join(",", ColumnParts().Select(p =>
    {
        var m = PartRegex.Match(p);
        if (!m.Success) return p; // an expression: as typed
        var name = m.Groups[1].Value;
        return TableDesign.QuoteName(name) + m.Groups[2].Value.Replace(" ", "") + (m.Groups[3].Success ? " " + m.Groups[3].Value.ToUpperInvariant() : "");
    }));

    public string Definition()
    {
        var head = Kind switch
        {
            "PRIMARY" => "PRIMARY KEY",
            "UNIQUE" => $"UNIQUE INDEX {TableDesign.Q(Name.Trim())}",
            "FULLTEXT" => $"FULLTEXT INDEX {TableDesign.Q(Name.Trim())}",
            "SPATIAL" => $"SPATIAL INDEX {TableDesign.Q(Name.Trim())}",
            _ => $"INDEX {TableDesign.Q(Name.Trim())}"
        };
        return $"{head} ({ColumnSql()}){(Tail.Length > 0 ? " " + Tail : "")}";
    }

    private static string Normal(string s) => Regex.Replace(TableDesign.Unquote(s), @"\s+", "").ToLowerInvariant();

    public bool SameAs(DesignIndex o) =>
        Kind == o.Kind && (Kind == "PRIMARY" || Name.Trim() == o.Name.Trim()) && Normal(Columns) == Normal(o.Columns);

    private static readonly Regex Head = new(@"^(PRIMARY KEY|(UNIQUE |FULLTEXT |SPATIAL )?KEY `((?:[^`]|``)+)`)\s*", RegexOptions.IgnoreCase);

    /// <summary>A line of SHOW CREATE TABLE: <c>UNIQUE KEY `u` (`a`,`b`(10)) USING BTREE</c>.</summary>
    public static DesignIndex? TryParse(string line)
    {
        var m = Head.Match(line);
        if (!m.Success) return null;
        if (TableDesign.Bracketed(line, m.Length) is not var (inner, rest)) return null;
        var kind = m.Groups[1].Value.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) ? "PRIMARY"
            : m.Groups[2].Success ? m.Groups[2].Value.Trim().ToUpperInvariant() : "INDEX";
        var name = kind == "PRIMARY" ? "PRIMARY" : m.Groups[3].Value.Replace("``", "`");
        return new DesignIndex
        {
            OriginalName = name,
            Name = name,
            Kind = kind,
            Columns = string.Join(", ", TableDesign.Split(inner).Select(TableDesign.Unquote)),
            Tail = rest
        };
    }
}

/// <summary>A foreign key (MySQL / MariaDB).</summary>
public sealed class DesignForeignKey
{
    public static IReadOnlyList<string> Actions { get; } = ["RESTRICT", "CASCADE", "SET NULL", "NO ACTION", "SET DEFAULT"];

    public string? OriginalName { get; init; }
    public string Name { get; set; } = "";
    public string Columns { get; set; } = "";

    /// <summary>The referenced table: <c>t</c>, or <c>db.t</c> in another database.</summary>
    public string RefTable { get; set; } = "";
    public string RefColumns { get; set; } = "";
    public string OnUpdate { get; set; } = "RESTRICT";
    public string OnDelete { get; set; } = "RESTRICT";

    public DesignForeignKey Clone() => (DesignForeignKey)MemberwiseClone();

    private static string List(string columns) => string.Join(",", TableDesign.Split(columns).Select(TableDesign.QuoteName));

    public string Definition() =>
        (string.IsNullOrWhiteSpace(Name) ? "" : $"CONSTRAINT {TableDesign.Q(Name.Trim())} ")
        + $"FOREIGN KEY ({List(Columns)}) REFERENCES {TableDesign.QuoteName(RefTable)} ({List(RefColumns)}) "
        + $"ON DELETE {Action(OnDelete)} ON UPDATE {Action(OnUpdate)}";

    private static string Action(string? a) => string.IsNullOrWhiteSpace(a) ? "RESTRICT" : a.Trim().ToUpperInvariant();

    private static string Normal(string s) => Regex.Replace(TableDesign.Unquote(s), @"\s+", "").ToLowerInvariant();

    public bool SameAs(DesignForeignKey o) =>
        Name.Trim() == o.Name.Trim() && Normal(Columns) == Normal(o.Columns) && Normal(RefTable) == Normal(o.RefTable)
        && Normal(RefColumns) == Normal(o.RefColumns) && Action(OnUpdate) == Action(o.OnUpdate) && Action(OnDelete) == Action(o.OnDelete);

    private static readonly Regex Head = new(@"^CONSTRAINT `((?:[^`]|``)+)` FOREIGN KEY\s*", RegexOptions.IgnoreCase);
    private static readonly Regex Ref = new(@"^REFERENCES\s+((?:`(?:[^`]|``)+`\.)?`(?:[^`]|``)+`)\s*", RegexOptions.IgnoreCase);
    private static readonly Regex OnDeleteRegex = new(@"ON DELETE (RESTRICT|CASCADE|SET NULL|NO ACTION|SET DEFAULT)", RegexOptions.IgnoreCase);
    private static readonly Regex OnUpdateRegex = new(@"ON UPDATE (RESTRICT|CASCADE|SET NULL|NO ACTION|SET DEFAULT)", RegexOptions.IgnoreCase);

    /// <summary>A line of SHOW CREATE TABLE: <c>CONSTRAINT `fk` FOREIGN KEY (`a`) REFERENCES `t` (`id`) ON DELETE CASCADE</c>.</summary>
    public static DesignForeignKey? TryParse(string line)
    {
        var m = Head.Match(line);
        if (!m.Success) return null;
        if (TableDesign.Bracketed(line, m.Length) is not var (cols, rest)) return null;
        var r = Ref.Match(rest);
        if (!r.Success) return null;
        if (TableDesign.Bracketed(rest, r.Length) is not var (refCols, tail)) return null;
        var name = m.Groups[1].Value.Replace("``", "`");
        return new DesignForeignKey
        {
            OriginalName = name,
            Name = name,
            Columns = string.Join(", ", TableDesign.Split(cols).Select(TableDesign.Unquote)),
            RefTable = TableDesign.Unquote(r.Groups[1].Value),
            RefColumns = string.Join(", ", TableDesign.Split(refCols).Select(TableDesign.Unquote)),
            OnDelete = OnDeleteRegex.Match(tail) is { Success: true } d ? d.Groups[1].Value.ToUpperInvariant() : "RESTRICT",
            OnUpdate = OnUpdateRegex.Match(tail) is { Success: true } u ? u.Groups[1].Value.ToUpperInvariant() : "RESTRICT"
        };
    }
}

/// <summary>Table options (MySQL / MariaDB), as HeidiSQL's Options tab.</summary>
public sealed class DesignOptions
{
    public static IReadOnlyList<string> RowFormats { get; } = ["DEFAULT", "DYNAMIC", "FIXED", "COMPRESSED", "REDUNDANT", "COMPACT", "PAGE"];

    public string Engine { get; set; } = "";
    public string Collation { get; set; } = "";
    public string AutoIncrement { get; set; } = "";
    public string AvgRowLength { get; set; } = "";
    public string MaxRows { get; set; } = "";
    public bool Checksum { get; set; }
    public string RowFormat { get; set; } = "DEFAULT";

    /// <summary>With a new collation: convert the text columns too (CONVERT TO), not only the table's default.</summary>
    public bool ConvertData { get; set; }

    public string Comment { get; set; } = "";

    public DesignOptions Clone() => (DesignOptions)MemberwiseClone();

    public static DesignOptions Parse(string options, string? tableCollation)
    {
        var o = new DesignOptions { Collation = tableCollation ?? "" };
        foreach (var token in TableDesign.Tokens(options))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0) continue;
            var key = token[..eq].ToUpperInvariant();
            var value = token[(eq + 1)..];
            switch (key)
            {
                case "ENGINE": o.Engine = value; break;
                case "AUTO_INCREMENT": o.AutoIncrement = value; break;
                case "AVG_ROW_LENGTH": o.AvgRowLength = value; break;
                case "MAX_ROWS": o.MaxRows = value; break;
                case "CHECKSUM": o.Checksum = value == "1"; break;
                case "ROW_FORMAT": o.RowFormat = value.ToUpperInvariant(); break;
                case "COLLATE" when string.IsNullOrEmpty(tableCollation): o.Collation = value; break;
                case "COMMENT": o.Comment = TableDesign.TokenUnquote(value) ?? ""; break;
            }
        }
        return o;
    }

    private static bool Differs(string a, string b) => !string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Number(string s, string what)
    {
        s = s.Trim();
        if (s.Length == 0) return "0";
        if (!ulong.TryParse(s, out _)) throw new InvalidOperationException($"{what} must be a whole number.");
        return s;
    }

    /// <summary>The ALTER TABLE options for what changed.</summary>
    public List<string> Clauses(DesignOptions before, IReadOnlyDictionary<string, string>? charsets)
    {
        var list = new List<string>();
        if (Differs(Engine, before.Engine) && Engine.Trim().Length > 0) list.Add($"ENGINE={Engine.Trim()}");
        if (Differs(Collation, before.Collation) && Collation.Trim().Length > 0)
        {
            var c = Collation.Trim();
            if (ConvertData)
            {
                var cs = charsets != null && charsets.TryGetValue(c, out var x) ? x : c.Split('_')[0];
                list.Add($"CONVERT TO CHARACTER SET {cs} COLLATE {c}");
            }
            else list.Add($"COLLATE {c}");
        }
        if (Differs(AutoIncrement, before.AutoIncrement) && AutoIncrement.Trim().Length > 0)
            list.Add($"AUTO_INCREMENT={Number(AutoIncrement, "Auto increment")}");
        if (Differs(AvgRowLength, before.AvgRowLength)) list.Add($"AVG_ROW_LENGTH={Number(AvgRowLength, "Average row length")}");
        if (Differs(MaxRows, before.MaxRows)) list.Add($"MAX_ROWS={Number(MaxRows, "Maximum row count")}");
        if (Checksum != before.Checksum) list.Add($"CHECKSUM={(Checksum ? 1 : 0)}");
        if (Differs(RowFormat, before.RowFormat) && RowFormat.Trim().Length > 0) list.Add($"ROW_FORMAT={RowFormat.Trim().ToUpperInvariant()}");
        return list;
    }
}
