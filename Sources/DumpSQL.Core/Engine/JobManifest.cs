using System.Text.Json.Serialization;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Engine;

public enum JobType
{
    /// <summary>Database → backup folder (SQL or binary chunks).</summary>
    Backup,
    /// <summary>Backup folder → database.</summary>
    Restore,
    /// <summary>Database → database (any engine, including SQLite files).</summary>
    Transfer,
    /// <summary>Run an external .sql / .sql.gz script.</summary>
    ImportScript
}

public enum JobStatus
{
    New,
    Scheduled,
    Running,
    Paused,
    AutoPaused,
    WaitingWindow,
    Retrying,
    Completed,
    Failed,
    Stopped
}

public enum BackupFormat
{
    /// <summary>Compact, typed, engine neutral binary chunks (.dsb). Can be restored to any engine.</summary>
    Binary,
    /// <summary>Plain SQL INSERT statements in one dialect.</summary>
    Sql
}

public enum CompressionKind
{
    None,
    GZip,
    Brotli
}

public enum TableMode
{
    CreateIfMissing,
    DropAndCreate,
    Truncate,
    Append
}

public enum CompletionAction
{
    None,
    Sleep,
    Hibernate,
    Shutdown
}

public enum TableStatus
{
    Pending,
    Running,
    Done,
    Skipped,
    Failed
}

public sealed class JobEndpoint
{
    public ConnectionProfile? Profile { get; set; }
    public string? Database { get; set; }

    /// <summary>Backup folder or script file. Stored relative to the job file when inside its folder.</summary>
    public string? Path { get; set; }
}

public sealed class JobOptions
{
    /// <summary>
    /// MySQL/MariaDB TIMESTAMP values are read (and, for transfers, written) with the session in UTC.
    /// Null for jobs made by versions before 2.2, which used the server's time zone; decided when the job first runs.
    /// </summary>
    public bool? UtcTimestamps { get; set; }

    public BackupFormat Format { get; set; } = BackupFormat.Binary;
    public CompressionKind Compression { get; set; } = CompressionKind.GZip;

    /// <summary>Dialect of SQL backups; null = same as the source.</summary>
    public DbKind? SqlDialect { get; set; }

    /// <summary>
    /// Backup as one .sql file (in the backup folder). The data is still downloaded in chunks, so the job can be paused
    /// and resumed; at the end the chunks are joined into the single file and then deleted (unless <see cref="KeepChunks"/>).
    /// </summary>
    public bool SingleSqlFile { get; set; }

    /// <summary>
    /// With <see cref="SingleSqlFile"/>: the .sql (.sql.gz) file to write, chosen by the user. The job then works in
    /// the folder "&lt;file&gt;.parts" next to it (Target.Path) and removes that folder at the end, so only the file is
    /// left, as with HeidiSQL. Null for older jobs: the file is written into the backup folder.
    /// </summary>
    public string? SqlFile { get; set; }

    /// <summary>With <see cref="SingleSqlFile"/>: keep the chunk files too (the folder can then also be restored by DumpSQL).</summary>
    public bool KeepChunks { get; set; }

    /// <summary>With <see cref="SingleSqlFile"/>: CREATE DATABASE IF NOT EXISTS + USE (or drop and create) at the start of the file.</summary>
    public Formats.ScriptDatabaseMode ScriptDatabase { get; set; }

    /// <summary>Database name used by <see cref="ScriptDatabase"/>; null = the source database name.</summary>
    public string? ScriptDatabaseName { get; set; }

    public bool IncludeSchema { get; set; } = true;
    public bool IncludeData { get; set; } = true;

    /// <summary>Views, procedures, functions, triggers.</summary>
    public bool IncludeObjects { get; set; } = true;

    public TableMode TableMode { get; set; } = TableMode.CreateIfMissing;
    public bool CreateIndexes { get; set; } = true;
    public bool CreateForeignKeys { get; set; } = true;

    /// <summary>Create the target database when it does not exist.</summary>
    public bool CreateDatabase { get; set; } = true;

    /// <summary>Target schema (SQL Server). Null = keep source schema / default.</summary>
    public string? TargetSchema { get; set; }

    /// <summary>Rows per INSERT statement.</summary>
    public int RowsPerInsert { get; set; } = 500;

    /// <summary>Script import: statements per transaction.</summary>
    public int StatementsPerBatch { get; set; } = 100;

    /// <summary>Script import: log failing statements and continue.</summary>
    public bool ContinueOnError { get; set; }

