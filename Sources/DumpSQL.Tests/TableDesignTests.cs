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

public class TableDesignIndexTests
{
    private const string Create = """
        CREATE TABLE `c` (
          `id` int(11) NOT NULL,
          `a` int(11) DEFAULT NULL,
          `b` varchar(30) DEFAULT NULL,
          PRIMARY KEY (`id`),
          UNIQUE KEY `u` (`b`,`id`),
          KEY `ix_a` (`a`) USING BTREE COMMENT 'hi',
          KEY `ix_b` (`b`(10) DESC),
          CONSTRAINT `fk_a` FOREIGN KEY (`a`) REFERENCES `p` (`id`) ON DELETE CASCADE
        ) ENGINE=InnoDB AUTO_INCREMENT=362 DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_general_ci MAX_ROWS=1000 AVG_ROW_LENGTH=100 CHECKSUM=1 ROW_FORMAT=DYNAMIC COMMENT='x, y'
        """;

    [Fact]
    public void Parses_Indexes_ForeignKeys_Options()
    {
        var t = TableDesign.TableFromCreate("c", Create, null);
        Assert.Equal(["id", "a", "b"], t.Columns.Select(c => c.Name));
        Assert.Equal(["PRIMARY", "u", "ix_a", "ix_b"], t.Indexes.Select(i => i.Name));
        Assert.Equal(["PRIMARY", "UNIQUE", "INDEX", "INDEX"], t.Indexes.Select(i => i.Kind));
        Assert.Equal("b(10) DESC", t.Indexes[3].Columns);
        Assert.Equal("b, id", t.Indexes[1].Columns);
        Assert.Equal("USING BTREE COMMENT 'hi'", t.Indexes[2].Tail);
        var fk = Assert.Single(t.ForeignKeys);
        Assert.Equal(("fk_a", "a", "p", "id", "CASCADE", "RESTRICT"), (fk.Name, fk.Columns, fk.RefTable, fk.RefColumns, fk.OnDelete, fk.OnUpdate));
        var o = t.Options;
        Assert.Equal(("InnoDB", "utf8mb4_general_ci", "362", "100", "1000", true, "DYNAMIC"), (o.Engine, o.Collation, o.AutoIncrement, o.AvgRowLength, o.MaxRows, o.Checksum, o.RowFormat));
        Assert.Equal("x, y", t.Comment);
    }

    private static DesignTable Copy(DesignTable t) => new()
    {
        Name = t.Name, Comment = t.Comment, Columns = t.Columns.Select(c => c.Clone()).ToList(),
        Indexes = t.Indexes.Select(i => i.Clone()).ToList(), ForeignKeys = t.ForeignKeys.Select(f => f.Clone()).ToList(), Options = t.Options.Clone()
    };

    [Fact]
    public void AlterScript_IndexesForeignKeysOptions()
    {
        var before = TableDesign.TableFromCreate("c", Create, null);
        Assert.Empty(TableDesign.AlterScript("db", before, Copy(before)));

        var after = Copy(before);
        after.Indexes.RemoveAll(i => i.Name == "u");
        after.Indexes.Single(i => i.Name == "ix_b").Columns = "b(5)";
        after.Indexes.Add(new DesignIndex { Name = "ix_ab", Kind = "UNIQUE", Columns = "a, `b`" });
        after.ForeignKeys[0].OnDelete = "SET NULL";
        after.ForeignKeys.Add(new DesignForeignKey { Name = "fk_b", Columns = "b", RefTable = "other.q", RefColumns = "code" });
        after.Options.Engine = "Aria";
        after.Options.Collation = "utf8mb4_bin";
        after.Options.ConvertData = true;
        after.Options.Checksum = false;
        var sql = TableDesign.AlterScript("db", before, after, new Dictionary<string, string> { ["utf8mb4_bin"] = "utf8mb4" });
        Assert.Equal(3, sql.Count);
        Assert.Equal("ALTER TABLE `db`.`c`\n  DROP FOREIGN KEY `fk_a`", sql[0]);
        Assert.Equal("""
            ALTER TABLE `db`.`c`
              DROP INDEX `u`,
              DROP INDEX `ix_b`,
              ADD INDEX `ix_b` (`b`(5)),
              ADD UNIQUE INDEX `ix_ab` (`a`,`b`),
              ENGINE=Aria,
              CONVERT TO CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
              CHECKSUM=0
            """.Replace("\r", ""), sql[1]);
        Assert.Equal("""
            ALTER TABLE `db`.`c`
              ADD CONSTRAINT `fk_a` FOREIGN KEY (`a`) REFERENCES `p` (`id`) ON DELETE SET NULL ON UPDATE RESTRICT,
              ADD CONSTRAINT `fk_b` FOREIGN KEY (`b`) REFERENCES `other`.`q` (`code`) ON DELETE RESTRICT ON UPDATE RESTRICT
            """.Replace("\r", ""), sql[2]);
    }

