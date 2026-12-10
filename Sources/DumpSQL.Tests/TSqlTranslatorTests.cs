using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;

namespace DumpSQL.Tests;

public class TSqlTranslatorTests
{
    internal const string View1 = """
        CREATE VIEW [dbo].[vCustomerOrders] AS
        SELECT TOP 100 PERCENT c.[Id], c.[FirstName] + N' ' + c.[LastName] AS FullName, ISNULL(o.Total, 0) AS Total,
               CONVERT(varchar(10), o.OrderDate, 120) AS OrderDay, LEN(c.FirstName) AS NameLength,
               DATEADD(day, 1, o.OrderDate) AS NextDay, IIF(c.Active = 1, 'yes', 'no') AS IsActive
        FROM dbo.Customers c WITH (NOLOCK)
        LEFT JOIN [dbo].[Orders] o (NOLOCK) ON o.CustomerId = c.Id
        WHERE c.Active = 1
        ORDER BY c.Id, o.Id
        """;

    internal const string View2 = """
        CREATE VIEW dbo.vLastCustomers AS
        SELECT * FROM (SELECT TOP 2 Id, FirstName FROM dbo.Customers ORDER BY Id DESC) x
        """;

    internal const string ProcAddOrder = """
        CREATE PROCEDURE [dbo].[usp_AddOrder]
            @CustomerId INT,
            @Amount DECIMAL(10,2) = 0,
            @NewId INT OUTPUT
        AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @Count INT = 0, @Msg NVARCHAR(200)
            SELECT @Count = COUNT(*) FROM dbo.Orders WHERE CustomerId = @CustomerId
            IF @Count >= 3
            BEGIN
                RAISERROR('Too many orders', 16, 1)
                RETURN
            END
            ELSE IF @Amount <= 0
                SET @Amount = 1
            ELSE
                PRINT 'ok'
            BEGIN TRAN
            INSERT INTO dbo.Orders (CustomerId, Total, OrderDate) VALUES (@CustomerId, @Amount, GETDATE())
            SET @NewId = SCOPE_IDENTITY()
            COMMIT TRANSACTION
            SET @Msg = 'Order ' + CAST(@NewId AS NVARCHAR(10)) + ' added'
            SELECT @Msg AS Message
        END
        """;

    internal const string ProcNumbers = """
        CREATE PROC dbo.usp_Numbers @Max int AS
        SET NOCOUNT ON
        CREATE TABLE #n (i INT NOT NULL PRIMARY KEY, sq INT NULL)
        DECLARE @i int
        SET @i = 1
        WHILE @i <= @Max
        BEGIN
          IF @i = 4 BEGIN SET @i += 1 CONTINUE END
          INSERT INTO #n (i, sq) VALUES (@i, @i * @i)
          SET @i = @i + 1
          IF @i > 100 BREAK
        END
        SELECT TOP (@Max) i, sq FROM #n ORDER BY i
        DROP TABLE #n
        """;

    internal const string FuncFullName = """
        CREATE FUNCTION dbo.fnFullName(@First NVARCHAR(50), @Last NVARCHAR(50))
        RETURNS NVARCHAR(101)
        AS
        BEGIN
          DECLARE @r NVARCHAR(101)
          SET @r = LTRIM(RTRIM(ISNULL(@First, '') + ' ' + ISNULL(@Last, '')))
          RETURN @r
        END
        """;

    internal const string ProcRecalc = """
        CREATE PROCEDURE dbo.usp_Recalc AS
        UPDATE c SET c.OrderCount = x.Cnt
        FROM dbo.Customers c INNER JOIN (SELECT CustomerId, COUNT(*) Cnt FROM dbo.Orders GROUP BY CustomerId) x ON x.CustomerId = c.Id
        EXEC dbo.usp_Numbers 2
        """;

    private static DbObjectInfo Obj(string type, string name, string sql) => new() { Schema = "dbo", Name = name, Type = type, Definition = sql };

    private static TSqlToMySqlTranslator Translator() => new(["dbo"], ["FirstName", "LastName"]);

    [Fact]
    public void View_IsTranslated()
    {
        var r = Translator().Translate(Obj("VIEW", "vCustomerOrders", View1));
        Assert.True(r.Success, r.Error);
        var sql = r.Sql!;
        Assert.StartsWith("CREATE OR REPLACE VIEW `vCustomerOrders` AS", sql);
        Assert.Contains("CONCAT(c.`FirstName`, ' ', c.`LastName`)", sql.Replace("`c`.", "c."));
        Assert.Contains("IFNULL(", sql);
        Assert.Contains("DATE_FORMAT(", sql);
        Assert.Contains("DATE_ADD(", sql);
        Assert.DoesNotContain("NOLOCK", sql);
        Assert.DoesNotContain("TOP", sql);
        Assert.DoesNotContain("[", sql);
        Assert.DoesNotContain("dbo", sql);
    }

    [Theory]
    [InlineData("TRIGGER", "CREATE TRIGGER trg ON dbo.Orders AFTER INSERT AS INSERT INTO log SELECT Id FROM inserted", "triggers")]
    [InlineData("PROCEDURE", "CREATE PROCEDURE p AS BEGIN TRY SELECT 1 END TRY BEGIN CATCH SELECT 2 END CATCH", "TRY/CATCH")]
    [InlineData("PROCEDURE", "CREATE PROCEDURE p AS DECLARE c CURSOR FOR SELECT 1", "variable expected")]
    [InlineData("PROCEDURE", "CREATE PROCEDURE p AS DECLARE @c CURSOR", "cursors")]
    [InlineData("PROCEDURE", "CREATE PROCEDURE p @sql nvarchar(max) AS EXEC (@sql)", "dynamic SQL")]
    [InlineData("PROCEDURE", "CREATE PROCEDURE p AS EXEC sp_executesql N'SELECT 1'", "sp_executesql")]
    [InlineData("FUNCTION", "CREATE FUNCTION f() RETURNS TABLE AS RETURN (SELECT 1 AS a)", "table valued")]
    [InlineData("VIEW", "CREATE VIEW v AS SELECT a.x FROM a CROSS APPLY b", "APPLY")]
    [InlineData("VIEW", "CREATE VIEW v AS SELECT FORMAT(GETDATE(), 'yyyy') AS y", "FORMAT")]
    public void Unsupported_IsReported(string type, string sql, string reason)
    {
        var r = Translator().Translate(Obj(type, "x", sql));
        Assert.False(r.Success);
        Assert.Contains(reason, r.Error, StringComparison.OrdinalIgnoreCase);
    }

