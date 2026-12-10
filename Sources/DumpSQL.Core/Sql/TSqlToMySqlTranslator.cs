using System.Globalization;
using System.Text;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Sql;

/// <summary>Result of translating one view / procedure / function.</summary>
public sealed record ObjectTranslation(DbObjectInfo Source, string? Sql, string? Error)
{
    public bool Success => Sql != null;
}

/// <summary>
/// Converts SQL Server (T-SQL) views, stored procedures and scalar functions into MySQL / MariaDB SQL.
/// <para>
/// It handles the common constructs: [names], N'strings', schema prefixes, TOP / OFFSET-FETCH, ISNULL, GETDATE,
/// DATEADD / DATEDIFF / DATEPART, CONVERT with date styles, string concatenation with +, table hints,
/// DECLARE / SET / SELECT @v = ..., IF / ELSE, WHILE / BREAK / CONTINUE, RETURN, EXEC, transactions,
/// RAISERROR / THROW and simple #temp tables. Constructs that have no safe equivalent (TRY/CATCH, cursors,
/// dynamic SQL, MERGE, APPLY, PIVOT, FOR XML, table valued functions, triggers ...) are reported instead of guessed.
/// </para>
/// </summary>
public sealed class TSqlToMySqlTranslator
{
    private readonly HashSet<string> _schemas;
    private readonly HashSet<string> _stringColumns;

