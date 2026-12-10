using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;

namespace DumpSQL.Tests;

/// <summary>The server went away during a backup: the chunks already downloaded must still be usable elsewhere.</summary>
public class PartialBackupTests
{
    private static async Task<(string src, string folder, long customersDone)> PartialBackupAsync(TempDir dir, BackupFormat format)
    {
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 3000);
        var folder = dir.File("backup");
        var job = new JobManifest
        {
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = TestDb.Sqlite(src) },
            Target = new JobEndpoint { Path = folder },
            Options = new JobOptions { Format = format, Compression = Core.Engine.CompressionKind.GZip },
            Throttle = new ThrottleOptions { ChunkRows = 100, DelayBetweenChunksMs = 1 },
            Tables = [new TableState { Name = "customers" }, new TableState { Name = "orders" }, new TableState { Name = "logs" }],
            FilePath = new BackupLayout(folder).JobFile
        };
        using var cts = new CancellationTokenSource();
        var runner = new JobRunner(job);
        runner.Progress += p => { if (p.TotalRows >= 700) cts.Cancel(); }; // "connection lost" while in the first table
        await runner.RunAsync(cts.Token);
        Assert.Equal(JobStatus.Stopped, job.Status);
        var done = job.Tables[0].RowsDone;
        Assert.InRange(done, 700, 2999);
        Assert.Equal(0, job.Tables[1].RowsDone);

        // leftovers of an interrupted write must be ignored
        var dataDir = new BackupLayout(folder).TableDataDir(job.Tables[0].Folder!);
        await File.WriteAllTextAsync(Path.Combine(dataDir, "999999.dsb.tmp"), "garbage");
        return (src, folder, done);
    }

    [Theory]
    [InlineData(BackupFormat.Binary)]
    [InlineData(BackupFormat.Sql)]
    public async Task PartialBackup_RestoresDownloadedRows_ToAnotherServer(BackupFormat format)
    {
        using var dir = new TempDir();
        var (src, folder, done) = await PartialBackupAsync(dir, format);

        var dst = dir.File("dst.db");
        var restore = new JobManifest
        {
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(dst) },
            FilePath = dir.File("restore.dsjob")
        };
        var log = new List<string>();
        var runner = new JobRunner(restore);
        runner.Log += (_, m) => log.Add(m);
        await runner.RunAsync(CancellationToken.None);
        Assert.True(restore.Status == JobStatus.Completed, restore.LastError + "\n" + string.Join("\n", log));
        Assert.Equal(done, TestDb.Scalar(dst, "SELECT COUNT(*) FROM customers"));
        // the rows that are there are identical to the source
        Assert.Equal(TestDb.Dump(src, "customers", "id").Take((int)done), TestDb.Dump(dst, "customers", "id"));
        Assert.Contains(log, m => m.Contains("not complete", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PartialBackup_ExportsSingleSqlFile()
    {
        using var dir = new TempDir();
        var (_, folder, done) = await PartialBackupAsync(dir, BackupFormat.Binary);
        var file = dir.File("partial.sql");
        var r = await BackupSqlExporter.ExportAsync(folder, file);
        Assert.Equal(done, r.Rows);
        Assert.Contains("backup NOT complete", await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData(BackupFormat.Binary)]
    [InlineData(BackupFormat.Sql)]
    public async Task PartialBackup_WithDamagedLastChunk_RestoresEverythingBefore(BackupFormat format)
    {
        using var dir = new TempDir();
        var (src, folder, done) = await PartialBackupAsync(dir, format);
        var layout = new BackupLayout(folder);
        var info = layout.LoadInfo()!;
        var tableFolder = info.Tables[0].Folder;
        var last = Directory.GetFiles(layout.TableDataDir(tableFolder)).Where(f => !f.EndsWith(".tmp")).Max()!;
        var bytes = await File.ReadAllBytesAsync(last);
        await File.WriteAllBytesAsync(last, bytes[..(bytes.Length / 2)]); // cut off while copying

        var dst = dir.File("dst.db");
        var restore = new JobManifest
        {
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(dst) },
            Throttle = new ThrottleOptions { ChunkRows = 100 },
            FilePath = dir.File("restore.dsjob")
        };
        var log = new List<string>();
        var runner = new JobRunner(restore);
        runner.Log += (_, m) => log.Add(m);
        await runner.RunAsync(CancellationToken.None);
        Assert.True(restore.Status == JobStatus.Completed, restore.LastError + "\n" + string.Join("\n", log));
        Assert.Equal(done - 100, TestDb.Scalar(dst, "SELECT COUNT(*) FROM customers"));
        Assert.Contains(log, m => m.Contains("damaged"));

        var r = await BackupSqlExporter.ExportAsync(folder, dir.File("partial.sql"));
        Assert.Equal(done - 100, r.Rows);
    }
}
