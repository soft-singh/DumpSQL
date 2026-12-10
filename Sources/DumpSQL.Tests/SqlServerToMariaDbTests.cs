using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.Tests;

/// <summary>
/// Simulates a backup taken from SQL Server (schema and CLR values exactly as the SQL Server
/// provider / SqlClient produce them) and restores it into MySQL/MariaDB.
/// </summary>
public class SqlServerToMariaDbTests
{
    private static ColumnInfo Col(string name, string type, string baseType, GenericType g, bool nullable = true,
        int? len = null, int? prec = null, int? scale = null, string? def = null) => new()
    {
        Name = name, DataType = type, BaseType = baseType, Generic = g, IsNullable = nullable,
        MaxLength = len, Precision = prec, Scale = scale, DefaultValue = def
    };

    private static TableSchema ItemsSchema()
    {
        var id = Col("id", "int", "int", GenericType.Int32, false);
        id.IsIdentity = true;
        id.IsPrimaryKey = true;
        var small = Col("small", "tinyint", "tinyint", GenericType.Int8);
        small.IsUnsigned = true;
        var rv = Col("rv", "timestamp", "timestamp", GenericType.FixedBinary, false, 8);
        rv.IsReadOnly = true;
        var total = Col("total", "money", "money", GenericType.Decimal, true, null, 19, 4);
        total.IsReadOnly = true;
        total.ComputedExpression = "([price]*(2))";
        var s = new TableSchema
        {
            SourceKind = DbKind.SqlServer,
            Table = new TableInfo { Schema = "sales", Name = "items", RowCount = 3 },
            Columns =
            [
                id,
                Col("uid", "uniqueidentifier", "uniqueidentifier", GenericType.Guid, false, def: "(newid())"),
                Col("name", "nvarchar(100)", "nvarchar", GenericType.String, false, 100, def: "(N'n/a')"),
                Col("notes", "nvarchar(max)", "nvarchar", GenericType.Text, true, -1),
                Col("price", "money", "money", GenericType.Decimal, false, null, 19, 4, "((0))"),
                Col("flag", "bit", "bit", GenericType.Boolean, false, def: "((1))"),
                small,
                Col("created", "datetime2(7)", "datetime2", GenericType.DateTime, true, null, 27, 7, "(sysdatetime())"),
                Col("legacy", "datetime", "datetime", GenericType.DateTime),
                Col("d", "date", "date", GenericType.Date),
                Col("t", "time(7)", "time", GenericType.Time),
                Col("dto", "datetimeoffset(7)", "datetimeoffset", GenericType.DateTimeOffset),
                Col("data", "varbinary(max)", "varbinary", GenericType.Blob, true, -1),
                rv,
                total
            ],
            Indexes =
            [
                new IndexInfo { Name = "PK__items__3213E83F", IsPrimary = true, IsUnique = true, Columns = ["id"] },
                new IndexInfo { Name = "IX_items_name", Columns = ["name"] },
                new IndexInfo { Name = "UX_items_uid", IsUnique = true, Columns = ["uid"] }
            ]
        };
        for (var i = 0; i < s.Columns.Count; i++) s.Columns[i].Ordinal = i + 1;
        return s;
    }

    private static TableSchema OrdersSchema() => new()
    {
        SourceKind = DbKind.SqlServer,
        Table = new TableInfo { Schema = "sales", Name = "orders" },
        Columns =
        [
            new ColumnInfo { Name = "order_no", DataType = "varchar(20)", BaseType = "varchar", Generic = GenericType.String, MaxLength = 20, IsNullable = false, IsPrimaryKey = true, Ordinal = 1 },
            new ColumnInfo { Name = "item_id", DataType = "int", BaseType = "int", Generic = GenericType.Int32, IsNullable = false, Ordinal = 2 }
        ],
        Indexes = [new IndexInfo { Name = "PK_orders", IsPrimary = true, IsUnique = true, Columns = ["order_no"] }],
        ForeignKeys = [new ForeignKeyInfo { Name = "FK_orders_items", Columns = ["item_id"], RefSchema = "sales", RefTable = "items", RefColumns = ["id"], OnDelete = "CASCADE" }]
    };

