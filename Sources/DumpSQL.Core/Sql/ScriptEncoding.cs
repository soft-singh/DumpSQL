using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace DumpSQL.Core.Sql;

/// <summary>
/// The encoding of a .sql file, chosen like HeidiSQL does: a UTF-8 byte order mark or valid UTF-8 means UTF-8;
/// anything else (e.g. a file saved as "ANSI" by Notepad, Excel or an older tool) is read in the Windows ANSI code
/// page. Reading such a file as UTF-8 turns characters like ’ – into U+FFFD, which a latin1 column rejects
/// ("Incorrect string value: '\xEF\xBF\xBD…'").
/// </summary>
public static class ScriptEncoding
{
    public static readonly Encoding Utf8 = new UTF8Encoding(false);

    static ScriptEncoding() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>The system's ANSI code page (Windows-1252 in western locales).</summary>
    public static Encoding Ansi
    {
        get
        {
            var cp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            if (cp is <= 0 or 65001) cp = 1252;
            try { return Encoding.GetEncoding(cp); }
            catch (Exception) { return Encoding.GetEncoding(1252); }
        }
    }

    public static bool IsUtf8(Encoding e) => e.CodePage == Encoding.UTF8.CodePage;

    /// <summary>The encoding of a file (a .gz file is looked at decompressed).</summary>
    public static Encoding Detect(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using Stream s = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(fs, CompressionMode.Decompress) : fs;
        return Detect(s);
    }

    /// <summary>Reads the stream to its end (or to its first byte that is not UTF-8).</summary>
    public static Encoding Detect(Stream stream)
    {
        var decoder = new UTF8Encoding(false, throwOnInvalidBytes: true).GetDecoder();
        var bytes = new byte[1 << 16];
        var chars = new char[bytes.Length + 4];
        int n;
        try
        {
            while ((n = stream.Read(bytes, 0, bytes.Length)) > 0)
                decoder.GetChars(bytes, 0, n, chars, 0, flush: false);
            decoder.GetChars(bytes, 0, 0, chars, 0, flush: true); // a sequence cut off at the end
        }
        catch (DecoderFallbackException)
        {
            return Ansi;
        }
        return Utf8;
    }

    /// <summary>The whole file as text, in its detected encoding (a byte order mark is removed).</summary>
    public static string ReadAllText(string path) => File.ReadAllText(path, Detect(path));

    /// <summary>A short name for the log: "UTF-8" or "ANSI (Windows-1252)".</summary>
    public static string Describe(Encoding e) => IsUtf8(e) ? "UTF-8" : $"ANSI ({e.WebName switch { "windows-1252" => "Windows-1252", var w => w }})";
}
