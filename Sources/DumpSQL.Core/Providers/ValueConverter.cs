using System.Globalization;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Providers;

/// <summary>Converts values read from one engine into CLR values suitable for a column of a given generic type.</summary>
public static class ValueConverter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK", "yyyy-MM-dd HH:mm:ss.FFFFFFFK", "o"
    ];

    public static object? Convert(object? value, GenericType target)
    {
        if (value is null or DBNull) return null;
        try
        {
            return target switch
            {
                GenericType.Boolean => ToBool(value),
                GenericType.Int8 or GenericType.Int16 or GenericType.Int32 or GenericType.Int64 => ToInteger(value),
                GenericType.Decimal => ToDecimal(value),
                GenericType.Single or GenericType.Double => ToDouble(value),
                GenericType.String or GenericType.FixedString or GenericType.Text or GenericType.Json or GenericType.Xml => ToText(value),
                GenericType.Binary or GenericType.FixedBinary or GenericType.Blob => ToBytes(value),
                GenericType.Date => ToDateTime(value) is DateTime d ? d.Date : value,
                GenericType.Time => ToTime(value),
                GenericType.DateTime => ToDateTime(value),
                GenericType.DateTimeOffset => ToDateTimeOffset(value),
                GenericType.Guid => ToGuid(value),
                _ => Normalize(value)
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            // Leave the value as is and let the server decide.
            return Normalize(value);
        }
    }

    /// <summary>Converts provider specific types into plain CLR types.</summary>
    public static object? Normalize(object? value) => value switch
    {
        null or DBNull => null,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        TimeOnly t => t.ToTimeSpan(),
        char c => c.ToString(),
        char[] cs => new string(cs),
        _ => value
    };

    private static object ToBool(object v) => v switch
    {
        bool b => b,
        string s => s.Trim() is "1" or "true" or "True" or "TRUE" or "y" or "Y" or "yes",
        byte[] bytes => bytes.Any(x => x != 0),
        _ => System.Convert.ToInt64(v, Inv) != 0
    };

    private static object ToInteger(object v) => v switch
    {
        bool b => b ? 1L : 0L,
        ulong u => u <= long.MaxValue ? (long)u : u,
        string s => long.TryParse(s.Trim(), NumberStyles.Integer, Inv, out var l) ? l
            : ulong.TryParse(s.Trim(), NumberStyles.Integer, Inv, out var ul) ? ul
            : (object)decimal.Parse(s.Trim(), NumberStyles.Float, Inv),
        decimal d => d == Math.Truncate(d) && d >= long.MinValue && d <= long.MaxValue ? (long)d : d,
        double d => (long)d,
        float f => (long)f,
        byte[] bytes => BytesToLong(bytes),
        _ => System.Convert.ToInt64(v, Inv)
    };

    private static long BytesToLong(byte[] b)
    {
        long r = 0;
        foreach (var x in b) r = (r << 8) | x; // big endian (MySQL BIT, SQL Server rowversion)
        return r;
    }

    private static object ToDecimal(object v) => v switch
    {
        decimal d => d,
        string s => decimal.Parse(s.Trim(), NumberStyles.Float, Inv),
        double d when double.IsNaN(d) || double.IsInfinity(d) => d,
        bool b => b ? 1m : 0m,
        _ => System.Convert.ToDecimal(v, Inv)
    };

    private static object ToDouble(object v) => v switch
    {
        double d => d,
        float f => (double)f,
        string s => double.Parse(s.Trim(), NumberStyles.Float, Inv),
        bool b => b ? 1d : 0d,
        _ => System.Convert.ToDouble(v, Inv)
    };

    public static string ToText(object v) => v switch
    {
        string s => s,
        DateTime d => d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", Inv),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", Inv),
        DateOnly d => d.ToString("yyyy-MM-dd", Inv),
        TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", Inv),
        TimeSpan t => t.ToString("c", Inv),
        bool b => b ? "1" : "0",
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        IFormattable f => f.ToString(null, Inv),
        _ => v.ToString() ?? ""
    };

    private static object ToBytes(object v) => v switch
    {
        byte[] b => b,
        string s => System.Text.Encoding.UTF8.GetBytes(s),
        Guid g => g.ToByteArray(),
        bool b => new[] { b ? (byte)1 : (byte)0 },
        long or int or short or ulong or uint => Enumerable.Reverse(BitConverter.GetBytes(System.Convert.ToInt64(v, Inv))).ToArray(),
        _ => System.Text.Encoding.UTF8.GetBytes(ToText(v))
    };

    private static object ToDateTime(object v) => v switch
    {
        DateTime d => d,
        DateTimeOffset o => o.DateTime,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        string s => DateTime.ParseExact(s.Trim(), DateFormats, Inv, DateTimeStyles.AllowWhiteSpaces),
        long l => DateTimeOffset.FromUnixTimeSeconds(l).UtcDateTime,
        double d => DateTime.FromOADate(d),
        _ => v
    };

    private static object ToDateTimeOffset(object v) => v switch
    {
        DateTimeOffset o => o,
        DateTime d => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), TimeSpan.Zero),
        string s => DateTimeOffset.Parse(s.Trim(), Inv, DateTimeStyles.AssumeUniversal),
        _ => v
    };

    private static object ToTime(object v) => v switch
    {
        TimeSpan t => t,
        TimeOnly t => t.ToTimeSpan(),
        DateTime d => d.TimeOfDay,
        string s => TimeSpan.TryParse(s.Trim(), Inv, out var ts) ? ts : DateTime.Parse(s, Inv).TimeOfDay,
        _ => v
    };

    private static object ToGuid(object v) => v switch
    {
        Guid g => g,
        string s => Guid.Parse(s),
        byte[] { Length: 16 } b => new Guid(b),
        _ => v
    };
}
