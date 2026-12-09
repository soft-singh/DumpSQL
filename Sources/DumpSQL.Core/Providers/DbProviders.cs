using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

public static class DbProviders
{
    private static readonly SqlServerProvider SqlServer = new();
    private static readonly MySqlProvider MySql = new(DbKind.MySql);
    private static readonly MySqlProvider MariaDb = new(DbKind.MariaDb);
    private static readonly SqliteProvider Sqlite = new();

    public static IDbProvider Get(DbKind kind) => kind switch
    {
        DbKind.SqlServer => SqlServer,
        DbKind.MySql => MySql,
        DbKind.MariaDb => MariaDb,
        DbKind.Sqlite => Sqlite,
        _ => throw new NotSupportedException(kind.ToString())
    };
}
