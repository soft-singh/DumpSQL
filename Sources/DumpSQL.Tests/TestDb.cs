using DumpSQL.Core.Models;
using Microsoft.Data.Sqlite;

namespace DumpSQL.Tests;

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dumpsql-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path, true); } catch { }
    }
}

internal static class TestDb
{
    public static ConnectionProfile Sqlite(string file) => new() { Name = "test", Kind = DbKind.Sqlite, FilePath = file };

    /// <summary>Creates a SQLite database with a variety of tables and types.</summary>
    public static void CreateSample(string file, int customers = 1234)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        Exec(c, """
            CREATE TABLE customers (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              name VARCHAR(100) NOT NULL,
              email TEXT,
              balance DECIMAL(12,2) DEFAULT 0,
              score REAL,
              active BOOLEAN NOT NULL DEFAULT 1,
              created DATETIME,
              photo BLOB
            );
            CREATE INDEX ix_customers_name ON customers(name);
            CREATE TABLE orders (
              customer_id INTEGER NOT NULL REFERENCES customers(id),
              line INTEGER NOT NULL,
              item TEXT,
              qty INTEGER,
              PRIMARY KEY (customer_id, line)
            );
            CREATE TABLE logs (message TEXT, level INTEGER);
            CREATE VIEW v_active AS SELECT id, name FROM customers WHERE active = 1;
            CREATE TRIGGER trg_logs AFTER INSERT ON customers BEGIN
              INSERT INTO logs(message, level) VALUES ('new customer; ' || NEW.name, 1);
            END;
            """);
        using var tx = c.BeginTransaction();
        var rnd = new Random(42);
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO customers(name, email, balance, score, active, created, photo) VALUES ($n, $e, $b, $s, $a, $c, $p)";
            var pn = cmd.Parameters.Add("$n", SqliteType.Text);
            var pe = cmd.Parameters.Add("$e", SqliteType.Text);
            var pb = cmd.Parameters.Add("$b", SqliteType.Text);
            var ps = cmd.Parameters.Add("$s", SqliteType.Real);
            var pa = cmd.Parameters.Add("$a", SqliteType.Integer);
            var pc = cmd.Parameters.Add("$c", SqliteType.Text);
            var pp = cmd.Parameters.Add("$p", SqliteType.Blob);
            for (var i = 1; i <= customers; i++)
            {
                pn.Value = i % 7 == 0 ? $"O'Brien; \"quoted\" {i}\nline2 \\ back" : $"Customer {i} ünïcödé 中文";
                pe.Value = i % 5 == 0 ? DBNull.Value : $"c{i}@example.com";
                pb.Value = (i * 1.25m).ToString(System.Globalization.CultureInfo.InvariantCulture);
                ps.Value = rnd.NextDouble();
                pa.Value = i % 3 == 0 ? 0 : 1;
                pc.Value = new DateTime(2024, 1, 1).AddMinutes(i).ToString("yyyy-MM-dd HH:mm:ss");
                pp.Value = i % 4 == 0 ? DBNull.Value : new byte[] { (byte)i, 0, 255, (byte)(i >> 8) };
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO orders(customer_id, line, item, qty) VALUES ($c, $l, $i, $q)";
            var pc = cmd.Parameters.Add("$c", SqliteType.Integer);
            var pl = cmd.Parameters.Add("$l", SqliteType.Integer);
            var pi = cmd.Parameters.Add("$i", SqliteType.Text);
            var pq = cmd.Parameters.Add("$q", SqliteType.Integer);
            for (var i = 1; i <= customers; i += 3)
                for (var l = 1; l <= 3; l++)
                {
                    pc.Value = i; pl.Value = l; pi.Value = $"item {l}"; pq.Value = l * i;
                    cmd.ExecuteNonQuery();
                }
        }
        tx.Commit();
    }

    public static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Dumps a table as sorted text lines for comparison.</summary>
    public static List<string> Dump(string file, string table, string orderBy)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT * FROM \"{table}\" ORDER BY {orderBy}";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            var vals = new List<string>();
            for (var i = 0; i < r.FieldCount; i++)
            {
                var v = r.IsDBNull(i) ? "NULL" : r.GetValue(i) switch
                {
                    byte[] b => Convert.ToHexString(b),
                    double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    var o => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture)!
                };
                vals.Add(v);
            }
            list.Add(string.Join("|", vals));
        }
        return list;
    }

    public static long Scalar(string file, string sql)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
