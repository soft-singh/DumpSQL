using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Tests;

public class TableDesignTests
{
    private const string Create = """
        CREATE TABLE `t` (
          `id` bigint(20) unsigned NOT NULL AUTO_INCREMENT,
          `a` varchar(10) COLLATE utf8mb4_general_ci DEFAULT 'it''s, (x)' COMMENT 'A, b',
          `b` int(11) DEFAULT NULL,
          `c` timestamp NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
          `e` enum('x y','z') NOT NULL DEFAULT 'z',
          `d` int(11) GENERATED ALWAYS AS (`b` * 2) VIRTUAL,
          PRIMARY KEY (`id`),
          KEY `ix_b` (`b`)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4
        """;

    [Fact]
    public void Parses_ShowCreateTable_Columns()
    {
        var cols = TableDesign.FromCreateTable(Create, null);
        Assert.Equal(["id", "a", "b", "c", "e", "d"], cols.Select(c => c.Name));
        Assert.Equal("bigint(20) unsigned", cols[0].Type);
        Assert.True(cols[0].AutoIncrement);
        Assert.False(cols[0].Nullable);
        Assert.Equal("'it''s, (x)'", cols[1].Default);
        Assert.Equal("A, b", cols[1].Comment);
        Assert.Equal("utf8mb4_general_ci", cols[1].Collation);
        Assert.Equal("NULL", cols[2].Default);
        Assert.Equal("current_timestamp()", cols[3].OnUpdate);
        Assert.Equal("enum('x y','z')", cols[4].Type);
        Assert.True(cols[5].IsGenerated);
        // unchanged: the definition is reused exactly
        Assert.Equal(cols[3].OriginalDefinition, cols[3].Definition());
    }

    [Fact]
    public void AlterScript_OnlyWhatChanged()
    {
        var before = TableDesign.FromCreateTable(Create, null);
        var after = before.Select(c => c.Clone()).ToList();
        Assert.Empty(TableDesign.AlterScript("db", "t", before, after));

        // move c to the top, rename a, drop b, add n after a
        var c = after[3]; after.RemoveAt(3); after.Insert(0, c);
        after.Single(x => x.Name == "a").Name = "a2";
        after.RemoveAll(x => x.Name == "b");
        after.Insert(after.FindIndex(x => x.Name == "a2") + 1, new DesignColumn { Name = "n", Type = "int", Nullable = false, Default = "0" });
        var sql = TableDesign.AlterScript("db", "t", before, after, newName: "t2", oldComment: "", newComment: "hi");
        Assert.Equal("""
            ALTER TABLE `db`.`t`
              DROP COLUMN `b`,
              CHANGE COLUMN `c` `c` timestamp NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp() FIRST,
              CHANGE COLUMN `a` `a2` varchar(10) COLLATE utf8mb4_general_ci DEFAULT 'it''s, (x)' COMMENT 'A, b',
              ADD COLUMN `n` int NOT NULL DEFAULT 0 AFTER `a2`
            """.Replace("\r", ""), sql[0]);
        Assert.Equal("ALTER TABLE `db`.`t` COMMENT = 'hi'", sql[1]);
        Assert.Equal("RENAME TABLE `db`.`t` TO `db`.`t2`", sql[2]);

        // a changed definition is rebuilt from the fields
        var edit = before.Select(x => x.Clone()).ToList();
        edit[2].Type = "bigint";
        edit[2].Nullable = false;
        edit[2].Default = "5";
        Assert.Equal("ALTER TABLE `db`.`t`\n  CHANGE COLUMN `b` `b` bigint NOT NULL DEFAULT 5", TableDesign.AlterScript("db", "t", before, edit)[0]);
    }

    [MySqlFact]
    public async Task MariaDb_ReorderRenameAddDrop()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        var ct = CancellationToken.None;
        await s.ExecuteAsync("CREATE DATABASE IF NOT EXISTS dsql_design", ct);
        await s.ExecuteAsync("DROP TABLE IF EXISTS dsql_design.t, dsql_design.t2", ct);
        await s.ExecuteAsync(Create.Replace("CREATE TABLE `t`", "CREATE TABLE dsql_design.`t`"), ct);
        await s.ExecuteAsync("INSERT INTO dsql_design.t (a, b) VALUES ('v', 7)", ct);

        async Task<string> ShowCreate(string table)
        {
            await using var cmd = s.CreateCommand($"SHOW CREATE TABLE dsql_design.{table}");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            return r.GetString(1);
        }
        var before = TableDesign.FromCreateTable(await ShowCreate("t"), null);
        var after = before.Select(c => c.Clone()).ToList();
        var e = after.Single(x => x.Name == "e"); after.Remove(e); after.Insert(1, e);
        after.Single(x => x.Name == "a").Name = "a2";
        after.Single(x => x.Name == "a2").Comment = "new";
        after.Add(new DesignColumn { Name = "n", Type = "int", Nullable = false, Default = "3" });
        foreach (var sql in TableDesign.AlterScript("dsql_design", "t", before, after, "t2", "", "c")) await s.ExecuteAsync(sql, ct);

        var now = TableDesign.FromCreateTable(await ShowCreate("t2"), null);
        Assert.Equal(["id", "e", "a2", "b", "c", "d", "n"], now.Select(c => c.Name));
        Assert.Equal("new", now.Single(x => x.Name == "a2").Comment);
        Assert.Equal("current_timestamp()", now.Single(x => x.Name == "c").OnUpdate);
        Assert.True(now.Single(x => x.Name == "d").IsGenerated);
        await using (var cmd = s.CreateCommand("SELECT CONCAT(a2, b, d, n) FROM dsql_design.t2"))
            Assert.Equal("v7143", Convert.ToString(await cmd.ExecuteScalarAsync(ct)));
        await s.ExecuteAsync("DROP DATABASE dsql_design", ct);
    }
}
