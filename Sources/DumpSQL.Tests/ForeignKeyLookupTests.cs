using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Tests;

public class ForeignKeyLookupTests
{
    private const string Setup = """
        CREATE TABLE student (id INT PRIMARY KEY, roll_no VARCHAR(10), name VARCHAR(50), notes TEXT);
        CREATE TABLE application (id INT PRIMARY KEY, student_id INT, FOREIGN KEY (student_id) REFERENCES student(id));
        INSERT INTO student VALUES (1, 'R1', 'Aarti Kakkar', NULL), (2, 'R2', 'Bimal 50% Rao', NULL), (3, 'R3', 'Chetan', NULL),
                                   (15, 'R15', 'Deepa', NULL), (51, 'R51', NULL, NULL);
        INSERT INTO application VALUES (100, 1);
        """;

    private static async Task<ForeignKeyLookup> LookupAsync(DbSession s, string database)
    {
        var schema = await s.Provider.GetTableSchemaAsync(s.Connection, database, new TableInfo { Name = "application" }, CancellationToken.None);
        var fk = ForeignKeyLookup.Find(schema, "student_id");
        Assert.NotNull(fk);
        Assert.Null(ForeignKeyLookup.Find(schema, "id"));
        var refSchema = await s.Provider.GetTableSchemaAsync(s.Connection, database, new TableInfo { Name = fk!.RefTable }, CancellationToken.None);
        var lookup = new ForeignKeyLookup(s.Provider, database, "student_id", fk, refSchema);
        Assert.Equal("id", lookup.KeyColumn);
        Assert.Equal("name", lookup.DisplayColumn); // "name" wins over the first text column (roll_no)
        return lookup;
    }

    private static async Task CheckAsync(DbSession s, ForeignKeyLookup lookup)
    {
        var all = await lookup.SearchAsync(s, null, null, 100, CancellationToken.None);
        Assert.Equal(5, all.Count);
        Assert.Equal("Aarti Kakkar (1)", all.First(i => i.KeyText == "1").Text);
        Assert.Equal("51", all.First(i => i.KeyText == "51").Text); // no name: the key alone

        // the current value comes first
        var pinned = await lookup.SearchAsync(s, null, 3, 100, CancellationToken.None);
        Assert.Equal("3", pinned[0].KeyText);

        // name search, case-insensitive, part of the name
        var byName = await lookup.SearchAsync(s, "kakk", null, 100, CancellationToken.None);
        Assert.Equal(["1"], byName.Select(i => i.KeyText));

        // LIKE wildcards are taken literally
        var percent = await lookup.SearchAsync(s, "50%", null, 100, CancellationToken.None);
        Assert.Equal(["2"], percent.Select(i => i.KeyText));
        Assert.Empty(await lookup.SearchAsync(s, "_", null, 100, CancellationToken.None));

        // a typed key: that row first, then names containing the digits
        var byKey = await lookup.SearchAsync(s, "15", null, 100, CancellationToken.None);
        Assert.Equal("15", byKey[0].KeyText);

        // limit
        Assert.Equal(2, (await lookup.SearchAsync(s, null, null, 2, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Sqlite_SearchesReferencedRows()
    {
        using var dir = new TempDir();
        var file = dir.File("fk.db");
        await using (var setup = await ConnectionFactory.OpenAsync(TestDb.Sqlite(file), null, CancellationToken.None))
            await setup.ExecuteAsync(Setup, CancellationToken.None);
        await using var s = await ConnectionFactory.OpenAsync(TestDb.Sqlite(file), null, CancellationToken.None);
        await CheckAsync(s, await LookupAsync(s, "main"));
    }

    [MySqlFact]
    public async Task MariaDb_SearchesReferencedRows()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        await s.ExecuteAsync("DROP DATABASE IF EXISTS dsfk; CREATE DATABASE dsfk; USE dsfk;", CancellationToken.None);
        await s.ExecuteAsync(Setup, CancellationToken.None);
        await CheckAsync(s, await LookupAsync(s, "dsfk"));
        await s.ExecuteAsync("DROP DATABASE dsfk", CancellationToken.None);
    }

    [Fact]
    public void SqlServer_UsesTop()
    {
        var schema = new TableSchema { Table = new TableInfo { Name = "student" }, Columns = [new ColumnInfo { Name = "id", Generic = GenericType.Int32 }, new ColumnInfo { Name = "full_name", Generic = GenericType.String }] };
        var fk = new ForeignKeyInfo { Columns = ["student_id"], RefSchema = "dbo", RefTable = "student", RefColumns = ["id"] };
        var lookup = new ForeignKeyLookup(DbProviders.Get(DbKind.SqlServer), "cms", "student_id", fk, schema);
        Assert.Equal("full_name", lookup.DisplayColumn);
        var (sql, prms) = lookup.BuildQuery("aa", 7, 50);
        Assert.StartsWith("SELECT TOP (50) [id], [full_name] FROM [dbo].[student] WHERE [full_name] LIKE @like ESCAPE '!'", sql);
        Assert.DoesNotContain("LIMIT", sql);
        Assert.Contains(prms, x => x.Key == "@pin" && Equals(x.Value, 7L));
    }
}
