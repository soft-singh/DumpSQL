using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DumpSQL.Core.Models;

namespace DumpSQL.App.Services;

/// <summary>Logo and colour of each database engine (Themes/EngineIcons.xaml).</summary>
public static class EngineIcons
{
    public static Geometry? Icon(DbKind kind) =>
        Application.Current?.TryFindResource("Icon.Engine." + kind) as Geometry
        ?? Application.Current?.TryFindResource("Icon.Server") as Geometry; // SQL Server: a server icon of our own

    public static string DisplayName(DbKind kind) => kind switch
    {
        DbKind.SqlServer => "Microsoft SQL Server",
        DbKind.MySql => "MySQL",
        DbKind.MariaDb => "MariaDB",
        DbKind.Sqlite => "SQLite",
        _ => kind.ToString()
    };

    public static Brush Brush(DbKind kind) =>
        Application.Current?.TryFindResource("Brush.Engine." + kind) as Brush ?? Brushes.SlateGray;
}

/// <summary>Binds a DbKind or a ConnectionProfile to its engine logo; ConverterParameter="brush" gives its colour.</summary>
public sealed class EngineIconConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        DbKind? kind = value switch { DbKind k => k, ConnectionProfile p => p.Kind, _ => null };
        if (kind is not { } k2) return null;
        return (parameter as string) switch
        {
            "brush" => EngineIcons.Brush(k2),
            "name" => EngineIcons.DisplayName(k2),
            _ => EngineIcons.Icon(k2)
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
