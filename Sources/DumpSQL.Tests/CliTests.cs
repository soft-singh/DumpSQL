using System.Text.Json;
using DumpSQL.Cli;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;

namespace DumpSQL.Tests;

public class CliTests
{
    private static async Task<(int code, string stdout, string stderr)> Ds(CancellationToken ct, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliApp.RunAsync(args, o, e, ct);
        return (code, o.ToString(), e.ToString());
    }

    private static Task<(int code, string stdout, string stderr)> Ds(params string[] args) => Ds(CancellationToken.None, args);

    private static List<JsonElement> Lines(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    [Fact]
    public void Connections_AreParsed()
    {
        var m = Connections.Parse("mariadb://bob:p%40ss@db1.local:3307/shop?timeout=5", null);
        Assert.Equal((DbKind.MariaDb, "db1.local", 3307, "bob", "p@ss", "shop", 5), (m.Kind, m.Host, m.Port, m.User, m.Password, m.Database, m.ConnectTimeout));

        var s = Connections.Parse("sqlserver://sql01?integrated=true&encrypt=true&proxy=socks5://127.0.0.1:9050", "override");
        Assert.Equal((DbKind.SqlServer, 1433, true, true, "override"), (s.Kind, s.Port, s.IntegratedSecurity, s.Encrypt, s.Password));
        Assert.Equal((ProxyKind.Socks5, "127.0.0.1", 9050), (s.Proxy.Kind, s.Proxy.Host, s.Proxy.Port));

        Assert.Equal(DbKind.Sqlite, Connections.Parse("sqlite:data/x.db", null).Kind);
        Assert.Equal(DbKind.Sqlite, Connections.Parse("C:/data/x.sqlite", null).Kind);
        Assert.Throws<UsageException>(() => Connections.Parse("oracle://x", null));
    }

    [Fact]
    public void JsonRequest_BecomesOptions()
    {
        var a = CliArgs.FromJson("""{ "command": "Backup", "source": "x", "tables": ["a", "b"], "json": true, "noData": false, "chunk-rows": 500 }""");
        Assert.Equal("backup", a.Command);
        Assert.Equal(["a", "b"], a.List("tables")!);
        Assert.True(a.Flag("json"));
        Assert.Equal(500, a.Int("chunk-rows"));
        Assert.Equal(TableMode.DropAndCreate, CliArgs.Parse(["restore", "--mode=drop-and-create"]).Enum<TableMode>("mode"));
    }

    [Fact]
    public async Task Usage_Errors_Return2()
    {
        Assert.Equal(2, (await Ds("backup", "--database", "x")).code);
        Assert.Equal(2, (await Ds("nonsense")).code);
        var (code, stdout, _) = await Ds("backup", "--json");
        Assert.Equal(2, code);
        Assert.Equal("Error", Lines(stdout).Last().GetProperty("status").GetString());
        Assert.Equal(0, (await Ds("help")).code);
    }

    [Fact]
    public async Task Backup_Restore_Export_Status()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 3000);
        var folder = dir.File("bk");

        var (code, stdout, stderr) = await Ds("backup", "--source", "sqlite:" + src, "--out", folder, "--exclude", "log*", "--chunk-rows", "700", "--json");
        Assert.True(code == 0, stdout + stderr);
        var result = Lines(stdout).Last();
        Assert.Equal("result", result.GetProperty("type").GetString());
        Assert.Equal("Completed", result.GetProperty("status").GetString());
        Assert.DoesNotContain(result.GetProperty("tables").EnumerateArray(), t => t.GetProperty("name").GetString() == "logs");
        Assert.Contains(Lines(stdout), l => l.GetProperty("type").GetString() == "progress");

