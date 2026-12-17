using System.Reflection;
using System.Text.RegularExpressions;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Storage;

namespace DumpSQL.Cli;

/// <summary>dsql.exe: runs DumpSQL backup / restore / transfer / script jobs from the command line or from other programs.</summary>
public static class CliApp
{
    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;
    public const int ExitStopped = 3;

    public static string Version
    {
        get
        {
            var v = typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
            var plus = v.IndexOf('+');
            return plus >= 0 ? v[..plus] : v;
        }
    }

    public static async Task<int> RunAsync(string[] argv, TextWriter stdout, TextWriter stderr, CancellationToken externalCancel = default)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
        SecretProtection.Current = new DpapiSecretProtector();

        CliArgs args;
        try
        {
            args = CliArgs.Parse(argv);
            if (args.Command is "request")
            {
                var file = args.Positional.FirstOrDefault() ?? throw new UsageException("dsql request <file.json | ->");
                var text = file == "-" ? await Console.In.ReadToEndAsync() : await File.ReadAllTextAsync(file);
                var outer = args;
                args = CliArgs.FromJson(text);
                foreach (var name in outer.Names) args.Set(name, outer.Get(name)!); // e.g. --json given on the command line
            }
        }
        catch (Exception ex) when (ex is UsageException or System.Text.Json.JsonException or IOException)
        {
            stderr.WriteLine("ERROR: " + ex.Message);
            return ExitUsage;
        }

        var output = new Output(stdout, stderr, args.Flag("json"), args.Flag("quiet"));
        if (args.Flag("version")) { output.Data("version", new { version = Version }, w => w.WriteLine($"dsql (DumpSQL) {Version}")); return ExitOk; }
        if (args.Command is null or "help" || args.Flag("help")) { stdout.WriteLine(Help.Text(Version)); return args.Command is null && !args.Flag("help") ? ExitUsage : ExitOk; }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancel);
        var stops = 0;
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (++stops > 1) return; // second Ctrl+C: hard exit
            e.Cancel = true;
            output.Log(JobLogLevel.Warning, "Stopping after the current chunk… (press Ctrl+C again to quit at once)");
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return args.Command switch
            {
                "backup" => await Commands.BackupAsync(args, output, cts.Token),
                "restore" => await Commands.RestoreAsync(args, output, cts.Token),
                "transfer" => await Commands.TransferAsync(args, output, cts.Token),
                "run-sql" => await Commands.RunSqlAsync(args, output, cts.Token),
                "export-sql" => await Commands.ExportSqlAsync(args, output, cts.Token),
                "run" or "resume" => await Commands.RunJobFileAsync(args, output, cts.Token),
                "status" => Commands.Status(args, output),
                "sessions" => Commands.Sessions(output),
                "databases" => await Commands.DatabasesAsync(args, output, cts.Token),
                "tables" => await Commands.TablesAsync(args, output, cts.Token),
                "backup-info" => Commands.BackupInfo(args, output),
                _ => throw new UsageException($"Unknown command '{args.Command}'. Run 'dsql help'.")
            };
        }
        catch (UsageException ex)
        {
            output.Error(ex.Message, ExitUsage);
            return ExitUsage;
        }
        catch (OperationCanceledException)
        {
            output.Error("Stopped.", ExitStopped);
            return ExitStopped;
        }
        catch (Exception ex)
        {
            output.Error(ex.Message, ExitFailed);
            return ExitFailed;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}

internal static class Commands
{
    /// <summary>DSQL_SOURCE_PASSWORD etc.; the older DS_ names still work.</summary>
    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable("DSQL_" + name) is { Length: > 0 } v ? v : Environment.GetEnvironmentVariable("DS_" + name);

    // ---------------------------------------------------------------- jobs

