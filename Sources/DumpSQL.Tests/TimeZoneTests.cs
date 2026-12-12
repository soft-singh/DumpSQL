using DumpSQL.Cli;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;

namespace DumpSQL.Tests;

/// <summary>These tests change the server's global time zone, so nothing else may run at the same time.</summary>
[CollectionDefinition("GlobalTimeZone", DisableParallelization = true)]
public class GlobalTimeZoneCollection;

[Collection("GlobalTimeZone")]
public class TimeZoneTests
{
    // 2026-03-01 12:00:00 UTC
    private const long Instant = 1772366400;

    private static string[] Env => Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');

    private static ConnectionProfile Profile() =>
        new() { Kind = DbKind.MariaDb, Host = Env[0], Port = int.Parse(Env[1]), User = Env[2], Password = Env[3] };

    private static string Url => $"mariadb://{Env[2]}@{Env[0]}:{Env[1]}";

    private static async Task<(int code, string output)> Dsql(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliApp.RunAsync(args, o, e, CancellationToken.None);
        return (code, o + e.ToString());
    }

    private static async Task<DbSession> OpenAsync() => await ConnectionFactory.OpenAsync(Profile(), null, CancellationToken.None);

    private static async Task<object?> Scalar(DbSession s, string sql)
    {
        await using var cmd = s.CreateCommand(sql);
        return await cmd.ExecuteScalarAsync();
    }

    /// <summary>The server's default time zone for new connections (the PC / server setting the jobs see).</summary>
    private static async Task SetServerTimeZone(string tz)
    {
        await using var s = await OpenAsync();
        await s.ExecuteAsync($"SET GLOBAL time_zone = '{tz}'", CancellationToken.None);
    }

    private static async Task CreateSourceAsync(string db)
    {
        await using var s = await OpenAsync();
        await s.ExecuteAsync($"DROP DATABASE IF EXISTS {db}; CREATE DATABASE {db};" +
                             $"CREATE TABLE {db}.events (id INT PRIMARY KEY, at TIMESTAMP NULL, local_dt DATETIME NULL);" +
                             // the moment is given in UTC; DATETIME is plain wall time and must never move
                             $"SET time_zone = '+00:00'; INSERT INTO {db}.events VALUES (1, FROM_UNIXTIME({Instant}), '2026-03-01 09:15:00');", CancellationToken.None);
    }

    private static async Task AssertSameMomentAsync(string db)
    {
        await using var s = await OpenAsync();
        Assert.Equal(Instant, Convert.ToInt64(await Scalar(s, $"SELECT UNIX_TIMESTAMP(at) FROM {db}.events WHERE id = 1")));
        Assert.Equal("2026-03-01 09:15:00", Convert.ToString(await Scalar(s, $"SELECT DATE_FORMAT(local_dt, '%Y-%m-%d %H:%i:%s') FROM {db}.events WHERE id = 1")));
    }

    private static async Task DropAsync(params string[] dbs)
    {
        await using var s = await OpenAsync();
        foreach (var db in dbs) await s.ExecuteAsync($"DROP DATABASE IF EXISTS {db}", CancellationToken.None);
    }

    [MySqlFact]
    public async Task BinaryBackup_RestoredOnServerInOtherTimeZone_KeepsTheMoment()
    {
        using var dir = new TempDir();
        var folder = dir.File("bk");
        try
        {
            await CreateSourceAsync("dstz_src");
            await SetServerTimeZone("+05:30");  // the server where the backup is made
            var (code, output) = await Dsql("backup", "--source", Url, "--source-password", Env[3], "--database", "dstz_src", "--out", folder);
            Assert.True(code == 0, output);
            Assert.True(new BackupLayout(folder).LoadInfo()!.TimestampsUtc);

            await SetServerTimeZone("-03:00");  // the server it is restored on
            (code, output) = await Dsql("restore", "--in", folder, "--target", Url, "--target-password", Env[3], "--database", "dstz_dst");
            Assert.True(code == 0, output);
        }
        finally
        {
            await SetServerTimeZone("SYSTEM");
        }
        await AssertSameMomentAsync("dstz_dst");
        await DropAsync("dstz_src", "dstz_dst");
    }

    [MySqlFact]
    public async Task Transfer_BetweenTimeZones_KeepsTheMoment()
    {
        try
        {
            await CreateSourceAsync("dstz_tsrc");
            await SetServerTimeZone("+09:00");
            var (code, output) = await Dsql("transfer", "--source", Url, "--source-password", Env[3], "--source-database", "dstz_tsrc",
                "--target", Url, "--target-password", Env[3], "--target-database", "dstz_tdst");
            Assert.True(code == 0, output);
        }
        finally
        {
            await SetServerTimeZone("SYSTEM");
        }
        await AssertSameMomentAsync("dstz_tdst");
        await DropAsync("dstz_tsrc", "dstz_tdst");
    }

