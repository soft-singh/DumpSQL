using System.IO.Compression;
using System.Text;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Formats;

/// <summary>
/// DumpSQL binary chunk (.dsb): typed, compact and engine neutral.
/// <code>
/// "DSB1" | compression:byte | payload (optionally compressed):
///   columns:int32 { name:string generic:byte }*
///   rows:int32 { value }*
///   value = tag:byte + payload
/// </code>
/// </summary>
public static class BinaryChunk
{
    private static readonly byte[] Magic = "DSB1"u8.ToArray();

    private enum Tag : byte
    {
        Null = 0, False = 1, True = 2, UInt8 = 3, Int16 = 4, Int32 = 5, Int64 = 6, Decimal = 7, Single = 8, Double = 9,
        String = 10, Bytes = 11, DateTime = 12, DateTimeOffset = 13, TimeSpan = 14, Guid = 15, Int8 = 16,
        UInt16 = 17, UInt32 = 18, UInt64 = 19, DateOnly = 20, TimeOnly = 21
    }

    public static void Write(Stream output, CompressionKind compression, IReadOnlyList<ColumnInfo> columns, IReadOnlyList<object?[]> rows)
    {
        output.Write(Magic);
        output.WriteByte((byte)compression);
        using var payload = Compress(output, compression);
        using var w = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true);
        w.Write(columns.Count);
        foreach (var c in columns)
        {
            w.Write(c.Name);
            w.Write((byte)c.Generic);
        }
        w.Write(rows.Count);
        foreach (var row in rows)
            for (var i = 0; i < columns.Count; i++)
                WriteValue(w, row[i]);
        w.Flush();
    }

    public static (List<(string name, GenericType type)> columns, List<object?[]> rows) Read(Stream input)
    {
        var head = new byte[5];
        input.ReadExactly(head);
        if (!head.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("Not a DumpSQL binary chunk.");
        using var payload = Decompress(input, (CompressionKind)head[4]);
        using var r = new BinaryReader(payload, Encoding.UTF8, leaveOpen: true);
        var colCount = r.ReadInt32();
        var cols = new List<(string, GenericType)>(colCount);
        for (var i = 0; i < colCount; i++) cols.Add((r.ReadString(), (GenericType)r.ReadByte()));
        var rowCount = r.ReadInt32();
        var rows = new List<object?[]>(rowCount);
        for (var n = 0; n < rowCount; n++)
        {
            var row = new object?[colCount];
            for (var i = 0; i < colCount; i++) row[i] = ReadValue(r);
            rows.Add(row);
        }
        return (cols, rows);
    }

    public static Stream Compress(Stream output, CompressionKind kind) => kind switch
    {
        CompressionKind.GZip => new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true),
        CompressionKind.Brotli => new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true),
        _ => new NonClosingStream(output)
    };

    public static Stream Decompress(Stream input, CompressionKind kind) => kind switch
    {
        CompressionKind.GZip => new GZipStream(input, CompressionMode.Decompress, leaveOpen: true),
        CompressionKind.Brotli => new BrotliStream(input, CompressionMode.Decompress, leaveOpen: true),
        _ => new NonClosingStream(input)
    };

    private static void WriteValue(BinaryWriter w, object? v)
    {
        switch (v)
        {
            case null or DBNull: w.Write((byte)Tag.Null); break;
            case bool b: w.Write((byte)(b ? Tag.True : Tag.False)); break;
            case byte x: w.Write((byte)Tag.UInt8); w.Write(x); break;
            case sbyte x: w.Write((byte)Tag.Int8); w.Write(x); break;
            case short x: w.Write((byte)Tag.Int16); w.Write(x); break;
            case ushort x: w.Write((byte)Tag.UInt16); w.Write(x); break;
            case int x: w.Write((byte)Tag.Int32); w.Write(x); break;
            case uint x: w.Write((byte)Tag.UInt32); w.Write(x); break;
            case long x: w.Write((byte)Tag.Int64); w.Write(x); break;
            case ulong x: w.Write((byte)Tag.UInt64); w.Write(x); break;
            case decimal x: w.Write((byte)Tag.Decimal); w.Write(x); break;
            case float x: w.Write((byte)Tag.Single); w.Write(x); break;
            case double x: w.Write((byte)Tag.Double); w.Write(x); break;
            case string s: w.Write((byte)Tag.String); w.Write(s); break;
            case byte[] bytes: w.Write((byte)Tag.Bytes); w.Write7BitEncodedInt(bytes.Length); w.Write(bytes); break;
            case DateTime d: w.Write((byte)Tag.DateTime); w.Write(d.ToBinary()); break;
            case DateTimeOffset o: w.Write((byte)Tag.DateTimeOffset); w.Write(o.Ticks); w.Write((short)o.Offset.TotalMinutes); break;
            case TimeSpan t: w.Write((byte)Tag.TimeSpan); w.Write(t.Ticks); break;
            case Guid g: w.Write((byte)Tag.Guid); w.Write(g.ToByteArray()); break;
            case DateOnly d: w.Write((byte)Tag.DateOnly); w.Write(d.DayNumber); break;
            case TimeOnly t: w.Write((byte)Tag.TimeOnly); w.Write(t.Ticks); break;
            case char c: w.Write((byte)Tag.String); w.Write(c.ToString()); break;
            default: w.Write((byte)Tag.String); w.Write(Providers.ValueConverter.ToText(v)); break;
        }
    }

    private static object? ReadValue(BinaryReader r)
    {
        var tag = (Tag)r.ReadByte();
        return tag switch
        {
            Tag.Null => null,
            Tag.False => false,
            Tag.True => true,
            Tag.UInt8 => r.ReadByte(),
            Tag.Int8 => r.ReadSByte(),
            Tag.Int16 => r.ReadInt16(),
            Tag.UInt16 => r.ReadUInt16(),
            Tag.Int32 => r.ReadInt32(),
            Tag.UInt32 => r.ReadUInt32(),
            Tag.Int64 => r.ReadInt64(),
            Tag.UInt64 => r.ReadUInt64(),
            Tag.Decimal => r.ReadDecimal(),
            Tag.Single => r.ReadSingle(),
            Tag.Double => r.ReadDouble(),
            Tag.String => r.ReadString(),
            Tag.Bytes => r.ReadBytes(r.Read7BitEncodedInt()),
            Tag.DateTime => DateTime.FromBinary(r.ReadInt64()),
            Tag.DateTimeOffset => new DateTimeOffset(r.ReadInt64(), TimeSpan.FromMinutes(r.ReadInt16())),
            Tag.TimeSpan => new TimeSpan(r.ReadInt64()),
            Tag.Guid => new Guid(r.ReadBytes(16)),
            Tag.DateOnly => DateOnly.FromDayNumber(r.ReadInt32()),
            Tag.TimeOnly => new TimeOnly(r.ReadInt64()),
            _ => throw new InvalidDataException($"Unknown value tag {(byte)tag}.")
        };
    }

    /// <summary>Wrapper that does not close the inner stream.</summary>
    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
