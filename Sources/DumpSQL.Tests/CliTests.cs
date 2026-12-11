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
        Assert.Contains("ds run", stdout);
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

        // stopped halfway: the chunks so far are kept, no single file yet
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600)))
        {
            var (stopCode, o1, e1) = await Ds(cts.Token, "backup", "--source", src, "--out", folder, "--single-file", "--tables", "customers,orders",
                "--chunk-rows", "200", "--delay-ms", "100");
            Assert.True(stopCode == 3, o1 + e1);
        }
        Assert.False(File.Exists(Path.Combine(folder, "main.sql")));
        Assert.True(Directory.Exists(Path.Combine(folder, "data")));

        var (code, stdout, stderr) = await Ds("run", folder, "--json");
        Assert.True(code == 0, stdout + stderr);
        var result = Lines(stdout).Last();
        var file = result.GetProperty("singleFile").GetString()!;
        Assert.Equal(Path.Combine(folder, "main.sql"), file);
        Assert.False(Directory.Exists(Path.Combine(folder, "data")), "chunks are removed");
        var info = new Core.Formats.BackupLayout(folder).LoadInfo()!;
        Assert.True(info.ChunksRemoved);

        // the folder can no longer be restored as chunks: a clear message points to the file
        (code, stdout, stderr) = await Ds("restore", "--in", folder, "--target", dir.File("x.db"));
        Assert.Equal(1, code);
        Assert.Contains("single SQL file main.sql", stdout + stderr);

        // the single file holds everything: run it into an empty database
        var dst = dir.File("dst.db");
        (code, stdout, stderr) = await Ds("run-sql", "--file", file, "--target", dst, "--job-file", dir.File("s.dsjob"));
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
        Assert.Equal(TestDb.Dump(src, "orders", "customer_id, line"), TestDb.Dump(dst, "orders", "customer_id, line"));

        // running the finished job again changes nothing
        Assert.Equal(0, (await Ds("run", folder)).code);
        Assert.True(File.Exists(file));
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
        (code, stdout, stderr) = await Ds("restore", "--in", folder, "--target", dst);
        Assert.True(code == 0, stdout + stderr);
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
    }
}
