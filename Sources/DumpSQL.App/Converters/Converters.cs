using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DumpSQL.Core.Engine;

namespace DumpSQL.App.Converters;

public sealed class BytesToSizeConverter : IValueConverter
{
    public static string Format(long? bytes)
    {
        if (bytes is null) return "";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes.Value;
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{v:N0} {units[u]}" : $"{v:N1} {units[u]}";
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null ? "" : Format(System.Convert.ToInt64(value, CultureInfo.InvariantCulture));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class NullableNumberConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null ? "" : System.Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString("N0", culture);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter is "invert") b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is Visibility.Visible;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

public sealed class LogLevelBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        JobLogLevel.Error => Brushes.Firebrick,
        JobLogLevel.Warning => Brushes.DarkGoldenrod,
        _ => Brushes.Black
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Shows binary values as a short hex preview in data grids.</summary>
public sealed class BinaryPreviewConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        byte[] b when b.Length <= 32 => "0x" + System.Convert.ToHexString(b),
        byte[] b => $"0x{System.Convert.ToHexString(b, 0, 32)}… ({b.Length:N0} bytes)",
        DBNull => "(NULL)",
        _ => value ?? ""
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
