using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;

namespace DumpSQL.Tests;

/// <summary>Backup folder → one .sql file → run it like HeidiSQL "Run SQL file" would.</summary>
public class SqlExportTests
{
    private static async Task<string> BackupAsync(TempDir dir, string src, BackupFormat format, Core.Engine.CompressionKind compression)
    {
        var folder = dir.File("backup");
        var job = new JobManifest
        {
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = TestDb.Sqlite(src) },
            Target = new JobEndpoint { Path = folder },
            Options = new JobOptions { Format = format, Compression = compression, RowsPerInsert = 50 },
            Throttle = new ThrottleOptions { ChunkRows = 100 },
            Tables = [new TableState { Name = "customers" }, new TableState { Name = "orders" }, new TableState { Name = "logs" }],
            FilePath = new BackupLayout(folder).JobFile
        };
        await new JobRunner(job).RunAsync(CancellationToken.None);
        Assert.Equal(JobStatus.Completed, job.Status);
        return folder;
    }

    private static async Task RunScriptAsync(string script, string dbFile, string jobFile)
    {
        var job = new JobManifest
        {
            Type = JobType.ImportScript,
            Source = new JobEndpoint { Path = script },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(dbFile) },
            FilePath = jobFile
        };
        await new JobRunner(job).RunAsync(CancellationToken.None);
        Assert.Null(job.LastError);
        Assert.Equal(JobStatus.Completed, job.Status);
    }

    [Theory]
    [InlineData(BackupFormat.Sql, Core.Engine.CompressionKind.GZip, "all.sql")]
    [InlineData(BackupFormat.Sql, Core.Engine.CompressionKind.None, "all.sql")]
    [InlineData(BackupFormat.Binary, Core.Engine.CompressionKind.Brotli, "all.sql")]
    [InlineData(BackupFormat.Binary, Core.Engine.CompressionKind.GZip, "all.sql.gz")]
    public async Task Export_SingleFile_RunsAndMatchesSource(BackupFormat format, Core.Engine.CompressionKind compression, string name)
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src);
        var folder = await BackupAsync(dir, src, format, compression);

        var file = dir.File(name);
        var result = await BackupSqlExporter.ExportAsync(folder, file);
        Assert.Equal(3, result.Tables);
        Assert.Equal(DbKind.Sqlite, result.Dialect);
        Assert.Equal(TestDb.Scalar(src, "SELECT COUNT(*) FROM customers") + TestDb.Scalar(src, "SELECT COUNT(*) FROM orders") + TestDb.Scalar(src, "SELECT COUNT(*) FROM logs"), result.Rows);

        var script = file;
        if (name.EndsWith(".gz"))
        {
            script = dir.File("unzipped.sql");
            await using var gz = new System.IO.Compression.GZipStream(File.OpenRead(file), System.IO.Compression.CompressionMode.Decompress);
            await using var o = File.Create(script);
            await gz.CopyToAsync(o);
        }
        var text = await File.ReadAllTextAsync(script);
        Assert.StartsWith("-- ----", text);
        Assert.DoesNotContain("-- DumpSQL rows:", text);

        var dst = dir.File("dst.db");
        await RunScriptAsync(script, dst, dir.File("import.dsjob"));
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
        Assert.Equal(TestDb.Dump(src, "orders", "customer_id, line"), TestDb.Dump(dst, "orders", "customer_id, line"));
        Assert.Equal(TestDb.Dump(src, "logs", "rowid"), TestDb.Dump(dst, "logs", "rowid"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'v_active'"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'trg_logs'"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_customers_name'"));

        // DROP statements make the script re-runnable.
        await RunScriptAsync(script, dst, dir.File("import2.dsjob"));
        Assert.Equal(TestDb.Dump(src, "customers", "id"), TestDb.Dump(dst, "customers", "id"));
    }

    [Fact]
    public async Task Export_SchemaOnly_And_Sample()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src);
        var folder = await BackupAsync(dir, src, BackupFormat.Binary, Core.Engine.CompressionKind.GZip);

        var schemaFile = dir.File("schema.sql");
        var r = await BackupSqlExporter.ExportAsync(folder, schemaFile, new SqlExportOptions { IncludeData = false });
        Assert.Equal(0, r.Rows);
        Assert.DoesNotContain("INSERT INTO \"customers\"", await File.ReadAllTextAsync(schemaFile));
        var dst = dir.File("schema.db");
        await RunScriptAsync(schemaFile, dst, dir.File("s.dsjob"));
        Assert.Equal(0, TestDb.Scalar(dst, "SELECT COUNT(*) FROM customers"));

        var sampleFile = dir.File("sample.sql");
        r = await BackupSqlExporter.ExportAsync(folder, sampleFile, new SqlExportOptions { MaxRowsPerTable = 10 });
        Assert.Equal(30, r.Rows);
        var dst2 = dir.File("sample.db");
        await RunScriptAsync(sampleFile, dst2, dir.File("s2.dsjob"));
        Assert.Equal(10, TestDb.Scalar(dst2, "SELECT COUNT(*) FROM customers"));
    }

    [Fact]
    public async Task Export_BinaryBackup_ToOtherDialects()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 50);
        var folder = await BackupAsync(dir, src, BackupFormat.Binary, Core.Engine.CompressionKind.None);

        var ms = dir.File("mssql.sql");
        await BackupSqlExporter.ExportAsync(folder, ms, new SqlExportOptions { Dialect = DbKind.SqlServer });
        var text = await File.ReadAllTextAsync(ms);
        Assert.Contains("\nGO\n", text);
        Assert.Contains("CREATE TABLE [dbo].[customers]", text);
        Assert.Contains("SET IDENTITY_INSERT [dbo].[customers] ON;", text);
        Assert.Contains("were not included", text); // SQLite view/trigger cannot be translated

        var my = dir.File("mariadb.sql");
        await BackupSqlExporter.ExportAsync(folder, my, new SqlExportOptions { Dialect = DbKind.MariaDb });
        text = await File.ReadAllTextAsync(my);
        Assert.Contains("CREATE TABLE `customers`", text);
        Assert.Contains("FOREIGN_KEY_CHECKS = 0", text);
    }

    [Fact]
    public async Task Export_SqlBackup_ToOtherDialect_ConvertsValues()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 20);
        var folder = await BackupAsync(dir, src, BackupFormat.Sql, Core.Engine.CompressionKind.None);
        var file = dir.File("x.sql");
        var r = await BackupSqlExporter.ExportAsync(folder, file, new SqlExportOptions { Dialect = DbKind.MySql, MaxRowsPerTable = 10 });
        Assert.Equal(30, r.Rows); // converted rows are cut exactly at 10 per table
        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("INSERT INTO `customers`", text);
        Assert.Contains("O\\'Brien", text); // MySQL escaping
    }
}
