using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Formats;

public sealed class BackupTableEntry
{
    public string? Schema { get; set; }
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Rows { get; set; }
    public int Chunks { get; set; }
    public bool Complete { get; set; }
}

/// <summary>backup.json: describes the content of a backup folder.</summary>
public sealed class BackupInfo
{
    public int FormatVersion { get; set; } = 1;
    public string Tool { get; set; } = "DumpSQL";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public DbKind SourceKind { get; set; }
    public string? SourceDatabase { get; set; }
    public string? ServerVersion { get; set; }

    /// <summary>Default character set and collation of the source database (MySQL/MariaDB), for CREATE DATABASE.</summary>
    public string? DatabaseCharset { get; set; }
    public string? DatabaseCollation { get; set; }

    /// <summary>
    /// MySQL/MariaDB TIMESTAMP values were read in UTC (2.2 and later). Older backups hold them in the source
    /// server's time zone and are restored as before.
    /// </summary>
    public bool TimestampsUtc { get; set; }
    public BackupFormat Format { get; set; }
    public CompressionKind Compression { get; set; }

    /// <summary>Dialect of SQL chunks.</summary>
    public DbKind SqlDialect { get; set; }

    public bool IncludesData { get; set; } = true;
    public bool Complete { get; set; }

    /// <summary>Single SQL file written at the end of the backup (file name inside the backup folder).</summary>
    public string? SingleFile { get; set; }

    /// <summary>The chunk files were deleted after the single SQL file was written: restore that file instead.</summary>
    public bool ChunksRemoved { get; set; }
    public List<BackupTableEntry> Tables { get; set; } = [];
}

/// <summary>
/// Folder structure of a backup:
/// <code>
/// job.dsjob              job state (resume)
/// backup.json            content description
/// schema/&lt;t&gt;.json        table definition (engine neutral)
/// schema/&lt;t&gt;.sql         CREATE TABLE in the backup dialect
/// schema/objects.json    views / routines / triggers
/// data/&lt;t&gt;/000001.dsb   data chunks (or .sql / .sql.gz / .sql.br)
/// </code>
/// </summary>
public sealed class BackupLayout(string root)
{
    public const string InfoFileName = "backup.json";
    public const string JobFileName = "job" + JobManifest.Extension;

    public string Root { get; } = Path.GetFullPath(root);
    public string InfoFile => Path.Combine(Root, InfoFileName);
    public string JobFile => Path.Combine(Root, JobFileName);
    public string SchemaDir => Path.Combine(Root, "schema");
    public string DataDir => Path.Combine(Root, "data");
    public string ObjectsFile => Path.Combine(SchemaDir, "objects.json");

    public static bool IsBackupFolder(string path) => File.Exists(Path.Combine(path, InfoFileName));

    public static string FolderName(string? schema, string table)
    {
        var name = string.IsNullOrEmpty(schema) ? table : schema + "." + table;
        var safe = new StringBuilder();
        foreach (var ch in name) safe.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_');
        var s = safe.ToString();
        if (s.Length > 60) s = s[..60];
        // short hash keeps names unique (case-insensitive file systems, sanitized characters)
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(name)))[..6].ToLowerInvariant();
        return $"{s}_{hash}";
    }

    public string SchemaJson(string folder) => Path.Combine(SchemaDir, folder + ".json");
    public string SchemaSql(string folder) => Path.Combine(SchemaDir, folder + ".sql");
    public string TableDataDir(string folder) => Path.Combine(DataDir, folder);

    public static string ChunkExtension(BackupFormat format, CompressionKind compression) => format switch
    {
        BackupFormat.Binary => ".dsb",
        _ => compression switch
        {
            CompressionKind.GZip => ".sql.gz",
            CompressionKind.Brotli => ".sql.br",
            _ => ".sql"
        }
    };

    public string ChunkFile(string folder, int index, BackupFormat format, CompressionKind compression) =>
        Path.Combine(TableDataDir(folder), index.ToString("D6") + ChunkExtension(format, compression));

    public BackupInfo? LoadInfo() => File.Exists(InfoFile) ? Json.Load<BackupInfo>(InfoFile) : null;

    public void SaveInfo(BackupInfo info) => Json.SaveAtomic(InfoFile, info);

    public TableSchema LoadSchema(string folder) =>
        Json.Load<TableSchema>(SchemaJson(folder)) ?? throw new InvalidDataException($"Missing schema for {folder}.");
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static T? Load<T>(string path)
    {
        using var fs = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(fs, Options);
    }

    /// <summary>Writes to a temp file and renames it, so a crash never leaves a half written file.</summary>
    public static void SaveAtomic<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, value, Options);
            fs.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