    public static async Task<int> BackupAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var source = Source(a);
        var database = a.Get("database") ?? (string.IsNullOrEmpty(source.Database) ? null : source.Database) ?? (source.Kind == DbKind.Sqlite ? "main" : null)
                       ?? throw new UsageException("--database is required (the database to back up).");
        var options = JobOptions(a);
        // two formats: binary chunks (DumpSQL only) or one .sql file that any tool can run;
        // --single-file is the older spelling of --format sql
        var format = a.Flag("single-file") ? BackupFormat.Sql : a.Enum<BackupFormat>("format") ?? BackupFormat.Binary;
        options.SingleSqlFile = format == BackupFormat.Sql;
        options.KeepChunks = a.Flag("keep-chunks");
        options.ScriptDatabase = ScriptDatabase(a);
        options.ScriptDatabaseName = a.Get("database-name");
        options.Format = format;
        options.SqlDialect = options.Format == BackupFormat.Sql ? Kind(a.Get("dialect")) ?? source.Kind : null;

        string folder, jobFile;
        if (format == BackupFormat.Sql)
        {
            // like HeidiSQL: --out is the .sql file (a folder gets <database>.sql); only that file is left at the end
            var file = SqlFileTarget(a, database, out var compression);
            options.Compression = compression;
            options.SqlFile = file;
            folder = JobStore.SqlFileWorkFolder(file);
            jobFile = a.Get("job-file") is { } jf ? Path.GetFullPath(jf) : JobStore.SqlFileJobPath(file, UserData.JobsDir);
            if (Directory.Exists(folder))
            {
                if (!a.Flag("restart"))
                    throw new UsageException($"An unfinished backup into {file} exists ({folder}). Resume it with: dsql run \"{jobFile}\" (or add --restart to start it again).");
                Directory.Delete(folder, recursive: true);
            }
        }
        else
        {
            folder = Path.GetFullPath(a.Get("out") ?? Path.Combine(Environment.CurrentDirectory, $"{Safe(database)}_{DateTime.Now:dd-MM-yyyy_HHmm}"));
            jobFile = new BackupLayout(folder).JobFile;
            if (File.Exists(jobFile) && !a.Flag("restart"))
                throw new UsageException($"{folder} already holds a backup job. Resume it with: dsql run \"{jobFile}\" (or add --restart to start it again).");
            options.Compression = a.Enum<CompressionKind>("compression") ?? CompressionKind.GZip;
        }