    /// <param name="schemaNames">Schema names of the source database (dbo is always included): prefixes like dbo.x are dropped.</param>
    /// <param name="stringColumns">Names of text columns of the source tables: "+" with them becomes CONCAT.</param>
    public TSqlToMySqlTranslator(IEnumerable<string>? schemaNames = null, IEnumerable<string>? stringColumns = null)
    {
        _schemas = new HashSet<string>(schemaNames ?? [], StringComparer.OrdinalIgnoreCase) { "dbo" };
        _stringColumns = new HashSet<string>(stringColumns ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Builds a translator from the table definitions of the source database.</summary>
    public static TSqlToMySqlTranslator ForTables(IEnumerable<TableSchema> tables)
    {
        var list = tables.ToList();
        var text = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var other = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in list.SelectMany(t => t.Columns))
            (c.Generic is GenericType.String or GenericType.FixedString or GenericType.Text or GenericType.Guid ? text : other).Add(c.Name);
        text.ExceptWith(other); // ambiguous names (text in one table, number in another) are left alone
        return new TSqlToMySqlTranslator(list.Select(t => t.Table.Schema).OfType<string>(), text);
    }

    /// <summary>
    /// Translates all objects and orders them for creation: functions first, then views (a view that uses another view
    /// comes after it), then procedures.
    /// </summary>
    public List<ObjectTranslation> TranslateAll(IEnumerable<DbObjectInfo> objects)
    {
        var all = objects.Select(Translate).ToList();
        static int Rank(string type) => type.ToUpperInvariant() switch { "FUNCTION" => 0, "VIEW" => 1, "PROCEDURE" => 2, _ => 3 };
        var result = new List<ObjectTranslation>();
        foreach (var group in all.GroupBy(t => Rank(t.Source.Type)).OrderBy(g => g.Key))
        {
            var pending = group.ToList();
            while (pending.Count > 0)
            {
                // next: an object whose definition names no other pending object
                var next = pending.FirstOrDefault(a => !pending.Any(b => b != a && Mentions(a.Source.Definition, b.Source.Name))) ?? pending[0];
                result.Add(next);
                pending.Remove(next);
            }
        }
        return result;
    }

    private static bool Mentions(string? sql, string name) =>
        !string.IsNullOrEmpty(sql) && System.Text.RegularExpressions.Regex.IsMatch(sql, @"(?<![\w@#$])\[?" + System.Text.RegularExpressions.Regex.Escape(name) + @"\]?(?![\w$])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The MySQL statement that removes a translated object before it is created again (null for views: CREATE OR REPLACE).</summary>
    public static string? DropStatement(DbObjectInfo obj) => obj.Type.ToUpperInvariant() switch
    {
        "PROCEDURE" => $"DROP PROCEDURE IF EXISTS `{obj.Name.Replace("`", "``")}`",
        "FUNCTION" => $"DROP FUNCTION IF EXISTS `{obj.Name.Replace("`", "``")}`",
        _ => null
    };

    public ObjectTranslation Translate(DbObjectInfo obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Definition)) return new(obj, null, "the definition is empty");
        try
        {
            var tokens = Lexer.Tokenize(obj.Definition);
            var sql = obj.Type.ToUpperInvariant() switch
            {
                "VIEW" => new Body(this, tokens, BodyKind.View).TranslateView(),
                "PROCEDURE" => new Body(this, tokens, BodyKind.Procedure).TranslateRoutine(),
                "FUNCTION" => new Body(this, tokens, BodyKind.Function).TranslateRoutine(),
                "TRIGGER" => throw new NotSupportedException("SQL Server triggers work on whole statements (inserted/deleted tables); MySQL triggers work row by row, so they must be rewritten by hand"),
                _ => throw new NotSupportedException($"{obj.Type} objects are not converted")
            };
            return new(obj, sql, null);
        }
        catch (NotSupportedException ex)
        {
            return new(obj, null, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IndexOutOfRangeException or FormatException)
        {
            return new(obj, null, "could not be read: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ tokens

    private enum K { Word, Name, Str, Num, Var, Sym }

    private sealed class Tok
    {
        public K Kind;
        public string Text = "";
        public List<string>? Parts; // Name: identifier parts (quoted or not)
        public bool Quoted;          // Name with a single [quoted] part

        public string Up => Text.ToUpperInvariant();
        public bool Is(string word) => Kind == K.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        public bool IsSym(string s) => Kind == K.Sym && Text == s;
        public override string ToString() => Kind == K.Name ? string.Join(".", Parts!) : Text;

        public static Tok Sym(string s) => new() { Kind = K.Sym, Text = s };
        public static Tok W(string s) => new() { Kind = K.Word, Text = s };
        public static Tok Raw(string s) => new() { Kind = K.Word, Text = s }; // rendered as is
        public static Tok S(string s) => new() { Kind = K.Str, Text = s };
        public static Tok Ident(string s) => new() { Kind = K.Name, Parts = [s], Quoted = true };
    }

    private static class Lexer
    {
        public static List<Tok> Tokenize(string s)
        {
            var list = new List<Tok>();
            var i = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '-' && At(s, i + 1) == '-') { var nl = s.IndexOf('\n', i); i = nl < 0 ? s.Length : nl + 1; continue; }
                if (c == '/' && At(s, i + 1) == '*')
                {
                    var depth = 0;
                    while (i < s.Length)
                    {
                        if (s[i] == '/' && At(s, i + 1) == '*') { depth++; i += 2; }
                        else if (s[i] == '*' && At(s, i + 1) == '/') { depth--; i += 2; if (depth == 0) break; }
                        else i++;
                    }
                    continue;
                }
                if (c == '[' || c == '"')
                {
                    var close = c == '[' ? ']' : '"';
                    var sb = new StringBuilder();
                    i++;
                    while (true)
                    {
                        if (i >= s.Length) throw new FormatException("unterminated identifier");
                        if (s[i] == close) { if (At(s, i + 1) == close) { sb.Append(close); i += 2; continue; } i++; break; }
                        sb.Append(s[i++]);
                    }
                    list.Add(new Tok { Kind = K.Name, Parts = [sb.ToString()], Quoted = true });
                    continue;
                }
                if ((c is 'N' or 'n') && At(s, i + 1) == '\'') { i++; c = '\''; }
                if (c == '\'')
                {
                    var sb = new StringBuilder();
                    i++;
                    while (true)
                    {
                        if (i >= s.Length) throw new FormatException("unterminated string");
                        if (s[i] == '\'') { if (At(s, i + 1) == '\'') { sb.Append('\''); i += 2; continue; } i++; break; }
                        sb.Append(s[i++]);
                    }
                    list.Add(Tok.S(sb.ToString()));
                    continue;
                }
                if (char.IsDigit(c) || (c == '.' && char.IsDigit(At(s, i + 1))))
                {
                    var st = i;
                    if (c == '0' && At(s, i + 1) is 'x' or 'X') { i += 2; while (i < s.Length && Uri.IsHexDigit(s[i])) i++; }
                    else
                    {
                        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
                        if (i < s.Length && s[i] is 'e' or 'E' && (char.IsDigit(At(s, i + 1)) || At(s, i + 1) is '-' or '+')) { i += 2; while (i < s.Length && char.IsDigit(s[i])) i++; }
                    }
                    list.Add(new Tok { Kind = K.Num, Text = s[st..i] });
                    continue;
                }
                if (c == '@')
                {
                    var st = i++;
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '@' or '#' or '$')) i++;
                    list.Add(new Tok { Kind = K.Var, Text = s[st..i] });
                    continue;
                }
                if (char.IsLetter(c) || c is '_' or '#')
                {
                    var st = i++;
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '#' or '$' or '@')) i++;
                    list.Add(Tok.W(s[st..i]));
                    continue;
                }
                var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
                if (two is "<=" or ">=" or "<>" or "!=" or "!<" or "!>" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or "::")
                {
                    list.Add(Tok.Sym(two));
                    i += 2;
                    continue;
                }
                list.Add(Tok.Sym(c.ToString()));
                i++;
            }
            return MergeNames(list);
        }

        private static char At(string s, int i) => i < s.Length ? s[i] : '\0';

        /// <summary>a.b.c (any part [quoted]) becomes one Name token.</summary>
        private static List<Tok> MergeNames(List<Tok> t)
        {
            var o = new List<Tok>();
            for (var i = 0; i < t.Count; i++)
            {
                var x = t[i];
                var isPart = x.Kind == K.Name || (x.Kind == K.Word && !x.Text.StartsWith('#'));
                if (isPart && i + 1 < t.Count && t[i + 1].IsSym("."))
                {
                    var parts = new List<string> { x.Kind == K.Name ? x.Parts![0] : x.Text };
                    while (i + 1 < t.Count && t[i + 1].IsSym("."))
                    {
                        var n = i + 2 < t.Count ? t[i + 2] : null;
                        if (n == null) break;
                        if (n.Kind == K.Name) parts.Add(n.Parts![0]);
                        else if (n.Kind == K.Word) parts.Add(n.Text);
                        else if (n.IsSym("*")) parts.Add("*");
                        else if (n.IsSym(".")) { parts.Add(""); i += 1; continue; } // db..table
                        else break;
                        i += 2;
                    }
                    o.Add(new Tok { Kind = K.Name, Parts = parts });
                    continue;
                }
                o.Add(x);
            }
            return o;
        }
    }

    // ------------------------------------------------------------------ translation of a body

    private enum BodyKind { View, Procedure, Function }

    private sealed class Body(TSqlToMySqlTranslator owner, List<Tok> tokens, BodyKind kind)
    {
        private int _i;
        private readonly Dictionary<string, (string Name, string Type)> _vars = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _declarations = [];
        private readonly Stack<string> _loops = new();
        private int _loopCounter;
        private const string ProcLabel = "proc_body";

        private Tok? Peek(int o = 0) => _i + o < tokens.Count ? tokens[_i + o] : null;
        private Tok Next() => _i < tokens.Count ? tokens[_i++] : throw new FormatException("unexpected end of definition");
        private bool AtEnd => _i >= tokens.Count;

        private void Expect(string word)
        {
            var t = Next();
            if (!t.Is(word)) throw new FormatException($"{word} expected near {t}");
        }

        private bool Accept(string word)
        {
            if (Peek()?.Is(word) != true) return false;
            _i++;
            return true;
        }

        private bool AcceptSym(string s)
        {
            if (Peek()?.IsSym(s) != true) return false;
            _i++;
            return true;
        }

        // ---------------- views

        public string TranslateView()
        {
            if (!Accept("CREATE")) throw new FormatException("CREATE expected");
            Accept("OR"); Accept("ALTER");
            Expect("VIEW");
            var name = Next();
            var sb = new StringBuilder("CREATE OR REPLACE VIEW ").Append(owner.RenderName(name));
            if (Peek()?.IsSym("(") == true)
            {
                var cols = ReadParenGroup();
                sb.Append(" (").Append(owner.Render(owner.TranslateExpr(cols, this))).Append(')');
            }
            if (Accept("WITH"))
            {
                // SCHEMABINDING, ENCRYPTION, VIEW_METADATA: not needed
                while (!AtEnd && !Peek()!.Is("AS")) _i++;
            }
            Expect("AS");
            var body = tokens.Skip(_i).ToList();
            // WITH CHECK OPTION exists in MySQL too; trailing ; removed
            while (body.Count > 0 && body[^1].IsSym(";")) body.RemoveAt(body.Count - 1);
            body = DropTop100Percent(body);
            sb.Append(" AS\n").Append(owner.Render(owner.TranslateExpr(body, this), pretty: true));
            return sb.ToString();
        }

        /// <summary>SELECT TOP 100 PERCENT ... ORDER BY (the usual trick to order a view) → plain SELECT ... ORDER BY.</summary>
        private static List<Tok> DropTop100Percent(List<Tok> t)
        {
            for (var i = 0; i + 2 < t.Count; i++)
            {
                if (!t[i].Is("TOP")) continue;
                var j = i + 1;
                var paren = t[j].IsSym("(");
                if (paren) j++;
                if (t[j].Kind == K.Num && t[j].Text == "100")
                {
                    var k = j + 1 + (paren ? 1 : 0);
                    if (k < t.Count && t[k].Is("PERCENT")) { t.RemoveRange(i, k - i + 1); return t; }
                }
            }
            return t;
        }

        // ---------------- procedures and functions

        public string TranslateRoutine()
        {
            if (!Accept("CREATE")) throw new FormatException("CREATE expected");
            Accept("OR"); Accept("ALTER");
            var isProc = Accept("PROCEDURE") || Accept("PROC");
            if (!isProc) Expect("FUNCTION");
            var name = Next();
            if (name.Kind is not (K.Name or K.Word)) throw new FormatException("routine name expected");
            if (Peek()?.IsSym(";") == true && Peek(1)?.Kind == K.Num) throw new NotSupportedException("numbered procedures are not supported");

            // parameters
            var parameters = new List<string>();
            var paren = AcceptSym("(");
            while (!AtEnd && Peek()!.Kind == K.Var)
            {
                var v = Next().Text;
                Accept("AS");
                var typeTokens = new List<Tok>();
                var depth = 0;
                while (!AtEnd && (depth > 0 || !(Peek()!.IsSym(",") || Peek()!.IsSym("=") || Peek()!.IsSym(")") || Peek()!.Is("OUTPUT") || Peek()!.Is("OUT")
                                     || Peek()!.Is("READONLY") || Peek()!.Is("AS") || Peek()!.Is("WITH") || Peek()!.Is("RETURNS"))))
                {
                    if (Peek()!.IsSym("(")) depth++;
                    else if (Peek()!.IsSym(")")) depth--;
                    typeTokens.Add(Next());
                }
                var type = TranslateType(typeTokens, forDeclare: true);
                var mode = "IN";
                string? defaultNote = null;
                if (AcceptSym("="))
                {
                    var def = new List<Tok>();
                    while (!AtEnd && !(Peek()!.IsSym(",") || Peek()!.IsSym(")") || Peek()!.Is("OUTPUT") || Peek()!.Is("OUT") || Peek()!.Is("AS")
                                         || Peek()!.Is("WITH") || Peek()!.Is("RETURNS") || Peek()!.Is("READONLY")))
                        def.Add(Next());
                    defaultNote = string.Join(" ", def.Select(d => d.ToString()));
                }
                if (Accept("OUTPUT") || Accept("OUT")) mode = isProc ? "INOUT" : throw new NotSupportedException("OUTPUT parameters in functions");
                if (Accept("READONLY")) throw new NotSupportedException("table valued parameters are not supported");
                var mapped = "p_" + v.TrimStart('@');
                _vars[v] = (mapped, type);
                parameters.Add((isProc ? mode + " " : "") + Quote(mapped) + " " + type + (defaultNote != null ? $" /* default {defaultNote.Replace("*/", "* /")} */" : ""));
                AcceptSym(",");
            }
            if (paren) AcceptSym(")");

            string? returns = null;
            if (!isProc)
            {
                Expect("RETURNS");
                if (Peek()?.Kind == K.Var || Peek()?.Is("TABLE") == true)
                    throw new NotSupportedException("table valued functions have no MySQL equivalent (use a view or a procedure)");
                var typeTokens = new List<Tok>();
                while (!AtEnd && !(Peek()!.Is("AS") || Peek()!.Is("WITH") || Peek()!.Is("BEGIN"))) typeTokens.Add(Next());
                returns = TranslateType(typeTokens, forDeclare: true);
            }
            if (Accept("WITH")) while (!AtEnd && !(Peek()!.Is("AS") || Peek()!.Is("BEGIN"))) _i++; // RECOMPILE, EXECUTE AS, SCHEMABINDING...
            Accept("AS");
            if (Peek()?.Is("EXTERNAL") == true) throw new NotSupportedException("CLR routines are not supported");

            // body: a BEGIN ... END block or a list of statements up to the end
            var body = new StringBuilder();
            if (Peek()?.Is("BEGIN") == true && !IsTransactionOrTry(1))
            {
                _i++;
                ParseStatements(body, 1, untilEnd: true);
                Accept("END");
                AcceptSym(";");
            }
            else
            {
                ParseStatements(body, 1, untilEnd: false);
            }
            if (!AtEnd) throw new FormatException($"unexpected {Peek()} after the end of the routine");

            var sb = new StringBuilder();
            sb.Append(isProc ? "CREATE PROCEDURE " : "CREATE FUNCTION ").Append(owner.RenderName(name)).Append('(')
              .Append(string.Join(", ", parameters)).Append(')');
            if (!isProc) sb.Append("\nRETURNS ").Append(returns).Append("\nREADS SQL DATA");
            sb.Append('\n').Append(isProc ? ProcLabel + ": BEGIN\n" : "BEGIN\n");
            foreach (var d in _declarations) sb.Append("  ").Append(d).Append('\n');
            sb.Append(body);
            sb.Append(isProc ? "END " + ProcLabel : "END");
            return sb.ToString();
        }

        private bool IsTransactionOrTry(int o) => Peek(o) is { } t && (t.Is("TRAN") || t.Is("TRANSACTION") || t.Is("TRY") || t.Is("DISTRIBUTED"));

        private static readonly HashSet<string> StatementStart = new(StringComparer.OrdinalIgnoreCase)
        {
            "SELECT", "INSERT", "UPDATE", "DELETE", "SET", "DECLARE", "IF", "WHILE", "BEGIN", "END", "RETURN", "EXEC", "EXECUTE",
            "PRINT", "BREAK", "CONTINUE", "ELSE", "RAISERROR", "THROW", "COMMIT", "ROLLBACK", "WITH", "TRUNCATE", "MERGE", "GOTO",
            "OPEN", "FETCH", "CLOSE", "DEALLOCATE", "CREATE", "DROP", "ALTER", "WAITFOR", "SAVE"
        };

        private void ParseStatements(StringBuilder sb, int indent, bool untilEnd)
        {
            while (!AtEnd)
            {
                if (AcceptSym(";")) continue;
                if (Peek()!.Is("END") && untilEnd) return;
                if (Peek()!.Is("END")) throw new FormatException("unexpected END");
                ParseStatement(sb, indent);
            }
            if (untilEnd) throw new FormatException("END expected");
        }

        private void ParseStatement(StringBuilder sb, int indent)
        {
            var pad = new string(' ', indent * 2);
            var t = Peek()!;
            if (t.Kind != K.Word) throw new FormatException($"statement expected near {t}");
            switch (t.Up)
            {
                case "BEGIN":
                    _i++;
                    if (Accept("TRAN") || Accept("TRANSACTION"))
                    {
                        if (Peek() is { Kind: K.Word or K.Var } n && !StatementStart.Contains(n.Text)) _i++; // transaction name
                        sb.Append(pad).Append("START TRANSACTION;\n");
                        return;
                    }
                    if (Peek()?.Is("TRY") == true) throw new NotSupportedException("TRY/CATCH (use DECLARE ... HANDLER in MySQL)");
                    if (Peek()?.Is("DISTRIBUTED") == true) throw new NotSupportedException("distributed transactions");
                    sb.Append(pad).Append("BEGIN\n");
                    ParseStatements(sb, indent + 1, untilEnd: true);
                    Expect("END");
                    sb.Append(pad).Append("END;\n");
                    return;
                case "IF":
                {
                    _i++;
                    var cond = ReadCondition();
                    sb.Append(pad).Append("IF ").Append(owner.Render(owner.TranslateExpr(cond, this))).Append(" THEN\n");
                    ParseBranch(sb, indent + 1);
                    while (AcceptSym(";")) { }
                    if (Accept("ELSE"))
                    {
                        if (Peek()?.Is("IF") == true)
                        {
                            // ELSE IF chain → ELSEIF
                            var nested = new StringBuilder();
                            ParseStatement(nested, indent);
                            var text = nested.ToString();
                            var trimmed = text.TrimStart();
                            sb.Append(pad).Append("ELSE").Append(trimmed[..^"END IF;\n".Length].TrimEnd()).Append('\n');
                            sb.Append(pad).Append("END IF;\n");
                            return;
                        }
                        sb.Append(pad).Append("ELSE\n");
                        ParseBranch(sb, indent + 1);
                    }
                    sb.Append(pad).Append("END IF;\n");
                    return;
                }
                case "WHILE":
                {
                    _i++;
                    var cond = ReadCondition();
                    var label = "loop" + (++_loopCounter).ToString(CultureInfo.InvariantCulture);
                    _loops.Push(label);
                    sb.Append(pad).Append(label).Append(": WHILE ").Append(owner.Render(owner.TranslateExpr(cond, this))).Append(" DO\n");
                    ParseBranch(sb, indent + 1);
                    _loops.Pop();
                    sb.Append(pad).Append("END WHILE ").Append(label).Append(";\n");
                    return;
                }
                case "BREAK":
                    _i++;
                    sb.Append(pad).Append("LEAVE ").Append(_loops.Count > 0 ? _loops.Peek() : throw new NotSupportedException("BREAK outside a loop")).Append(";\n");
                    return;
                case "CONTINUE":
                    _i++;
                    sb.Append(pad).Append("ITERATE ").Append(_loops.Count > 0 ? _loops.Peek() : throw new NotSupportedException("CONTINUE outside a loop")).Append(";\n");
                    return;
                case "DECLARE":
                    _i++;
                    ParseDeclare(sb, pad);
                    return;
                case "SET":
                    _i++;
                    ParseSet(sb, pad);
                    return;
                case "SELECT":
                    ParseSelect(sb, pad);
                    return;
                case "INSERT" or "DELETE" or "TRUNCATE" or "WITH":
                {
                    var st = ReadStatementTokens();
                    if (st.Any(x => x.Is("OUTPUT"))) throw new NotSupportedException("the OUTPUT clause");
                    sb.Append(pad).Append(owner.Render(owner.TranslateExpr(st, this), pretty: true, indent: pad)).Append(";\n");
                    return;
                }
                case "UPDATE":
                {
                    var st = ReadStatementTokens();
                    if (st.Any(x => x.Is("OUTPUT"))) throw new NotSupportedException("the OUTPUT clause");
                    st = RewriteUpdateFrom(st);
                    sb.Append(pad).Append(owner.Render(owner.TranslateExpr(st, this), pretty: true, indent: pad)).Append(";\n");
                    return;
                }
                case "RETURN":
                {
                    _i++;
                    var st = ReadStatementTokens();
                    if (kind == BodyKind.Function)
                        sb.Append(pad).Append("RETURN ").Append(owner.Render(owner.TranslateExpr(st, this))).Append(";\n");
                    else
                        sb.Append(pad).Append("LEAVE ").Append(ProcLabel).Append(";\n"); // a procedure's return code has no MySQL equivalent
                    return;
                }
                case "EXEC" or "EXECUTE":
                    ParseExec(sb, pad);
                    return;
                case "PRINT":
                    _i++;
                    ReadStatementTokens(); // no console output in MySQL
                    return;
                case "RAISERROR":
                {
                    _i++;
                    var st = ReadStatementTokens();
                    if (st.Count > 0 && st[0].IsSym("(")) st = st.Skip(1).ToList();
                    var msg = SplitTopLevel(st, ",").FirstOrDefault() ?? [Tok.S("error")];
                    sb.Append(pad).Append("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = ").Append(owner.Render(owner.TranslateExpr(TrimParen(msg), this))).Append(";\n");
                    return;
                }
                case "THROW":
                {
                    _i++;
                    var st = ReadStatementTokens();
                    if (st.Count == 0) throw new NotSupportedException("THROW without arguments (re-throw)");
                    var args = SplitTopLevel(st, ",");
                    if (args.Count < 2) throw new FormatException("THROW needs a message");
                    sb.Append(pad).Append("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = ").Append(owner.Render(owner.TranslateExpr(args[1], this))).Append(";\n");
                    return;
                }
                case "COMMIT" or "ROLLBACK":
                {
                    _i++;
                    if (Peek()?.Is("TRAN") == true || Peek()?.Is("TRANSACTION") == true || Peek()?.Is("WORK") == true) _i++;
                    if (Peek() is { Kind: K.Word or K.Var } n && !StatementStart.Contains(n.Text)) _i++;
                    sb.Append(pad).Append(t.Up).Append(";\n");
                    return;
                }
                case "CREATE":
                    ParseCreateTemp(sb, pad);
                    return;
                case "DROP":
                {
                    var st = ReadStatementTokens();
                    if (st.Count >= 3 && st[1].Is("TABLE"))
                    {
                        var rest = st.Skip(2).ToList();
                        if (rest.Count >= 2 && rest[0].Is("IF") && rest[1].Is("EXISTS")) rest = rest.Skip(2).ToList();
                        var temp = rest.All(x => x.IsSym(",") || (x.Kind == K.Word && x.Text.StartsWith('#')));
                        sb.Append(pad).Append(temp ? "DROP TEMPORARY TABLE IF EXISTS " : "DROP TABLE IF EXISTS ")
                          .Append(owner.Render(owner.TranslateExpr(rest, this))).Append(";\n");
                        return;
                    }
                    throw new NotSupportedException("DROP " + (st.Count > 1 ? st[1].Up : "") + " inside a routine");
                }
                case "OPEN" or "FETCH" or "CLOSE" or "DEALLOCATE":
                    throw new NotSupportedException("cursors");
                case "MERGE":
                    throw new NotSupportedException("MERGE (use INSERT ... ON DUPLICATE KEY UPDATE)");
                case "GOTO":
                    throw new NotSupportedException("GOTO");
                case "WAITFOR":
                    throw new NotSupportedException("WAITFOR (use DO SLEEP(n))");
                case "SAVE":
                    throw new NotSupportedException("SAVE TRANSACTION");
                case "ALTER":
                    throw new NotSupportedException("ALTER inside a routine");
                default:
                    if (Peek(1)?.IsSym(":") == true) throw new NotSupportedException("labels / GOTO");
                    throw new NotSupportedException($"the statement '{t.Text}'");
            }
        }

        private void ParseBranch(StringBuilder sb, int indent)
        {
            while (AcceptSym(";")) { }
            if (Peek()?.Is("BEGIN") == true && !IsTransactionOrTry(1))
            {
                _i++;
                var inner = new StringBuilder();
                ParseStatements(inner, indent, untilEnd: true);
                Expect("END");
                if (inner.Length == 0) inner.Append(new string(' ', indent * 2)).Append("DO 0;\n"); // empty block
                sb.Append(inner);
                return;
            }
            var before = sb.Length;
            ParseStatement(sb, indent);
            if (sb.Length == before) sb.Append(new string(' ', indent * 2)).Append("DO 0;\n"); // e.g. a dropped PRINT
        }

        /// <summary>Condition of IF / WHILE: everything up to the first statement keyword outside parentheses.</summary>
        private List<Tok> ReadCondition()
        {
            var list = new List<Tok>();
            var depth = 0;
            var caseDepth = 0;
            while (!AtEnd)
            {
                var t = Peek()!;
                if (t.IsSym("(")) depth++;
                else if (t.IsSym(")")) depth--;
                else if (t.Is("CASE")) caseDepth++;
                else if (t.Is("END") && caseDepth > 0) { caseDepth--; list.Add(Next()); continue; }
                if (depth == 0 && caseDepth == 0 && t.Kind == K.Word && StatementStart.Contains(t.Text) && list.Count > 0) break;
                list.Add(Next());
            }
            if (list.Count == 0) throw new FormatException("condition expected");
            return list;
        }

        /// <summary>Tokens of one simple statement: up to ';' or the next statement keyword at the top level.</summary>
        private List<Tok> ReadStatementTokens()
        {
            var list = new List<Tok>();
            var depth = 0;
            var caseDepth = 0;
            var first = list.Count == 0 && !AtEnd ? Peek()!.Up : "";
            var allowSelect = first is "INSERT" or "WITH";
            var allowSet = first == "UPDATE";
            while (!AtEnd)
            {
                var t = Peek()!;
                if (depth == 0 && t.IsSym(";")) { _i++; break; }
                if (list.Count == 0 && depth == 0 && (t.Is("END") || t.Is("ELSE"))) break; // e.g. a bare RETURN before END
                if (t.IsSym("(")) depth++;
                else if (t.IsSym(")")) { depth--; if (depth < 0) break; }
                else if (t.Is("CASE")) caseDepth++;
                else if (t.Is("END") && caseDepth > 0) { caseDepth--; list.Add(Next()); continue; }
                else if (depth == 0 && caseDepth == 0 && t.Kind == K.Word && list.Count > 0 && StatementStart.Contains(t.Text))
                {
                    var prev = list[^1];
                    var cont = false;
                    if (t.Is("SELECT") && (allowSelect || prev.Is("UNION") || prev.Is("ALL") || prev.Is("EXCEPT") || prev.Is("INTERSECT")))
                    {
                        cont = true;
                        allowSelect = false;
                    }
                    else if (t.Is("SET") && allowSet) { cont = true; allowSet = false; }
                    else if (t.Is("WITH") && (Peek(1)?.IsSym("(") == true || Peek(1)?.Is("TIES") == true || Peek(1)?.Is("CHECK") == true)) cont = true;
                    else if (t.Is("FETCH") && (prev.Is("ROWS") || prev.Is("ROW"))) cont = true;
                    else if (t.Is("EXEC") || t.Is("EXECUTE")) { if (first == "INSERT") throw new NotSupportedException("INSERT ... EXEC"); }
                    else if (t.Is("DELETE") && first == "INSERT") throw new NotSupportedException("INSERT ... DELETE");
                    if (!cont) break;
                }
                list.Add(Next());
            }
            return list;
        }

        private void ParseDeclare(StringBuilder sb, string pad)
        {
            while (true)
            {
                var v = Next();
                if (v.Kind != K.Var) throw new FormatException("variable expected after DECLARE");
                if (Peek()?.Is("CURSOR") == true) throw new NotSupportedException("cursors");
                Accept("AS");
                if (Peek()?.Is("TABLE") == true) throw new NotSupportedException("table variables (use a temporary table)");
                var typeTokens = new List<Tok>();
                var depth = 0;
                while (!AtEnd)
                {
                    var t = Peek()!;
                    if (t.IsSym("(")) depth++;
                    if (t.IsSym(")")) depth--;
                    if (depth == 0 && (t.IsSym("=") || t.IsSym(",") || t.IsSym(";") || (t.Kind == K.Word && StatementStart.Contains(t.Text)))) break;
                    typeTokens.Add(Next());
                }
                var type = TranslateType(typeTokens, forDeclare: true);
                var name = "v_" + v.Text.TrimStart('@');
                if (_vars.ContainsKey(v.Text) && _vars[v.Text].Name.StartsWith("p_", StringComparison.Ordinal)) name = "v_" + name;
                _vars[v.Text] = (name, type);
                _declarations.Add($"DECLARE {Quote(name)} {type};");
                if (AcceptSym("="))
                {
                    var init = ReadExpressionList();
                    sb.Append(pad).Append("SET ").Append(Quote(name)).Append(" = ").Append(owner.Render(owner.TranslateExpr(init, this))).Append(";\n");
                }
                if (!AcceptSym(",")) break;
            }
            AcceptSym(";");
        }

        /// <summary>Expression up to ',' / ';' / next statement at the top level.</summary>
        private List<Tok> ReadExpressionList()
        {
            var list = new List<Tok>();
            var depth = 0;
            var caseDepth = 0;
            while (!AtEnd)
            {
                var t = Peek()!;
                if (t.IsSym("(")) depth++;
                else if (t.IsSym(")")) depth--;
                else if (t.Is("CASE")) caseDepth++;
                else if (t.Is("END") && caseDepth > 0) { caseDepth--; list.Add(Next()); continue; }
                if (depth == 0 && caseDepth == 0 && (t.IsSym(",") || t.IsSym(";") || (t.Kind == K.Word && StatementStart.Contains(t.Text) && !(t.Is("SELECT") && list.Count > 0 && list[^1].IsSym("("))))) break;
                list.Add(Next());
            }
            return list;
        }

        private void ParseSet(StringBuilder sb, string pad)
        {
            var t = Peek() ?? throw new FormatException("SET without target");
            if (t.Kind == K.Word)
            {
                if (t.Is("TRANSACTION"))
                {
                    var st = ReadStatementTokens();
                    sb.Append(pad).Append("SET ").Append(string.Join(" ", st.Select(x => x.Text.ToUpperInvariant()))).Append(";\n");
                    return;
                }
                // NOCOUNT, XACT_ABORT, ANSI_NULLS, QUOTED_IDENTIFIER, ARITHABORT, DATEFIRST, LANGUAGE ...: session options without equivalent
                ReadStatementTokens();
                return;
            }
            if (t.Kind != K.Var) throw new FormatException("variable expected after SET");
            _i++;
            var op = Next();
            if (op.Kind != K.Sym || op.Text is not ("=" or "+=" or "-=" or "*=" or "/=" or "%=")) throw new FormatException($"= expected after SET {t.Text}");
            var expr = ReadStatementTokens();
            var (name, type) = Var(t.Text);
            var value = owner.Render(owner.TranslateExpr(expr, this));
            if (op.Text != "=")
            {
                var o = op.Text[..1];
                value = o == "+" && IsTextType(type) ? $"CONCAT({Quote(name)}, {value})" : $"{Quote(name)} {o} ({value})";
            }
            sb.Append(pad).Append("SET ").Append(Quote(name)).Append(" = ").Append(value).Append(";\n");
        }

        private void ParseSelect(StringBuilder sb, string pad)
        {
            var st = ReadStatementTokens();
            // SELECT [DISTINCT] [TOP n] @a = expr, @b = expr FROM ...  →  SELECT expr, expr INTO a, b FROM ...
            var start = 1;
            if (st.Count > start && (st[start].Is("DISTINCT") || st[start].Is("ALL"))) start++;
            var topTokens = new List<Tok>();
            if (st.Count > start && st[start].Is("TOP"))
            {
                var j = start + 1;
                if (st[j].IsSym("(")) { var close = MatchParen(st, j); j = close + 1; }
                else j++;
                topTokens = st.GetRange(start, j - start);
                start = j;
            }
            if (st.Count > start + 1 && st[start].Kind == K.Var && st[start + 1].IsSym("="))
            {
                var end = st.Count;
                var depth = 0;
                for (var k = start; k < st.Count; k++)
                {
                    if (st[k].IsSym("(")) depth++;
                    else if (st[k].IsSym(")")) depth--;
                    else if (depth == 0 && st[k].Kind == K.Word && st[k].Up is "FROM" or "WHERE" or "GROUP" or "ORDER" or "HAVING" or "UNION" or "OPTION") { end = k; break; }
                }
                var items = SplitTopLevel(st.GetRange(start, end - start), ",");
                var vars = new List<string>();
                var exprs = new List<Tok>();
                foreach (var item in items)
                {
                    if (item.Count < 3 || item[0].Kind != K.Var || !item[1].IsSym("="))
                        throw new NotSupportedException("a SELECT that both assigns variables and returns columns");
                    vars.Add(Quote(Var(item[0].Text).Name));
                    if (exprs.Count > 0) exprs.Add(Tok.Sym(","));
                    exprs.AddRange(item.Skip(2));
                }
                var rebuilt = new List<Tok> { st[0] };
                rebuilt.AddRange(st.GetRange(1, start - 1 - topTokens.Count));
                rebuilt.AddRange(topTokens);
                rebuilt.AddRange(exprs);
                rebuilt.Add(Tok.Raw("INTO " + string.Join(", ", vars)));
                rebuilt.AddRange(st.Skip(end));
                var hasLimit = topTokens.Count > 0 || st.Any(x => x.Is("OFFSET"));
                var text = owner.Render(owner.TranslateExpr(rebuilt, this), pretty: true, indent: pad);
                // T-SQL keeps the last row when several match; MySQL fails: take one row.
                if (!hasLimit && st.Skip(end).Any(x => x.Is("FROM"))) text += " LIMIT 1";
                sb.Append(pad).Append(text).Append(";\n");
                return;
            }
            if (st.Any(x => x.Is("INTO")) && st.SkipWhile(x => !x.Is("INTO")).Skip(1).FirstOrDefault() is { Kind: K.Word } target && target.Text.StartsWith('#'))
                throw new NotSupportedException("SELECT ... INTO #temp (create the temporary table first)");
            sb.Append(pad).Append(owner.Render(owner.TranslateExpr(st, this), pretty: true, indent: pad)).Append(";\n");
        }

        /// <summary>UPDATE a SET ... FROM t a JOIN ... WHERE  →  UPDATE t a JOIN ... SET ... WHERE</summary>
        private static List<Tok> RewriteUpdateFrom(List<Tok> st)
        {
            int set = -1, from = -1, where = -1, depth = 0;
            for (var k = 0; k < st.Count; k++)
            {
                if (st[k].IsSym("(")) depth++;
                else if (st[k].IsSym(")")) depth--;
                else if (depth == 0 && st[k].Is("SET") && set < 0) set = k;
                else if (depth == 0 && st[k].Is("FROM") && set >= 0 && from < 0) from = k;
                else if (depth == 0 && st[k].Is("WHERE") && from >= 0 && where < 0) where = k;
            }
            if (from < 0) return st;
            var setList = st.GetRange(set, from - set);
            var fromList = st.GetRange(from + 1, (where < 0 ? st.Count : where) - from - 1);
            var rest = where < 0 ? [] : st.Skip(where).ToList();
            var result = new List<Tok> { st[0] };
            result.AddRange(fromList);
            result.AddRange(setList);
            result.AddRange(rest);
            return result;
        }

        private void ParseExec(StringBuilder sb, string pad)
        {
            _i++;
            if (Peek()?.Kind == K.Var && Peek(1)?.IsSym("=") == true) throw new NotSupportedException("EXEC @result = procedure (return codes)");
            var proc = Next();
            if (proc.Kind is K.Str or K.Var || proc.IsSym("(")) throw new NotSupportedException("dynamic SQL (EXEC of a string)");
            var procName = proc.Kind == K.Name ? proc.Parts![^1] : proc.Text;
            if (procName.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || procName.StartsWith("xp_", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"the system procedure {procName}");
            var args = ReadStatementTokens();
            var parts = args.Count == 0 ? [] : SplitTopLevel(args, ",");
            var rendered = new List<string>();
            foreach (var a in parts)
            {
                if (a.Count >= 2 && a[0].Kind == K.Var && a[1].IsSym("=")) throw new NotSupportedException("EXEC with named parameters (@p = value)");
                var arg = a.Where(x => !(x.Is("OUTPUT") || x.Is("OUT"))).ToList();
                rendered.Add(owner.Render(owner.TranslateExpr(arg, this)));
            }
            sb.Append(pad).Append("CALL ").Append(owner.RenderName(proc)).Append('(').Append(string.Join(", ", rendered)).Append(");\n");
        }

        private void ParseCreateTemp(StringBuilder sb, string pad)
        {
            _i++;
            if (!Accept("TABLE")) throw new NotSupportedException("CREATE " + Peek() + " inside a routine");
            var name = Next();
            if (name.Kind != K.Word || !name.Text.StartsWith('#')) throw new NotSupportedException("CREATE TABLE of a permanent table inside a routine");
            var group = ReadParenGroup();
            var columns = new List<string>();
            foreach (var col in SplitTopLevel(group, ","))
            {
                if (col.Count == 0) continue;
                if (col[0].Is("PRIMARY") || col[0].Is("CONSTRAINT") || col[0].Is("UNIQUE") || col[0].Is("INDEX"))
                {
                    columns.Add(owner.Render(owner.TranslateExpr(col.Where(x => !(x.Is("CLUSTERED") || x.Is("NONCLUSTERED"))).ToList(), this)));
                    continue;
                }
                var colName = col[0].Kind == K.Name ? col[0].Parts![0] : col[0].Text;
                var j = 1;
                var typeTokens = new List<Tok>();
                while (j < col.Count && !(col[j].Is("NULL") || col[j].Is("NOT") || col[j].Is("PRIMARY") || col[j].Is("IDENTITY") || col[j].Is("DEFAULT")
                                          || col[j].Is("UNIQUE") || col[j].Is("COLLATE") || col[j].Is("CONSTRAINT")))
                    typeTokens.Add(col[j++]);
                var def = new StringBuilder(Quote(colName)).Append(' ').Append(TranslateType(typeTokens, forDeclare: true));
                for (; j < col.Count; j++)
                {
                    var x = col[j];
                    if (x.Is("IDENTITY"))
                    {
                        def.Append(" AUTO_INCREMENT");
                        if (j + 1 < col.Count && col[j + 1].IsSym("(")) j = MatchParen(col, j + 1);
                    }
                    else if (x.Is("COLLATE")) j++;
                    else if (x.Is("CLUSTERED") || x.Is("NONCLUSTERED")) { }
                    else if (x.Is("DEFAULT"))
                    {
                        var d = new List<Tok>();
                        j++;
                        if (j < col.Count && col[j].IsSym("(")) { var c = MatchParen(col, j); d.AddRange(col.GetRange(j + 1, c - j - 1)); j = c; }
                        else if (j < col.Count) d.Add(col[j]);
                        def.Append(" DEFAULT ").Append(owner.Render(owner.TranslateExpr(d, this)));
                    }
                    else def.Append(' ').Append(x.Text.ToUpperInvariant());
                }
                columns.Add(def.ToString());
            }
            AcceptSym(";");
            sb.Append(pad).Append("CREATE TEMPORARY TABLE ").Append(owner.RenderName(name)).Append(" (\n")
              .Append(string.Join(",\n", columns.Select(c => pad + "  " + c))).Append('\n').Append(pad).Append(");\n");
        }

        private List<Tok> ReadParenGroup()
        {
            if (!AcceptSym("(")) throw new FormatException("( expected");
            var list = new List<Tok>();
            var depth = 1;
            while (true)
            {
                var t = Next();
                if (t.IsSym("(")) depth++;
                else if (t.IsSym(")") && --depth == 0) return list;
                list.Add(t);
            }
        }

        public (string Name, string Type) Var(string t)
        {
            if (_vars.TryGetValue(t, out var v)) return v;
            if (t.StartsWith("@@", StringComparison.Ordinal)) throw new NotSupportedException($"the system variable {t}");
            throw new NotSupportedException($"the variable {t} is not declared");
        }

        /// <summary>Is the rendered variable (`v_name`) declared with a text type?</summary>
        public bool IsTextVarRendered(string rendered) => _vars.Values.Any(v => Quote(v.Name) == rendered && IsTextType(v.Type));

        private static bool IsTextType(string type) =>
            type.StartsWith("VARCHAR", StringComparison.Ordinal) || type.StartsWith("CHAR", StringComparison.Ordinal) || type.EndsWith("TEXT", StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private static string Quote(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    private static int MatchParen(List<Tok> t, int open)
    {
        var depth = 0;
        for (var k = open; k < t.Count; k++)
        {
            if (t[k].IsSym("(")) depth++;
            else if (t[k].IsSym(")") && --depth == 0) return k;
        }
        throw new FormatException("unbalanced parentheses");
    }

    private static List<List<Tok>> SplitTopLevel(List<Tok> t, string sep)
    {
        var result = new List<List<Tok>> { new() };
        var depth = 0;
        var caseDepth = 0;
        foreach (var x in t)
        {
            if (x.IsSym("(")) depth++;
            else if (x.IsSym(")")) depth--;
            else if (x.Is("CASE")) caseDepth++;
            else if (x.Is("END") && caseDepth > 0) caseDepth--;
            if (depth == 0 && caseDepth == 0 && x.IsSym(sep)) { result.Add([]); continue; }
            result[^1].Add(x);
        }
        return result;
    }

    private static List<Tok> TrimParen(List<Tok> t) =>
        t.Count >= 2 && t[0].IsSym("(") && MatchParen(t, 0) == t.Count - 1 ? t.GetRange(1, t.Count - 2) : t;

    /// <summary>T-SQL data type → MySQL data type (declarations: variables, parameters, columns, RETURNS).</summary>
    private static string TranslateType(List<Tok> t, bool forDeclare)
    {
        if (t.Count == 0) throw new FormatException("data type expected");
        var name = (t[0].Kind == K.Name ? t[0].Parts![^1] : t[0].Text).ToLowerInvariant();
        var args = t.Count > 1 && t[1].IsSym("(")
            ? string.Join("", t.Skip(2).TakeWhile(x => !x.IsSym(")")).Select(x => x.Text)).ToLowerInvariant()
            : null;
        var n = args is null or "max" ? (int?)null : int.TryParse(args.Split(',')[0], out var v) ? v : null;
        return name switch
        {
            "bigint" => "BIGINT",
            "int" or "integer" => "INT",
            "smallint" => "SMALLINT",
            "tinyint" => "TINYINT UNSIGNED",
            "bit" => "TINYINT(1)",
            "decimal" or "numeric" or "dec" => args != null ? $"DECIMAL({args})" : "DECIMAL(18,0)",
            "money" => "DECIMAL(19,4)",
            "smallmoney" => "DECIMAL(10,4)",
            "float" => args != null && n <= 24 ? "FLOAT" : "DOUBLE",
            "real" => "FLOAT",
            "date" => "DATE",
            "time" => n is > 0 ? $"TIME({Math.Min(n.Value, 6)})" : "TIME",
            "datetime" => "DATETIME(3)",
            "smalldatetime" => "DATETIME",
            "datetime2" or "datetimeoffset" => $"DATETIME({Math.Min(n ?? 7, 6)})",
            "char" or "nchar" => $"CHAR({n ?? 1})",
            "varchar" or "nvarchar" or "sysname" => args == "max" ? "LONGTEXT" : name == "sysname" ? "VARCHAR(128)" : $"VARCHAR({n ?? (forDeclare ? 1 : 30)})",
            "text" or "ntext" or "xml" => "LONGTEXT",
            "uniqueidentifier" => "CHAR(36)",
            "binary" => $"BINARY({n ?? 1})",
            "varbinary" => args == "max" ? "LONGBLOB" : $"VARBINARY({n ?? 1})",
            "image" => "LONGBLOB",
            "timestamp" or "rowversion" => "BINARY(8)",
            _ => throw new NotSupportedException($"the data type {name}")
        };
    }

    /// <summary>T-SQL type in CAST / CONVERT → MySQL CAST target.</summary>
    private static string CastType(List<Tok> t)
    {
        var name = (t[0].Kind == K.Name ? t[0].Parts![^1] : t[0].Text).ToLowerInvariant();
        var args = t.Count > 1 && t[1].IsSym("(") ? string.Join("", t.Skip(2).TakeWhile(x => !x.IsSym(")")).Select(x => x.Text)).ToLowerInvariant() : null;
        return name switch
        {
            "char" or "nchar" or "varchar" or "nvarchar" or "text" or "ntext" or "sysname" or "xml" =>
                args is null or "max" ? (name is "char" or "nchar" ? "CHAR(1)" : args == "max" ? "CHAR" : "CHAR(30)") : $"CHAR({args})",
            "int" or "integer" or "bigint" or "smallint" or "tinyint" => "SIGNED",
            "bit" => "UNSIGNED",
            "decimal" or "numeric" or "dec" => args != null ? $"DECIMAL({args})" : "DECIMAL(18,0)",
            "money" or "smallmoney" => "DECIMAL(19,4)",
            "float" or "real" => "DOUBLE",
            "date" => "DATE",
            "time" => "TIME",
            "datetime" or "smalldatetime" => "DATETIME(3)",
            "datetime2" or "datetimeoffset" => "DATETIME(6)",
            "uniqueidentifier" => "CHAR(36)",
            "binary" or "varbinary" or "image" => "BINARY",
            _ => throw new NotSupportedException($"CAST to {name}")
        };
    }

    private static bool IsCharType(List<Tok> t)
    {
        var name = (t[0].Kind == K.Name ? t[0].Parts![^1] : t[0].Text).ToLowerInvariant();
        return name is "char" or "nchar" or "varchar" or "nvarchar";
    }

    private static readonly Dictionary<string, string> DateParts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["year"] = "YEAR", ["yy"] = "YEAR", ["yyyy"] = "YEAR",
        ["quarter"] = "QUARTER", ["qq"] = "QUARTER", ["q"] = "QUARTER",
        ["month"] = "MONTH", ["mm"] = "MONTH", ["m"] = "MONTH",
        ["dayofyear"] = "DAY", ["dy"] = "DAY", ["y"] = "DAY",
        ["day"] = "DAY", ["dd"] = "DAY", ["d"] = "DAY",
        ["week"] = "WEEK", ["wk"] = "WEEK", ["ww"] = "WEEK",
        ["weekday"] = "WEEKDAY", ["dw"] = "WEEKDAY", ["w"] = "WEEKDAY",
        ["hour"] = "HOUR", ["hh"] = "HOUR",
        ["minute"] = "MINUTE", ["mi"] = "MINUTE", ["n"] = "MINUTE",
        ["second"] = "SECOND", ["ss"] = "SECOND", ["s"] = "SECOND",
        ["millisecond"] = "MILLISECOND", ["ms"] = "MILLISECOND",
        ["microsecond"] = "MICROSECOND", ["mcs"] = "MICROSECOND",
    };

    private static string DatePart(List<Tok> arg)
    {
        var text = arg.Count == 1 ? (arg[0].Kind == K.Str ? arg[0].Text : arg[0].ToString()) : "";
        return DateParts.TryGetValue(text, out var p) ? p : throw new NotSupportedException($"the date part '{text}'");
    }

    private static readonly Dictionary<int, string> DateStyles = new()
    {
        [23] = "%Y-%m-%d", [120] = "%Y-%m-%d %H:%i:%s", [20] = "%Y-%m-%d %H:%i:%s", [121] = "%Y-%m-%d %H:%i:%s.%f", [21] = "%Y-%m-%d %H:%i:%s.%f",
        [126] = "%Y-%m-%dT%H:%i:%s.%f", [127] = "%Y-%m-%dT%H:%i:%s.%f", [112] = "%Y%m%d", [12] = "%y%m%d", [101] = "%m/%d/%Y", [1] = "%m/%d/%y",
        [103] = "%d/%m/%Y", [3] = "%d/%m/%y", [104] = "%d.%m.%Y", [4] = "%d.%m.%y", [105] = "%d-%m-%Y", [5] = "%d-%m-%y", [102] = "%Y.%m.%d",
        [2] = "%y.%m.%d", [108] = "%H:%i:%s", [8] = "%H:%i:%s", [110] = "%m-%d-%Y", [10] = "%m-%d-%y", [111] = "%Y/%m/%d", [11] = "%y/%m/%d",
        [106] = "%d %b %Y", [107] = "%b %d, %Y", [114] = "%H:%i:%s.%f",
    };

    private static readonly HashSet<string> Unsupported = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATINDEX", "FORMAT", "STR", "OBJECT_ID", "OBJECT_NAME", "OPENQUERY", "OPENROWSET", "OPENXML", "OPENJSON", "ERROR_MESSAGE",
        "ERROR_NUMBER", "ERROR_LINE", "ERROR_SEVERITY", "ERROR_STATE", "ERROR_PROCEDURE", "CHECKSUM", "BINARY_CHECKSUM", "NEWSEQUENTIALID",
        "HASHBYTES", "SOUNDEX_DIFFERENCE", "DIFFERENCE", "TRANSLATE", "STRING_SPLIT", "GREATEST_N", "SCHEMA_NAME", "TYPE_NAME", "COL_LENGTH",
        "XACT_STATE", "PARSENAME", "QUOTENAME", "FILEPROPERTY", "SERVERPROPERTY", "DATABASEPROPERTYEX", "CONTAINS", "FREETEXT", "SESSION_CONTEXT",
        "TODATETIMEOFFSET", "SWITCHOFFSET", "DATEFROMPARTS", "DATETIMEFROMPARTS", "TIMEFROMPARTS", "PARSE", "TRY_PARSE", "JSON_MODIFY"
    };

    private static readonly HashSet<string> StringFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONCAT", "CONCAT_WS", "LEFT", "RIGHT", "SUBSTRING", "UPPER", "LOWER", "LTRIM", "RTRIM", "TRIM", "REPLACE", "REPEAT", "SPACE",
        "INSERT", "CHAR", "UUID", "DATE_FORMAT", "MONTHNAME", "DAYNAME", "GROUP_CONCAT", "REVERSE", "LPAD", "RPAD", "CURRENT_USER", "DATABASE"
    };

    // ------------------------------------------------------------------ expressions

    /// <summary>Translates an expression / query fragment token by token.</summary>
    private List<Tok> TranslateExpr(List<Tok> input, Body? body)
    {
        var t = RemoveHints(input);
        var o = new List<Tok>();
        // TOP n → LIMIT n at the end of the same SELECT (tracked per parenthesis depth)
        var pendingLimit = new Dictionary<int, List<Tok>>();
        var depth = 0;
        for (var i = 0; i < t.Count; i++)
        {
            var x = t[i];
            if (x.IsSym("("))
            {
                depth++;
                o.Add(x);
                continue;
            }
            if (x.IsSym(")"))
            {
                if (pendingLimit.Remove(depth, out var lim)) { o.Add(Tok.W("LIMIT")); o.AddRange(lim); }
                depth--;
                o.Add(x);
                continue;
            }
            if (x.Kind == K.Word)
            {
                switch (x.Up)
                {
                    case "TOP":
                    {
                        var j = i + 1;
                        List<Tok> count;
                        if (t[j].IsSym("(")) { var c = MatchParen(t, j); count = t.GetRange(j + 1, c - j - 1); j = c + 1; }
                        else { count = [t[j]]; j++; }
                        if (j < t.Count && t[j].Is("PERCENT")) throw new NotSupportedException("TOP ... PERCENT");
                        if (j + 1 < t.Count && t[j].Is("WITH") && t[j + 1].Is("TIES")) throw new NotSupportedException("TOP ... WITH TIES");
                        if (count.Count != 1 || count[0].Kind is not (K.Num or K.Var)) throw new NotSupportedException("TOP with an expression");
                        if (t.Skip(j).Any(z => z.Is("UNION") || z.Is("EXCEPT") || z.Is("INTERSECT")) && depth == 0)
                            throw new NotSupportedException("TOP in a UNION");
                        pendingLimit[depth] = TranslateExpr(count, body);
                        i = j - 1;
                        continue;
                    }
                    case "OFFSET":
                    {
                        // OFFSET x ROWS [FETCH NEXT y ROWS ONLY] → LIMIT y OFFSET x
                        var j = i + 1;
                        var off = new List<Tok>();
                        while (j < t.Count && !(t[j].Is("ROWS") || t[j].Is("ROW"))) off.Add(t[j++]);
                        j++;
                        var fetch = new List<Tok>();
                        if (j < t.Count && t[j].Is("FETCH"))
                        {
                            j += 2; // FETCH NEXT|FIRST
                            while (j < t.Count && !(t[j].Is("ROWS") || t[j].Is("ROW"))) fetch.Add(t[j++]);
                            j += 2; // ROWS ONLY
                        }
                        o.Add(Tok.W("LIMIT"));
                        o.AddRange(fetch.Count > 0 ? TranslateExpr(fetch, body) : [Tok.Raw("18446744073709551615")]);
                        o.Add(Tok.W("OFFSET"));
                        o.AddRange(TranslateExpr(off, body));
                        i = j - 1;
                        continue;
                    }
                    case "COLLATE":
                        i++; // collation names differ between engines
                        continue;
                    case "UNION" or "EXCEPT" or "INTERSECT":
                        if (pendingLimit.ContainsKey(depth)) throw new NotSupportedException("TOP in a UNION");
                        break;
                    case "APPLY":
                        throw new NotSupportedException("CROSS/OUTER APPLY");
                    case "PIVOT" or "UNPIVOT":
                        throw new NotSupportedException(x.Up);
                    case "FOR" when i + 1 < t.Count && (t[i + 1].Is("XML") || t[i + 1].Is("JSON")):
                        throw new NotSupportedException("FOR " + t[i + 1].Up);
                    case "OPTION" when i + 1 < t.Count && t[i + 1].IsSym("("):
                        i = MatchParen(t, i + 1); // query hints
                        continue;
                    case "CURRENT_TIMESTAMP":
                        o.Add(Tok.Raw("CURRENT_TIMESTAMP"));
                        continue;
                }
                // function call
                if (i + 1 < t.Count && t[i + 1].IsSym("("))
                {
                    var close = MatchParen(t, i + 1);
                    var args = SplitTopLevel(t.GetRange(i + 2, close - i - 2), ",");
                    if (args.Count == 1 && args[0].Count == 0) args.Clear();
                    o.AddRange(TranslateFunction(x.Text, args, t.GetRange(i + 2, close - i - 2), body));
                    i = close;
                    continue;
                }
            }
            if (x.Kind == K.Name && i + 1 < t.Count && t[i + 1].IsSym("(") && x.Parts!.Count >= 2)
            {
                // user function dbo.f(...)
                var close = MatchParen(t, i + 1);
                var args = SplitTopLevel(t.GetRange(i + 2, close - i - 2), ",");
                if (args.Count == 1 && args[0].Count == 0) args.Clear();
                o.Add(Tok.Raw(RenderName(x)));
                o.Add(Tok.Sym("("));
                AppendArgs(o, args.Select(a => TranslateExpr(a, body)));
                o.Add(Tok.Sym(")"));
                i = close;
                continue;
            }
            if (x.Kind == K.Var)
            {
                o.Add(Tok.Raw(TranslateVariable(x.Text, body)));
                continue;
            }
            if (x.IsSym("!<")) { o.Add(Tok.Sym(">=")); continue; }
            if (x.IsSym("!>")) { o.Add(Tok.Sym("<=")); continue; }
            if (x.IsSym("::")) throw new NotSupportedException("the :: syntax");
            o.Add(x);
        }
        foreach (var lim in pendingLimit.OrderByDescending(p => p.Key)) { o.Add(Tok.W("LIMIT")); o.AddRange(lim.Value); }
        return ConvertConcat(o, body);
    }

    private static string TranslateVariable(string v, Body? body)
    {
        switch (v.ToUpperInvariant())
        {
            case "@@IDENTITY": return "LAST_INSERT_ID()";
            case "@@ROWCOUNT": return "ROW_COUNT()";
            case "@@VERSION": return "VERSION()";
            case "@@SERVERNAME": return "@@hostname";
            case "@@SPID": return "CONNECTION_ID()";
            case "@@FETCH_STATUS": throw new NotSupportedException("cursors");
        }
        if (v.StartsWith("@@", StringComparison.Ordinal)) throw new NotSupportedException($"the system variable {v}");
        if (body == null) throw new NotSupportedException($"the variable {v} in a view");
        return Quote(body.Var(v).Name);
    }

    /// <summary>Removes table hints: WITH (NOLOCK), (NOLOCK), WITH (INDEX(x), READPAST) ...</summary>
    private static List<Tok> RemoveHints(List<Tok> t)
    {
        var o = new List<Tok>(t.Count);
        for (var i = 0; i < t.Count; i++)
        {
            var withHint = t[i].Is("WITH") && i + 1 < t.Count && t[i + 1].IsSym("(") && IsHintGroup(t, i + 1);
            if (withHint) { i = MatchParen(t, i + 1); continue; }
            if (t[i].IsSym("(") && i > 0 && t[i - 1].Kind is K.Name or K.Word && IsHintGroup(t, i) && t[i + 1].Up == "NOLOCK")
            {
                i = MatchParen(t, i);
                continue;
            }
            o.Add(t[i]);
        }
        return o;
    }

    private static readonly HashSet<string> Hints = new(StringComparer.OrdinalIgnoreCase)
    {
        "NOLOCK", "READUNCOMMITTED", "READCOMMITTED", "REPEATABLEREAD", "SERIALIZABLE", "ROWLOCK", "PAGLOCK", "TABLOCK", "TABLOCKX",
        "UPDLOCK", "XLOCK", "HOLDLOCK", "READPAST", "NOWAIT", "INDEX", "FORCESEEK", "FORCESCAN", "NOEXPAND", "READCOMMITTEDLOCK", "SNAPSHOT"
    };

    private static bool IsHintGroup(List<Tok> t, int open)
    {
        var close = MatchParen(t, open);
        if (close == open + 1) return false;
        var depth = 0;
        for (var k = open + 1; k < close; k++)
        {
            if (t[k].IsSym("(")) { depth++; continue; }
            if (t[k].IsSym(")")) { depth--; continue; }
            if (depth > 0 || t[k].IsSym(",")) continue;
            if (!(t[k].Kind == K.Word && Hints.Contains(t[k].Text))) return false;
        }
        return true;
    }

    private static void AppendArgs(List<Tok> o, IEnumerable<List<Tok>> args)
    {
        var first = true;
        foreach (var a in args)
        {
            if (!first) o.Add(Tok.Sym(","));
            o.AddRange(a);
            first = false;
        }
    }

    private List<Tok> Call(string name, params List<Tok>[] args)
    {
        var o = new List<Tok> { Tok.Raw(name), Tok.Sym("(") };
        AppendArgs(o, args);
        o.Add(Tok.Sym(")"));
        return o;
    }

    private List<Tok> TranslateFunction(string name, List<List<Tok>> rawArgs, List<Tok> rawInner, Body? body)
    {
        var up = name.ToUpperInvariant();
        if (Unsupported.Contains(up)) throw new NotSupportedException($"the function {up}");
        List<Tok> A(int i) => TranslateExpr(rawArgs[i], body);
        List<Tok>[] All() => rawArgs.Select(a => TranslateExpr(a, body)).ToArray();
        switch (up)
        {
            case "GETDATE" or "SYSDATETIME" or "SYSDATETIMEOFFSET" or "CURRENT_TIMESTAMP": return Call("NOW");
            case "GETUTCDATE" or "SYSUTCDATETIME": return Call("UTC_TIMESTAMP");
            case "NEWID": return Call("UUID");
            case "ISNULL": return Call("IFNULL", All());
            case "IIF": return Call("IF", All());
            case "LEN": return Call("CHAR_LENGTH", Call("RTRIM", A(0)));
            case "DATALENGTH": return Call("LENGTH", All());
            case "CHARINDEX": return Call("LOCATE", All());
            case "REPLICATE": return Call("REPEAT", All());
            case "STUFF": return Call("INSERT", All());
            case "SCOPE_IDENTITY" or "IDENT_CURRENT": return Call("LAST_INSERT_ID");
            case "SQUARE": return Call("POW", A(0), [new Tok { Kind = K.Num, Text = "2" }]);
            case "UNICODE": return Call("ORD", All());
            case "NCHAR": return Call("CHAR", All());
            case "ATN2": return Call("ATAN2", All());
            case "COUNT_BIG": return Call("COUNT", rawArgs.Count == 1 && rawArgs[0] is [{ Kind: K.Sym, Text: "*" }] ? [[Tok.Sym("*")]] : All());
            case "DB_NAME": return Call("DATABASE");
            case "SUSER_SNAME" or "SUSER_NAME" or "USER_NAME" or "SYSTEM_USER" or "ORIGINAL_LOGIN": return Call("CURRENT_USER");
            case "LOG" when rawArgs.Count == 2: return Call("LOG", A(1), A(0));
            case "EOMONTH" when rawArgs.Count == 1: return Call("LAST_DAY", A(0));
            case "EOMONTH": throw new NotSupportedException("EOMONTH with a month offset");
            case "CHOOSE": return Call("ELT", All());
            case "ROUND" when rawArgs.Count == 3: return Call("TRUNCATE", A(0), A(1));
            case "STRING_AGG":
            {
                var o = new List<Tok> { Tok.Raw("GROUP_CONCAT"), Tok.Sym("(") };
                o.AddRange(A(0));
                o.Add(Tok.W("SEPARATOR"));
                o.AddRange(A(1));
                o.Add(Tok.Sym(")"));
                return o;
            }
            case "DATEADD":
            {
                var part = DatePart(rawArgs[0]);
                var n = A(1);
                if (part == "MILLISECOND") { part = "MICROSECOND"; n = [Tok.Sym("("), .. n, Tok.Sym(")"), Tok.Sym("*"), new Tok { Kind = K.Num, Text = "1000" }]; }
                if (part == "WEEKDAY") part = "DAY";
                var o = new List<Tok> { Tok.Raw("DATE_ADD"), Tok.Sym("(") };
                o.AddRange(A(2));
                o.Add(Tok.Sym(","));
                o.Add(Tok.W("INTERVAL"));
                o.Add(Tok.Sym("("));
                o.AddRange(n);
                o.Add(Tok.Sym(")"));
                o.Add(Tok.W(part));
                o.Add(Tok.Sym(")"));
                return o;
            }
            case "DATEDIFF" or "DATEDIFF_BIG":
            {
                var part = DatePart(rawArgs[0]);
                // T-SQL counts boundaries crossed; for days that is DATEDIFF(end, start) in MySQL.
                if (part == "DAY") return Call("DATEDIFF", A(2), A(1));
                if (part == "YEAR") return [Tok.Raw("YEAR"), Tok.Sym("("), .. A(2), Tok.Sym(")"), Tok.Sym("-"), Tok.Raw("YEAR"), Tok.Sym("("), .. A(1), Tok.Sym(")")];
                if (part == "MILLISECOND") part = "MICROSECOND";
                var o = new List<Tok> { Tok.Raw("TIMESTAMPDIFF"), Tok.Sym("("), Tok.W(part), Tok.Sym(",") };
                o.AddRange(A(1));
                o.Add(Tok.Sym(","));
                o.AddRange(A(2));
                o.Add(Tok.Sym(")"));
                if (rawArgs[0][0].Text.Equals("millisecond", StringComparison.OrdinalIgnoreCase) || rawArgs[0][0].Text.Equals("ms", StringComparison.OrdinalIgnoreCase))
                    o = [Tok.Raw("FLOOR"), Tok.Sym("("), .. o, Tok.Sym("/"), new Tok { Kind = K.Num, Text = "1000" }, Tok.Sym(")")];
                return o;
            }
            case "DATEPART":
            {
                var part = DatePart(rawArgs[0]);
                if (part == "WEEKDAY") return Call("DAYOFWEEK", A(1));
                if (part == "DAY" && rawArgs[0][0].Text.ToLowerInvariant() is "dayofyear" or "dy" or "y") return Call("DAYOFYEAR", A(1));
                if (part == "MILLISECOND") return [Tok.Raw("FLOOR"), Tok.Sym("("), Tok.Raw("MICROSECOND"), Tok.Sym("("), .. A(1), Tok.Sym(")"), Tok.Sym("/"), new Tok { Kind = K.Num, Text = "1000" }, Tok.Sym(")")];
                return [Tok.Raw("EXTRACT"), Tok.Sym("("), Tok.W(part), Tok.W("FROM"), .. A(1), Tok.Sym(")")];
            }
            case "DATENAME":
            {
                var part = DatePart(rawArgs[0]);
                if (part == "MONTH") return Call("MONTHNAME", A(1));
                if (part == "WEEKDAY") return Call("DAYNAME", A(1));
                return Call("CAST", [Tok.Raw("EXTRACT"), Tok.Sym("("), Tok.W(part), Tok.W("FROM"), .. A(1), Tok.Sym(")"), Tok.W("AS"), Tok.Raw("CHAR")]);
            }
            case "CAST" or "TRY_CAST":
            {
                // CAST(expr AS type)
                var asIndex = -1;
                var depth = 0;
                for (var k = 0; k < rawInner.Count; k++)
                {
                    if (rawInner[k].IsSym("(")) depth++;
                    else if (rawInner[k].IsSym(")")) depth--;
                    else if (depth == 0 && rawInner[k].Is("AS")) asIndex = k;
                }
                if (asIndex < 0) throw new FormatException("CAST without AS");
                var expr = TranslateExpr(rawInner.GetRange(0, asIndex), body);
                var type = CastType(rawInner.Skip(asIndex + 1).ToList());
                return [Tok.Raw("CAST"), Tok.Sym("("), .. expr, Tok.W("AS"), Tok.Raw(type), Tok.Sym(")")];
            }
            case "CONVERT" or "TRY_CONVERT":
            {
                var typeTokens = rawArgs[0];
                var expr = A(1);
                if (rawArgs.Count == 3 && rawArgs[2] is [{ Kind: K.Num } style] && int.TryParse(style.Text, out var st) && DateStyles.TryGetValue(st, out var fmt))
                {
                    var typeName = (typeTokens[0].Kind == K.Name ? typeTokens[0].Parts![^1] : typeTokens[0].Text).ToLowerInvariant();
                    if (IsCharType(typeTokens))
                    {
                        var f = Call("DATE_FORMAT", expr, [Tok.S(fmt)]);
                        var len = typeTokens.Count > 2 && typeTokens[1].IsSym("(") && int.TryParse(typeTokens[2].Text, out var l) ? l : (int?)null;
                        return len != null ? Call("LEFT", f, [new Tok { Kind = K.Num, Text = len.Value.ToString(CultureInfo.InvariantCulture) }]) : f;
                    }
                    if (typeName is "date" or "datetime" or "datetime2" or "smalldatetime")
                    {
                        var parsed = Call("STR_TO_DATE", expr, [Tok.S(fmt)]);
                        return typeName == "date" ? Call("DATE", parsed) : parsed;
                    }
                }
                return [Tok.Raw("CAST"), Tok.Sym("("), .. expr, Tok.W("AS"), Tok.Raw(CastType(typeTokens)), Tok.Sym(")")];
            }
        }
        // same name in MySQL (COUNT, SUM, UPPER, SUBSTRING, COALESCE, ABS, ROUND, YEAR ...) or keyword followed by (
        var output = new List<Tok> { new() { Kind = K.Word, Text = name } };
        output.Add(Tok.Sym("("));
        if (up is "EXISTS" or "IN" or "VALUES" or "OVER" or "AS" || IsKeywordBeforeParen(up))
            output.AddRange(TranslateExpr(rawInner, body));
        else
            AppendArgs(output, rawArgs.Select(a => TranslateExpr(a, body)));
        output.Add(Tok.Sym(")"));
        return output;
    }

    private static readonly HashSet<string> KeywordsBeforeParen = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "ON", "JOIN", "THEN", "ELSE", "WHEN", "INTO", "IF", "WHILE", "RETURN", "UNION",
        "ALL", "ANY", "SOME", "BY", "CASE", "SET", "TABLE", "KEY", "REFERENCES", "CHECK", "DEFAULT", "LIKE", "BETWEEN", "IS", "HAVING",
        "OUTPUT", "PARTITION", "WITH", "DISTINCT", "LIMIT", "OFFSET", "INTERVAL", "USING", "EXCEPT", "INTERSECT", "UPDATE", "DELETE", "INSERT"
    };

    private static bool IsKeywordBeforeParen(string up) => KeywordsBeforeParen.Contains(up);

    // ------------------------------------------------------------------ string concatenation

    /// <summary>a + 'x' + b → CONCAT(a, 'x', b) when one of the operands is text (MySQL "+" always adds numbers).</summary>
    private List<Tok> ConvertConcat(List<Tok> t, Body? body)
    {
        if (!t.Any(x => x.IsSym("+"))) return t;
        var o = new List<Tok>();
        var i = 0;
        while (i < t.Count)
        {
            var start = i;
            var end = TermEnd(t, i);
            if (end < 0 || end >= t.Count || !t[end].IsSym("+") || (start > 0 && IsOperator(t[start - 1])))
            {
                o.Add(t[i]);
                i++;
                continue;
            }
            var terms = new List<List<Tok>> { t.GetRange(start, end - start) };
            var j = end;
            while (j < t.Count && t[j].IsSym("+"))
            {
                var e = TermEnd(t, j + 1);
                if (e < 0) break;
                terms.Add(t.GetRange(j + 1, e - j - 1));
                j = e;
            }
            var chainEndsCleanly = j >= t.Count || !IsOperator(t[j]);
            if (terms.Count >= 2 && chainEndsCleanly && terms.Any(x => IsTextTerm(x, body)))
            {
                o.Add(Tok.Raw("CONCAT"));
                o.Add(Tok.Sym("("));
                AppendArgs(o, terms);
                o.Add(Tok.Sym(")"));
                i = j;
                continue;
            }
            o.AddRange(t.GetRange(start, j - start));
            i = j;
        }
        return o;
    }

    private static bool IsOperator(Tok t) => t.Kind == K.Sym && t.Text is "*" or "/" or "%" or "-" or "&" or "|" or "^";

    /// <summary>End (exclusive) of the operand starting at i, or -1.</summary>
    private static int TermEnd(List<Tok> t, int i)
    {
        if (i >= t.Count) return -1;
        var x = t[i];
        if (x.IsSym("(")) return MatchParen(t, i) + 1;
        if (x.Is("CASE"))
        {
            var depth = 0;
            for (var k = i; k < t.Count; k++)
            {
                if (t[k].Is("CASE")) depth++;
                else if (t[k].Is("END") && --depth == 0) return k + 1;
            }
            return -1;
        }
        if (x.Kind is K.Str or K.Num or K.Name || (x.Kind == K.Word && !KeywordsBeforeParen.Contains(x.Text) && !x.Is("AS") && !x.Is("NULL") && !x.Is("END")))
        {
            if (i + 1 < t.Count && t[i + 1].IsSym("(") && x.Kind is K.Word or K.Name) return MatchParen(t, i + 1) + 1;
            return i + 1;
        }
        return -1;
    }

    private bool IsTextTerm(List<Tok> term, Body? body)
    {
        if (term.Count == 0) return false;
        var x = term[0];
        if (x.Kind == K.Str) return true;
        if (term.Count >= 2 && term[1].IsSym("(") && x.Kind == K.Word)
        {
            if (StringFunctions.Contains(x.Text)) return true;
            if (x.Is("CAST") && term.Count >= 4 && term[^2].Kind == K.Word && term[^2].Text.StartsWith("CHAR", StringComparison.OrdinalIgnoreCase)) return true;
            if (x.Is("IFNULL") || x.Is("COALESCE")) return IsTextTerm(TermArgs(term)[0], body) || TermArgs(term).Skip(1).Any(a => IsTextTerm(a, body));
        }
        if (x.IsSym("(") && term.Count > 2) return IsTextTerm(term.GetRange(1, term.Count - 2), body);
        if (term.Count == 1 && x.Kind == K.Name) return _stringColumns.Contains(x.Parts![^1]);
        if (term.Count == 1 && x.Kind == K.Word && x.Text.StartsWith('`')) return body?.IsTextVarRendered(x.Text) ?? false;
        if (term.Count == 1 && x.Kind == K.Word) return _stringColumns.Contains(x.Text);
        return false;
    }

    private static List<List<Tok>> TermArgs(List<Tok> call) => SplitTopLevel(call.GetRange(2, call.Count - 3), ",");

    // ------------------------------------------------------------------ rendering

    private string RenderName(Tok t)
    {
        if (t.Kind == K.Word) return t.Text.StartsWith('#') ? Quote("tmp_" + t.Text.TrimStart('#')) : Quote(t.Text);
        var parts = t.Parts!.ToList();
        while (parts.Count > 1 && _schemas.Contains(parts[0]) && parts[1] != "*") parts.RemoveAt(0);
        if (parts.Count > 1 && parts[0].Length == 0) parts.RemoveAt(0);
        if (parts.Count >= 3)
        {
            // database.schema.table: keep database.table
            if (parts.Count == 3 && _schemas.Contains(parts[1])) parts.RemoveAt(1);
            else if (parts.Count == 3 && parts[1].Length == 0) parts.RemoveAt(1);
        }
        if (parts.Count >= 4) throw new NotSupportedException("names on linked servers");
        return string.Join(".", parts.Select(p => p == "*" ? "*" : Quote(p.StartsWith('#') ? "tmp_" + p.TrimStart('#') : p)));
    }

    private static string EscapeString(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "''") + "'";

    private static readonly HashSet<string> NewLineKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "LIMIT"
    };

    private static readonly HashSet<string> JoinStarts = new(StringComparer.OrdinalIgnoreCase) { "LEFT", "RIGHT", "INNER", "FULL", "CROSS", "JOIN" };

    private string Render(List<Tok> t, bool pretty = false, string indent = "")
    {
        var sb = new StringBuilder();
        var depth = 0;
        Tok? prev = null;
        foreach (var x in t)
        {
            string text = x.Kind switch
            {
                K.Name => x.Parts!.Count == 1 && x.Parts[0] == "*" ? "*" : RenderName(x),
                K.Str => EscapeString(x.Text),
                K.Word when x.Text.StartsWith('#') => Quote("tmp_" + x.Text.TrimStart('#')),
                _ => x.Text
            };
            var newline = pretty && depth == 0 && x.Kind == K.Word && prev != null
                          && (NewLineKeywords.Contains(x.Text) || (JoinStarts.Contains(x.Text) && !(prev.Kind == K.Word && JoinStarts.Contains(prev.Text)) && !prev.Is("OUTER")));
            if (prev != null)
            {
                if (newline) sb.Append('\n').Append(indent).Append("  ");
                else if (NeedsSpace(prev, x)) sb.Append(' ');
            }
            sb.Append(text);
            if (x.IsSym("(")) depth++;
            else if (x.IsSym(")")) depth--;
            prev = x;
        }
        return sb.ToString();
    }

    private static bool NeedsSpace(Tok prev, Tok x)
    {
        if (x.IsSym(",") || x.IsSym(")") || x.IsSym(";") || x.IsSym(".")) return false;
        if (prev.IsSym("(") || prev.IsSym(".")) return false;
        if (x.IsSym("("))
        {
            // no space between a function name and "(" (MySQL treats "COUNT (" as a column name)
            if (prev.Kind == K.Word && !KeywordsBeforeParen.Contains(prev.Text) && !prev.Is("AS") && !prev.Is("IN") && !prev.Is("EXISTS")
                && !prev.Is("VALUES") && !prev.Is("OVER") && !prev.Is("NOT")) return false;
            if (prev.Kind == K.Name) return false;
        }
        return true;
    }
}
