using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;

namespace DumpSQL.Tests;

public class QueryLogTests
{
    [Fact]
    public void Lines_LookLikeHeidiSql()
    {
        Assert.Equal("UPDATE t SET a = 1;", QueryLog.Statement("  UPDATE t SET a = 1 ").Text);
        // one line without comment lines: the log must not look like a second copy of the script
        Assert.Equal("CREATE TABLE t ( id INT, v TEXT );",
            QueryLog.Statement("-- The rows it changes are kept first\n\nCREATE TABLE t (\r\n    id INT,\n    # note\n    v TEXT\n)").Text);
        Assert.Equal("/* Info: 1 row affected, 0.002 s */", QueryLog.Affected(1, TimeSpan.FromMilliseconds(2)).Text);
        Assert.Equal("/* Warning: (1265) Data truncated for column 'a' at row 1 */",
            QueryLog.Message(new ServerMessage("Warning", 1265, "Data truncated for column 'a' at row 1")).Text);
        Assert.Equal(QueryLogKind.Note, QueryLog.Message(new ServerMessage("Note", 1051, "Unknown table 'x'")).Kind);
        Assert.Equal("/* Error: bad * / x */", QueryLog.Error("bad */ x").Text); // a */ in a message cannot end the comment
        var longSql = "INSERT INTO t VALUES " + string.Join(",", Enumerable.Repeat("(1)", 2000));
        Assert.True(QueryLog.Statement(longSql).Text.Length < QueryLog.MaxStatementLength + 40);
        Assert.StartsWith("/* Done: 3 of 3 statements, 2 rows affected, 1 warning, 0 errors",
            QueryLog.Summary(3, 3, 2, 1, 0, false, TimeSpan.FromSeconds(1)).Text);
    }

    [MySqlFact]
    public async Task MariaDb_WarningsAndNotes_AreCaptured()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        using var messages = ServerMessages.Capture(s.Connection);

        async Task Run(string sql)
        {
            await using var cmd = s.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync();
        }

        await Run("CREATE DATABASE IF NOT EXISTS dsql_log_test");
        messages.Take();
        await Run("DROP TABLE IF EXISTS dsql_log_test.nothing_here");
        var note = Assert.Single(messages.Take());
        Assert.Equal(1051, note.Code);
        Assert.Equal(QueryLogKind.Note, QueryLog.Message(note).Kind);

        await Run("SET SESSION sql_mode = ''");
        await Run("CREATE TABLE dsql_log_test.t (a VARCHAR(3))");
        messages.Take();
        await Run("INSERT INTO dsql_log_test.t VALUES ('abcdef')"); // like HeidiSQL's "Data truncated for column"
        var warning = Assert.Single(messages.Take());
        Assert.Equal(1265, warning.Code);
        Assert.Contains("Data truncated", QueryLog.Message(warning).Text);
        await Run("DROP DATABASE dsql_log_test");
    }

    [MySqlFact]
    public async Task MariaDb_DatabaseSizes_ForTheSidebar()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        var sizes = await s.Provider.GetDatabaseSizesAsync(s.Connection, CancellationToken.None);
        Assert.True(sizes.TryGetValue("mysql", out var bytes) && bytes > 0);
    }
}