        var dst = dir.File("dst.db");
        (code, stdout, stderr) = await Ds("restore", "--in", folder, "--target", dst, "--tables", "cust*");
        Assert.True(code == 0, stdout + stderr);
        Assert.Contains("Completed: 3,000 rows", stdout);
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));

        (code, stdout, _) = await Ds("status", folder, "--json");
        Assert.Equal(0, code);
        Assert.Equal("Completed", Lines(stdout).Single().GetProperty("data").GetProperty("status").GetString());

        var req = dir.File("req.json");
        await File.WriteAllTextAsync(req, JsonSerializer.Serialize(new { command = "export-sql", @in = folder, @out = dir.File("all.sql"), dialect = "mariadb" }));
        (code, stdout, stderr) = await Ds("request", req, "--json");
        Assert.True(code == 0, stdout + stderr);
        Assert.Contains("CREATE TABLE `customers`", await File.ReadAllTextAsync(dir.File("all.sql")));
    }

    [Fact]
    public async Task StoppedJob_ExitCode3_ThenResumes()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 3000);
        var dst = dir.File("dst.db");
        var jobFile = dir.File("t.dsjob");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        var (code, stdout, stderr) = await Ds(cts.Token, "transfer", "--source", src, "--target", dst, "--tables", "customers", "--job-file", jobFile,
            "--chunk-rows", "100", "--delay-ms", "100");
        Assert.True(code == 3, stdout + stderr);
        Assert.Contains("dsql run", stdout);
        var partial = JobStore.Load(jobFile);
        Assert.Equal(JobStatus.Stopped, partial.Status);
        Assert.InRange(partial.RowsDone, 1, 2999);

        (code, stdout, stderr) = await Ds("run", jobFile, "--quiet");
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
    }

    [Fact]
    public async Task SingleFileBackup_StoppedResumed_ThenRunsAsScript()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 3000);
        var folder = dir.File("bk");
        var sqlFile = Path.Combine(folder, "shop.sql");
        var jobFile = dir.File("bk.dsjob");

        // stopped halfway: the chunks so far are kept in the work folder next to the file, no file yet
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600)))
        {
            var (stopCode, o1, e1) = await Ds(cts.Token, "backup", "--source", src, "--out", sqlFile, "--format", "sql", "--tables", "customers,orders",
                "--chunk-rows", "200", "--delay-ms", "100", "--job-file", jobFile);
            Assert.True(stopCode == 3, o1 + e1);
        }
        Assert.False(File.Exists(sqlFile));
        Assert.True(Directory.Exists(Path.Combine(sqlFile + ".parts", "data")));

        // a second backup into the same file is refused while the first is unfinished
        var (code, stdout, stderr) = await Ds("backup", "--source", src, "--out", sqlFile, "--format", "sql", "--job-file", jobFile);
        Assert.Equal(2, code);
        Assert.Contains("unfinished backup", stdout + stderr);

        (code, stdout, stderr) = await Ds("run", jobFile, "--json");
        Assert.True(code == 0, stdout + stderr);
        var result = Lines(stdout).Last();
        Assert.Equal(sqlFile, result.GetProperty("singleFile").GetString());
        Assert.False(result.TryGetProperty("backupFolder", out _));
        // like HeidiSQL: only the .sql file is left
        Assert.Equal([sqlFile], Directory.GetFileSystemEntries(folder));

        // the file holds everything: run it into an empty database
        var dst = dir.File("dst.db");
        (code, stdout, stderr) = await Ds("run-sql", "--file", sqlFile, "--target", dst, "--job-file", dir.File("s.dsjob"));
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
        Assert.Equal(TestDb.Dump(src, "orders", "customer_id, line"), TestDb.Dump(dst, "orders", "customer_id, line"));

        // "restore" takes the .sql file too
        var dst2 = dir.File("dst2.db");
        (code, stdout, stderr) = await Ds("restore", "--in", sqlFile, "--target", dst2, "--job-file", dir.File("r.dsjob"));
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal(TestDb.Dump(src, "orders", "customer_id, line"), TestDb.Dump(dst2, "orders", "customer_id, line"));

        // running the finished job again changes nothing
        var written = File.GetLastWriteTimeUtc(sqlFile);
        Assert.Equal(0, (await Ds("run", jobFile)).code);
        Assert.Equal(written, File.GetLastWriteTimeUtc(sqlFile));
    }

    [Fact]
    public async Task SingleFileBackup_KeepChunks_StaysRestorable()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 500);
        var folder = dir.File("bk");
        var (code, stdout, stderr) = await Ds("backup", "--source", src, "--out", folder, "--single-file", "--keep-chunks", "--compression", "gzip", "--tables", "customers");
        Assert.True(code == 0, stdout + stderr);
        Assert.True(File.Exists(Path.Combine(folder, "main.sql.gz")));
        var dst = dir.File("dst.db");
        // the kept chunks are the work folder next to the file: a normal DumpSQL backup folder
        (code, stdout, stderr) = await Ds("restore", "--in", Path.Combine(folder, "main.sql.gz.parts"), "--target", dst);
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
    }

    [Fact]
    public async Task FormatSql_IsOneSqlFile_WithoutChunks()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 300);
        var folder = dir.File("bk");
        var (code, stdout, stderr) = await Ds("backup", "--source", src, "--out", folder, "--format", "sql", "--tables", "customers", "--json");
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal([Path.Combine(folder, "main.sql")], Directory.GetFileSystemEntries(folder)); // nothing else
        Assert.Contains("INSERT INTO", await File.ReadAllTextAsync(Path.Combine(folder, "main.sql")));
        Assert.Equal((byte)'-', (await File.ReadAllBytesAsync(Path.Combine(folder, "main.sql")))[0]); // SQLite: no byte order mark
    }

    [MySqlFact]
    public async Task SingleFile_CreateDatabase_RunsWithoutSelectedDatabase()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 300);
        var folder = dir.File("bk");
        var (code, stdout, stderr) = await Ds("backup", "--source", src, "--out", folder, "--single-file", "--dialect", "mariadb",
            "--create-database", "--database-name", "dsfile_db", "--tables", "customers,orders", "--keep-chunks");
        Assert.True(code == 0, stdout + stderr);
        var script = await File.ReadAllTextAsync(Path.Combine(folder, "main.sql"));
        Assert.Contains("CREATE DATABASE IF NOT EXISTS `dsfile_db`", script);
        Assert.Contains("USE `dsfile_db`;", script);

        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var c = await DumpSQL.Core.Providers.ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        await c.ExecuteAsync("DROP DATABASE IF EXISTS dsfile_db", CancellationToken.None);
        async Task RunScript(string sql)
        {
            foreach (var st in DumpSQL.Core.Sql.SqlStatementSplitter.Split(sql, DumpSQL.Core.Sql.ScriptDialect.MySql))
                await c.ExecuteAsync(st, CancellationToken.None);
        }
        async Task<long> Count(string sql)
        {
            await using var cmd = c.CreateCommand(sql);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        await RunScript(script); // no database selected: the script creates it
        Assert.Equal(300, await Count("SELECT COUNT(*) FROM dsfile_db.customers"));
        await RunScript(script); // again: still fine (tables dropped and created)
        Assert.Equal(300, await Count("SELECT COUNT(*) FROM dsfile_db.customers"));

        // --drop-database: the database is created again, so an extra table in it disappears
        await c.ExecuteAsync("CREATE TABLE dsfile_db.extra (id INT)", CancellationToken.None);
        var file2 = dir.File("drop.sql");
        (code, stdout, stderr) = await Ds("export-sql", "--in", Path.Combine(folder, "main.sql.parts"), "--out", file2, "--dialect", "mariadb", "--drop-database", "--database-name", "dsfile_db");
        Assert.True(code == 0, stdout + stderr);
        await RunScript(await File.ReadAllTextAsync(file2));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = 'dsfile_db' AND TABLE_NAME = 'extra'"));
        Assert.Equal(300, await Count("SELECT COUNT(*) FROM dsfile_db.customers"));
        await c.ExecuteAsync("DROP DATABASE dsfile_db", CancellationToken.None);
    }

    [MySqlFact]
    public async Task SqlFile_KeepsDatabaseCollation_LikeHeidiSql()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using var c = await DumpSQL.Core.Providers.ConnectionFactory.OpenAsync(profile, null, CancellationToken.None);
        await c.ExecuteAsync("DROP DATABASE IF EXISTS dscoll_src; CREATE DATABASE dscoll_src CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;" +
                             "CREATE TABLE dscoll_src.t (id INT PRIMARY KEY, name VARCHAR(20)); INSERT INTO dscoll_src.t VALUES (1, 'a');", CancellationToken.None);
        using var dir = new TempDir();
        var folder = dir.File("bk");
        var (code, stdout, stderr) = await Ds("backup", "--source", $"mariadb://{p[2]}@{p[0]}:{p[1]}", "--source-password", p[3],
            "--database", "dscoll_src", "--out", folder, "--format", "sql", "--keep-chunks", "--create-database", "--database-name", "dscoll_copy");
        Assert.True(code == 0, stdout + stderr);
        var script = await File.ReadAllTextAsync(Path.Combine(folder, "dscoll_src.sql"));
        // UTF-8 byte order mark: Windows tools (HeidiSQL) must not read the file as ANSI
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, (await File.ReadAllBytesAsync(Path.Combine(folder, "dscoll_src.sql")))[..3]);
        Assert.Contains("CREATE DATABASE IF NOT EXISTS `dscoll_copy` /*!40100 DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci */;", script);

        // for MySQL the MariaDB collation is left out (it may not exist there)
        var mysqlFile = dir.File("mysql.sql");
        (code, stdout, stderr) = await Ds("export-sql", "--in", Path.Combine(folder, "dscoll_src.sql.parts"), "--out", mysqlFile, "--dialect", "mysql", "--create-database");
        Assert.True(code == 0, stdout + stderr);
        Assert.Contains("/*!40100 DEFAULT CHARACTER SET utf8mb4 */", await File.ReadAllTextAsync(mysqlFile));
        await c.ExecuteAsync("DROP DATABASE dscoll_src", CancellationToken.None);
    }
}
