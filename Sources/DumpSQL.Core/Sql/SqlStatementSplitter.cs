using System.Text;
using System.Text.RegularExpressions;

namespace DumpSQL.Core.Sql;

public enum ScriptDialect
{
    Generic,
    MySql,
    SqlServer,
    Sqlite
}

/// <summary>A statement read from a script and the byte position right after it.</summary>
public readonly record struct SqlStatement(string Text, long EndPosition, string Delimiter);

/// <summary>
/// Streaming SQL script splitter working on raw UTF-8 bytes, so that the byte position
/// of every statement boundary is known exactly (used to resume huge imports).
/// Handles quotes, comments, MySQL <c>DELIMITER</c>, SQL Server <c>GO</c>, and
/// procedure/trigger bodies.
/// </summary>
public sealed partial class SqlStatementSplitter
{
    private readonly Stream _stream;
    private readonly ScriptDialect _dialect;
    private readonly byte[] _buffer = new byte[1 << 16];
    private int _bufLen, _bufPos;
    private long _position;
    private string _delimiter;
    private readonly Encoding _encoding;

    private enum State { Normal, Single, Double, Backtick, Bracket, LineComment, BlockComment }

    /// <param name="stream">Script stream positioned at <paramref name="startPosition"/>.</param>
    /// <param name="startPosition">Byte position of the stream (for reporting only).</param>
    /// <param name="encoding">The file's encoding (<see cref="ScriptEncoding.Detect(string)"/>); UTF-8 by default.
    /// Any ASCII-compatible encoding works: the splitting itself only looks at ASCII bytes.</param>
    public SqlStatementSplitter(Stream stream, ScriptDialect dialect, long startPosition = 0, string delimiter = ";", Encoding? encoding = null)
    {
        _encoding = encoding ?? Encoding.UTF8;
        _stream = stream;
        _dialect = dialect;
        _position = startPosition;
        _delimiter = string.IsNullOrEmpty(delimiter) ? ";" : delimiter;
    }

    public long Position => _position;

    public string Delimiter => _delimiter;

