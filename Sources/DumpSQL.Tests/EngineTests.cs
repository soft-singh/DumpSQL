using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;

namespace DumpSQL.Tests;

public class EngineTests
{
    private static JobManifest BackupJob(string source, string folder, BackupFormat format, Core.Engine.CompressionKind compression)
    {
        var job = new JobManifest
        {
            Name = "backup",
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = TestDb.Sqlite(source) },
            Target = new JobEndpoint { Path = folder },
            Options = new JobOptions { Format = format, Compression = compression, RowsPerInsert = 50 },
            Throttle = new ThrottleOptions { ChunkRows = 100 },
            Tables = [new TableState { Name = "customers" }, new TableState { Name = "orders" }, new TableState { Name = "logs" }]
        };
        job.FilePath = new BackupLayout(folder).JobFile;
        return job;
    }

    private static JobManifest RestoreJob(string folder, string target) => new()
    {
        Name = "restore",
        Type = JobType.Restore,
        Source = new JobEndpoint { Path = folder },
        Target = new JobEndpoint { Profile = TestDb.Sqlite(target) },
        Throttle = new ThrottleOptions { ChunkRows = 100 },
        FilePath = Path.Combine(folder, "restore.dsjob")
    };

    private static void AssertSame(string a, string b)
    {
        Assert.Equal(TestDb.Dump(a, "customers", "id"), TestDb.Dump(b, "customers", "id"));
        Assert.Equal(TestDb.Dump(a, "orders", "customer_id, line"), TestDb.Dump(b, "orders", "customer_id, line"));
        Assert.Equal(TestDb.Dump(a, "logs", "rowid"), TestDb.Dump(b, "logs", "rowid"));
    }

    [Theory]
    [InlineData(BackupFormat.Binary, Core.Engine.CompressionKind.GZip)]
    [InlineData(BackupFormat.Binary, Core.Engine.CompressionKind.Brotli)]
    [InlineData(BackupFormat.Binary, Core.Engine.CompressionKind.None)]
    [InlineData(BackupFormat.Sql, Core.Engine.CompressionKind.GZip)]
    [InlineData(BackupFormat.Sql, Core.Engine.CompressionKind.None)]
    public async Task BackupAndRestore_RoundTrips(BackupFormat format, Core.Engine.CompressionKind compression)
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src);
        // trigger added logs rows
        Assert.True(TestDb.Scalar(src, "SELECT COUNT(*) FROM logs") > 0);

        var folder = dir.File("backup");
        var job = BackupJob(src, folder, format, compression);
        var runner = new JobRunner(job);
        await runner.RunAsync(CancellationToken.None);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.True(File.Exists(Path.Combine(folder, "backup.json")));
        Assert.True(File.Exists(Path.Combine(folder, "job.dsjob")));
        Assert.Equal(13, job.Tables[0].ChunkIndex); // 1234 rows / 100

        var dst = dir.File("dst.db");
        var restore = RestoreJob(folder, dst);
        await new JobRunner(restore).RunAsync(CancellationToken.None);
        Assert.Equal(JobStatus.Completed, restore.Status);
        Assert.Null(restore.LastError);
        AssertSame(src, dst);

        // view and trigger restored (same engine)
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'v_active'"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'trg_logs'"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_customers_name'"));
    }

    [Fact]
    public async Task StoppedBackup_ResumesFromJobFile_WithoutDuplicates()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 3000);
        var folder = dir.File("backup");
        var job = BackupJob(src, folder, BackupFormat.Binary, Core.Engine.CompressionKind.GZip);
        job.Throttle.DelayBetweenChunksMs = 1;

        using var cts = new CancellationTokenSource();
        var runner = new JobRunner(job);
        runner.Progress += p => { if (p.TotalRows >= 700) cts.Cancel(); };
        await runner.RunAsync(cts.Token);
        Assert.Equal(JobStatus.Stopped, job.Status);
        Assert.InRange(job.Tables[0].RowsDone, 700, 2999);

        // "Move to another computer": copy the folder elsewhere and resume from the job file there.
        var moved = dir.File("moved");
        CopyDir(folder, moved);
        var loaded = JobStore.Load(Path.Combine(moved, "job.dsjob"));
        Assert.Equal(moved, loaded.ResolvePath(loaded.Target.Path));
        await new JobRunner(loaded).RunAsync(CancellationToken.None);
        Assert.Equal(JobStatus.Completed, loaded.Status);
        Assert.Equal(3000, loaded.Tables[0].RowsDone);

        var dst = dir.File("dst.db");
        var restore = RestoreJob(moved, dst);

        // stop the restore too, then resume
        using var cts2 = new CancellationTokenSource();
        var r2 = new JobRunner(restore);
        r2.Progress += p => { if (p.TotalRows >= 1500) cts2.Cancel(); };
        await r2.RunAsync(cts2.Token);
        Assert.Equal(JobStatus.Stopped, restore.Status);
        var reloaded = JobStore.Load(restore.FilePath!);
        await new JobRunner(reloaded).RunAsync(CancellationToken.None);
        Assert.Equal(JobStatus.Completed, reloaded.Status);
        AssertSame(src, dst);
    }

    [Fact]
    public async Task Transfer_SqliteToSqlite_WithAutoPause()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 500);
        var dst = dir.File("out", "copy.db");
        var job = new JobManifest
        {
            Name = "transfer",
            Type = JobType.Transfer,
            Source = new JobEndpoint { Profile = TestDb.Sqlite(src) },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(dst) },
            Throttle = new ThrottleOptions { ChunkRows = 50, PauseAfterRows = 200, PauseMinutes = 0.002, DisconnectWhenPausedSeconds = 0 },
            Tables = [new TableState { Name = "customers" }, new TableState { Name = "orders" }, new TableState { Name = "logs" }],
            FilePath = dir.File("transfer.dsjob")
        };
        var statuses = new List<JobStatus>();
        var runner = new JobRunner(job);
        runner.StatusChanged += (s, _) => statuses.Add(s);
        await runner.RunAsync(CancellationToken.None);
        Assert.Null(job.LastError);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Contains(JobStatus.AutoPaused, statuses);
        AssertSame(src, dst);
    }

    [Fact]
    public async Task ManualPauseAndResume()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 600);
        var job = BackupJob(src, dir.File("b"), BackupFormat.Binary, Core.Engine.CompressionKind.None);
        var runner = new JobRunner(job);
        var paused = new TaskCompletionSource();
        runner.Progress += p => { if (p.TotalRows == 200) runner.Control.Pause(); };
        runner.StatusChanged += (s, _) => { if (s == JobStatus.Paused) paused.TrySetResult(); };
        var run = runner.RunAsync(CancellationToken.None);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var before = job.RowsDone;
        await Task.Delay(300);
        Assert.Equal(before, job.RowsDone);
        runner.Control.Resume();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(JobStatus.Completed, job.Status);
    }

    [Fact]
    public async Task ScriptImport_ResumesAtBytePosition()
    {
        using var dir = new TempDir();
        var script = dir.File("script.sql");
        var lines = new List<string> { "CREATE TABLE t (id INTEGER PRIMARY KEY, txt TEXT);" };
        for (var i = 1; i <= 300; i++) lines.Add($"INSERT INTO t VALUES ({i}, 'a;b''c -- {i}'); /* c;omment */");
        lines.Add("CREATE TRIGGER trg AFTER INSERT ON t BEGIN UPDATE t SET txt = txt || ';' WHERE id = NEW.id; END;");
        File.WriteAllLines(script, lines);
        var dst = dir.File("dst.db");
        var job = new JobManifest
        {
            Name = "import",
            Type = JobType.ImportScript,
            Source = new JobEndpoint { Path = script },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(dst) },
            Options = new JobOptions { StatementsPerBatch = 10 },
            FilePath = dir.File("import.dsjob")
        };
        using var cts = new CancellationTokenSource();
        var runner = new JobRunner(job);
        runner.Progress += p => { if (p.TotalRows >= 100) cts.Cancel(); };
        await runner.RunAsync(cts.Token);
        Assert.Equal(JobStatus.Stopped, job.Status);
        var resumed = JobStore.Load(job.FilePath!);
        await new JobRunner(resumed).RunAsync(CancellationToken.None);
        Assert.Equal(JobStatus.Completed, resumed.Status);
        Assert.Equal(302, resumed.Script!.StatementsDone);
        Assert.Equal(300, TestDb.Scalar(dst, "SELECT COUNT(*) FROM t"));
        Assert.Equal(300, TestDb.Scalar(dst, "SELECT COUNT(*) FROM t WHERE txt LIKE 'a;b''c -- %'"));
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest);
        }
    }
}
