using System.Globalization;

namespace DumpSQL.Core.Engine;

/// <summary>JSON friendly value with its CLR type preserved (paging keys in job files).</summary>
public sealed class TypedValue
{
    public string T { get; set; } = "null";
    public string? V { get; set; }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static TypedValue From(object? value) => value switch
    {
        null or DBNull => new TypedValue(),
        bool b => new TypedValue { T = "bool", V = b ? "1" : "0" },
        byte x => new TypedValue { T = "u8", V = x.ToString(Inv) },
        sbyte x => new TypedValue { T = "i8", V = x.ToString(Inv) },
        short x => new TypedValue { T = "i16", V = x.ToString(Inv) },
        ushort x => new TypedValue { T = "u16", V = x.ToString(Inv) },
        int x => new TypedValue { T = "i32", V = x.ToString(Inv) },
        uint x => new TypedValue { T = "u32", V = x.ToString(Inv) },
        long x => new TypedValue { T = "i64", V = x.ToString(Inv) },
        ulong x => new TypedValue { T = "u64", V = x.ToString(Inv) },
        decimal x => new TypedValue { T = "dec", V = x.ToString(Inv) },
        double x => new TypedValue { T = "f64", V = x.ToString("R", Inv) },
        float x => new TypedValue { T = "f32", V = x.ToString("R", Inv) },
        string s => new TypedValue { T = "str", V = s },
        Guid g => new TypedValue { T = "guid", V = g.ToString() },
        DateTime d => new TypedValue { T = "dt", V = d.Ticks.ToString(Inv) + "|" + (int)d.Kind },
        DateTimeOffset o => new TypedValue { T = "dto", V = o.Ticks.ToString(Inv) + "|" + o.Offset.Ticks.ToString(Inv) },
        TimeSpan t => new TypedValue { T = "ts", V = t.Ticks.ToString(Inv) },
        DateOnly d => new TypedValue { T = "date", V = d.DayNumber.ToString(Inv) },
        TimeOnly t => new TypedValue { T = "time", V = t.Ticks.ToString(Inv) },
        byte[] b => new TypedValue { T = "bin", V = Convert.ToBase64String(b) },
        _ => new TypedValue { T = "str", V = Convert.ToString(value, Inv) }
    };

    public object? ToObject() => T switch
    {
        "null" => null,
        "bool" => V == "1",
        "u8" => byte.Parse(V!, Inv),
        "i8" => sbyte.Parse(V!, Inv),
        "i16" => short.Parse(V!, Inv),
        "u16" => ushort.Parse(V!, Inv),
        "i32" => int.Parse(V!, Inv),
        "u32" => uint.Parse(V!, Inv),
        "i64" => long.Parse(V!, Inv),
        "u64" => ulong.Parse(V!, Inv),
        "dec" => decimal.Parse(V!, Inv),
        "f64" => double.Parse(V!, Inv),
        "f32" => float.Parse(V!, Inv),
        "guid" => Guid.Parse(V!),
        "dt" => new DateTime(long.Parse(V!.Split('|')[0], Inv), (DateTimeKind)int.Parse(V.Split('|')[1], Inv)),
        "dto" => new DateTimeOffset(long.Parse(V!.Split('|')[0], Inv), new TimeSpan(long.Parse(V.Split('|')[1], Inv))),
        "ts" => new TimeSpan(long.Parse(V!, Inv)),
        "date" => DateOnly.FromDayNumber(int.Parse(V!, Inv)),
        "time" => new TimeOnly(long.Parse(V!, Inv)),
        "bin" => Convert.FromBase64String(V!),
        _ => V
    };
}
