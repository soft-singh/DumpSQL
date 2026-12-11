using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Tests;

public class DatabaseAdminTests
{
    private static ConnectionProfile Profile()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        return new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
    }

    private static async Task<long> Scalar(DbSession s, string sql)
    {
        await using var cmd = s.CreateCommand(sql);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [MySqlFact]
    public async Task Create_Rename_Drop()
    {
        await using var s = await ConnectionFactory.OpenAsync(Profile(), null, CancellationToken.None);
        foreach (var d in new[] { "dsadm_a", "dsadm_b", "dsadm_v" }) await s.ExecuteAsync($"DROP DATABASE IF EXISTS {d}", CancellationToken.None);

        await DatabaseAdmin.CreateAsync(s, "dsadm_a", CancellationToken.None);
        await s.ExecuteAsync("""
            CREATE TABLE dsadm_a.parent (id INT PRIMARY KEY, name VARCHAR(20));
            CREATE TABLE dsadm_a.child (id INT PRIMARY KEY, parent_id INT, FOREIGN KEY (parent_id) REFERENCES dsadm_a.parent(id));
            INSERT INTO dsadm_a.parent VALUES (1, 'x'), (2, 'y');
            INSERT INTO dsadm_a.child VALUES (10, 1);
            """, CancellationToken.None);

        await DatabaseAdmin.RenameAsync(s, "dsadm_a", "dsadm_b", false, CancellationToken.None);
        var dbs = await s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None);
        Assert.DoesNotContain("dsadm_a", dbs);
        Assert.Contains("dsadm_b", dbs);
        Assert.Equal(2, await Scalar(s, "SELECT COUNT(*) FROM dsadm_b.parent"));
        // the foreign key moved with the tables
        await Assert.ThrowsAnyAsync<Exception>(() => s.ExecuteAsync("INSERT INTO dsadm_b.child VALUES (11, 99)", CancellationToken.None));

        // a name that exists is refused
        await DatabaseAdmin.CreateAsync(s, "dsadm_v", CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseAdmin.RenameAsync(s, "dsadm_b", "dsadm_v", false, CancellationToken.None));

        // views cannot be moved: refused, nothing changed
        await s.ExecuteAsync("CREATE VIEW dsadm_v.v AS SELECT 1 AS x; CREATE TABLE dsadm_v.t (id INT)", CancellationToken.None);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseAdmin.RenameAsync(s, "dsadm_v", "dsadm_w", false, CancellationToken.None));
        Assert.Contains("Transfer", ex.Message);
        Assert.Equal(1, await Scalar(s, "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = 'dsadm_v' AND TABLE_NAME = 't'"));
        Assert.DoesNotContain("dsadm_w", await s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None));

        await DatabaseAdmin.DropAsync(s, "dsadm_b", false, CancellationToken.None);
        await DatabaseAdmin.DropAsync(s, "dsadm_v", false, CancellationToken.None);
        dbs = await s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None);
        Assert.DoesNotContain("dsadm_b", dbs);
        Assert.DoesNotContain("dsadm_v", dbs);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseAdmin.DropAsync(s, "mysql", false, CancellationToken.None));
    }
}
