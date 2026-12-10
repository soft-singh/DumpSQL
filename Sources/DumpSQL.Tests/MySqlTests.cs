using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Tests;

/// <summary>Runs only when DUMPSQL_TEST_MYSQL="host;port;user;password;mysql|mariadb" is set.</summary>
public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")))
            Skip = "Set DUMPSQL_TEST_MYSQL=host;port;user;password;mariadb to run MySQL/MariaDB tests.";
    }
}

public class MySqlTests
{
    private static ConnectionProfile Profile(string database)
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        return new ConnectionProfile
        {
            Name = "mysql",
            Kind = p.Length > 4 && p[4].Equals("mysql", StringComparison.OrdinalIgnoreCase) ? DbKind.MySql : DbKind.MariaDb,
            Host = p[0],
            Port = int.Parse(p[1]),
            User = p[2],
            Password = p[3],
            Database = database
        };
    }

    private static async Task ExecAsync(string sql, string? db = null)
    {
        await using var s = await ConnectionFactory.OpenAsync(Profile(db ?? ""), db, CancellationToken.None);
        foreach (var st in Core.Sql.SqlStatementSplitter.Split(sql, Core.Sql.ScriptDialect.MySql))
            await s.ExecuteAsync(st, CancellationToken.None);
    }

    private static async Task<List<string>> DumpAsync(string db, string sql)
    {
        await using var s = await ConnectionFactory.OpenAsync(Profile(db), db, CancellationToken.None);
        await using var cmd = s.CreateCommand(sql);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<string>();
        while (await r.ReadAsync())
        {
            var vals = new List<string>();
            for (var i = 0; i < r.FieldCount; i++)
                vals.Add(r.IsDBNull(i) ? "NULL" : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!);
            list.Add(string.Join("|", vals));
        }
        return list;
    }

    private static List<TableState> Tables(params string[] names) => names.Select(n => new TableState { Name = n }).ToList();

    [MySqlFact]
    public async Task Sqlite_To_MySql_And_Back()
    {
        using var dir = new TempDir();
        var src = dir.File("src.db");
        TestDb.CreateSample(src, 777);
        var db = "dumpsql_t1";
        await ExecAsync($"DROP DATABASE IF EXISTS {db}; CREATE DATABASE {db} CHARACTER SET utf8mb4;");

        var toMy = new JobManifest
        {
            Type = JobType.Transfer,
            Source = new JobEndpoint { Profile = TestDb.Sqlite(src) },
            Target = new JobEndpoint { Profile = Profile(db), Database = db },
            Throttle = new ThrottleOptions { ChunkRows = 100 },
            Tables = Tables("customers", "orders", "logs"),
            FilePath = dir.File("t1.dsjob")
        };
        await new JobRunner(toMy).RunAsync(CancellationToken.None);
        Assert.Null(toMy.LastError);
        Assert.Equal(JobStatus.Completed, toMy.Status);
        var rows = await DumpAsync(db, "SELECT id, name, balance, active, photo FROM customers ORDER BY id");
        Assert.Equal(777, rows.Count);
        Assert.Contains("O'Brien; \"quoted\" 7\nline2 \\ back", rows[6]);

        // MySQL -> binary backup -> SQLite
        var folder = dir.File("bk");
        var backup = new JobManifest
        {
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = Profile(db), Database = db },
            Target = new JobEndpoint { Path = folder },
            Throttle = new ThrottleOptions { ChunkRows = 64 },
            Tables = Tables("customers", "orders", "logs"),
            FilePath = new BackupLayout(folder).JobFile
        };
        await new JobRunner(backup).RunAsync(CancellationToken.None);
        Assert.Null(backup.LastError);

        var back = dir.File("back.db");
        var restore = new JobManifest
        {
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(back) },
            FilePath = dir.File("r.dsjob")
        };
        await new JobRunner(restore).RunAsync(CancellationToken.None);
        Assert.Null(restore.LastError);
        Assert.Equal(
            TestDb.Dump(src, "orders", "customer_id, line"),
            TestDb.Dump(back, "orders", "customer_id, line"));
        Assert.Equal(777, TestDb.Scalar(back, "SELECT COUNT(*) FROM customers"));
        Assert.Equal(
            TestDb.Dump(src, "customers", "id").Select(l => l.Split('|')[1]),
            TestDb.Dump(back, "customers", "id").Select(l => l.Split('|')[1]));
    }

    [MySqlFact]
    public async Task MySql_SqlBackup_Restore_SameEngine_WithObjects()
    {
        using var dir = new TempDir();
        var db = "dumpsql_t2";
        var db2 = "dumpsql_t2_restored";
        await ExecAsync($"DROP DATABASE IF EXISTS {db}; DROP DATABASE IF EXISTS {db2}; CREATE DATABASE {db}; CREATE DATABASE {db2};");
        await ExecAsync("""
            CREATE TABLE items (
              id INT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
              code CHAR(36) NOT NULL,
              price DECIMAL(10,3) NOT NULL DEFAULT 1.5,
              note VARCHAR(50) DEFAULT 'n/a',
              created DATETIME(6) DEFAULT CURRENT_TIMESTAMP(6),
              d DATE, t TIME, flag BIT(1), kind ENUM('a','b') DEFAULT 'a',
              doubled INT AS (id * 2) VIRTUAL,
              UNIQUE KEY uq_code (code)
            );
            CREATE TABLE nokey (a INT, b TEXT);
            INSERT INTO items (code, price, note, d, t, flag, kind) VALUES (UUID(), 2.5, 'x''y\\z', '2020-02-29', '25:10:00', b'1', 'b');
            INSERT INTO items (code, price, note, d, t, flag) VALUES (UUID(), 3, NULL, NULL, '-01:00:00', b'0');
            INSERT INTO nokey VALUES (1, 'a'), (1, 'a'), (2, NULL);
            CREATE VIEW v_items AS SELECT id, code FROM items;
            DELIMITER $$
            CREATE PROCEDURE p_count() BEGIN SELECT COUNT(*) FROM items; END$$
            DELIMITER ;
            """, db);
        var folder = dir.File("bk");
        var backup = new JobManifest
        {
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = Profile(db), Database = db },
            Target = new JobEndpoint { Path = folder },
            Options = new JobOptions { Format = BackupFormat.Sql, Compression = Core.Engine.CompressionKind.GZip },
            Throttle = new ThrottleOptions { ChunkRows = 1 },
            Tables = Tables("items", "nokey"),
            FilePath = new BackupLayout(folder).JobFile
        };
        await new JobRunner(backup).RunAsync(CancellationToken.None);
        Assert.Null(backup.LastError);

        var restore = new JobManifest
        {
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = Profile(db2), Database = db2 },
            FilePath = dir.File("r.dsjob")
        };
        await new JobRunner(restore).RunAsync(CancellationToken.None);
        Assert.Null(restore.LastError);
        Assert.Equal(await DumpAsync(db, "SELECT * FROM items ORDER BY id"), await DumpAsync(db2, "SELECT * FROM items ORDER BY id"));
        Assert.Equal(await DumpAsync(db, "SELECT * FROM nokey ORDER BY a, b"), await DumpAsync(db2, "SELECT * FROM nokey ORDER BY a, b"));
        Assert.Single(await DumpAsync(db2, "SELECT 1 FROM information_schema.VIEWS WHERE TABLE_SCHEMA = 'dumpsql_t2_restored' AND TABLE_NAME = 'v_items'"));
        Assert.Single(await DumpAsync(db2, "SELECT 1 FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'dumpsql_t2_restored' AND ROUTINE_NAME = 'p_count'"));
    }

    [MySqlFact]
    public async Task MySql_Backup_ExportSingleFile_RunsOnMariaDb()
    {
        using var dir = new TempDir();
        var db = "dumpsql_t3";
        var db2 = "dumpsql_t3_script";
        await ExecAsync($"DROP DATABASE IF EXISTS {db}; DROP DATABASE IF EXISTS {db2}; CREATE DATABASE {db}; CREATE DATABASE {db2};");
        await ExecAsync("""
            CREATE TABLE parent (id INT AUTO_INCREMENT PRIMARY KEY, name VARCHAR(40) NOT NULL, note TEXT);
            CREATE TABLE child (id INT AUTO_INCREMENT PRIMARY KEY, parent_id INT NOT NULL, v DECIMAL(8,2),
              CONSTRAINT fk_child_parent FOREIGN KEY (parent_id) REFERENCES parent(id));
            INSERT INTO parent (name, note) VALUES ('a', 'x;y'), ('b''c', NULL), ('d', 'line1\nline2');
            INSERT INTO child (parent_id, v) VALUES (1, 1.5), (2, 2.25), (3, NULL);
            CREATE VIEW v_child AS SELECT c.id, p.name FROM child c JOIN parent p ON p.id = c.parent_id;
            DELIMITER $$
            CREATE PROCEDURE p_total() BEGIN SELECT SUM(v) FROM child; END$$
            CREATE TRIGGER trg_parent BEFORE INSERT ON parent FOR EACH ROW BEGIN SET NEW.note = IFNULL(NEW.note, 'none'); END$$
            DELIMITER ;
            """, db);
        foreach (var format in new[] { BackupFormat.Sql, BackupFormat.Binary })
        {
            var folder = dir.File("bk_" + format);
            var backup = new JobManifest
            {
                Type = JobType.Backup,
                Source = new JobEndpoint { Profile = Profile(db), Database = db },
                Target = new JobEndpoint { Path = folder },
                Options = new JobOptions { Format = format, Compression = Core.Engine.CompressionKind.GZip },
                Throttle = new ThrottleOptions { ChunkRows = 2 },
                Tables = Tables("child", "parent"),
                FilePath = new BackupLayout(folder).JobFile
            };
            await new JobRunner(backup).RunAsync(CancellationToken.None);
            Assert.Null(backup.LastError);

            var file = dir.File(format + ".sql");
            var result = await BackupSqlExporter.ExportAsync(folder, file);
            Assert.Equal(6, result.Rows);
            var text = await File.ReadAllTextAsync(file);
            Assert.Contains("DELIMITER ;;", text);

            // Run twice: the script drops and re-creates everything.
            for (var i = 0; i < 2; i++) await ExecAsync(text, db2);
            Assert.Equal(await DumpAsync(db, "SELECT * FROM parent ORDER BY id"), await DumpAsync(db2, "SELECT * FROM parent ORDER BY id"));
            Assert.Equal(await DumpAsync(db, "SELECT * FROM child ORDER BY id"), await DumpAsync(db2, "SELECT * FROM child ORDER BY id"));
            Assert.Single(await DumpAsync(db2, $"SELECT 1 FROM information_schema.VIEWS WHERE TABLE_SCHEMA = '{db2}' AND TABLE_NAME = 'v_child'"));
            Assert.Single(await DumpAsync(db2, $"SELECT 1 FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{db2}' AND ROUTINE_NAME = 'p_total'"));
            Assert.Single(await DumpAsync(db2, $"SELECT 1 FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = '{db2}' AND TRIGGER_NAME = 'trg_parent'"));
            Assert.Single(await DumpAsync(db2, $"SELECT 1 FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{db2}' AND CONSTRAINT_NAME = 'fk_child_parent'"));
        }
    }
}
