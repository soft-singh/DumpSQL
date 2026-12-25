using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DumpSQL.App.Services;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;
using Microsoft.Win32;

namespace DumpSQL.App.ViewModels;

public enum JobWizardKind
{
    Backup,
    Restore,
    Transfer,
    ExportSqlite,
    ImportSqlite,
    ImportScript
}

public sealed record JobWizardContext(ConnectionProfile? Profile, string? Database, List<string> SelectedTables);

public sealed partial class TableChoice : ObservableObject
{
    public string? Schema { get; init; }
    public string Name { get; init; } = "";
    public long? Rows { get; init; }
    public long? Size { get; init; }
    public string? Folder { get; init; }

    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";

    public string RowsText => Rows is { } r ? $"{r:N0} rows" : "";

    public string SizeText => JobWizardViewModel.FormatSize(Size);

    [ObservableProperty] private bool _selected = true;
}

/// <summary>A database in the sidebar tree (like HeidiSQL's table tools): its tables are loaded when it is opened.</summary>
public sealed partial class DatabaseChoice : ObservableObject
{
    private static readonly string[] NotLoaded = ["…"];
    private readonly JobWizardViewModel _owner;

    private readonly IEnumerable? _fixedItems;

    /// <param name="fixedItems">Shown instead of the tables (e.g. a note for a SQL file, which runs as a whole).</param>
    public DatabaseChoice(JobWizardViewModel owner, string name, long? size, IEnumerable? fixedItems = null)
    {
        _owner = owner;
        Name = name;
        Size = size;
        _fixedItems = fixedItems;
    }

    /// <summary>False for a SQL file: its tables cannot be chosen.</summary>
    public bool CanCheck => _fixedItems == null;

    public string Name { get; }

    public long? Size { get; }

    public string SizeText => JobWizardViewModel.FormatSize(Size);

    /// <summary>The database of the job: only its tables are listed and can be ticked.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Items), nameof(Checked))] private bool _isCurrent;

    [ObservableProperty] private bool _isExpanded;

    [ObservableProperty] private bool _isSelected;

    /// <summary>The tables of the current database; a placeholder for the others, so they show an expander.</summary>
    public IEnumerable Items => IsCurrent ? _fixedItems ?? _owner.TablesView : NotLoaded;

    /// <summary>All tables ticked, none, or some (null).</summary>
    public bool? Checked
    {
        get => IsCurrent ? _owner.TablesCheckState : false;
        set => _owner.CheckDatabase(this, value == true);
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !IsCurrent) _owner.SourceDatabase = Name; // opening a database makes it the one to back up
    }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && !IsCurrent) _owner.SourceDatabase = Name;
    }

    internal void Refresh() => OnPropertyChanged(nameof(Checked));
}

public sealed record DialectChoice(DbKind? Kind, string Text);

public sealed record TableModeChoice(TableMode Mode, string Text);

public sealed partial class JobWizardViewModel : ObservableObject
{
    private readonly JobWizardContext _context;
    private BackupInfo? _backupInfo;