    private static List<object?[]> ItemRows() =>
    [
        [1, Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"), "Widget ü 中文 'quote' \\ back", "long text\nline 2", 12.3456m, true, (byte)200,
            new DateTime(2024, 2, 29, 13, 45, 10).AddTicks(1234567), new DateTime(1999, 12, 31, 23, 59, 59, 997), new DateTime(2020, 1, 1),
            new TimeSpan(0, 23, 59, 58, 123), new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.FromHours(5.5)), new byte[] { 0, 1, 2, 255 },
            new byte[] { 0, 0, 0, 0, 0, 0, 7, 209 }, 24.6912m],
        [2, Guid.NewGuid(), "Gadget", null, 0m, false, (byte)0, null, null, null, null, null, null, new byte[] { 0, 0, 0, 0, 0, 0, 7, 210 }, 0m],
        [5, Guid.NewGuid(), "Third; with semicolon", "", 99999.9999m, true, (byte)255, DateTime.MinValue.AddYears(1999), null, null, TimeSpan.Zero, null, Array.Empty<byte>(),
            new byte[] { 0, 0, 0, 0, 0, 0, 7, 211 }, 199999.9998m]
    ];

    /// <summary>Writes a backup folder exactly like a backup job reading a SQL Server database would.</summary>
    private static async Task WriteBackupAsync(string folder, BackupFormat format, DbKind? dialect)
    {
        var job = new JobManifest
        {
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = new ConnectionProfile { Kind = DbKind.SqlServer, Name = "mssql" }, Database = "Shop" },
            Target = new JobEndpoint { Path = folder },
            Options = new JobOptions { Format = format, SqlDialect = dialect, Compression = Core.Engine.CompressionKind.GZip, RowsPerInsert = 2 },
            Tables = [new TableState { Schema = "sales", Name = "items" }, new TableState { Schema = "sales", Name = "orders" }]
        };
        var sink = new BackupFileSink(job, new BackupLayout(folder), "Microsoft SQL Server 2022", _ => { });
        await sink.OpenAsync(CancellationToken.None);
        var schemas = new[] { ItemsSchema(), OrdersSchema() };
        var data = new[] { ItemRows(), new List<object?[]> { new object?[] { "A-1", 1 }, new object?[] { "A-2", 5 } } };
        for (var t = 0; t < 2; t++)
        {
            var st = job.Tables[t];
            st.Definition = schemas[t];
            await sink.PrepareTableAsync(schemas[t], st, CancellationToken.None);
            var rows = data[t];
            // two chunks per table
            for (int i = 0, chunk = 1; i < rows.Count; i += 2, chunk++)
            {
                var part = rows.Skip(i).Take(2).ToList();
                await sink.WriteChunkAsync(schemas[t], st, new RowChunk { Columns = schemas[t].Columns, Rows = part, RowCount = part.Count }, chunk, CancellationToken.None);
                st.ChunkIndex = chunk;
                st.RowsDone += part.Count;
            }
            await sink.FinalizeTableAsync(schemas[t], st, CancellationToken.None);
        }
        await sink.WriteObjectsAsync(
        [
            new DbObjectInfo { Schema = "sales", Name = "v_item_orders", Type = "VIEW", Definition = "CREATE VIEW sales.v_item_orders AS SELECT v.id, v.label, o.order_no FROM sales.v_items v JOIN [sales].[orders] o ON o.item_id = v.id" },
            new DbObjectInfo { Schema = "sales", Name = "v_items", Type = "VIEW", Definition = "CREATE VIEW sales.v_items AS SELECT TOP 10 id, name + N' #' + CAST(id AS nvarchar(10)) AS label FROM sales.items ORDER BY id" },
            new DbObjectInfo { Schema = "sales", Name = "usp_ItemCount", Type = "PROCEDURE", Definition = "CREATE PROCEDURE sales.usp_ItemCount @MinPrice money = 0, @Cnt int OUTPUT AS SET NOCOUNT ON; SELECT @Cnt = COUNT(*) FROM sales.items WHERE price >= @MinPrice" },
            new DbObjectInfo { Schema = "sales", Name = "trg_items", Type = "TRIGGER", Definition = "CREATE TRIGGER sales.trg_items ON sales.items AFTER UPDATE AS UPDATE sales.items SET flag = 1 WHERE id IN (SELECT id FROM inserted)" }
        ], DbKind.SqlServer, CancellationToken.None);
        await sink.CompleteAsync(CancellationToken.None);
    }

    [MySqlFact]
    public Task Binary_SqlServerBackup_RestoresIntoMariaDb() => RunAsync(BackupFormat.Binary, null, "dumpsql_mssql_bin");

    [MySqlFact]
    public Task Sql_SqlServerBackup_WithMariaDbDialect_RestoresIntoMariaDb() => RunAsync(BackupFormat.Sql, DbKind.MariaDb, "dumpsql_mssql_sql");

    /// <summary>A SQL backup in the SQL Server dialect: its INSERTs are read back and converted.</summary>
    [MySqlFact]
    public Task Sql_SqlServerDialectBackup_RestoresIntoMariaDb() => RunAsync(BackupFormat.Sql, null, "dumpsql_mssql_sqlsrv");

    [Fact]
    public async Task Sql_SqlServerDialectBackup_RestoresIntoSqlite()
    {
        using var dir = new TempDir();
        var folder = dir.File("bk");
        await WriteBackupAsync(folder, BackupFormat.Sql, null);
        Assert.Contains("SET IDENTITY_INSERT", await ReadChunkTextAsync(folder));
        var dst = dir.File("dst.db");
        var restore = new JobManifest
        {
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = TestDb.Sqlite(dst) },
            FilePath = dir.File("r.dsjob")
        };
        await new JobRunner(restore).RunAsync(CancellationToken.None);
        Assert.Null(restore.LastError);
        Assert.Equal(JobStatus.Completed, restore.Status);
        Assert.Equal(3, TestDb.Scalar(dst, "SELECT COUNT(*) FROM items"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM items WHERE name = 'Widget ü 中文 ''quote'' \\ back' AND notes = 'long text' || char(10) || 'line 2' AND price = 12.3456"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM items WHERE id = 1 AND hex(data) = '000102FF' AND lower(uid) = '6f9619ff-8b86-d011-b42d-00c04fc964ff'"));
        Assert.Equal(1, TestDb.Scalar(dst, "SELECT COUNT(*) FROM items WHERE id = 5 AND name = 'Third; with semicolon' AND notes = '' AND small = 255"));
        Assert.Equal(2, TestDb.Scalar(dst, "SELECT COUNT(*) FROM orders"));
    }

    [Theory]
    [InlineData(DbKind.SqlServer)]
    [InlineData(DbKind.MariaDb)]
    [InlineData(DbKind.Sqlite)]
    public async Task InsertParser_ReadsBackWhatEachDialectWrites(DbKind dialect)
    {
        var schema = ItemsSchema();
        var rows = ItemRows();
        var p = DbProviders.Get(dialect);
        var w = new StringWriter();
        var same = SqlScriptWriter.SameFamily(dialect, schema.SourceKind);
        await SqlScriptWriter.WriteInsertsAsync(w, p, schema, schema.Columns, rows, 2, CancellationToken.None);
        var (cols, parsed) = SqlInsertParser.ParseTyped("-- DumpSQL rows: 3\n" + w, dialect, schema);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(same ? 13 : 15, cols.Count);
        for (var r = 0; r < rows.Count; r++)
            for (var c = 0; c < cols.Count; c++)
            {
                var expected = ValueConverter.Convert(rows[r][schema.Columns.IndexOf(cols[c])], cols[c].Generic);
                var actual = parsed[r][c];
                if (expected is DateTime de && actual is DateTime da) Assert.True(Math.Abs((de - da).TotalMilliseconds) < 1, $"{cols[c].Name}: {de:o} vs {da:o}");
                else if (expected is DateTimeOffset oe && actual is DateTimeOffset oa) Assert.Equal(oe.UtcDateTime, oa.UtcDateTime);
                else if (expected is byte[] be) Assert.Equal(Convert.ToHexString(be), Convert.ToHexString((byte[])actual!));
                else if (expected is decimal or double or float or int or long or byte) Assert.Equal(Convert.ToDecimal(expected), Convert.ToDecimal(actual));
                else Assert.Equal(expected, actual);
            }
    }

    [MySqlFact]
    public async Task Sql_SqlServerDialectBackup_ExportsMariaDbScript()
    {
        using var dir = new TempDir();
        var folder = dir.File("bk");
        await WriteBackupAsync(folder, BackupFormat.Sql, null);
        var file = dir.File("mariadb.sql");
        var result = await BackupSqlExporter.ExportAsync(folder, file, new SqlExportOptions { Dialect = DbKind.MariaDb });
        Assert.Equal(5, result.Rows);
        var text = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("IDENTITY_INSERT", text);
        Assert.DoesNotContain("N'", text);
        Assert.Contains("-- VIEW sales.v_items (converted from SQL Server)", text);
        Assert.Contains("-- PROCEDURE sales.usp_ItemCount (converted from SQL Server)", text);
        Assert.Contains("-- TRIGGER sales.trg_items NOT converted", text);
        Assert.Contains("--   CREATE TRIGGER sales.trg_items", text);
        Assert.True(text.IndexOf("VIEW sales.v_items (", StringComparison.Ordinal) < text.IndexOf("VIEW sales.v_item_orders (", StringComparison.Ordinal), "dependent view must come later");

        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        const string db = "dumpsql_mssql_export";
        await using (var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None))
            await s.ExecuteAsync($"DROP DATABASE IF EXISTS {db}; CREATE DATABASE {db}", CancellationToken.None);
        await using var c = await ConnectionFactory.OpenAsync(profile, db, CancellationToken.None);
        foreach (var st in Core.Sql.SqlStatementSplitter.Split(text, Core.Sql.ScriptDialect.MySql))
            await c.ExecuteAsync(st, CancellationToken.None);
        await using var cmd = c.CreateCommand("SELECT CONCAT(COUNT(*), '|', SUM(price), '|', MAX(name)) FROM items");
        Assert.Equal("3|100012.3455|Widget ü 中文 'quote' \\ back", Convert.ToString(await cmd.ExecuteScalarAsync()));
        await using var vc = c.CreateCommand("SELECT GROUP_CONCAT(label ORDER BY id SEPARATOR ',') FROM v_items");
        Assert.Equal("Widget ü 中文 'quote' \\ back #1,Gadget #2,Third; with semicolon #5", Convert.ToString(await vc.ExecuteScalarAsync()));
    }

    private static async Task<string> ReadChunkTextAsync(string folder)
    {
        var layout = new BackupLayout(folder);
        var info = layout.LoadInfo()!;
        await using var fs = File.OpenRead(layout.ChunkFile(info.Tables[0].Folder, 1, info.Format, info.Compression));
        await using var payload = BinaryChunk.Decompress(fs, info.Compression);
        return await new StreamReader(payload).ReadToEndAsync();
    }

    private static async Task RunAsync(BackupFormat format, DbKind? dialect, string db)
    {
        using var dir = new TempDir();
        var folder = dir.File("bk");
        await WriteBackupAsync(folder, format, dialect);

        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        await using (var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None))
            await s.ExecuteAsync($"DROP DATABASE IF EXISTS {db}", CancellationToken.None);

        var restore = new JobManifest
        {
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = profile, Database = db },
            FilePath = dir.File("r.dsjob")
        };
        var log = new List<string>();
        var runner = new JobRunner(restore);
        runner.Log += (_, m) => log.Add(m);
        await runner.RunAsync(CancellationToken.None);
        Assert.True(restore.Status == JobStatus.Completed, restore.LastError + "\n" + string.Join("\n", log));

        await using var c = await ConnectionFactory.OpenAsync(profile, db, CancellationToken.None);
        async Task<List<string>> Q(string sql)
        {
            await using var cmd = c.CreateCommand(sql);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await r.ReadAsync())
                rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            return rows;
        }

        // SQL Server views/procedures converted; the trigger is reported
        Assert.Equal(["Widget ü 中文 'quote' \\ back #1|A-1", "Third; with semicolon #5|A-2"], await Q("SELECT label, order_no FROM v_item_orders ORDER BY order_no"));
        await Q("CALL usp_ItemCount(10, @n)");
        Assert.Equal(["2"], await Q("SELECT @n"));
        Assert.Contains(log, m => m.Contains("trigger sales.trg_items not converted"));

        var items = await Q("SELECT id, uid, name, notes, price, flag, small, DATE_FORMAT(created, '%Y-%m-%d %H:%i:%s.%f'), legacy, d, t, dto, data, rv, total FROM items ORDER BY id");
        Assert.Equal(3, items.Count);
        var first = items[0].Split('|');
        Assert.Equal("1", first[0]);
        Assert.Equal("6f9619ff-8b86-d011-b42d-00c04fc964ff", first[1]);
        Assert.Equal("Widget ü 中文 'quote' \\ back", first[2]);
        Assert.Equal("long text\nline 2", first[3]);
        Assert.Equal("12.3456", first[4]);
        Assert.Equal("True", first[5]);
        Assert.Equal("200", first[6]);
        Assert.Equal("2024-02-29 13:45:10.123456", first[7]);
        Assert.Equal("000102FF", first[12]);
        if (format == BackupFormat.Binary || dialect != null)
        {
            Assert.Equal("00000000000007D1", first[13]);
            Assert.Equal("24.6912", first[14]);
        }
        else
        {
            // SQL Server dialect: rowversion/computed values are generated by SQL Server, so the backup does not contain them.
            Assert.Equal("NULL", first[13]);
            Assert.Equal("NULL", first[14]);
        }
        Assert.Contains("NULL|NULL|NULL", items[1]);
        Assert.Equal(["A-1|1", "A-2|5"], await Q("SELECT order_no, item_id FROM orders ORDER BY order_no"));

        // identity continues after the restored ids, defaults/indexes/foreign key exist
        await using (var ins = c.CreateCommand("INSERT INTO items (uid, price) VALUES (UUID(), 1)")) await ins.ExecuteNonQueryAsync();
        Assert.Equal(["6|n/a|True"], await Q("SELECT id, name, flag FROM items WHERE id > 5"));
        Assert.Contains(await Q($"SELECT INDEX_NAME FROM information_schema.STATISTICS WHERE TABLE_SCHEMA='{db}' AND TABLE_NAME='items'"), r => r == "IX_items_name");
        Assert.Single(await Q($"SELECT 1 FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA='{db}' AND CONSTRAINT_NAME='FK_orders_items'"));
    }
}