    [MySqlFact]
    public async Task Translated_Objects_Run_On_MariaDb()
    {
        var p = Environment.GetEnvironmentVariable("DUMPSQL_TEST_MYSQL")!.Split(';');
        var profile = new ConnectionProfile { Kind = DbKind.MariaDb, Host = p[0], Port = int.Parse(p[1]), User = p[2], Password = p[3] };
        const string db = "dumpsql_tsql";
        await using (var s = await ConnectionFactory.OpenAsync(profile, null, CancellationToken.None))
            await s.ExecuteAsync($"DROP DATABASE IF EXISTS {db}; CREATE DATABASE {db}", CancellationToken.None);
        await using var c = await ConnectionFactory.OpenAsync(profile, db, CancellationToken.None);
        foreach (var sql in new[]
                 {
                     "CREATE TABLE Customers (Id INT AUTO_INCREMENT PRIMARY KEY, FirstName VARCHAR(50), LastName VARCHAR(50), Active TINYINT(1), OrderCount INT NULL)",
                     "CREATE TABLE Orders (Id INT AUTO_INCREMENT PRIMARY KEY, CustomerId INT, Total DECIMAL(10,2), OrderDate DATETIME)",
                     "INSERT INTO Customers (FirstName, LastName, Active) VALUES ('Ann', 'Lee', 1), ('Bob', NULL, 1), ('Cy', 'Zed', 0), ('Di', 'Ng', 1)",
                     "INSERT INTO Orders (CustomerId, Total, OrderDate) VALUES (1, 10.5, '2024-03-01 10:00:00'), (1, 20, '2024-03-02 11:00:00')"
                 })
            await c.ExecuteAsync(sql, CancellationToken.None);

        var t = Translator();
        foreach (var (type, name, def) in new[]
                 {
                     ("VIEW", "vCustomerOrders", View1), ("VIEW", "vLastCustomers", View2), ("PROCEDURE", "usp_AddOrder", ProcAddOrder),
                     ("PROCEDURE", "usp_Numbers", ProcNumbers), ("FUNCTION", "fnFullName", FuncFullName), ("PROCEDURE", "usp_Recalc", ProcRecalc)
                 })
        {
            var r = t.Translate(Obj(type, name, def));
            Assert.True(r.Success, $"{name}: {r.Error}");
            try { await c.ExecuteAsync(r.Sql!, CancellationToken.None); }
            catch (Exception ex) { Assert.Fail($"{name}: {ex.Message}\n{r.Sql}"); }
        }

        async Task<List<string>> Q(string sql)
        {
            await using var cmd = c.CreateCommand(sql);
            await using var rd = await cmd.ExecuteReaderAsync();
            var rows = new List<string>();
            do
            {
                while (await rd.ReadAsync())
                    rows.Add(string.Join("|", Enumerable.Range(0, rd.FieldCount).Select(i => rd.IsDBNull(i) ? "NULL" : rd.GetValue(i) is DateTime d ? d.ToString("yyyy-MM-dd HH:mm:ss") : Convert.ToString(rd.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            } while (await rd.NextResultAsync());
            return rows;
        }

        Assert.Equal(
            ["1|Ann Lee|10.50|2024-03-01|3|2024-03-02 10:00:00|yes", "1|Ann Lee|20.00|2024-03-02|3|2024-03-03 11:00:00|yes", "2|NULL|0.00|NULL|3|NULL|yes", "4|Di Ng|0.00|NULL|2|NULL|yes"],
            await Q("SELECT Id, FullName, Total, OrderDay, NameLength, NextDay, IsActive FROM vCustomerOrders"));
        Assert.Equal(["4|Di", "3|Cy"], await Q("SELECT * FROM vLastCustomers"));
        Assert.Equal(["Ann Lee", "Bob", "Lee"], await Q("SELECT fnFullName('Ann', 'Lee') UNION ALL SELECT fnFullName('Bob', NULL) UNION ALL SELECT fnFullName(NULL, 'Lee')"));
        Assert.Equal(["1|1", "2|4", "3|9", "5|25"], await Q("CALL usp_Numbers(5)"));

        Assert.Equal(["Order 3 added"], await Q("CALL usp_AddOrder(1, 0, @id)"));
        Assert.Equal(["3"], await Q("SELECT @id"));
        Assert.Equal(["1.00"], await Q("SELECT Total FROM Orders WHERE Id = 3")); // ELSE IF branch: amount 0 → 1
        var err = await Assert.ThrowsAnyAsync<Exception>(() => Q("CALL usp_AddOrder(1, 5, @id)"));
        Assert.Contains("Too many orders", err.Message);

        Assert.Equal(["1|1", "2|4"], await Q("CALL usp_Recalc()"));
        Assert.Equal(["1|3", "2|NULL"], await Q("SELECT Id, OrderCount FROM Customers WHERE Id <= 2 ORDER BY Id"));
    }
}
