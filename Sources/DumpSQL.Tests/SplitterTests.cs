using DumpSQL.Core.Sql;

namespace DumpSQL.Tests;

public class SplitterTests
{
    [Fact]
    public void Utf8ByteOrderMark_IsSkipped()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes("SET NAMES utf8mb4;\nINSERT INTO t VALUES ('é');\n")).ToArray();
        var sp = new SqlStatementSplitter(new MemoryStream(bytes), ScriptDialect.MySql);
        var first = sp.Next()!.Value;
        Assert.Equal("SET NAMES utf8mb4", first.Text.Trim());
        Assert.Equal("INSERT INTO t VALUES ('é')", sp.Next()!.Value.Text.Trim());
        Assert.Null(sp.Next());
        Assert.Equal(bytes.Length, sp.Position);
    }

    [Fact]
    public void MySql_ExecutableComments_AreStatements()
    {
        // header of a HeidiSQL / mysqldump file: the /*!nnnnn … */ lines are run by the server, not comments
        const string sql = """
            -- Host: 127.0.0.1
            /*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;
            /*!40103 SET TIME_ZONE='+00:00' */;
            /*!40014 SET @OLD_FOREIGN_KEY_CHECKS=@@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS=0 */;
            /* only a comment */;
            INSERT INTO t VALUES (1);
            """;
        var list = SqlStatementSplitter.Split(sql, ScriptDialect.MySql).Select(x => x.Trim()).ToList();
        Assert.Equal(4, list.Count);
        Assert.Contains("SET TIME_ZONE='+00:00'", list[1]);
        Assert.Contains("FOREIGN_KEY_CHECKS=0", list[2]);
        Assert.EndsWith("INSERT INTO t VALUES (1)", list[3]);
    }

    [Fact]
    public void MySql_DelimiterQuotesAndComments()
    {
        var sql = """
            -- comment; with semicolon
            INSERT INTO a VALUES ('x;y', "q;\"r", `c;d`); # hash; comment
            INSERT INTO a VALUES ('it\'s; fine');
            DELIMITER $$
            CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END$$
            DELIMITER ;
            /* multi
               line; */ SELECT 3; SELECT 4;
            """;
        var parts = SqlStatementSplitter.Split(sql, ScriptDialect.MySql).ToList();
        Assert.Equal(5, parts.Count);
        Assert.EndsWith("`c;d`)", parts[0]);
        Assert.Contains("it\\'s; fine", parts[1]);
        Assert.StartsWith("CREATE PROCEDURE", parts[2]);
        Assert.EndsWith("END", parts[2]);
        Assert.EndsWith("SELECT 3", parts[3]);
        Assert.Equal("SELECT 4", parts[4]);
    }

    [Fact]
    public void SqlServer_GoAndProcedures()
    {
        var sql = """
            CREATE TABLE [a;b] (id int);
            INSERT INTO [a;b] VALUES (1); INSERT INTO [a;b] VALUES (2);
            GO
            CREATE PROCEDURE dbo.p AS
            BEGIN
              SELECT 1;
              SELECT 'x;y';
            END
            GO
            SELECT 5
            """;
        var parts = SqlStatementSplitter.Split(sql, ScriptDialect.SqlServer).ToList();
        Assert.Equal(5, parts.Count);
        Assert.StartsWith("CREATE PROCEDURE", parts[3]);
        Assert.Contains("SELECT 'x;y';", parts[3]);
        Assert.Equal("SELECT 5", parts[4]);
    }

    [Fact]
    public void AnsiFile_IsDetected_AndReadAsAnsi()
    {
        // saved as "ANSI" (Windows-1252): 0x92 is ’ and 0x96 is –, neither is valid UTF-8
        var ansi = new byte[] { 0x49, 0x4E, 0x53, 0x45, 0x52, 0x54, 0x20, 0x49, 0x4E, 0x54, 0x4F, 0x20, 0x74, 0x20, 0x56, 0x41, 0x4C, 0x55, 0x45,
            0x53, 0x20, 0x28, 0x27, 0x54, 0x65, 0x61, 0x63, 0x68, 0x65, 0x72, 0x92, 0x73, 0x20, 0x96, 0x20, 0x49, 0x49, 0x49, 0x27, 0x29, 0x3B, 0x0A };
        var enc = ScriptEncoding.Detect(new MemoryStream(ansi));
        Assert.False(ScriptEncoding.IsUtf8(enc));
        var sp = new SqlStatementSplitter(new MemoryStream(ansi), ScriptDialect.MySql, encoding: enc);
        Assert.Equal("INSERT INTO t VALUES ('Teacher’s – III')", sp.Next()!.Value.Text);

        // valid UTF-8 (with or without a byte order mark) stays UTF-8, also with a character cut across read buffers
        var utf8 = System.Text.Encoding.UTF8.GetBytes(new string('x', (1 << 16) - 1) + "’");
        Assert.True(ScriptEncoding.IsUtf8(ScriptEncoding.Detect(new MemoryStream(utf8))));
        Assert.True(ScriptEncoding.IsUtf8(ScriptEncoding.Detect(new MemoryStream([0xEF, 0xBB, 0xBF, 0x41]))));
    }

    [Fact]
    public void Positions_AllowResume()
    {
        var sql = "SELECT 1; SELECT 2;\nSELECT 'ü;'; SELECT 4;\n";
        var bytes = System.Text.Encoding.UTF8.GetBytes(sql);
        var sp = new SqlStatementSplitter(new MemoryStream(bytes), ScriptDialect.Generic);
        var all = new List<SqlStatement>();
        while (sp.Next() is { } s) all.Add(s);
        Assert.Equal(4, all.Count);
        // resume after the 2nd statement
        var ms = new MemoryStream(bytes);
        ms.Seek(all[1].EndPosition, SeekOrigin.Begin);
        var sp2 = new SqlStatementSplitter(ms, ScriptDialect.Generic, all[1].EndPosition);
        Assert.Equal("SELECT 'ü;'", sp2.Next()!.Value.Text);
        var last = sp2.Next()!.Value;
        Assert.Equal("SELECT 4", last.Text);
        Assert.Equal(all[3].EndPosition, last.EndPosition);
    }
}