    [MySqlFact]
    public async Task SqlFile_IsInUtc_AndRunsCorrectlyInAnyTimeZone()
    {
        using var dir = new TempDir();
        var folder = dir.File("bk");
        string script;
        try
        {
            await CreateSourceAsync("dstz_fsrc");
            await SetServerTimeZone("+05:30");
            var (code, output) = await Dsql("backup", "--source", Url, "--source-password", Env[3], "--database", "dstz_fsrc", "--out", folder,
                "--format", "sql", "--create-database", "--database-name", "dstz_fdst");
            Assert.True(code == 0, output);
            script = await File.ReadAllTextAsync(Path.Combine(folder, "dstz_fsrc.sql"));
            Assert.Contains("/*!40103 SET TIME_ZONE = '+00:00' */;", script);
            Assert.Contains("'2026-03-01 12:00:00'", script);     // the TIMESTAMP in UTC
            Assert.Contains("'2026-03-01 09:15:00'", script);     // the DATETIME unchanged
            Assert.Contains("SET TIME_ZONE = IFNULL(@OLD_TIME_ZONE, 'SYSTEM')", script);

            // run it like HeidiSQL would, on one connection whose time zone is something else again
            await SetServerTimeZone("-07:00");
            await using var s = await OpenAsync();
            foreach (var st in SqlStatementSplitter.Split(script, ScriptDialect.MySql))
                await s.ExecuteAsync(st, CancellationToken.None);
            Assert.Equal("-07:00", Convert.ToString(await Scalar(s, "SELECT @@session.time_zone"))); // put back at the end
        }
        finally
        {
            await SetServerTimeZone("SYSTEM");
        }
        await AssertSameMomentAsync("dstz_fdst");
        await DropAsync("dstz_fsrc", "dstz_fdst");
    }

    [MySqlFact]
    public async Task OldBackup_WithoutUtcFlag_IsExportedAsBefore()
    {
        using var dir = new TempDir();
        var folder = dir.File("bk");
        await CreateSourceAsync("dstz_osrc");
        var (code, output) = await Dsql("backup", "--source", Url, "--source-password", Env[3], "--database", "dstz_osrc", "--out", folder);
        Assert.True(code == 0, output);
        var layout = new BackupLayout(folder);
        var info = layout.LoadInfo()!;
        info.TimestampsUtc = false; // as written by versions before 2.2
        layout.SaveInfo(info);
        var file = dir.File("old.sql");
        (code, output) = await Dsql("export-sql", "--in", folder, "--out", file);
        Assert.True(code == 0, output);
        Assert.DoesNotContain("TIME_ZONE", await File.ReadAllTextAsync(file));
        await DropAsync("dstz_osrc");
    }

    [MySqlFact]
    public async Task RunSqlFile_Resumed_RepeatsTheSessionSettings()
    {
        using var dir = new TempDir();
        await DropAsync("dstz_script");
        await using (var s = await OpenAsync())
            await s.ExecuteAsync("CREATE DATABASE dstz_script; CREATE TABLE dstz_script.t (id INT PRIMARY KEY, at TIMESTAMP NULL)", CancellationToken.None);

        // the script was stopped after its first statement; the job is resumed in a new process (new connection)
        const string first = "SET TIME_ZONE = '+05:30';";
        var file = dir.File("script.sql");
        await File.WriteAllTextAsync(file, first + "\nINSERT INTO t VALUES (1, '2026-03-01 17:30:00');\n");
        var profile = Profile();
        var job = new JobManifest
        {
            Name = "resume test",
            Type = JobType.ImportScript,
            Source = new JobEndpoint { Path = file },
            Target = new JobEndpoint { Profile = profile, Database = "dstz_script" },
            Script = new ScriptState { Position = first.Length, StatementsDone = 1 }
        };
        JobRunner.RememberSessionStatements(job.Script, [new SqlStatement("-- settings\n" + first, first.Length, ";")]);
        Assert.Equal(["SET TIME_ZONE = '+05:30';"], job.Script.SessionStatements);
        var jobFile = dir.File("script.dsjob");
        JobStore.Save(job, jobFile);

        var (code, output) = await Dsql("run", jobFile, "--target-password", Env[3]);
        Assert.True(code == 0, output);
        await using (var s = await OpenAsync())
            Assert.Equal(Instant, Convert.ToInt64(await Scalar(s, "SELECT UNIX_TIMESTAMP(at) FROM dstz_script.t WHERE id = 1")));
        await DropAsync("dstz_script");
    }

    [Fact]
    public void SessionStatements_KeepSettingsOnly_InOrder_WithoutRepeats()
    {
        var st = new ScriptState();
        string[] sql =
        [
            "/*!40101 SET NAMES utf8mb4 */", "SET FOREIGN_KEY_CHECKS = 0", "INSERT INTO t VALUES (1)", "SET TRANSACTION ISOLATION LEVEL READ COMMITTED",
            "USE `shop`", "SET FOREIGN_KEY_CHECKS = 0", "UPDATE t SET a = 1", "PRAGMA foreign_keys = OFF", "SET @x = 1"
        ];
        JobRunner.RememberSessionStatements(st, sql.Select(s => new SqlStatement(s, 0, ";")));
        Assert.Equal(["/*!40101 SET NAMES utf8mb4 */", "USE `shop`", "SET FOREIGN_KEY_CHECKS = 0", "PRAGMA foreign_keys = OFF", "SET @x = 1"], st.SessionStatements);
    }
}