    public JobWizardViewModel(JobWizardKind kind, JobWizardContext context)
    {
        Kind = kind;
        _context = context;
        Settings = new JobSettingsModel(Throttle, Options);
        var profiles = ProfileStore.Instance.Profiles.Select(p => p.Clone()).ToList();
        if (context.Profile != null && profiles.All(p => p.Id != context.Profile.Id)) profiles.Insert(0, context.Profile.Clone());
        Profiles = profiles;
        ServerProfiles = profiles.Where(p => p.Kind != DbKind.Sqlite).ToList();

        Name = kind switch
        {
            JobWizardKind.Backup => $"Backup {context.Database ?? ""} {DateTime.Now:yyyy-MM-dd HH:mm}".Replace("  ", " "),
            JobWizardKind.Restore => $"Restore {DateTime.Now:yyyy-MM-dd HH:mm}",
            JobWizardKind.Transfer => $"Transfer {context.Database ?? ""} {DateTime.Now:yyyy-MM-dd HH:mm}".Replace("  ", " "),
            JobWizardKind.ExportSqlite => $"Export {context.Database ?? ""} to SQLite".Replace("  ", " "),
            JobWizardKind.ImportSqlite => "SQLite to server",
            _ => "Run SQL file"
        };

        TargetFolder = AppSettings.Current.LastBackupFolder ?? AppPaths.DefaultBackupDir;
        if (kind == JobWizardKind.Backup && !AppSettings.Current.LastBackupBinary) FormatSingleFile = true;
        TablesExpanded = kind is not (JobWizardKind.Backup or JobWizardKind.Restore or JobWizardKind.Transfer); // normally every table: the list stays folded away
        TablesView = CollectionViewSource.GetDefaultView(Tables);
        TablesView.Filter = o => o is TableChoice t && (string.IsNullOrWhiteSpace(TableFilter)
                                                        || t.DisplayName.Contains(TableFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        Tables.CollectionChanged += (_, e) =>
        {
            foreach (TableChoice t in e.NewItems ?? Array.Empty<TableChoice>())
                t.PropertyChanged += (_, _) => TablesChanged();
            TablesChanged();
        };
        if (kind is JobWizardKind.Restore or JobWizardKind.Transfer)
        {
            Options.TableMode = TableMode.CreateIfMissing;
        }

        if (ShowSourceProfile)
        {
            SourceProfile = context.Profile != null ? Profiles.FirstOrDefault(p => p.Id == context.Profile.Id) : Profiles.FirstOrDefault();
        }
        if (ShowTargetProfile)
        {
            TargetProfile = kind == JobWizardKind.Transfer
                ? ServerProfiles.FirstOrDefault(p => p.Id != context.Profile?.Id) ?? ServerProfiles.FirstOrDefault()
                : (context.Profile is { Kind: not DbKind.Sqlite } ? ServerProfiles.FirstOrDefault(p => p.Id == context.Profile.Id) : null) ?? ServerProfiles.FirstOrDefault();
            if (kind is JobWizardKind.ImportScript or JobWizardKind.Restore && context.Database != null) TargetDatabase = context.Database;
        }
    }

    public JobWizardKind Kind { get; }

    public bool IsBackup => Kind == JobWizardKind.Backup;

    public string SourceHeader => Kind switch
    {
        JobWizardKind.Backup => "What to back up",
        JobWizardKind.Restore => "Backup to restore",
        JobWizardKind.Transfer => "Copy from",
        _ => "Source"
    };

    public string TargetHeader => Kind switch
    {
        JobWizardKind.Backup => "Save as",
        JobWizardKind.Restore => "Restore into",
        JobWizardKind.Transfer => "Copy to",
        _ => "Target"
    };

    /// <summary>Only read once by the view: the table list starts open except for backups.</summary>
    public bool TablesExpanded { get; }

    // ---- sidebar: databases and their tables, like HeidiSQL's table tools ----

    /// <summary>Backup, transfer and "save as SQLite" pick the database and tables in a tree on the left.</summary>
    public bool ShowSourceTree => ShowSourceProfile || Kind is JobWizardKind.Restore or JobWizardKind.ImportSqlite;

    /// <summary>Top of the sidebar: the session (server sources) or the backup / file with Browse (restore, SQLite).</summary>
    public bool ShowSidebarSession => ShowSourceProfile;
    public bool ShowSidebarPath => ShowSourceTree && !ShowSourceProfile;

    /// <summary>Shown in the empty tree until a backup or file is chosen.</summary>
    public string SidebarHint => ShowSidebarPath && string.IsNullOrWhiteSpace(SourcePath)
        ? Kind == JobWizardKind.Restore ? "Click Browse… and choose a .sql file, or backup.json in a DumpSQL backup folder." : "Click Browse… and choose the SQLite file."
        : "";

    /// <summary>Restore and "SQLite → Server": one node for the backup or file, with its tables.</summary>
    private void ShowSourceNode(string name, long? size, IEnumerable? fixedItems = null)
    {
        DatabaseTree.Clear();
        DatabaseTree.Add(new DatabaseChoice(this, name, size, fixedItems) { IsCurrent = true, IsExpanded = true });
    }

    private static long? FolderSize(string dir)
    {
        try { return Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public ObservableCollection<DatabaseChoice> DatabaseTree { get; } = [];

    /// <summary>The tables of the current database, filtered by <see cref="TableFilter"/>.</summary>
    public ICollectionView TablesView { get; }

    [ObservableProperty] private string _tableFilter = "";

    partial void OnTableFilterChanged(string value)
    {
        TablesView.Refresh();
        if (DatabaseTree.FirstOrDefault(d => d.IsCurrent) is { } db && !string.IsNullOrWhiteSpace(value)) db.IsExpanded = true;
    }

    public bool? TablesCheckState
    {
        get
        {
            var selected = Tables.Count(t => t.Selected);
            return selected == 0 ? false : selected == Tables.Count ? true : null;
        }
    }

    /// <summary>Footer of the sidebar, like HeidiSQL's "47 selected objects, size: 22.4 MiB".</summary>
    public string SelectionSummary
    {
        get
        {
            if (IsLoading) return "Loading…";
            if (Tables.Count == 0) return "";
            var selected = Tables.Where(t => t.Selected).ToList();
            var size = selected.Sum(t => t.Size ?? 0);
            return $"{selected.Count} of {Tables.Count} tables selected{(size > 0 ? $", size: {FormatSize(size)}" : "")}";
        }
    }

    private void TablesChanged()
    {
        OnPropertyChanged(nameof(TablesSummary));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(TablesCheckState));
        foreach (var d in DatabaseTree) d.Refresh();
    }

    /// <summary>Ticking a database: another database becomes the job's database with all tables; the current one toggles all.</summary>
    internal void CheckDatabase(DatabaseChoice db, bool check)
    {
        if (!db.IsCurrent)
        {
            SourceDatabase = db.Name;
            db.IsExpanded = true;
            return;
        }
        foreach (var t in Tables) t.Selected = check;
    }

    /// <summary>Sizes like HeidiSQL: 16.0 KiB, 5.3 MiB.</summary>
    public static string FormatSize(long? bytes) => bytes switch
    {
        null or < 0 => "",
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024d:0.0} KiB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024:0.0} MiB",
        _ => $"{bytes / 1024d / 1024 / 1024:0.0} GiB"
    };

    public string TablesSummary
    {
        get
        {
            if (IsLoading) return "Tables: loading…";
            var selected = Tables.Count(t => t.Selected);
            return Tables.Count == 0 ? "Tables"
                : selected == Tables.Count ? $"Tables: all {Tables.Count} selected (click to choose)"
                : selected == 0 ? "Tables: none selected"
                : $"Tables: {selected} of {Tables.Count} selected";
        }
    }

    public string Title => Kind switch
    {
        JobWizardKind.Backup => "Backup database",
        JobWizardKind.Restore => "Restore backup",
        JobWizardKind.Transfer => "Copy a database to another server",
        JobWizardKind.ExportSqlite => "Save tables as SQLite database file",
        JobWizardKind.ImportSqlite => "Dump SQLite database into a server",
        _ => "Run / import a SQL file (in resumable batches)"
    };

    public List<ConnectionProfile> Profiles { get; }
    public List<ConnectionProfile> ServerProfiles { get; }

    public ThrottleOptions Throttle { get; } = new();
    public JobOptions Options { get; } = new();
    public JobSettingsModel Settings { get; }

    public static TableMode[] TableModes { get; } = Enum.GetValues<TableMode>();
    public static CompressionKind[] Compressions { get; } = Enum.GetValues<CompressionKind>();

    public static DialectChoice[] Dialects { get; } =
    [
        new(null, "Same as source"), new(DbKind.MySql, "MySQL"), new(DbKind.MariaDb, "MariaDB"),
        new(DbKind.SqlServer, "SQL Server"), new(DbKind.Sqlite, "SQLite")
    ];

    // visibility of sections
    public bool ShowSourceProfile => Kind is JobWizardKind.Backup or JobWizardKind.Transfer or JobWizardKind.ExportSqlite;
    public bool ShowSourcePath => Kind is JobWizardKind.Restore or JobWizardKind.ImportSqlite or JobWizardKind.ImportScript;
    public bool ShowTables => Kind != JobWizardKind.ImportScript && !RestoreFromSqlFile;
    public bool ShowTargetProfile => Kind is JobWizardKind.Restore or JobWizardKind.Transfer or JobWizardKind.ImportSqlite or JobWizardKind.ImportScript;
    public bool ShowTargetFolder => Kind == JobWizardKind.Backup;
    public bool ShowTargetFile => Kind == JobWizardKind.ExportSqlite;
    public bool ShowTableOptions => Kind is not (JobWizardKind.Backup or JobWizardKind.ImportScript) && !RestoreFromSqlFile;
    public bool ShowScriptOptions => Kind == JobWizardKind.ImportScript || RestoreFromSqlFile;

    public bool IsRestore => Kind == JobWizardKind.Restore;

    /// <summary>Restore accepts a DumpSQL backup folder or a .sql / .sql.gz file (run like "Run SQL file").</summary>
    public bool RestoreFromSqlFile => Kind == JobWizardKind.Restore && IsSqlFileName(SourcePath);

    private static bool IsSqlFileName(string? path) =>
        path != null && (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase));

