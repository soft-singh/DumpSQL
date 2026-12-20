using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Tests;

public class UserAdminTests
{
    [Fact]
    public void Script_GrantsAndRevokesTheDifference()
    {
        var old = new PrivilegeScope(PrivilegeLevel.Database, "shop\\_db");
        old.Privileges.UnionWith(["SELECT", "INSERT"]);
        var now = old.Clone();
        now.Privileges.Remove("INSERT");
        now.Privileges.UnionWith(["UPDATE", "GRANT OPTION"]);
        var table = new PrivilegeScope(PrivilegeLevel.Table, "shop_db", "orders");
        table.Privileges.Add("SELECT");
        var sql = UserAdmin.Script(DbKind.MariaDb, new UserChange
        {
            Original = new DbUserAccount("bob", "localhost", ""),
            OriginalScopes = [new PrivilegeScope(PrivilegeLevel.Global), old],
            Name = "bob", Host = "%", Password = "it's",
            Scopes = [new PrivilegeScope(PrivilegeLevel.Global), now, table]
        });
        Assert.Equal([
            "RENAME USER 'bob'@'localhost' TO 'bob'@'%'",
            "ALTER USER 'bob'@'%' IDENTIFIED BY 'it''s'",
            "REVOKE INSERT ON `shop\\_db`.* FROM 'bob'@'%'",
            "GRANT UPDATE ON `shop\\_db`.* TO 'bob'@'%' WITH GRANT OPTION",
            "GRANT SELECT ON `shop_db`.`orders` TO 'bob'@'%'"], sql);
        Assert.Equal("ALTER USER 'bob'@'%' IDENTIFIED BY '********'", UserAdmin.HidePassword(sql[1]));
        Assert.Equal("Database: shop_db", old.DisplayName);
        Assert.Equal("phd\\_ms\\_dev", UserAdmin.EscapePattern("phd_ms_dev"));

        var mssql = UserAdmin.Script(DbKind.SqlServer, new UserChange
        {
            Name = "app", Password = "S3cret!x",
            Scopes = [new PrivilegeScope(PrivilegeLevel.Global), Db("shop", "db_datareader")]
        });
        Assert.Equal([
            "CREATE LOGIN [app] WITH PASSWORD = N'S3cret!x'",
            "USE [shop]", "CREATE USER [app] FOR LOGIN [app]", "ALTER ROLE [db_datareader] ADD MEMBER [app]"], mssql);

        static PrivilegeScope Db(string db, string role)
        {
            var s = new PrivilegeScope(PrivilegeLevel.Database, db);
            s.Privileges.Add(role);
            return s;
        }
    }

    [MySqlFact]
    public async Task MariaDb_CreateEditAndDropAUser()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        await s.ExecuteAsync("DROP USER IF EXISTS 'dsql_u1'@'localhost', 'dsql_u2'@'%'", CancellationToken.None);
        var ct = CancellationToken.None;

        var catalog = await UserAdmin.GetCatalogAsync(s, ct);
        Assert.Contains("SELECT", catalog.Database);
        Assert.Contains("CREATE USER", catalog.Global);
        Assert.DoesNotContain("CREATE USER", catalog.Database);

        var db = new PrivilegeScope(PrivilegeLevel.Database, UserAdmin.EscapePattern("dsql_db"));
        db.Privileges.UnionWith(["SELECT", "EXECUTE"]);
        var global = new PrivilegeScope(PrivilegeLevel.Global);
        global.Privileges.Add("PROCESS");
        await UserAdmin.SaveAsync(s, UserAdmin.Script(DbKind.MariaDb, new UserChange
        {
            Name = "dsql_u1", Host = "localhost", Password = "pw1", Scopes = [global, db]
        }), null, ct);

        var u1 = Assert.Single(await UserAdmin.ListAsync(s, ct), u => u.Name == "dsql_u1");
        Assert.Equal("localhost", u1.Host);
        var scopes = await UserAdmin.GetPrivilegesAsync(s, u1, ct);
        Assert.Equal(["PROCESS"], scopes.Single(x => x.Level == PrivilegeLevel.Global).Privileges);
        var loaded = scopes.Single(x => x.Level == PrivilegeLevel.Database);
        Assert.Equal("dsql\\_db", loaded.Database);
        Assert.True(loaded.Privileges.SetEquals(["SELECT", "EXECUTE"]));

        // rename, move host, drop EXECUTE, add a table privilege
        var edited = scopes.Select(x => x.Clone()).ToList();
        edited.Single(x => x.Level == PrivilegeLevel.Database).Privileges.Remove("EXECUTE");
        var table = new PrivilegeScope(PrivilegeLevel.Table, "dsql_db", "t");
        table.Privileges.Add("INSERT");
        edited.Add(table);
        await s.ExecuteAsync("CREATE DATABASE IF NOT EXISTS dsql_db", ct);
        await s.ExecuteAsync("CREATE TABLE IF NOT EXISTS dsql_db.t (id INT)", ct);
        await UserAdmin.SaveAsync(s, UserAdmin.Script(DbKind.MariaDb, new UserChange
        {
            Original = u1, OriginalScopes = scopes, Name = "dsql_u2", Host = "%", Scopes = edited
        }), null, ct);

        var u2 = Assert.Single(await UserAdmin.ListAsync(s, ct), u => u.Name == "dsql_u2");
        Assert.DoesNotContain(await UserAdmin.ListAsync(s, ct), u => u.Name == "dsql_u1");
        var after = await UserAdmin.GetPrivilegesAsync(s, u2, ct);
        Assert.Equal(["SELECT"], after.Single(x => x.Level == PrivilegeLevel.Database).Privileges);
        Assert.Equal(["INSERT"], after.Single(x => x.Level == PrivilegeLevel.Table).Privileges);

        await UserAdmin.DropAsync(s, u2, after, null, ct);
        Assert.DoesNotContain(await UserAdmin.ListAsync(s, ct), u => u.Name == "dsql_u2");
        await s.ExecuteAsync("DROP DATABASE dsql_db", ct);
    }
}