    /// <summary>How many times a chunk is retried after a connection / IO failure.</summary>
    public int RetryCount { get; set; } = 20;

    public int RetryDelaySeconds { get; set; } = 30;
}

public sealed class TableState
{
    public string? Schema { get; set; }
    public string Name { get; set; } = "";
    public TableStatus Status { get; set; }
    public long RowsDone { get; set; }
    public long? RowsTotal { get; set; }

    /// <summary>Number of chunks written/read so far.</summary>
    public int ChunkIndex { get; set; }

    public long Bytes { get; set; }

    /// <summary>Keyset paging position (values of the paging key of the last row).</summary>
    public List<TypedValue>? LastKey { get; set; }

    /// <summary>Offset paging position (tables without a usable key).</summary>
    public long Offset { get; set; }

    /// <summary>Table was prepared on the target (created/truncated).</summary>
    public bool Prepared { get; set; }

    /// <summary>Table was created by this job (indexes/foreign keys must be added).</summary>
    public bool Created { get; set; }

    /// <summary>Folder name inside a backup.</summary>
    public string? Folder { get; set; }

    public string? Error { get; set; }

    /// <summary>Schema captured when the job first touched the table (portable with the job).</summary>
    public TableSchema? Definition { get; set; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";

    public void Reset()
    {
        Status = TableStatus.Pending;
        RowsDone = 0;
        ChunkIndex = 0;
        Bytes = 0;
        LastKey = null;
        Offset = 0;
        Prepared = false;
        Created = false;
        Error = null;
    }
}

public sealed class ScriptState
{
    /// <summary>Byte position (in the uncompressed script) after the last executed statement.</summary>
    public long Position { get; set; }
    public long StatementsDone { get; set; }
    public long Errors { get; set; }
    public string Delimiter { get; set; } = ";";

    /// <summary>
    /// Session settings the script has run so far (SET …, USE …, PRAGMA …). They are run again on a new
    /// connection (after a connection loss, or when the job is resumed), e.g. SET TIME_ZONE or FOREIGN_KEY_CHECKS.
    /// </summary>
    public List<string> SessionStatements { get; set; } = [];
}

/// <summary>
/// Everything needed to run or resume a job, persisted as JSON (*.dsjob).
/// Copy the job file (and its backup folder) to another computer and resume there.
/// </summary>
public sealed class JobManifest
{
    public const string Extension = ".dsjob";

    public int FormatVersion { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Job";
    public JobType Type { get; set; }
    public JobStatus Status { get; set; } = JobStatus.New;
    public string? StatusDetail { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }

    /// <summary>When to start automatically (local scheduler).</summary>
    public DateTime? ScheduledUtc { get; set; }

    public CompletionAction CompletionAction { get; set; }

    public JobEndpoint Source { get; set; } = new();
    public JobEndpoint Target { get; set; } = new();
    public JobOptions Options { get; set; } = new();
    public ThrottleOptions Throttle { get; set; } = new();
    public List<TableState> Tables { get; set; } = [];
    public ScriptState? Script { get; set; }

    public bool ObjectsDone { get; set; }
    public bool ForeignKeysDone { get; set; }
    public string? LastError { get; set; }
    public string? LastMachine { get; set; }

    [JsonIgnore]
    public string? FilePath { get; set; }

    [JsonIgnore]
    public string? Directory => FilePath is null ? null : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(FilePath));

    [JsonIgnore]
    public long RowsDone => Type == JobType.ImportScript ? Script?.StatementsDone ?? 0 : Tables.Sum(t => t.RowsDone);

    [JsonIgnore]
    public long? RowsTotal => Tables.Count == 0 || Tables.Any(t => t.RowsTotal is null) ? null : Tables.Sum(t => t.RowsTotal!.Value);

    [JsonIgnore]
    public bool IsFinished => Status == JobStatus.Completed;

    [JsonIgnore]
    public bool IsActive => Status is JobStatus.Running or JobStatus.Paused or JobStatus.AutoPaused or JobStatus.WaitingWindow or JobStatus.Retrying;

    /// <summary>Absolute path for an endpoint path (relative paths are resolved against the job file).</summary>
    public string? ResolvePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (System.IO.Path.IsPathRooted(path) || Directory is null) return path;
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(Directory, path));
    }

    /// <summary>Resets progress so the job starts over.</summary>
    public void ResetProgress()
    {
        foreach (var t in Tables) t.Reset();
        Script = null;
        ObjectsDone = false;
        ForeignKeysDone = false;
        Status = JobStatus.New;
        LastError = null;
        StartedUtc = CompletedUtc = null;
    }
}