    [MySqlFact]
    public async Task MariaDb_IndexesForeignKeysOptions()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        var ct = CancellationToken.None;
        await s.ExecuteAsync("DROP DATABASE IF EXISTS dsql_design2", ct);
        await s.ExecuteAsync("CREATE DATABASE dsql_design2", ct);
        await s.ExecuteAsync("USE dsql_design2", ct);
        await s.ExecuteAsync("CREATE TABLE dsql_design2.p (id INT PRIMARY KEY, code varchar(30) UNIQUE)", ct);
        await s.ExecuteAsync(Create.Replace("CREATE TABLE `c`", "CREATE TABLE dsql_design2.`c`").Replace(" AUTO_INCREMENT=362", ""), ct);

        async Task<DesignTable> Load()
        {
            await using var cmd = s.CreateCommand("SHOW CREATE TABLE dsql_design2.c");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            var create = r.GetString(1);
            await r.DisposeAsync();
            return TableDesign.TableFromCreate("c", create, null, await TableDesign.TableCollationAsync(s, "dsql_design2", "c", ct));
        }
        var before = await Load();
        var after = Copy(before);
        after.Columns.Single(c => c.Name == "b").Name = "b2";
        after.Indexes.Single(i => i.Name == "ix_b").Columns = "b2(5)";
        after.Indexes.Add(new DesignIndex { Name = "ix_ab", Kind = "INDEX", Columns = "a, b2" });
        after.ForeignKeys[0].OnDelete = "SET NULL";
        after.ForeignKeys.Add(new DesignForeignKey { Name = "fk_b", Columns = "b2", RefTable = "p", RefColumns = "code", OnUpdate = "CASCADE" });
        after.Options.Collation = "utf8mb4_bin";
        // (no CONVERT: b2 must keep the collation of p.code for fk_b)
        after.Options.RowFormat = "COMPACT";
        var (_, charsets) = await TableDesign.ServerListsAsync(s, ct);
        foreach (var sql in TableDesign.AlterScript("dsql_design2", before, after, charsets)) await s.ExecuteAsync(sql, ct);

        var now = await Load();
        Assert.Equal("b2(5)", now.Indexes.Single(i => i.Name == "ix_b").Columns);
        Assert.Equal("a, b2", now.Indexes.Single(i => i.Name == "ix_ab").Columns);
        Assert.Equal("SET NULL", now.ForeignKeys.Single(f => f.Name == "fk_a").OnDelete);
        Assert.Equal("CASCADE", now.ForeignKeys.Single(f => f.Name == "fk_b").OnUpdate);
        Assert.Equal("utf8mb4_bin", now.Options.Collation);
        Assert.Equal("COMPACT", now.Options.RowFormat);
        Assert.Empty(TableDesign.AlterScript("dsql_design2", now, Copy(now)));
        await s.ExecuteAsync("DROP DATABASE dsql_design2", ct);
    }
}
