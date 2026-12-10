using System.Globalization;
using System.Text;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Formats;

/// <summary>
/// Reads the INSERT statements of DumpSQL SQL chunks back into values, so a SQL backup written in one
/// dialect (e.g. SQL Server) can be restored to, or exported for, another engine (e.g. MariaDB).
/// Understands the literals DumpSQL writes: NULL, numbers, '...' / N'...' strings, 0x... / X'...' binaries.
/// Other statements (SET IDENTITY_INSERT, comments) are skipped.
/// </summary>
public static class SqlInsertParser
{
    public sealed class Result
    {
        public List<string> Columns { get; } = [];
        public List<object?[]> Rows { get; } = [];
    }

    /// <summary>Parses the statements of one chunk. All INSERTs must use the same column list.</summary>
    public static Result Parse(string sql, DbKind dialect)
    {
        var p = new Reader(sql, dialect is DbKind.MySql or DbKind.MariaDb);
        var result = new Result();
        while (true)
        {
            p.SkipSpace();
            if (p.End) break;
            if (p.TryKeyword("INSERT"))
            {
                p.ExpectKeyword("INTO");
                p.ReadQualifiedName();
                p.SkipSpace();
                p.Expect('(');
                var cols = new List<string>();
                do { p.SkipSpace(); cols.Add(p.ReadIdentifier()); p.SkipSpace(); } while (p.TryChar(','));
                p.Expect(')');
                p.ExpectKeyword("VALUES");
                if (result.Columns.Count == 0) result.Columns.AddRange(cols);
                else if (!result.Columns.SequenceEqual(cols, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("INSERT statements in one chunk use different column lists.");
                do
                {
                    p.SkipSpace();
                    p.Expect('(');
                    var row = new object?[cols.Count];
                    for (var i = 0; i < cols.Count; i++)
                    {
                        if (i > 0) { p.SkipSpace(); p.Expect(','); }
                        p.SkipSpace();
                        row[i] = p.ReadLiteral();
                    }
                    p.SkipSpace();
                    p.Expect(')');
                    result.Rows.Add(row);
                    p.SkipSpace();
                } while (p.TryChar(','));
                p.SkipSpace();
                p.TryChar(';');
            }
            else
            {
                p.SkipStatement(); // SET IDENTITY_INSERT ..., GO, etc.
            }
        }
        return result;
    }

    /// <summary>
    /// Checks that a SQL chunk holds as many rows as its "-- DumpSQL rows: N" header says
    /// (a chunk cut off while copying can still look like valid SQL up to the cut).
    /// </summary>
    public static void VerifyChunk(string sql, DbKind dialect)
    {
        const string header = "-- DumpSQL rows:";
        if (!sql.StartsWith(header, StringComparison.Ordinal)) throw new InvalidDataException("the chunk has no row count header");
        var nl = sql.IndexOf('\n');
        if (nl < 0 || !int.TryParse(sql[header.Length..nl].Trim(), out var expected)) throw new InvalidDataException("the chunk header is damaged");
        var found = Parse(sql, dialect).Rows.Count;
        if (found != expected) throw new InvalidDataException($"the chunk holds {found} of {expected} rows");
    }

    /// <summary>Parses a chunk and converts the values to the types of the table's columns.</summary>
    public static (List<ColumnInfo> columns, List<object?[]> rows) ParseTyped(string sql, DbKind dialect, TableSchema schema)
    {
        var r = Parse(sql, dialect);
        var columns = r.Columns.Select(n => schema.FindColumn(n) ?? new ColumnInfo { Name = n, Generic = GenericType.Text }).ToList();
        foreach (var row in r.Rows)
            for (var i = 0; i < row.Length; i++)
                row[i] = ConvertValue(row[i], columns[i]);
        return (columns, r.Rows);
    }

    private static object? ConvertValue(object? raw, ColumnInfo c)
    {
        if (raw is null) return null;
        // SQL Server writes binary as 0x..., MySQL writes an empty binary as ''.
        if (raw is string s && c.Generic is GenericType.Binary or GenericType.FixedBinary or GenericType.Blob && s.Length == 0) return Array.Empty<byte>();
        return Providers.ValueConverter.Convert(raw, c.Generic);
    }

    private sealed class Reader(string s, bool backslashEscapes)
    {
        private int _i;

        public bool End => _i >= s.Length;

        public void SkipSpace()
        {
            while (_i < s.Length)
            {
                var ch = s[_i];
                if (char.IsWhiteSpace(ch)) _i++;
                else if (ch == '-' && At(1) == '-' || ch == '#' && backslashEscapes)
                {
                    var nl = s.IndexOf('\n', _i);
                    _i = nl < 0 ? s.Length : nl + 1;
                }
                else if (ch == '/' && At(1) == '*')
                {
                    var e = s.IndexOf("*/", _i + 2, StringComparison.Ordinal);
                    _i = e < 0 ? s.Length : e + 2;
                }
                else break;
            }
        }

        private char At(int offset) => _i + offset < s.Length ? s[_i + offset] : '\0';

        public bool TryChar(char c)
        {
            if (At(0) != c) return false;
            _i++;
            return true;
        }

        public void Expect(char c)
        {
            if (!TryChar(c)) throw Error($"'{c}' expected");
        }

        public bool TryKeyword(string word)
        {
            if (_i + word.Length > s.Length || string.Compare(s, _i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
            var next = At(word.Length);
            if (char.IsLetterOrDigit(next) || next == '_') return false;
            _i += word.Length;
            return true;
        }

        public void ExpectKeyword(string word)
        {
            SkipSpace();
            if (!TryKeyword(word)) throw Error(word + " expected");
        }

        public void ReadQualifiedName()
        {
            do { SkipSpace(); ReadIdentifier(); SkipSpace(); } while (TryChar('.'));
        }

        public string ReadIdentifier()
        {
            var ch = At(0);
            char close = ch switch { '[' => ']', '`' => '`', '"' => '"', _ => '\0' };
            if (close != '\0')
            {
                _i++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (End) throw Error("unterminated identifier");
                    var c = s[_i++];
                    if (c == close)
                    {
                        if (At(0) == close) { sb.Append(close); _i++; continue; }
                        return sb.ToString();
                    }
                    sb.Append(c);
                }
            }
            var start = _i;
            while (_i < s.Length && (char.IsLetterOrDigit(s[_i]) || s[_i] is '_' or '$' or '@' or '#')) _i++;
            if (_i == start) throw Error("identifier expected");
            return s[start.._i];
        }

        public object? ReadLiteral()
        {
            var ch = At(0);
            if (TryKeyword("NULL")) return null;
            if (TryKeyword("TRUE")) return true;
            if (TryKeyword("FALSE")) return false;
            if (ch is 'N' or 'n' && At(1) == '\'') { _i++; return ReadString(); }
            if (ch == '\'') return ReadString();
            if (ch is 'X' or 'x' && At(1) == '\'')
            {
                _i++;
                return System.Convert.FromHexString(ReadString());
            }
            if (ch == '0' && At(1) is 'x' or 'X')
            {
                _i += 2;
                var start = _i;
                while (_i < s.Length && Uri.IsHexDigit(s[_i])) _i++;
                var hex = s[start.._i];
                return System.Convert.FromHexString(hex.Length % 2 == 1 ? "0" + hex : hex);
            }
            if (char.IsDigit(ch) || ch is '-' or '+' or '.') return ReadNumber();
            throw Error("value expected");
        }

        private string ReadString()
        {
            Expect('\'');
            var sb = new StringBuilder();
            while (true)
            {
                if (End) throw Error("unterminated string");
                var c = s[_i++];
                if (c == '\'')
                {
                    if (At(0) == '\'') { sb.Append('\''); _i++; continue; }
                    return sb.ToString();
                }
                if (c == '\\' && backslashEscapes && !End)
                {
                    var e = s[_i++];
                    sb.Append(e switch
                    {
                        '0' => "\0",
                        'n' => "\n",
                        'r' => "\r",
                        't' => "\t",
                        'b' => "\b",
                        'Z' => "\u001a",
                        '%' => "\\%",
                        '_' => "\\_",
                        _ => e.ToString()
                    });
                    continue;
                }
                sb.Append(c);
            }
        }

        private object ReadNumber()
        {
            var start = _i;
            if (At(0) is '-' or '+') _i++;
            while (_i < s.Length && char.IsDigit(s[_i])) _i++;
            var isDecimal = false;
            var isFloat = false;
            if (At(0) == '.') { isDecimal = true; _i++; while (_i < s.Length && char.IsDigit(s[_i])) _i++; }
            if (At(0) is 'e' or 'E')
            {
                isFloat = true;
                _i++;
                if (At(0) is '-' or '+') _i++;
                while (_i < s.Length && char.IsDigit(s[_i])) _i++;
            }
            var text = s[start.._i];
            if (text is "" or "-" or "+") throw Error("number expected");
            var inv = CultureInfo.InvariantCulture;
            if (isFloat) return double.Parse(text, NumberStyles.Float, inv);
            if (!isDecimal && long.TryParse(text, NumberStyles.AllowLeadingSign, inv, out var l)) return l;
            if (decimal.TryParse(text, NumberStyles.Number, inv, out var d)) return d;
            return double.Parse(text, NumberStyles.Float, inv);
        }

        /// <summary>Skips a statement that is not an INSERT (up to the next ';' or line break after GO).</summary>
        public void SkipStatement()
        {
            while (!End)
            {
                var c = s[_i];
                if (c == ';') { _i++; return; }
                if (c == '\'') { ReadString(); continue; }
                if (c == '\n') { _i++; return; }
                _i++;
            }
        }

        private InvalidDataException Error(string what)
        {
            var from = Math.Max(0, _i - 30);
            var snippet = s.Substring(from, Math.Min(60, s.Length - from)).Replace('\n', ' ');
            return new InvalidDataException($"Cannot read the SQL chunk: {what} near \"{snippet}\".");
        }
    }
}