    /// <summary>Plain names for the table modes.</summary>
    public static TableModeChoice[] TableModeChoices { get; } =
    [
        new(TableMode.CreateIfMissing, "Keep them, add the rows (create missing tables)"),
        new(TableMode.DropAndCreate, "Replace them (drop and create)"),
        new(TableMode.Truncate, "Empty them first, then add the rows"),
        new(TableMode.Append, "Only add the rows (never create tables)")
    ];

    public TableModeChoice TableModeChoice
    {
        get => TableModeChoices.First(c => c.Mode == Options.TableMode);
        set
        {
            if (value == null) return;
            Options.TableMode = value.Mode;
            OnPropertyChanged();
        }
    }
    public bool ShowTargetSchema => TargetProfile?.Kind == DbKind.SqlServer && ShowTableOptions;

    public string SourcePathLabel => Kind switch
    {
        JobWizardKind.Restore => "Backup: a .sql file or a DumpSQL backup folder",
        JobWizardKind.ImportSqlite => "SQLite file",
        _ => "SQL file (.sql / .sql.gz)"
    };

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private ConnectionProfile? _sourceProfile;
    [ObservableProperty] private List<string> _sourceDatabases = [];
    [ObservableProperty] private string? _sourceDatabase;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SidebarHint))] private string _sourcePath = "";
    [ObservableProperty] private string _sourceInfo = "";
    [ObservableProperty] private ConnectionProfile? _targetProfile;
    [ObservableProperty] private List<string> _targetDatabases = [];
    [ObservableProperty] private string? _targetDatabase;
    [ObservableProperty] private string _targetFolder = "";
    [ObservableProperty] private string _targetFile = "";
    [ObservableProperty] private bool _formatBinary = true;
    [ObservableProperty] private bool _formatSingleFile;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ScriptDatabaseNameEnabled))]
    private ScriptDatabaseChoice _scriptDatabase = ScriptDatabaseChoice.All[0];
    [ObservableProperty] private string _scriptDatabaseName = "";

    public bool ScriptDatabaseNameEnabled => ScriptDatabase.Mode != Core.Formats.ScriptDatabaseMode.None;
    [ObservableProperty] private DialectChoice _dialect = Dialects[0];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TablesSummary), nameof(SelectionSummary))] private bool _isLoading;
    [ObservableProperty] private string _error = "";

    public ObservableCollection<TableChoice> Tables { get; } = [];

    /// <summary>Dialect, database statements and "keep chunks" apply to the SQL file.</summary>
    public bool FormatSql => FormatSingleFile;

    public CompressionKind Compression
    {
        get => Options.Compression;
        set
        {
            Options.Compression = value;
            OnPropertyChanged();
            UpdateSqlFile(); // .sql or .sql.gz
        }
    }

    // ---- SQL file (like HeidiSQL: the user names the file; only that file is left at the end) ----

    [ObservableProperty] private string _sqlFile = "";
    private bool _sqlFileChosen;
    private bool _settingSqlFile;

    private string SqlExtension => Compression == CompressionKind.None ? ".sql" : ".sql.gz";

    partial void OnSqlFileChanged(string value)
    {
        if (!_settingSqlFile) _sqlFileChosen = true; // typed or browsed: no longer follows the database name
    }

    /// <summary>Default file name from folder, database and time; a chosen name only gets the right extension.</summary>
    private void UpdateSqlFile()
    {
        if (Kind != JobWizardKind.Backup) return;
        _settingSqlFile = true;
        try
        {
            if (_sqlFileChosen && SqlFile.Length > 0) SqlFile = StripSqlExtension(SqlFile) + SqlExtension;
            else SqlFile = Path.Combine(TargetFolder, SqlFileName + SqlExtension);
        }
        finally { _settingSqlFile = false; }
    }

    private static string StripSqlExtension(string file)
    {
        foreach (var ext in new[] { ".sql.gz", ".sql", ".gz" })
            if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return file[..^ext.Length];
        return file;
    }

    public bool KeepChunks
    {
        get => Options.KeepChunks;
        set => Options.KeepChunks = value;
    }

    partial void OnFormatBinaryChanged(bool value)
    {
        if (value) FormatSingleFile = false;
        OnPropertyChanged(nameof(FormatSql));
    }

    partial void OnFormatSingleFileChanged(bool value)
    {
        if (value)
        {
            FormatBinary = false;
            Compression = CompressionKind.None; // a plain .sql that HeidiSQL and other tools open directly
        }
        else
        {
            FormatBinary = true;
            if (Compression == CompressionKind.None) Compression = CompressionKind.GZip;
        }
        OnPropertyChanged(nameof(FormatSql));
    }

    public string BackupFolderPreview => Path.Combine(TargetFolder, BackupFolderName);

    private string SafeDatabaseName
    {
        get
        {
            var db = SourceDatabase ?? SourceProfile?.Name ?? "backup";
            return string.Concat(db.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        }
    }

    /// <summary>Default name of the backup folder and of the SQL file: database_dd-MM-yyyy_HHmm, e.g. cms_17-12-2026_1706.</summary>
    private string BackupFolderName => $"{SafeDatabaseName}_{DateTime.Now:dd-MM-yyyy_HHmm}";

    private string SqlFileName => BackupFolderName;

    partial void OnTargetFolderChanged(string value)
    {
        OnPropertyChanged(nameof(BackupFolderPreview));
        UpdateSqlFile();
    }

    partial void OnSourceProfileChanged(ConnectionProfile? value) => _ = LoadSourceDatabasesAsync();

    partial void OnSourceDatabaseChanged(string? value)
    {
        OnPropertyChanged(nameof(BackupFolderPreview));
        UpdateSqlFile();
        ScriptDatabaseName = value ?? ""; // the file creates the database under its own name by default
        if (Kind == JobWizardKind.Transfer && (string.IsNullOrEmpty(TargetDatabase) || TargetDatabase == _autoTargetDatabase))
            SetAutoTargetDatabase(value);
        if (Kind == JobWizardKind.ExportSqlite && value != null)
            TargetFile = Path.Combine(AppSettings.Current.LastBackupFolder ?? AppPaths.DefaultBackupDir, $"{value}.sqlite");
        foreach (var d in DatabaseTree)
        {
            d.IsCurrent = d.Name == value;
            if (!d.IsCurrent) d.IsExpanded = false;
        }
        if (DatabaseTree.FirstOrDefault(d => d.IsCurrent) is { } current)
        {
            current.IsSelected = true;
            current.IsExpanded = true;
        }
        _ = LoadTablesAsync();
    }

    partial void OnTargetProfileChanged(ConnectionProfile? value)
    {
        OnPropertyChanged(nameof(ShowTargetSchema));
        _ = LoadTargetDatabasesAsync();
    }

    partial void OnSourcePathChanged(string value)
    {
        if (Kind == JobWizardKind.Restore)
        {
            // picking the backup.json of a folder means the folder
            if (Path.GetFileName(value).Equals("backup.json", StringComparison.OrdinalIgnoreCase) && File.Exists(value))
            {
                SourcePath = Path.GetDirectoryName(value)!;
                return;
            }
            foreach (var name in new[] { nameof(RestoreFromSqlFile), nameof(ShowTables), nameof(ShowTableOptions), nameof(ShowScriptOptions), nameof(ShowTargetSchema) })
                OnPropertyChanged(name);
        }
        if (Kind is JobWizardKind.Restore or JobWizardKind.ImportSqlite) _ = LoadTablesAsync();
    }

    /// <summary>A short description of a .sql file, and the database it creates/selects itself (HeidiSQL, mysqldump and DumpSQL write USE `db`).</summary>
    private static (string Info, string? Database) DescribeSqlFile(string file)
    {
        var size = new FileInfo(file).Length;
        string? database = null;
        try
        {
            using var fs = File.OpenRead(file);
            using Stream input = file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Decompress) : fs;
            using var reader = new StreamReader(input, ScriptEncoding.Detect(file));
            var buffer = new char[256 * 1024];
            var head = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
            var m = System.Text.RegularExpressions.Regex.Match(head, @"^\s*USE\s+[`""\[]?([^`""\]\s;]+)", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) database = m.Groups[1].Value;
        }
        catch (Exception)
        {
            // unreadable here: the job reports it
        }
        var mb = size / 1024d / 1024d;
        var info = $"SQL file, {(mb >= 1 ? $"{mb:N1} MB" : $"{size / 1024d:N0} KB")}";
        if (database != null) info += $". It creates and selects the database '{database}' itself.";
        return (info, database);
    }

    private async Task LoadSourceDatabasesAsync()
    {
        if (SourceProfile == null) return;
        try
        {
            IsLoading = true;
            Error = "";
            await using var s = await ConnectionFactory.OpenAsync(SourceProfile, null, CancellationToken.None);
            var dbs = await s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None);
            var sizes = ShowSourceTree ? await s.Provider.GetDatabaseSizesAsync(s.Connection, CancellationToken.None) : [];
            DatabaseTree.Clear();
            foreach (var d in dbs) DatabaseTree.Add(new DatabaseChoice(this, d, sizes.TryGetValue(d, out var size) ? size : null));
            SourceDatabases = dbs;
            SourceDatabase = _context.Database != null && dbs.Contains(_context.Database) && SourceProfile.Id == _context.Profile?.Id
                ? _context.Database
                : !string.IsNullOrEmpty(SourceProfile.Database) && dbs.Contains(SourceProfile.Database) ? SourceProfile.Database : dbs.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private string? _autoTargetDatabase;

    private void SetAutoTargetDatabase(string? name)
    {
        _autoTargetDatabase = name;
        TargetDatabase = name;
    }

    private async Task LoadTargetDatabasesAsync()
    {
        if (TargetProfile == null) return;
        try
        {
            await using var s = await ConnectionFactory.OpenAsync(TargetProfile, null, CancellationToken.None);
            TargetDatabases = await s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None);
            if (Kind == JobWizardKind.Transfer)
            {
                // a copy keeps the database name unless one was typed (created on the target if missing)
                if (string.IsNullOrEmpty(TargetDatabase) || TargetDatabase == _autoTargetDatabase) SetAutoTargetDatabase(SourceDatabase);
            }
            else if (TargetDatabase == null || (!TargetDatabases.Contains(TargetDatabase) && Kind != JobWizardKind.Restore))
                TargetDatabase = !string.IsNullOrEmpty(TargetProfile.Database) ? TargetProfile.Database : TargetDatabase ?? SourceDatabase ?? TargetDatabases.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Error = "Target: " + ex.Message;
        }
    }

    private async Task LoadTablesAsync()
    {
        Tables.Clear();
        SourceInfo = "";
        if (ShowSidebarPath) DatabaseTree.Clear();
        _backupInfo = null;
        try
        {
            IsLoading = true;
            Error = "";
            if (RestoreFromSqlFile)
            {
                if (!File.Exists(SourcePath)) return;
                var (info, database) = DescribeSqlFile(SourcePath);
                SourceInfo = info;
                ShowSourceNode(Path.GetFileName(SourcePath), new FileInfo(SourcePath).Length,
                    new[] { "A SQL file is run as a whole:", "its tables cannot be chosen." });
                if (database != null) TargetDatabase = database;
                else if (string.IsNullOrEmpty(TargetDatabase)) TargetDatabase = Path.GetFileName(SourcePath).Split('_', '.')[0];
                return;
            }
            if (Kind == JobWizardKind.Restore)
            {
                if (string.IsNullOrWhiteSpace(SourcePath) || !BackupLayout.IsBackupFolder(SourcePath)) return;
                _backupInfo = new BackupLayout(SourcePath).LoadInfo()!;
                SourceInfo = $"{_backupInfo.SourceKind} database '{_backupInfo.SourceDatabase}', {_backupInfo.CreatedUtc.ToLocalTime():g}, " +
                             $"{_backupInfo.Format}{(_backupInfo.Format == BackupFormat.Sql ? $" ({_backupInfo.SqlDialect})" : "")}, " +
                             (_backupInfo.Complete ? "complete" : "INCOMPLETE (only finished chunks will be restored)");
                if (_backupInfo.ChunksRemoved && _backupInfo.SingleFile is { } single)
                {
                    // only the .sql file is left: restore that instead
                    var file = Path.IsPathRooted(single) ? single : Path.Combine(SourcePath, single);
                    if (File.Exists(file))
                    {
                        SourcePath = file;
                        return;
                    }
                    SourceInfo += $"\nThis backup was saved as the single SQL file {single}: choose that file instead.";
                }
                var layout = new BackupLayout(SourcePath);
                foreach (var t in _backupInfo.Tables)
                    Tables.Add(new TableChoice { Schema = t.Schema, Name = t.Name, Rows = t.Complete ? t.Rows : null, Folder = t.Folder,
                                                 Size = FolderSize(layout.TableDataDir(t.Folder)) }); // size on disk
                ShowSourceNode($"{_backupInfo.SourceDatabase ?? Path.GetFileName(layout.Root)} ({Path.GetFileName(layout.Root)})", FolderSize(layout.Root));
                if (string.IsNullOrEmpty(TargetDatabase)) TargetDatabase = _backupInfo.SourceDatabase;
                return;
            }

            var profile = Kind == JobWizardKind.ImportSqlite ? SqliteProfile(SourcePath) : SourceProfile;
            if (profile == null || (Kind == JobWizardKind.ImportSqlite && !File.Exists(SourcePath))) return;
            var db = Kind == JobWizardKind.ImportSqlite ? null : SourceDatabase;
            if (Kind != JobWizardKind.ImportSqlite && db == null) return;
            await using var s = await ConnectionFactory.OpenAsync(profile, db, CancellationToken.None);
            var tables = await s.Provider.GetTablesAsync(s.Connection, db ?? "main", CancellationToken.None);
            var preselect = _context.SelectedTables;
            foreach (var t in tables.Where(t => !t.IsView))
                Tables.Add(new TableChoice
                {
                    Schema = t.Schema,
                    Name = t.Name,
                    Rows = t.RowCount,
                    Size = t.SizeBytes,
                    Selected = preselect.Count == 0 || SourceProfile?.Id != _context.Profile?.Id || db != _context.Database || preselect.Contains(t.DisplayName)
                });
            var views = tables.Count(t => t.IsView);
            SourceInfo = $"{Tables.Count} tables{(views > 0 ? $", {views} views" : "")}, ~{Tables.Sum(t => t.Rows ?? 0):N0} rows";
            if (Kind == JobWizardKind.ImportSqlite)
            {
                ShowSourceNode(Path.GetFileName(SourcePath), new FileInfo(SourcePath).Length);
                if (string.IsNullOrEmpty(TargetDatabase)) TargetDatabase = Path.GetFileNameWithoutExtension(SourcePath);
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static ConnectionProfile SqliteProfile(string file) =>
        new() { Name = Path.GetFileName(file), Kind = DbKind.Sqlite, FilePath = file };

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var t in TablesView.Cast<TableChoice>()) t.Selected = true; // the tables the filter shows
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var t in TablesView.Cast<TableChoice>()) t.Selected = false;
    }

    [RelayCommand]
    private void BrowseSource()
    {
        switch (Kind)
        {
            case JobWizardKind.Restore:
            {
                // one dialog for both kinds of backup: a .sql file, or the backup.json inside a DumpSQL backup folder
                var dlg = new OpenFileDialog
                {
                    Title = "Choose the backup: a .sql file, or backup.json in a DumpSQL backup folder",
                    Filter = "Backups (*.sql, *.sql.gz, backup.json)|*.sql;*.sql.gz;backup.json|All files|*.*"
                };
                dlg.InitialDirectory = SourceStartFolder();
                if (dlg.ShowDialog() != true) break;
                SourcePath = dlg.FileName;
                // backup.json: remember the folder the backup folders are in, not the backup itself
                RememberRestoreFolder(Path.GetFileName(dlg.FileName).Equals("backup.json", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(Path.GetDirectoryName(dlg.FileName)) : Path.GetDirectoryName(dlg.FileName));
                break;
            }
            case JobWizardKind.ImportSqlite:
            {
                var dlg = new OpenFileDialog { Filter = "SQLite database|*.db;*.sqlite;*.sqlite3;*.db3|All files|*.*" };
                if (dlg.ShowDialog() == true) SourcePath = dlg.FileName;
                break;
            }
            default:
            {
                var dlg = new OpenFileDialog { Filter = "SQL script|*.sql;*.sql.gz;*.gz|All files|*.*", InitialDirectory = SourceStartFolder() };
                if (dlg.ShowDialog() != true) break;
                SourcePath = dlg.FileName;
                RememberRestoreFolder(Path.GetDirectoryName(dlg.FileName));
                break;
            }
        }
    }

    /// <summary>Browse… opens where the current source is, else where a backup was last chosen for restoring.</summary>
    private string SourceStartFolder()
    {
        var dir = Directory.Exists(SourcePath) ? SourcePath : string.IsNullOrWhiteSpace(SourcePath) ? null : Path.GetDirectoryName(SourcePath);
        if (Directory.Exists(dir)) return dir!;
        foreach (var d in new[] { AppSettings.Current.LastRestoreFolder, AppSettings.Current.LastBackupFolder })
            if (Directory.Exists(d)) return d!;
        return AppPaths.DefaultBackupDir;
    }

    private static void RememberRestoreFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || folder == AppSettings.Current.LastRestoreFolder) return;
        AppSettings.Current.LastRestoreFolder = folder;
        AppSettings.Current.Save();
    }

    [RelayCommand]
    private void BrowseTarget()
    {
        if (Kind == JobWizardKind.Backup && FormatSingleFile)
        {
            var dir = Path.GetDirectoryName(SqlFile);
            var dlg = new SaveFileDialog
            {
                Title = "Save the SQL file as",
                Filter = "SQL file (*.sql)|*.sql|Compressed SQL file (*.sql.gz)|*.sql.gz",
                FilterIndex = Compression == CompressionKind.None ? 1 : 2,
                FileName = Path.GetFileName(SqlFile),
                InitialDirectory = Directory.Exists(dir) ? dir : TargetFolder,
                OverwritePrompt = false // asked when the job is created
            };
            if (dlg.ShowDialog() != true) return;
            SqlFile = dlg.FileName;
            Compression = dlg.FileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? CompressionKind.GZip : CompressionKind.None;
        }
        else if (Kind == JobWizardKind.Backup)
        {
            var dlg = new OpenFolderDialog { Title = "Folder in which the backup folder is created" };
            if (dlg.ShowDialog() == true) TargetFolder = dlg.FolderName;
        }
        else
        {
            var dlg = new SaveFileDialog { Filter = "SQLite database|*.sqlite;*.db|All files|*.*", DefaultExt = ".sqlite", OverwritePrompt = false };
            if (dlg.ShowDialog() == true) TargetFile = dlg.FileName;
        }
    }

    [RelayCommand]
    private Task ReloadTables() => LoadTablesAsync();

    /// <summary>Builds the job; throws <see cref="InvalidOperationException"/> with a user message when incomplete.</summary>
    public JobManifest Build()
    {
        static Exception Fail(string m) => new InvalidOperationException(m);
        var job = new JobManifest
        {
            Name = string.IsNullOrWhiteSpace(Name) ? Title : Name.Trim(),
            Throttle = Throttle,
            Options = Options
        };
        Options.RowsPerInsert = Math.Max(1, Options.RowsPerInsert);
        Throttle.ChunkRows = Math.Max(1, Throttle.ChunkRows);

        List<TableState> SelectedTables()
        {
            var list = Tables.Where(t => t.Selected).Select(t => new TableState { Schema = t.Schema, Name = t.Name, Folder = t.Folder }).ToList();
            if (list.Count == 0 && Kind != JobWizardKind.ImportScript && !(Kind == JobWizardKind.Backup && Options.IncludeObjects))
                throw Fail("Select at least one table.");
            return list;
        }

        switch (Kind)
        {
            case JobWizardKind.Backup:
            {
                if (SourceProfile == null || SourceDatabase == null) throw Fail("Select the source session and database.");
                string folder;
                if (FormatSingleFile)
                {
                    if (string.IsNullOrWhiteSpace(SqlFile) || !Path.IsPathFullyQualified(SqlFile.Trim())) throw Fail("Choose the SQL file to save (full path).");
                    if (Compression == CompressionKind.Brotli) throw Fail("For the SQL file choose the compression None (.sql) or GZip (.sql.gz).");
                    var sqlFile = Path.GetFullPath(StripSqlExtension(SqlFile.Trim()) + SqlExtension);
                    Options.SqlFile = sqlFile;
                    folder = JobStore.SqlFileWorkFolder(sqlFile); // the resumable chunks while the job runs; removed at the end
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(TargetFolder)) throw Fail("Select a target folder.");
                    Options.SqlFile = null;
                    folder = BackupFolderPreview;
                }
                job.Type = JobType.Backup;
                job.Source = new JobEndpoint { Profile = SourceProfile.Clone(), Database = SourceDatabase };
                job.Target = new JobEndpoint { Path = folder };
                Options.Format = FormatBinary ? BackupFormat.Binary : BackupFormat.Sql;
                Options.SqlDialect = FormatBinary ? null : Dialect.Kind;
                Options.SingleSqlFile = FormatSingleFile;
                Options.ScriptDatabase = FormatSingleFile && (Dialect.Kind ?? SourceProfile.Kind) != DbKind.Sqlite ? ScriptDatabase.Mode : Core.Formats.ScriptDatabaseMode.None;
                Options.ScriptDatabaseName = string.IsNullOrWhiteSpace(ScriptDatabaseName) ? null : ScriptDatabaseName.Trim();
                job.Tables = SelectedTables();
                job.FilePath = Options.SqlFile != null ? JobStore.SqlFileJobPath(Options.SqlFile, AppPaths.JobsDir) : new BackupLayout(folder).JobFile;
                AppSettings.Current.LastBackupFolder = Options.SqlFile != null ? Path.GetDirectoryName(Options.SqlFile) : TargetFolder;
                AppSettings.Current.LastBackupBinary = FormatBinary;
                AppSettings.Current.Save();
                break;
            }
            case JobWizardKind.Restore when RestoreFromSqlFile:
                if (!File.Exists(SourcePath)) throw Fail("The SQL file does not exist.");
                RequireTarget();
                job.Type = JobType.ImportScript;
                job.Source = new JobEndpoint { Path = SourcePath };
                job.Target = new JobEndpoint { Profile = TargetProfile!.Clone(), Database = TargetDatabase };
                break;
            case JobWizardKind.Restore:
                if (_backupInfo == null) throw Fail("Choose a .sql file or a DumpSQL backup folder.");
                RequireTarget();
                job.Type = JobType.Restore;
                job.Source = new JobEndpoint { Path = SourcePath };
                job.Target = new JobEndpoint { Profile = TargetProfile!.Clone(), Database = TargetDatabase };
                job.Tables = SelectedTables();
                break;
            case JobWizardKind.Transfer:
                if (SourceProfile == null || SourceDatabase == null) throw Fail("Select the source session and database.");
                RequireTarget();
                if (SourceProfile.Id == TargetProfile!.Id && SourceDatabase == TargetDatabase) throw Fail("Source and target are the same database.");
                job.Type = JobType.Transfer;
                job.Source = new JobEndpoint { Profile = SourceProfile.Clone(), Database = SourceDatabase };
                job.Target = new JobEndpoint { Profile = TargetProfile.Clone(), Database = TargetDatabase };
                job.Tables = SelectedTables();
                break;
            case JobWizardKind.ExportSqlite:
                if (SourceProfile == null || SourceDatabase == null) throw Fail("Select the source session and database.");
                if (string.IsNullOrWhiteSpace(TargetFile)) throw Fail("Select the SQLite file to create.");
                job.Type = JobType.Transfer;
                job.Source = new JobEndpoint { Profile = SourceProfile.Clone(), Database = SourceDatabase };
                job.Target = new JobEndpoint { Profile = SqliteProfile(TargetFile) };
                job.Tables = SelectedTables();
                job.FilePath = TargetFile + JobManifest.Extension;
                break;
            case JobWizardKind.ImportSqlite:
                if (!File.Exists(SourcePath)) throw Fail("Select the SQLite file.");
                RequireTarget();
                job.Type = JobType.Transfer;
                job.Source = new JobEndpoint { Profile = SqliteProfile(SourcePath), Database = "main" };
                job.Target = new JobEndpoint { Profile = TargetProfile!.Clone(), Database = TargetDatabase };
                job.Tables = SelectedTables();
                break;
            case JobWizardKind.ImportScript:
                if (!File.Exists(SourcePath)) throw Fail("Select the SQL file.");
                RequireTarget();
                job.Type = JobType.ImportScript;
                job.Source = new JobEndpoint { Path = SourcePath };
                job.Target = new JobEndpoint { Profile = TargetProfile!.Clone(), Database = TargetDatabase };
                break;
        }
        return job;

        void RequireTarget()
        {
            if (TargetProfile == null) throw Fail("Select the target session.");
            if (string.IsNullOrWhiteSpace(TargetDatabase)) throw Fail("Enter the target database.");
            TargetDatabase = TargetDatabase.Trim();
            Options.CreateDatabase = true;
        }
    }
}
