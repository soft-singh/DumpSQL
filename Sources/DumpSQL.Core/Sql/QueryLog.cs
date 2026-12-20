using System.Data.Common;
using MySqlConnector;
using Microsoft.Data.SqlClient;

namespace DumpSQL.Core.Sql;

public enum QueryLogKind
{
    Statement,
    Info,
    Note,
    Warning,
    Error,
    Summary
}

public sealed record QueryLogLine(QueryLogKind Kind, string Text);

/// <summary>A message the server sent with a statement: a MySQL warning or note, a SQL Server PRINT or warning.</summary>
public sealed record ServerMessage(string Level, int Code, string Message);

/// <summary>
/// Collects the warnings and notes the server reports for each statement (MySqlConnector reads SHOW WARNINGS itself
/// when the server says there are some; SQL Server sends PRINT output and warnings as info messages).
/// </summary>
public sealed class ServerMessages : IDisposable
{
    private readonly DbConnection _connection;
    private readonly List<ServerMessage> _messages = [];
    private readonly object _lock = new();

    private ServerMessages(DbConnection connection)
    {
        _connection = connection;
        switch (connection)
        {
            case MySqlConnection my: my.InfoMessage += OnMySql; break;
            case SqlConnection sql: sql.InfoMessage += OnSqlServer; break;
        }
    }

    public static ServerMessages Capture(DbConnection connection) => new(connection);

    private void OnMySql(object sender, MySqlInfoMessageEventArgs e)
    {
        lock (_lock)
            foreach (var m in e.Errors) _messages.Add(new ServerMessage(m.Level, (int)m.ErrorCode, m.Message));
    }

    private void OnSqlServer(object sender, SqlInfoMessageEventArgs e)
    {
        lock (_lock)
            foreach (SqlError m in e.Errors) _messages.Add(new ServerMessage(m.Class > 0 ? "Warning" : "Note", m.Number, m.Message));
    }

    /// <summary>The messages since the last call.</summary>
    public List<ServerMessage> Take()
    {
        lock (_lock)
        {
            var list = _messages.ToList();
            _messages.Clear();
            return list;
        }
    }

    public void Dispose()
    {
        switch (_connection)
        {
            case MySqlConnection my: my.InfoMessage -= OnMySql; break;
            case SqlConnection sql: sql.InfoMessage -= OnSqlServer; break;
        }
    }
}

/// <summary>The lines of the query message log, in the style of HeidiSQL: each statement, then a comment with its result.</summary>
public static partial class QueryLog
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex WhiteSpace();

    /// <summary>Longest statement text shown in the log (a huge INSERT would make it unreadable).</summary>
    public const int MaxStatementLength = 1000;

    /// <summary>
    /// The statement on one line, without its comment lines, like HeidiSQL's log: the log lists what ran and its
    /// result, it does not repeat the script.
    /// </summary>
    public static QueryLogLine Statement(string sql)
    {
        var lines = sql.Replace("\r", "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal) && !l.StartsWith('#'));
        var text = WhiteSpace().Replace(string.Join(" ", lines), " ").Trim();
        if (text.Length == 0) text = sql.Trim(); // only comments: show them as they are
        if (text.Length > MaxStatementLength) text = text[..MaxStatementLength] + $" … ({text.Length:N0} characters)";
        if (!text.EndsWith(';')) text += ";";
        return new QueryLogLine(QueryLogKind.Statement, text);
    }

    public static QueryLogLine Affected(long rows, TimeSpan time) =>
        new(QueryLogKind.Info, $"/* Info: {rows:N0} {(rows == 1 ? "row" : "rows")} affected, {Seconds(time)} */");

    public static QueryLogLine ResultSet(int set, long rows, bool limited, TimeSpan time) =>
        new(QueryLogKind.Info, $"/* Info: result {set}: {rows:N0} {(rows == 1 ? "row" : "rows")}{(limited ? " (limit reached)" : "")}, {Seconds(time)} */");

    public static QueryLogLine Message(ServerMessage m)
    {
        var kind = m.Level.Equals("Note", StringComparison.OrdinalIgnoreCase) ? QueryLogKind.Note
            : m.Level.Equals("Error", StringComparison.OrdinalIgnoreCase) ? QueryLogKind.Error
            : QueryLogKind.Warning;
        var label = kind switch { QueryLogKind.Note => "Note", QueryLogKind.Error => "Error", _ => "Warning" };
        return new QueryLogLine(kind, $"/* {label}: {(m.Code != 0 ? $"({m.Code}) " : "")}{OneLine(m.Message)} */");
    }

    public static QueryLogLine Error(string message) => new(QueryLogKind.Error, $"/* Error: {OneLine(message)} */");

    public static QueryLogLine Summary(int done, int total, long affected, int warnings, int errors, bool stopped, TimeSpan time) =>
        new(QueryLogKind.Summary,
            $"/* {(stopped ? "Stopped" : errors > 0 ? "Stopped at an error" : "Done")}: {done:N0} of {total:N0} {(total == 1 ? "statement" : "statements")}, " +
            $"{affected:N0} rows affected, {warnings:N0} {(warnings == 1 ? "warning" : "warnings")}, {errors:N0} {(errors == 1 ? "error" : "errors")}, in {Seconds(time)} */");

    private static string Seconds(TimeSpan t) => t.TotalSeconds < 10 ? $"{t.TotalSeconds:0.000} s" : $"{t:hh\\:mm\\:ss\\.f}";

    private static string OneLine(string s) => s.Replace("*/", "* /").Replace("\r", " ").Replace("\n", " ").Trim();
}