        var job = new JobManifest
        {
            Name = a.Get("name") ?? $"Backup {database}",
            Type = JobType.Backup,
            Source = new JobEndpoint { Profile = source, Database = database },
            Target = new JobEndpoint { Path = folder },
            Options = options,
            Throttle = Throttle(a),
            Tables = await SelectTablesAsync(source, database, a, ct)
        };
        if (job.Tables.Count == 0 && !options.IncludeObjects) throw new UsageException("No tables match.");
        JobStore.Save(job, jobFile);
        return await RunJobAsync(job, o, ct);
    }

    /// <summary>
    /// The .sql / .sql.gz file of a SQL backup: --out when it names such a file, &lt;--out folder&gt;\&lt;database&gt;.sql,
    /// or &lt;database&gt;_&lt;date&gt;.sql in the current folder. Compression follows the extension unless --compression is given.
    /// </summary>
    private static string SqlFileTarget(CliArgs a, string database, out CompressionKind compression)
    {
        var given = a.Enum<CompressionKind>("compression");
        if (given == CompressionKind.Brotli) throw new UsageException("--format sql: --compression is gzip or none (.sql.gz or .sql).");
        var output = a.Get("out");
        string file;
        if (output != null && IsSqlFileName(output)) file = Path.GetFullPath(output);
        else
        {
            var name = output != null ? Safe(database) : $"{Safe(database)}_{DateTime.Now:dd-MM-yyyy_HHmm}";
            file = Path.Combine(Path.GetFullPath(output ?? Environment.CurrentDirectory), name + ".sql");
        }
        var gz = file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        compression = given ?? (gz ? CompressionKind.GZip : CompressionKind.None);
        if (compression == CompressionKind.GZip && !gz) file += ".gz";
        if (compression == CompressionKind.None && gz) file = file[..^3];
        return file;
    }

    private static bool IsSqlFileName(string path) =>
        path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase);

    /// <summary>A job file, a backup folder, a single SQL file (or its .parts work folder) → the job file.</summary>
    private static string ResolveJobPath(string path)
    {
        path = Path.GetFullPath(path);
        if (Directory.Exists(path))
        {
            var inFolder = new BackupLayout(path).JobFile;
            if (!File.Exists(inFolder) && path.EndsWith(".parts", StringComparison.OrdinalIgnoreCase))
                return JobStore.SqlFileJobPath(path[..^".parts".Length], UserData.JobsDir);
            return inFolder;
        }
        if (IsSqlFileName(path)) return JobStore.SqlFileJobPath(path, UserData.JobsDir);
        return path;
    }

    public static async Task<int> RestoreAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var folder = Path.GetFullPath(a.Require("in", "the backup folder or .sql file"));
        if (IsSqlFileName(folder)) return await RunSqlFileAsync(folder, a, o, ct); // a .sql backup is run like "run-sql"
        var info = new BackupLayout(folder).LoadInfo() ?? throw new UsageException($"{folder} is not a DumpSQL backup folder (backup.json is missing).");
        var target = Target(a);
        var database = TargetDatabase(a, target, info.SourceDatabase);
        var options = JobOptions(a);
        options.CreateDatabase = true;
        var filter = TableFilter(a);
        var job = new JobManifest
        {
            Name = a.Get("name") ?? $"Restore {Path.GetFileName(folder)} → {database}",
            Type = JobType.Restore,
            Source = new JobEndpoint { Path = folder },
            Target = new JobEndpoint { Profile = target, Database = database },
            Options = options,
            Throttle = Throttle(a),
            Tables = info.Tables.Where(t => filter(t.Schema, t.Name)).Select(t => new TableState { Schema = t.Schema, Name = t.Name, Folder = t.Folder }).ToList()
        };
        if (job.Tables.Count == 0) throw new UsageException("No tables match.");
        JobStore.Save(job, a.Get("job-file") ?? JobStore.DefaultJobPath(job, UserData.JobsDir));
        return await RunJobAsync(job, o, ct);
    }

    public static async Task<int> TransferAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var source = Source(a);
        var srcDb = a.Get("source-database") ?? a.Get("database") ?? (string.IsNullOrEmpty(source.Database) ? null : source.Database) ?? (source.Kind == DbKind.Sqlite ? "main" : null)
                    ?? throw new UsageException("--source-database is required.");
        var target = Target(a);
        var dstDb = a.Get("target-database") ?? (target.Kind == DbKind.Sqlite ? "main" : srcDb);
        var options = JobOptions(a);
        options.CreateDatabase = true;
        var job = new JobManifest
        {
            Name = a.Get("name") ?? $"Transfer {srcDb} → {dstDb}",
            Type = JobType.Transfer,
            Source = new JobEndpoint { Profile = source, Database = srcDb },
            Target = new JobEndpoint { Profile = target, Database = target.Kind == DbKind.Sqlite ? null : dstDb },
            Options = options,
            Throttle = Throttle(a),
            Tables = await SelectTablesAsync(source, srcDb, a, ct)
        };
        if (job.Tables.Count == 0) throw new UsageException("No tables match.");
        JobStore.Save(job, a.Get("job-file") ?? JobStore.DefaultJobPath(job, UserData.JobsDir));
        return await RunJobAsync(job, o, ct);
    }

    public static async Task<int> RunSqlAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var file = Path.GetFullPath(a.Require("file", "the .sql or .sql.gz script"));
        return await RunSqlFileAsync(file, a, o, ct);
    }

    private static async Task<int> RunSqlFileAsync(string file, CliArgs a, Output o, CancellationToken ct)
    {
        if (!File.Exists(file)) throw new UsageException($"{file} does not exist.");
        var target = Target(a);
        var database = TargetDatabase(a, target, null);
        var options = JobOptions(a);
        options.CreateDatabase = true;
        var job = new JobManifest
        {
            Name = a.Get("name") ?? $"Run {Path.GetFileName(file)}",
            Type = JobType.ImportScript,
            Source = new JobEndpoint { Path = file },
            Target = new JobEndpoint { Profile = target, Database = database },
            Options = options,
            Throttle = Throttle(a)
        };
        JobStore.Save(job, a.Get("job-file") ?? JobStore.DefaultJobPath(job, UserData.JobsDir));
        return await RunJobAsync(job, o, ct);
    }

    public static async Task<int> RunJobFileAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var path = a.Positional.FirstOrDefault() ?? a.Get("job") ?? throw new UsageException("dsql run <job file (.dsjob, or a backup folder)>");
        path = ResolveJobPath(path);
        if (!File.Exists(path)) throw new UsageException($"Job file {path} does not exist.");
        var job = JobStore.Load(path);
        if ((a.Get("source-password") ?? Env("SOURCE_PASSWORD")) is { Length: > 0 } sp && job.Source.Profile != null) job.Source.Profile.Password = sp;
        if ((a.Get("target-password") ?? Env("TARGET_PASSWORD")) is { Length: > 0 } tp && job.Target.Profile != null) job.Target.Profile.Password = tp;
        if (job.Status == JobStatus.Completed && !a.Flag("restart"))
        {
            o.Result(Result(job, CliApp.ExitOk, TimeSpan.Zero), $"The job '{job.Name}' is already completed. Add --restart to run it again.");
            return CliApp.ExitOk;
        }
        if (a.Flag("restart")) job.ResetProgress();
        return await RunJobAsync(job, o, ct);
    }

    private static async Task<int> RunJobAsync(JobManifest job, Output o, CancellationToken ct)
    {
        foreach (var (role, p) in new[] { ("source", job.Source.Profile), ("target", job.Target.Profile) })
            if (p is { IsServer: true, IntegratedSecurity: false } && string.IsNullOrEmpty(p.Password))
                o.Log(JobLogLevel.Warning, $"No password for the {role} connection ({Connections.Describe(p)}). Use --{role}-password or DSQL_{role.ToUpperInvariant()}_PASSWORD if it needs one.");

        o.Info($"Job file: {job.FilePath}");
        var runner = new JobRunner(job);
        runner.Log += o.Log;
        runner.Progress += o.Progress;
        runner.StatusChanged += o.Status;
        var started = DateTime.UtcNow;
        await runner.RunAsync(ct);

        var code = job.Status switch
        {
            JobStatus.Completed => CliApp.ExitOk,
            JobStatus.Stopped => CliApp.ExitStopped,
            _ => CliApp.ExitFailed
        };
        var text = code switch
        {
            CliApp.ExitOk => $"Completed: {job.RowsDone:N0} {(job.Type == JobType.ImportScript ? "statements" : "rows")} in {DateTime.UtcNow - started:hh\\:mm\\:ss}.",
            CliApp.ExitStopped => $"Stopped. Resume with: dsql run \"{job.FilePath}\"",
            _ => $"FAILED: {job.LastError}\nResume with: dsql run \"{job.FilePath}\""
        };
        o.Result(Result(job, code, DateTime.UtcNow - started), text);
        return code;
    }

    private static object Result(JobManifest job, int code, TimeSpan duration) => new
    {
        type = "result",
        status = job.Status,
        exitCode = code,
        job = job.Name,
        jobType = job.Type,
        jobFile = job.FilePath,
        backupFolder = job.Type == JobType.Backup ? (Directory.Exists(job.Target.Path) ? job.Target.Path : null)
            : job.Type == JobType.Restore ? job.Source.Path : null,
        singleFile = job.Type != JobType.Backup || !job.Options.SingleSqlFile ? null
            : job.Options.SqlFile is { } chosen ? (File.Exists(chosen) ? chosen : null)
            : job.Target.Path != null && new BackupLayout(job.Target.Path).LoadInfo()?.SingleFile is { } sf ? Path.Combine(job.Target.Path, sf) : null,
        rows = job.RowsDone,
        durationSeconds = Math.Round(duration.TotalSeconds, 1),
        error = job.LastError,
        tables = job.Tables.Select(t => new { name = t.DisplayName, status = t.Status, rows = t.RowsDone, totalRows = t.RowsTotal, error = t.Error })
    };

    public static async Task<int> ExportSqlAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var folder = Path.GetFullPath(a.Require("in", "the backup folder"));
        var info = new BackupLayout(folder).LoadInfo() ?? throw new UsageException($"{folder} is not a DumpSQL backup folder.");
        var dialect = Kind(a.Get("dialect")) ?? BackupSqlExporter.DefaultDialect(info);
        var file = Path.GetFullPath(a.Get("out") ?? Path.Combine(Path.GetDirectoryName(folder) ?? ".", Path.GetFileName(folder) + ".sql"));
        var options = new SqlExportOptions
        {
            Dialect = dialect,
            IncludeData = !a.Flag("no-data"),
            IncludeSchema = !a.Flag("no-schema"),
            IncludeObjects = !a.Flag("no-objects"),
            DropExisting = !a.Flag("keep-existing"),
            MaxRowsPerTable = a.Int("rows") ?? 0,
            Tables = a.List("tables"),
            Database = ScriptDatabase(a),
            DatabaseName = a.Get("database-name")
        };
        var progress = new Progress<string>(m => o.Info(m));
        var r = await BackupSqlExporter.ExportAsync(folder, file, options, progress, ct);
        o.Result(new { type = "result", status = "Completed", exitCode = 0, file, tables = r.Tables, rows = r.Rows, bytes = r.Bytes, dialect = r.Dialect, backupComplete = info.Complete },
            $"Written {file}: {r.Tables} tables, {r.Rows:N0} rows, {r.Bytes / 1024.0 / 1024.0:N1} MB ({r.Dialect}).");
        return CliApp.ExitOk;
    }

    // ---------------------------------------------------------------- queries

    public static int Status(CliArgs a, Output o)
    {
        var path = a.Positional.FirstOrDefault() ?? throw new UsageException("dsql status <job file or backup folder>");
        path = ResolveJobPath(path);
        var job = JobStore.Load(path);
        var data = new
        {
            name = job.Name, type = job.Type, status = job.Status, detail = job.StatusDetail, jobFile = job.FilePath, rows = job.RowsDone, totalRows = job.RowsTotal,
            started = job.StartedUtc, completed = job.CompletedUtc, lastMachine = job.LastMachine, error = job.LastError,
            tables = job.Tables.Select(t => new { name = t.DisplayName, status = t.Status, rows = t.RowsDone, totalRows = t.RowsTotal, error = t.Error })
        };
        o.Data("status", data, w =>
        {
            w.WriteLine($"{job.Name} ({job.Type}): {job.Status}{(job.StatusDetail is { } d ? " - " + d : "")}");
            w.WriteLine($"Rows: {job.RowsDone:N0}{(job.RowsTotal is { } t ? $" of {t:N0}" : "")}");
            if (job.LastError != null) w.WriteLine("Error: " + job.LastError);
            foreach (var t2 in job.Tables) w.WriteLine($"  {t2.DisplayName,-40} {t2.Status,-8} {t2.RowsDone,14:N0}{(t2.RowsTotal is { } rt ? $" / {rt:N0}" : "")}");
        });
        return job.Status == JobStatus.Completed ? CliApp.ExitOk : job.Status == JobStatus.Failed ? CliApp.ExitFailed : CliApp.ExitStopped;
    }

    public static int BackupInfo(CliArgs a, Output o)
    {
        var folder = a.Positional.FirstOrDefault() ?? a.Get("in") ?? throw new UsageException("dsql backup-info <backup folder>");
        var info = new BackupLayout(folder).LoadInfo() ?? throw new UsageException($"{folder} is not a DumpSQL backup folder.");
        o.Data("backup", info, w =>
        {
            w.WriteLine($"Backup of {info.SourceDatabase} ({info.SourceKind} {info.ServerVersion}), {info.Format}{(info.Format == BackupFormat.Sql ? " / " + info.SqlDialect : "")}, created {info.CreatedUtc.ToLocalTime():g}");
            w.WriteLine(info.Complete ? "Complete." : "NOT complete (stopped before the end): what was downloaded can still be restored.");
            foreach (var t in info.Tables) w.WriteLine($"  {(string.IsNullOrEmpty(t.Schema) ? t.Name : t.Schema + "." + t.Name),-40} {t.Rows,14:N0} rows {(t.Complete ? "" : " (partial)")}");
        });
        return CliApp.ExitOk;
    }

    public static int Sessions(Output o)
    {
        var list = UserData.LoadProfiles().Select(p => new
        {
            name = p.Name, id = p.Id, kind = p.Kind, host = p.Kind == DbKind.Sqlite ? null : p.Host, port = p.Kind == DbKind.Sqlite ? (int?)null : p.EffectivePort,
            user = p.User, database = p.Database, file = p.Kind == DbKind.Sqlite ? p.FilePath : null, proxy = p.Proxy.Kind
        }).ToList();
        o.Data("sessions", list, w =>
        {
            if (list.Count == 0) w.WriteLine($"No saved sessions ({UserData.ProfilesFile}).");
            foreach (var s in list) w.WriteLine($"{s.name,-30} {s.kind,-10} {(s.file ?? $"{s.user}@{s.host}:{s.port}")}");
        });
        return CliApp.ExitOk;
    }

    public static async Task<int> DatabasesAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var p = Source(a);
        await using var s = await ConnectionFactory.OpenAsync(p, null, ct);
        var dbs = await s.Provider.GetDatabasesAsync(s.Connection, ct);
        o.Data("databases", dbs, w => dbs.ForEach(w.WriteLine));
        return CliApp.ExitOk;
    }

    public static async Task<int> TablesAsync(CliArgs a, Output o, CancellationToken ct)
    {
        var p = Source(a);
        var db = a.Get("database") ?? (string.IsNullOrEmpty(p.Database) ? (p.Kind == DbKind.Sqlite ? "main" : null) : p.Database) ?? throw new UsageException("--database is required.");
        await using var s = await ConnectionFactory.OpenAsync(p, db, ct);
        var tables = (await s.Provider.GetTablesAsync(s.Connection, db, ct)).Where(t => a.Flag("views") || !t.IsView).ToList();
        o.Data("tables", tables.Select(t => new { schema = t.Schema, name = t.Name, isView = t.IsView, rows = t.RowCount, sizeBytes = t.SizeBytes }), w =>
        {
            foreach (var t in tables) w.WriteLine($"{(string.IsNullOrEmpty(t.Schema) ? t.Name : t.Schema + "." + t.Name),-50} {t.RowCount,14:N0} rows");
        });
        return CliApp.ExitOk;
    }

    // ---------------------------------------------------------------- helpers

    private static ConnectionProfile Source(CliArgs a) =>
        Connections.Parse(a.Require("source", "a saved session name or a connection like mariadb://user@host:3306"),
            a.Get("source-password") ?? Env("SOURCE_PASSWORD"));

    private static ConnectionProfile Target(CliArgs a) =>
        Connections.Parse(a.Require("target", "a saved session name or a connection like mariadb://user@host:3306"),
            a.Get("target-password") ?? Env("TARGET_PASSWORD"));

    private static string TargetDatabase(CliArgs a, ConnectionProfile target, string? fallback) =>
        target.Kind == DbKind.Sqlite ? "main"
        : a.Get("database") ?? a.Get("target-database") ?? (string.IsNullOrEmpty(target.Database) ? fallback : target.Database)
          ?? throw new UsageException("--database is required (the target database; it is created when missing).");

    /// <summary>--create-database (CREATE DATABASE IF NOT EXISTS + USE) or --drop-database (drop and create) for single SQL files.</summary>
    private static ScriptDatabaseMode ScriptDatabase(CliArgs a) =>
        a.Flag("drop-database") ? ScriptDatabaseMode.DropAndCreate : a.Flag("create-database") ? ScriptDatabaseMode.CreateIfMissing : ScriptDatabaseMode.None;

    private static DbKind? Kind(string? s) => s?.ToLowerInvariant() switch
    {
        null => null,
        "mysql" => DbKind.MySql,
        "mariadb" => DbKind.MariaDb,
        "sqlserver" or "mssql" => DbKind.SqlServer,
        "sqlite" => DbKind.Sqlite,
        _ => throw new UsageException($"Unknown dialect '{s}' (mysql, mariadb, sqlserver, sqlite).")
    };

    private static JobOptions JobOptions(CliArgs a)
    {
        var o = new JobOptions
        {
            IncludeData = !a.Flag("no-data"),
            IncludeSchema = !a.Flag("no-schema"),
            IncludeObjects = !a.Flag("no-objects"),
            CreateIndexes = !a.Flag("no-indexes"),
            CreateForeignKeys = !a.Flag("no-foreign-keys"),
            ContinueOnError = a.Flag("continue-on-error"),
            TableMode = a.Enum<TableMode>("mode") ?? TableMode.CreateIfMissing,
            TargetSchema = a.Get("target-schema")
        };
        if (a.Int("rows-per-insert") is { } rpi) o.RowsPerInsert = Math.Max(1, rpi);
        if (a.Int("retries") is { } r) o.RetryCount = r;
        if (a.Int("retry-delay") is { } rd) o.RetryDelaySeconds = rd;
        return o;
    }

    private static ThrottleOptions Throttle(CliArgs a)
    {
        var t = new ThrottleOptions { ReadUncommitted = !a.Flag("read-committed") };
        if (a.Int("chunk-rows") is { } c) t.ChunkRows = Math.Max(1, c);
        if (a.Int("delay-ms") is { } d) t.DelayBetweenChunksMs = d;
        if (a.Int("rows-per-second") is { } rps) t.MaxRowsPerSecond = rps;
        if (a.Int("pause-after-rows") is { } par) t.PauseAfterRows = par;
        if (a.Double("pause-minutes") is { } pm) t.PauseMinutes = pm;
        if (a.Get("window") is { } w)
        {
            var m = Regex.Match(w, @"^(\d{1,2}:\d{2})-(\d{1,2}:\d{2})$");
            if (!m.Success) throw new UsageException("--window must look like 01:00-06:00.");
            t.UseTimeWindow = true;
            t.WindowStart = m.Groups[1].Value;
            t.WindowEnd = m.Groups[2].Value;
        }
        return t;
    }

    /// <summary>--tables a,b,sales.* and --exclude log_*: names or "schema.name", * and ? as wildcards.</summary>
    private static Func<string?, string, bool> TableFilter(CliArgs a)
    {
        static Regex Glob(string p) => new("^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
        var include = a.List("tables")?.Select(Glob).ToList();
        var exclude = a.List("exclude")?.Select(Glob).ToList() ?? [];
        return (schema, name) =>
        {
            var full = string.IsNullOrEmpty(schema) ? name : schema + "." + name;
            bool Match(Regex r) => r.IsMatch(name) || r.IsMatch(full);
            return (include == null || include.Any(Match)) && !exclude.Any(Match);
        };
    }

    private static async Task<List<TableState>> SelectTablesAsync(ConnectionProfile p, string database, CliArgs a, CancellationToken ct)
    {
        await using var s = await ConnectionFactory.OpenAsync(p, database, ct);
        var filter = TableFilter(a);
        return (await s.Provider.GetTablesAsync(s.Connection, database, ct))
            .Where(t => !t.IsView && filter(t.Schema, t.Name))
            .Select(t => new TableState { Schema = t.Schema, Name = t.Name })
            .ToList();
    }

    private static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