    public static IEnumerable<string> Split(string script, ScriptDialect dialect)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(script));
        var sp = new SqlStatementSplitter(ms, dialect);
        while (sp.Next() is { } s) yield return s.Text;
    }

    private bool _started;

    /// <summary>Reads the next line including its '\n' (null at end of stream).</summary>
    private byte[]? ReadLine()
    {
        var line = new List<byte>(256);
        while (true)
        {
            if (_bufPos >= _bufLen)
            {
                _bufLen = _stream.Read(_buffer, 0, _buffer.Length);
                _bufPos = 0;
                if (_bufLen <= 0) return line.Count > 0 ? line.ToArray() : null;
                if (!_started)
                {
                    // a UTF-8 byte order mark at the start of the file (DumpSQL, Notepad, SSMS) is not SQL
                    _started = true;
                    if (_position == 0 && _bufLen >= 3 && _buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
                    {
                        _bufPos = 3;
                        _position = 3;
                    }
                }
            }
            var idx = Array.IndexOf(_buffer, (byte)'\n', _bufPos, _bufLen - _bufPos);
            if (idx < 0)
            {
                line.AddRange(new ArraySegment<byte>(_buffer, _bufPos, _bufLen - _bufPos));
                _bufPos = _bufLen;
                continue;
            }
            line.AddRange(new ArraySegment<byte>(_buffer, _bufPos, idx - _bufPos + 1));
            _bufPos = idx + 1;
            return line.ToArray();
        }
    }

    private readonly List<byte> _current = new(4096);
    private State _state = State.Normal;
    private byte[]? _pendingLine;
    private int _pendingOffset;
    private long _pendingLineStart;
    private bool _batchMode; // inside CREATE PROCEDURE/TRIGGER... body

    /// <summary>Returns the next statement or null at the end of the script.</summary>
    public SqlStatement? Next()
    {
        while (true)
        {
            byte[] line;
            int start;
            long lineStart;
            if (_pendingLine != null)
            {
                line = _pendingLine;
                start = _pendingOffset;
                lineStart = _pendingLineStart;
                _pendingLine = null;
            }
            else
            {
                var l = ReadLine();
                if (l == null)
                {
                    var rest = Flush();
                    return rest == null ? null : new SqlStatement(rest, _position, _delimiter);
                }
                line = l;
                start = 0;
                lineStart = _position;
                _position += l.Length;

                if (_state == State.Normal && start == 0 && IsBlank(_current))
                {
                    var text = _encoding.GetString(line).Trim();
                    if (_dialect is ScriptDialect.MySql or ScriptDialect.Generic && DelimiterRegex().Match(text) is { Success: true } m)
                    {
                        _current.Clear();
                        _delimiter = m.Groups[1].Value;
                        continue;
                    }
                }
                if (_dialect == ScriptDialect.SqlServer && _state is State.Normal && GoRegex().IsMatch(_encoding.GetString(line).Trim()))
                {
                    var batch = Flush();
                    if (batch != null) return new SqlStatement(batch, _position, _delimiter);
                    continue;
                }
            }

            var stmt = Scan(line, start, lineStart);
            if (stmt != null) return stmt;
        }
    }

    private static bool IsBlank(List<byte> bytes) => bytes.All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n');

    private string? Flush()
    {
        _batchMode = false;
        var text = _encoding.GetString(_current.ToArray()).Trim();
        _current.Clear();
        _state = State.Normal;
        return IsMeaningful(text) ? text : null;
    }

    /// <summary>True when the text contains something other than comments and whitespace.</summary>
    private static bool IsMeaningful(string text)
    {
        if (text.Length == 0) return false;
        // /*!40103 SET TIME_ZONE='+00:00' */ is not a comment: MySQL/MariaDB run it (mysqldump, HeidiSQL, DumpSQL use it)
        var stripped = PlainCommentRegex().Replace(text, "").Trim();
        return stripped.Length > 0;
    }

    private SqlStatement? Scan(byte[] line, int start, long lineStart)
    {
        var delim = _encoding.GetBytes(_delimiter);
        for (var i = start; i < line.Length; i++)
        {
            var c = line[i];
            var next = i + 1 < line.Length ? line[i + 1] : (byte)0;
            switch (_state)
            {
                case State.Normal:
                    if (c == '\'') _state = State.Single;
                    else if (c == '"') _state = State.Double;
                    else if (c == '`' && _dialect is ScriptDialect.MySql or ScriptDialect.Sqlite or ScriptDialect.Generic) _state = State.Backtick;
                    else if (c == '[' && _dialect is ScriptDialect.SqlServer or ScriptDialect.Sqlite) _state = State.Bracket;
                    else if (c == '-' && next == '-') _state = State.LineComment;
                    else if (c == '#' && _dialect == ScriptDialect.MySql) _state = State.LineComment;
                    else if (c == '/' && next == '*') { _state = State.BlockComment; _current.Add(c); i++; c = next; }
                    else if (Matches(line, i, delim) && !InBody())
                    {
                        var text = _encoding.GetString(_current.ToArray()).Trim();
                        _current.Clear();
                        _batchMode = false;
                        var end = i + delim.Length;
                        if (end < line.Length)
                        {
                            _pendingLine = line;
                            _pendingOffset = end;
                            _pendingLineStart = lineStart;
                        }
                        var pos = lineStart + end;
                        if (!IsMeaningful(text)) { if (_pendingLine != null) return Scan2(); continue; }
                        return new SqlStatement(text, pos, _delimiter);
                    }
                    break;
                case State.Single:
                    if (c == '\\' && _dialect == ScriptDialect.MySql) { _current.Add(c); i++; c = next; }
                    else if (c == '\'') _state = State.Normal;
                    break;
                case State.Double:
                    if (c == '\\' && _dialect == ScriptDialect.MySql) { _current.Add(c); i++; c = next; }
                    else if (c == '"') _state = State.Normal;
                    break;
                case State.Backtick:
                    if (c == '`') _state = State.Normal;
                    break;
                case State.Bracket:
                    if (c == ']') _state = State.Normal;
                    break;
                case State.LineComment:
                    if (c == '\n') _state = State.Normal;
                    break;
                case State.BlockComment:
                    if (c == '*' && next == '/') { _current.Add(c); i++; c = next; _state = State.Normal; }
                    break;
            }
            if (i < line.Length) _current.Add(c);
        }
        if (_state == State.LineComment) _state = State.Normal;
        return null;

        SqlStatement? Scan2()
        {
            var l = _pendingLine!;
            var o = _pendingOffset;
            var ls = _pendingLineStart;
            _pendingLine = null;
            return Scan(l, o, ls);
        }
    }

    private static bool Matches(byte[] line, int i, byte[] delim)
    {
        if (i + delim.Length > line.Length) return false;
        for (var k = 0; k < delim.Length; k++)
            if (char.ToUpperInvariant((char)line[i + k]) != char.ToUpperInvariant((char)delim[k])) return false;
        return true;
    }

    /// <summary>
    /// Inside a routine/trigger body where ';' does not end the statement
    /// (SQL Server: until GO; SQLite: until END;).
    /// </summary>
    private bool InBody()
    {
        if (_delimiter != ";") return false;
        if (_dialect is not (ScriptDialect.SqlServer or ScriptDialect.Sqlite)) return false;
        if (!_batchMode)
        {
            var head = _encoding.GetString(_current.Take(400).ToArray());
            head = CommentRegex().Replace(head, " ").TrimStart();
            _batchMode = _dialect == ScriptDialect.SqlServer
                ? RoutineRegex().IsMatch(head)
                : SqliteTriggerRegex().IsMatch(head);
            if (!_batchMode) return false;
        }
        if (_dialect == ScriptDialect.Sqlite)
        {
            var tail = _encoding.GetString(_current.Skip(Math.Max(0, _current.Count - 20)).ToArray()).TrimEnd();
            return !tail.EndsWith("END", StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    [GeneratedRegex(@"^DELIMITER\s+(\S+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DelimiterRegex();

    [GeneratedRegex(@"^GO(\s+\d+)?\s*;?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GoRegex();

    [GeneratedRegex(@"(--[^\n]*|/\*.*?\*/)", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    /// <summary>Comments, but not MySQL's executable /*! … */ comments.</summary>
    [GeneratedRegex(@"(--[^\n]*|/\*(?!!).*?\*/)", RegexOptions.Singleline)]
    private static partial Regex PlainCommentRegex();

    [GeneratedRegex(@"^(CREATE|ALTER)\s+(OR\s+ALTER\s+)?(PROC|PROCEDURE|FUNCTION|TRIGGER|VIEW)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoutineRegex();

    [GeneratedRegex(@"^CREATE\s+(TEMP\s+|TEMPORARY\s+)?TRIGGER\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqliteTriggerRegex();
}
