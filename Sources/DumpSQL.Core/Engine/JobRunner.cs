using System.Data.Common;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;

namespace DumpSQL.Core.Engine;

public enum JobLogLevel
{
    Info,
    Warning,
    Error
}

public sealed record JobProgress(
    string? Table,
    long TableRows,
    long? TableTotal,
    long TotalRows,
    long? TotalEstimate,
    long Bytes,
    double RowsPerSecond,
    int TablesDone,
    int TablesTotal);

/// <summary>
/// Runs (or resumes) a job. State is saved after every chunk, so a job can be stopped
/// at any moment, copied to another computer and resumed there.
/// </summary>
public sealed class JobRunner : IThrottleHost
{
    private readonly Stopwatch _rate = new();
    private long _rateRows;
    private IRowSource? _source;
    private IRowSink? _sink;
    private DbSession? _scriptSession;
    private StreamWriter? _logFile;

    public JobRunner(JobManifest job)
    {
        Job = job;
    }

    public JobManifest Job { get; }

    public JobControl Control { get; } = new();

    public event Action<JobLogLevel, string>? Log;

    public event Action<JobProgress>? Progress;

    public event Action<JobStatus, string?>? StatusChanged;

    public bool IsRunning { get; private set; }

    public async Task RunAsync(CancellationToken ct)
    {
        if (IsRunning) throw new InvalidOperationException("Job is already running.");
        IsRunning = true;
        OpenLogFile();
        Job.StartedUtc ??= DateTime.UtcNow;
        Job.LastMachine = Environment.MachineName;
        Job.LastError = null;
        SetStatus(JobStatus.Running, null);
        Info($"Job '{Job.Name}' started ({Job.Type}).");
        try
        {
            if (Job.Type == JobType.ImportScript) await RunScriptAsync(ct);
            else await RunDataAsync(ct);

            Job.CompletedUtc = DateTime.UtcNow;
            SetStatus(JobStatus.Completed, null);
            Info($"Job completed: {Job.RowsDone:N0} {(Job.Type == JobType.ImportScript ? "statements" : "rows")}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(JobStatus.Stopped, "Stopped by user; can be resumed");
            Info("Job stopped. It can be resumed later (also on another computer).");
        }
        catch (Exception ex)
        {
            Job.LastError = ex.Message;
            SetStatus(JobStatus.Failed, ex.Message);
            Error("Job failed: " + ex);
        }
        finally
        {
            try { if (_source != null) await _source.DisposeAsync(); } catch { }
            try { if (_sink != null) await _sink.DisposeAsync(); } catch { }
            try { if (_scriptSession != null) await _scriptSession.DisposeAsync(); } catch { }
            _source = null;
            _sink = null;
            _scriptSession = null;
            Save();
            IsRunning = false;
            _logFile?.Dispose();
            _logFile = null;
        }
    }

    // ---- data jobs ---------------------------------------------------------------

    private async Task RunDataAsync(CancellationToken ct)
    {
        var throttler = new Throttler(Job.Throttle, Control, this);
        string? serverVersion = null;

        if (Job.Type == JobType.Backup && Job.Options.SqlFile is { } sqlFile && !Directory.Exists(Job.Target.Path)
            && File.Exists(sqlFile) && Job.Tables.Where(t => t.Status != TableStatus.Skipped).All(t => t.Status == TableStatus.Done))
        {
            Info($"The SQL file {sqlFile} was already written; nothing to do.");
            return;
        }

        // New jobs read MySQL/MariaDB TIMESTAMP values in UTC. A job started by an older version keeps reading in the
        // server's time zone, so the rows it already copied and the rest stay consistent.
        if (Job.Options.UtcTimestamps == null)
        {
            Job.Options.UtcTimestamps = !Job.Tables.Any(t => t.RowsDone > 0 || t.Status == TableStatus.Done);
            Save();
        }
        var utc = Job.Options.UtcTimestamps == true;

        _source = Job.Type switch
        {
            JobType.Restore => new BackupRowSource(new BackupLayout(RequirePath(Job.Source.Path, "backup folder")), Warn),
            _ => new DatabaseRowSource(Job.Source, Job.Throttle, Warn) { UtcTimestamps = utc }
        };

        if (_source is BackupRowSource brs)
        {
            if (brs.Info.ChunksRemoved)
                throw new InvalidOperationException($"This backup was saved as the single SQL file {brs.Info.SingleFile}: restore it with 'Run SQL file' instead.");
            if (NeedsSqlConversion(brs.Info))
            {
                brs.ParseSqlRows = true;
                Info($"The backup is written in {brs.Info.SqlDialect} SQL: its values are read and inserted into {Job.Target.Profile!.Kind} (views/routines/triggers are skipped).");
            }
            if (Job.Tables.Count == 0)
                Job.Tables.AddRange(brs.Info.Tables.Select(t => new TableState { Schema = t.Schema, Name = t.Name, Folder = t.Folder }));
            CheckPartialBackup(brs);
        }

        if (Job.Type == JobType.Backup)
        {
            var layout = new BackupLayout(RequirePath(Job.Target.Path, "backup folder"));
            string? charset = null, collation = null;
            try
            {
                await using var s = await Retry("connect", () => ConnectionFactory.OpenAsync(Job.Source.Profile!, Job.Source.Database, ct), ct);
                serverVersion = await s.Provider.GetServerVersionAsync(s.Connection, ct);
                if (s.Provider.Kind is DbKind.MySql or DbKind.MariaDb && !string.IsNullOrEmpty(Job.Source.Database))
                {
                    // the database's own defaults, so CREATE DATABASE in a SQL file matches the source (like HeidiSQL)
                    await using var cmd = s.CreateCommand(
                        "SELECT DEFAULT_CHARACTER_SET_NAME, DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @db");
                    var prm = cmd.CreateParameter();
                    prm.ParameterName = "@db";
                    prm.Value = Job.Source.Database;
                    cmd.Parameters.Add(prm);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (await r.ReadAsync(ct))
                    {
                        charset = r.IsDBNull(0) ? null : r.GetString(0);
                        collation = r.IsDBNull(1) ? null : r.GetString(1);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Warn("Could not read server version: " + ex.Message); }
            _sink = new BackupFileSink(Job, layout, serverVersion, Warn, charset, collation);
        }
        else
        {
            // the rows hold UTC TIMESTAMP values when the backup says so, or when this job read them from MySQL/MariaDB
            var timestampsUtc = _source is BackupRowSource b
                ? b.Info.TimestampsUtc
                : utc && Job.Source.Profile is { } sp && TimeZones.HasSessionTimeZone(sp.Kind);
            _sink = new DatabaseRowSink(Job.Target, Job.Options, Warn) { TimestampsAreUtc = timestampsUtc };
        }

        var active = Job.Tables.Where(t => t.Status is not (TableStatus.Skipped)).ToList();

        // Capture table definitions once; they travel with the job file.
        foreach (var t in active.Where(t => t.Definition == null))
        {
            ct.ThrowIfCancellationRequested();
            t.Definition = await Retry($"read schema of {t.DisplayName}", () => _source.LoadSchemaAsync(t, ct), ct);
            if (t.RowsTotal == null && Job.Options.IncludeData)
            {
                try { t.RowsTotal = await _source.CountRowsAsync(t.Definition, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Warn($"Row count of {t.DisplayName} unavailable: {ex.Message}"); }
            }
            Save();
        }

        await Retry("open target", async () => { await _sink.OpenAsync(ct); return true; }, ct);
        Save();

        _rate.Restart();
        _rateRows = 0;
        var done = active.Count(t => t.Status == TableStatus.Done);

        foreach (var t in active)
        {
            if (t.Status == TableStatus.Done) continue;
            ct.ThrowIfCancellationRequested();
            var schema = t.Definition!;
            t.Status = TableStatus.Running;
            Info($"Table {t.DisplayName}: {(t.RowsDone > 0 ? $"resuming at row {t.RowsDone:N0}" : "starting")}");

            await Retry($"prepare {t.DisplayName}", async () => { await _sink.PrepareTableAsync(schema, t, ct); return true; }, ct);
            Save();

            if (Job.Options.IncludeData)
            {
                while (true)
                {
                    await throttler.BeforeChunkAsync(ct);
                    var chunk = await Retry($"read {t.DisplayName}", () => _source.ReadChunkAsync(schema, t, Math.Max(1, Job.Throttle.ChunkRows), ct), ct);
                    if (chunk.IsEmpty) break;

                    var index = t.ChunkIndex + 1;
                    var bytes = await Retry($"write {t.DisplayName}", () => _sink.WriteChunkAsync(schema, t, chunk, index, ct), ct);

                    t.ChunkIndex = index;
                    t.RowsDone += chunk.RowCount;
                    t.Bytes += bytes;
                    if (chunk.LastKey != null) t.LastKey = chunk.LastKey.Select(TypedValue.From).ToList();
                    else t.Offset += chunk.RowCount;
                    _rateRows += chunk.RowCount;
                    Save();
                    ReportProgress(t, done, active.Count);

                    if (chunk.IsLast) break;
                    await throttler.AfterChunkAsync(chunk.RowCount, ct);
                }
            }

            await Retry($"finalize {t.DisplayName}", async () => { await _sink.FinalizeTableAsync(schema, t, ct); return true; }, ct);
            t.Status = TableStatus.Done;
            done++;
            Save();
            ReportProgress(t, done, active.Count);
            Info($"Table {t.DisplayName}: done, {t.RowsDone:N0} rows");
        }

        if (!Job.ForeignKeysDone)
        {
            await Retry("foreign keys", async () => { await _sink.FinalizeAllAsync(active, ct); return true; }, ct);
            Job.ForeignKeysDone = true;
            Save();
        }

        if (Job.Options.IncludeObjects && !Job.ObjectsDone)
        {
            var objects = await Retry("read views/routines", () => _source.GetObjectsAsync(ct), ct);
            await Retry("write views/routines", async () => { await _sink.WriteObjectsAsync(objects, _source.Kind, ct); return true; }, ct);
            Job.ObjectsDone = true;
            Save();
        }

        await Retry("complete", async () => { await _sink.CompleteAsync(ct); return true; }, ct);

        if (Job.Type == JobType.Backup && Job.Options.SingleSqlFile)
            await WriteSingleFileAsync(new BackupLayout(RequirePath(Job.Target.Path, "backup folder")), ct);
    }

    /// <summary>
    /// Last step of a single-file backup: joins the chunks into one .sql file, then removes them. With a file chosen by
    /// the user (<see cref="JobOptions.SqlFile"/>) the whole work folder is removed, so only that file is left.
    /// </summary>
    private async Task WriteSingleFileAsync(BackupLayout layout, CancellationToken ct)
    {
        var info = layout.LoadInfo() ?? throw new InvalidDataException("backup.json is missing.");
        var chosen = Job.Options.SqlFile;
        var file = chosen != null
            ? Path.GetFullPath(chosen)
            : Path.Combine(layout.Root, string.Concat((Job.Source.Database ?? info.SourceDatabase ?? "backup").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c))
                                        + (Job.Options.Compression == CompressionKind.None ? ".sql" : ".sql.gz"));
        if (info.ChunksRemoved && File.Exists(file))
        {
            Info($"Single SQL file: {file} (already written).");
            if (Directory.Exists(layout.DataDir)) Directory.Delete(layout.DataDir, recursive: true);
            return; // stopped right after the chunks were removed
        }
        Info($"Writing the single SQL file {file}");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // written next to the target first: an existing file is only replaced by a complete one
        var temp = file + ".writing";
        var r = await BackupSqlExporter.ExportAsync(layout.Root, temp,
            new SqlExportOptions { Dialect = Job.Options.SqlDialect ?? info.SourceKind, IncludeSchema = Job.Options.IncludeSchema, IncludeData = Job.Options.IncludeData,
                                   IncludeObjects = Job.Options.IncludeObjects,
                                   Database = Job.Options.ScriptDatabase, DatabaseName = Job.Options.ScriptDatabaseName ?? Job.Source.Database },
            new Progress<string>(Info), ct);
        File.Move(temp, file, overwrite: true);
        info.SingleFile = chosen != null ? file : Path.GetFileName(file);

        if (chosen != null)
        {
            if (Job.Options.KeepChunks)
            {
                layout.SaveInfo(info);
                Info($"The DumpSQL backup folder is kept too: {layout.Root} (restorable into any engine).");
            }
            else
            {
                Directory.Delete(layout.Root, recursive: true);
                Info("Work folder removed: only the SQL file is left.");
            }
        }
        else if (!Job.Options.KeepChunks && Directory.Exists(layout.DataDir))
        {
            info.ChunksRemoved = true;
            layout.SaveInfo(info); // first, so a crash never leaves a folder that claims chunks it does not have
            Directory.Delete(layout.DataDir, recursive: true);
            Info("Chunk files removed (the single SQL file holds everything).");
        }
        else layout.SaveInfo(info);
        Info($"Single SQL file: {file} ({r.Bytes / 1024.0 / 1024.0:N1} MB). Run it with HeidiSQL (File > Run SQL file), the mysql/sqlcmd/sqlite3 tools or DumpSQL's Run SQL file.");
    }

    /// <summary>
    /// A backup that was stopped (e.g. the server became unreachable) is restored as far as it got:
    /// tables it never reached are skipped, tables it reached partly are restored with the rows downloaded so far.
    /// </summary>
    private void CheckPartialBackup(BackupRowSource source)
    {
        if (source.Info.Complete) return;
        Warn("This backup is not complete (it was stopped before the end, e.g. the server became unreachable). " +
             "Everything that was downloaded is restored; run the backup job again later to get the rest.");
        foreach (var t in Job.Tables.Where(t => t.Status != TableStatus.Skipped && t.Definition == null))
        {
            var entry = source.Find(t);
            if (!source.HasSchema(t))
            {
                t.Status = TableStatus.Skipped;
                Warn($"{t.DisplayName}: skipped, the backup had not reached this table.");
            }
            else if (entry is not { Complete: true })
            {
                var chunks = source.CountChunks(t);
                Info($"{t.DisplayName}: only partly downloaded ({chunks:N0} chunk(s)); these rows are restored.");
            }
        }
    }

    private bool NeedsSqlConversion(BackupInfo info)
    {
        if (info.Format != BackupFormat.Sql || Job.Target.Profile == null) return false;
        return !SqlScriptWriter.SameFamily(info.SqlDialect, Job.Target.Profile.Kind);
    }

    private static string RequirePath(string? path, string what) =>
        string.IsNullOrWhiteSpace(path) ? throw new InvalidOperationException($"No {what} specified.") : path;

    // ---- script import -----------------------------------------------------------

    private async Task RunScriptAsync(CancellationToken ct)
    {
        var path = RequirePath(Job.Source.Path, "script file");
        var profile = Job.Target.Profile ?? throw new InvalidOperationException("Target connection is missing.");
        var provider = DbProviders.Get(profile.Kind);
        var st = Job.Script ??= new ScriptState();
        var throttler = new Throttler(Job.Throttle, Control, this);
        var batchSize = Math.Max(1, Job.Options.StatementsPerBatch);

        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        Stream stream = file;
        var compressed = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        if (compressed) stream = new GZipStream(file, CompressionMode.Decompress);
        await using var _ = stream;

        if (st.Position > 0)
        {
            Info($"Resuming script at byte {st.Position:N0} (statement {st.StatementsDone:N0})");
            if (stream.CanSeek) stream.Seek(st.Position, SeekOrigin.Begin);
            else await SkipAsync(stream, st.Position, ct);
        }

        if (Job.Options.CreateDatabase && st.Position == 0
            && await Retry("create database", () => ConnectionFactory.EnsureDatabaseAsync(profile, Job.Target.Database, ct), ct))
            Info($"Created database {Job.Target.Database}");

        var encoding = ScriptEncoding.Detect(path);
        if (!ScriptEncoding.IsUtf8(encoding)) Info($"The file is not UTF-8: reading it as {ScriptEncoding.Describe(encoding)}");
        var splitter = new SqlStatementSplitter(stream, provider.ScriptDialect, st.Position, st.Delimiter, encoding);
        _rate.Restart();
        _rateRows = 0;

        while (true)
        {
            await throttler.BeforeChunkAsync(ct);
            var batch = new List<SqlStatement>(batchSize);
            while (batch.Count < batchSize && splitter.Next() is { } s) batch.Add(s);
            if (batch.Count == 0) break;

            await Retry("execute script batch", async () => { await ExecuteBatchAsync(profile, batch, ct); return true; }, ct);

            st.Position = batch[^1].EndPosition;
            st.Delimiter = batch[^1].Delimiter;
            RememberSessionStatements(st, batch);
            st.StatementsDone += batch.Count;
            _rateRows += batch.Count;
            Save();
            var pct = file.Length > 0 ? (double)file.Position / file.Length : 0;
            Progress?.Invoke(new JobProgress(Path.GetFileName(path), st.StatementsDone, null, st.StatementsDone,
                pct > 0 ? (long)(st.StatementsDone / pct) : null, compressed ? file.Position : st.Position, Rate(), 0, 1));
            await throttler.AfterChunkAsync(batch.Count, ct);
        }
        if (st.Errors > 0) Warn($"{st.Errors:N0} statements failed (see log).");
    }

    private static readonly System.Text.RegularExpressions.Regex SessionStatement = new(
        @"^(/\*!\d*\s*)?(SET\s+(?!(SESSION\s+|GLOBAL\s+)?TRANSACTION\b)|USE\s|PRAGMA\s)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Keeps the statements that change the session (not the data), in order, without repeats.</summary>
    internal static void RememberSessionStatements(ScriptState st, IEnumerable<SqlStatement> batch)
    {
        foreach (var s in batch)
        {
            var text = StripLeadingComments(s.Text).Trim();
            if (text.Length > 2000 || !SessionStatement.IsMatch(text)) continue;
            st.SessionStatements.Remove(text);
            st.SessionStatements.Add(text);
            if (st.SessionStatements.Count > 100) st.SessionStatements.RemoveAt(0);
        }
    }

    private async Task ExecuteBatchAsync(ConnectionProfile profile, List<SqlStatement> batch, CancellationToken ct)
    {
        if (_scriptSession is not { Connection.State: System.Data.ConnectionState.Open })
        {
            if (_scriptSession != null) await _scriptSession.DisposeAsync();
            _scriptSession = await ConnectionFactory.OpenAsync(profile, Job.Target.Database, ct);
            // a new connection starts with the server's defaults: run the script's session settings again
            // (SET TIME_ZONE, FOREIGN_KEY_CHECKS = 0, USE …), else a resumed import would continue differently
            if (Job.Script is { SessionStatements.Count: > 0 } replay)
            {
                Info($"New connection: running the script's {replay.SessionStatements.Count} session setting(s) again.");
                foreach (var sql in replay.SessionStatements)
                {
                    try { await _scriptSession.ExecuteAsync(sql, ct); }
                    catch (DbException ex) { Warn($"Could not repeat '{sql}': {ex.Message}"); }
                }
            }
        }
        var s = _scriptSession;
        // The importer commits per batch itself; BEGIN/COMMIT lines from dumps (sqlite3 .dump, exports) would clash with it.
        batch = batch.Where(st => !IsTransactionControl(st.Text)).ToList();
        // SQLite ignores some PRAGMAs (foreign_keys, journal_mode) inside a transaction: run them on their own.
        var sqlite = profile.Kind == DbKind.Sqlite;
        var pending = new List<SqlStatement>();
        foreach (var st in batch)
        {
            if (sqlite && StripLeadingComments(st.Text).StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
            {
                await RunInTransactionAsync(s, pending, ct);
                pending.Clear();
                await RunOneByOneAsync(s, [st], ct);
            }
            else pending.Add(st);
        }
        await RunInTransactionAsync(s, pending, ct);
    }

    private async Task RunInTransactionAsync(DbSession s, List<SqlStatement> batch, CancellationToken ct)
    {
        if (batch.Count == 0) return;
        await using (var tx = await s.Connection.BeginTransactionAsync(ct))
        {
            try
            {
                foreach (var st in batch) await s.ExecuteAsync(st.Text, ct, tx);
                await tx.CommitAsync(ct);
                return;
            }
            catch (DbException) when (Job.Options.ContinueOnError)
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            }
            catch
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { }
                throw;
            }
        }
        // ContinueOnError: run statements one by one and log the failing ones.
        await RunOneByOneAsync(s, batch, ct);
    }

    private async Task RunOneByOneAsync(DbSession s, List<SqlStatement> batch, CancellationToken ct)
    {
        foreach (var st in batch)
        {
            try { await s.ExecuteAsync(st.Text, ct); }
            catch (DbException ex) when (Job.Options.ContinueOnError && !IsConnectionError(ex))
            {
                Job.Script!.Errors++;
                Warn($"Statement failed: {ex.Message}\n{Truncate(st.Text, 500)}");
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex TransactionControl = new(
        @"^(BEGIN(\s+(DEFERRED|IMMEDIATE|EXCLUSIVE|TRAN|TRANSACTION|WORK))?|START\s+TRANSACTION|COMMIT(\s+(TRAN|TRANSACTION|WORK))?|END(\s+TRANSACTION)?|ROLLBACK(\s+(TRAN|TRANSACTION|WORK))?)\s*;?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string StripLeadingComments(string sql)
    {
        var t = sql.AsSpan().Trim();
        while (true)
        {
            if (t.StartsWith("--")) { var nl = t.IndexOf('\n'); t = nl < 0 ? [] : t[(nl + 1)..].TrimStart(); }
            else if (t.StartsWith("/*") && !t.StartsWith("/*!")) { var e = t.IndexOf("*/"); t = e < 0 ? [] : t[(e + 2)..].TrimStart(); }
            else return t.ToString();
        }
    }

    internal static bool IsTransactionControl(string sql)
    {
        var t = StripLeadingComments(sql);
        return t.Length is > 0 and < 40 && TransactionControl.IsMatch(t);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    private static async Task SkipAsync(Stream s, long count, CancellationToken ct)
    {
        var buf = new byte[1 << 16];
        while (count > 0)
        {
            var n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, count)), ct);
            if (n <= 0) break;
            count -= n;
        }
    }

    // ---- infrastructure ----------------------------------------------------------------

    private static bool IsTransient(Exception ex) => ex switch
    {
        SocketException or IOException or TimeoutException => ex is not FileNotFoundException and not DirectoryNotFoundException,
        DbException db => IsConnectionError(db),
        InvalidOperationException ioe when ioe.Message.Contains("connection", StringComparison.OrdinalIgnoreCase) => true,
        AggregateException ae => ae.InnerExceptions.Any(IsTransient),
        _ => ex.InnerException != null && IsTransient(ex.InnerException)
    };

    private static bool IsConnectionError(DbException ex)
    {
        if (ex.IsTransient) return true;
        var m = ex.Message;
        return m.Contains("connection", StringComparison.OrdinalIgnoreCase) && !m.Contains("syntax", StringComparison.OrdinalIgnoreCase)
               || m.Contains("timeout", StringComparison.OrdinalIgnoreCase)
               || m.Contains("transport", StringComparison.OrdinalIgnoreCase)
               || m.Contains("network", StringComparison.OrdinalIgnoreCase)
               || m.Contains("gone away", StringComparison.OrdinalIgnoreCase)
               || m.Contains("lost connection", StringComparison.OrdinalIgnoreCase)
               || ex.InnerException is SocketException or IOException;
    }

    /// <summary>Runs an operation, reconnecting and retrying on network failures.</summary>
    private async Task<T> Retry<T>(string what, Func<Task<T>> action, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                var result = await action();
                if (Job.Status == JobStatus.Retrying) SetStatus(JobStatus.Running, null);
                return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex) && attempt < Job.Options.RetryCount)
            {
                attempt++;
                var delay = TimeSpan.FromSeconds(Math.Min(Job.Options.RetryDelaySeconds * attempt, 600));
                Warn($"{what} failed ({ex.Message}). Retry {attempt}/{Job.Options.RetryCount} in {delay.TotalSeconds:N0}s.");
                SetStatus(JobStatus.Retrying, $"Connection problem, retry {attempt} at {DateTime.Now + delay:HH:mm:ss}");
                await SuspendAsync();
                await Control.DelayAsync(delay, ct);
            }
        }
    }

    public async Task SuspendAsync()
    {
        try { if (_source != null) await _source.SuspendAsync(); } catch { }
        try { if (_sink != null) await _sink.SuspendAsync(); } catch { }
        if (_scriptSession != null)
        {
            try { await _scriptSession.DisposeAsync(); } catch { }
            _scriptSession = null;
        }
    }

    public void SetStatus(JobStatus status, string? detail)
    {
        Job.Status = status;
        Job.StatusDetail = detail;
        if (detail != null && status is JobStatus.AutoPaused or JobStatus.WaitingWindow or JobStatus.Paused) Info(detail);
        Save();
        StatusChanged?.Invoke(status, detail);
    }

    private double Rate() => _rate.Elapsed.TotalSeconds > 0.5 ? _rateRows / _rate.Elapsed.TotalSeconds : 0;

    private void ReportProgress(TableState t, int done, int total) =>
        Progress?.Invoke(new JobProgress(t.DisplayName, t.RowsDone, t.RowsTotal, Job.RowsDone, Job.RowsTotal,
            Job.Tables.Sum(x => x.Bytes), Rate(), done, total));

    private void Save()
    {
        if (Job.FilePath == null) return;
        try { JobStore.Save(Job); }
        catch (Exception ex) { Log?.Invoke(JobLogLevel.Error, "Could not save job state: " + ex.Message); }
    }

    private void OpenLogFile()
    {
        if (Job.FilePath == null) return;
        try
        {
            _logFile = new StreamWriter(Path.ChangeExtension(Job.FilePath, ".log"), append: true) { AutoFlush = true };
        }
        catch { _logFile = null; }
    }

    private void Write(JobLogLevel level, string message)
    {
        try { _logFile?.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}"); } catch { }
        Log?.Invoke(level, message);
    }

    private void Info(string m) => Write(JobLogLevel.Info, m);
    private void Warn(string m) => Write(JobLogLevel.Warning, m);
    private void Error(string m) => Write(JobLogLevel.Error, m);
}
