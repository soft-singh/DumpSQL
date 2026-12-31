using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DumpSQL.App.Services;
using DumpSQL.App.Views;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using DumpSQL.Core.Sql;
using Microsoft.Win32;

namespace DumpSQL.App.ViewModels;

public enum MainTab
{
    Host,
    Database,
    Table,
    Data,
    Query,
    Tasks
}

public sealed partial class MainViewModel : ObservableObject
{
    private CancellationTokenSource? _queryCts;
    private DbCommand? _queryCommand;
    private TableSchema? _dataSchema;

    public MainViewModel()
    {
        Designer.SaveHandler = SaveTableDesignAsync;
        JobManager.Instance.Message += m => AddLog(JobLogLevel.Info, m);
        // a backup / restore / transfer starts (also scheduled or resumed at start): show it on the Tasks tab
        JobManager.Instance.JobStarted += job =>
        {
            SelectedJob = job;
            SelectedTab = (int)MainTab.Tasks;
            JobShown?.Invoke(job);
        };
    }

    public ObservableCollection<SessionNode> Sessions { get; } = [];

    public ObservableCollection<LogEntry> Log { get; } = [];

    public JobManager JobManager => JobManager.Instance;

    [ObservableProperty] private TreeNode? _selectedNode;
    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private bool _isBusy;

    // Host tab
    [ObservableProperty] private string _serverInfo = "";
    [ObservableProperty] private List<string> _databases = [];

    // Database tab
    [ObservableProperty] private List<TableInfo> _databaseTables = [];
    [ObservableProperty] private string _databaseInfo = "";

    // Table tab
    [ObservableProperty] private TableSchema? _tableSchema;

    /// <summary>The Table tab's designer (columns of MySQL / MariaDB tables can be edited there).</summary>
    public TableDesignerViewModel Designer { get; } = new();
    private TableNode? _designTable;
    private readonly Dictionary<SessionNode, (List<string> Engines, Dictionary<string, string> Charsets)> _serverLists = [];
    [ObservableProperty] private string _createScript = "";

    // Data tab
    [ObservableProperty] private DataView? _dataView;
    [ObservableProperty] private string _dataFilter = "";
    [ObservableProperty] private string _dataOrderBy = "";
    [ObservableProperty] private long _dataOffset;
    [ObservableProperty] private string _dataInfo = "";
    [ObservableProperty] private bool _canEditData;
    [ObservableProperty] private int _pageSize = AppSettings.Current.DataPageSize;

    // Query tab
    public ObservableCollection<QueryResult> QueryResults { get; } = [];
    [ObservableProperty] private QueryResult? _selectedResult;
    [ObservableProperty] private bool _isQueryRunning;
    /// <summary>Lines of the query message log, filled from the query's thread; the window shows them as they come.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<QueryLogLine> QueryLogPending { get; } = new();

    /// <summary>Raised on the UI thread when a new query starts: the message log is cleared.</summary>
    public event Action? QueryLogCleared;

    /// <summary>True when the last query returned rows: the results are shown above the message log.</summary>
    [ObservableProperty] private bool _hasQueryResults;

    // Tasks tab
    [ObservableProperty] private JobItemViewModel? _selectedJob;

    /// <summary>A job was brought into view (the window scrolls the list to it).</summary>
    public event Action<JobItemViewModel>? JobShown;

    public SessionNode? CurrentSession => SelectedNode?.Session;

    public string? CurrentDatabase => SelectedNode switch
    {
        DatabaseNode d => d.DatabaseName,
        TableNode t => t.Database.DatabaseName,
        ObjectNode o => o.Database.DatabaseName,
        SessionNode s => string.IsNullOrEmpty(s.Profile.Database) ? (s.Profile.Kind == DbKind.Sqlite ? "main" : null) : s.Profile.Database,
        _ => null
    };

    public TableNode? CurrentTable => SelectedNode as TableNode;

    public string WindowTitle => CurrentSession is { } s ? $"DumpSQL - {s.Name}{(CurrentDatabase is { } d ? " / " + d : "")}" : "DumpSQL";

    public void AddLog(JobLogLevel level, string message)
    {
        Log.Add(new LogEntry(DateTime.Now, level, message));
        while (Log.Count > 1000) Log.RemoveAt(0);
        if (level != JobLogLevel.Info) StatusText = message.Split('\n')[0];
    }

    private async Task BusyAsync(string text, Func<Task> action)
    {
        IsBusy = true;
        StatusText = text;
        try
        {
            await action();
            StatusText = "Ready";
        }
        catch (Exception ex)
        {
            AddLog(JobLogLevel.Error, ex.Message);
            MessageBox.Show(ex.Message, "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- sessions ---------------------------------------------------------------------

    [RelayCommand]
    private async Task ManageSessions()
    {
        var w = new SessionManagerWindow { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() == true && w.SelectedProfile != null)
            await ConnectAsync(w.SelectedProfile);
    }

    [RelayCommand]
    private async Task OpenSqliteFile()
    {
        var dlg = new OpenFileDialog { Filter = "SQLite database|*.db;*.sqlite;*.sqlite3;*.db3|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        await ConnectAsync(new ConnectionProfile { Name = Path.GetFileName(dlg.FileName), Kind = DbKind.Sqlite, FilePath = dlg.FileName });
    }

    public async Task ConnectAsync(ConnectionProfile profile)
    {
        await BusyAsync($"Connecting to {profile.Name}…", async () =>
        {
            var node = new SessionNode(this, profile.Clone());
            await node.ConnectAsync(CancellationToken.None);
            Sessions.Add(node);
            AddLog(JobLogLevel.Info, $"Connected to {profile.Name}: {node.ServerVersion}");
            node.IsSelected = true;
            node.IsExpanded = true;
            SelectedNode = node;
        });
    }

    [RelayCommand]
    private async Task Disconnect()
    {
        if (CurrentSession is not { } s) return;
        await s.DisconnectAsync();
        Sessions.Remove(s);
        SelectedNode = Sessions.FirstOrDefault();
        AddLog(JobLogLevel.Info, $"Disconnected from {s.Name}");
    }

    // ---- databases: create / rename / drop -----------------------------------------------

    public bool CanCreateDatabase => CurrentSession is { } s && Core.Providers.DatabaseAdmin.Supported(s.Profile.Kind);

    public bool CanChangeDatabase => SelectedNode is DatabaseNode d && CanCreateDatabase && !Core.Providers.DatabaseAdmin.IsSystemDatabase(d.DatabaseName);

    [RelayCommand(CanExecute = nameof(CanCreateDatabase))]
    private async Task CreateDatabase()
    {
        if (CurrentSession is not { } session || !CanCreateDatabase) return;
        var name = InputWindow.Ask(Application.Current.MainWindow, "Create database", $"Name of the new database on {session.Name}:", okText: "Create");
        if (name == null) return;
        await BusyAsync($"Creating database {name}…", async () =>
        {
            await session.RunAsync(async s => { await Core.Providers.DatabaseAdmin.CreateAsync(s, name, CancellationToken.None); return true; });
            AddLog(JobLogLevel.Info, $"Created database {name}");
            await ReloadDatabasesAsync(session, name);
        });
    }

    [RelayCommand(CanExecute = nameof(CanChangeDatabase))]
    private async Task RenameDatabase()
    {
        if (SelectedNode is not DatabaseNode db || !CanChangeDatabase) return;
        var session = db.Session;
        var note = session.Profile.Kind == DbKind.SqlServer
            ? null
            : "MySQL and MariaDB cannot rename a database: a new one is created and all tables are moved into it (no data is copied), then the old one is removed. " +
              "A database with views, procedures, functions, triggers or events cannot be renamed this way.";
        var name = InputWindow.Ask(Application.Current.MainWindow, "Rename database", $"New name for {db.DatabaseName}:", db.DatabaseName, "Rename", note);
        if (name == null || name == db.DatabaseName) return;
        await ChangeDatabaseAsync(session, $"Renaming {db.DatabaseName} to {name}…",
            close => s => Core.Providers.DatabaseAdmin.RenameAsync(s, db.DatabaseName, name, close, CancellationToken.None),
            $"Renamed database {db.DatabaseName} to {name}", name);
    }

    [RelayCommand(CanExecute = nameof(CanChangeDatabase))]
    private async Task DropDatabase()
    {
        if (SelectedNode is not DatabaseNode db || !CanChangeDatabase) return;
        var tables = db.Tables.Count > 0 ? $" with its {db.Tables.Count:N0} tables/views" : "";
        if (MessageBox.Show($"Drop the database {db.DatabaseName}{tables} on {db.Session.Name}?\n\nEverything in it is deleted permanently. This cannot be undone.",
                "Drop database", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ChangeDatabaseAsync(db.Session, $"Dropping {db.DatabaseName}…",
            close => s => Core.Providers.DatabaseAdmin.DropAsync(s, db.DatabaseName, close, CancellationToken.None),
            $"Dropped database {db.DatabaseName}", null);
    }

    /// <summary>Runs a rename/drop; on SQL Server, offers to disconnect other users when the database is in use.</summary>
    private async Task ChangeDatabaseAsync(SessionNode session, string busyText, Func<bool, Func<Core.Providers.DbSession, Task>> operation, string done, string? select)
    {
        var closeOthers = false;
        while (true)
        {
            try
            {
                await BusyAsyncThrowing(busyText, () => session.RunAsync(async s => { await operation(closeOthers)(s); return true; }));
                AddLog(JobLogLevel.Info, done);
                await ReloadDatabasesAsync(session, select);
                return;
            }
            catch (Core.Providers.DatabaseInUseException ex) when (!closeOthers)
            {
                if (MessageBox.Show(ex.Message + "\n\nDisconnect the other connections now? Their open transactions are rolled back.",
                        "Database in use", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                closeOthers = true;
            }
            catch (Exception ex)
            {
                AddLog(JobLogLevel.Error, ex.Message);
                MessageBox.Show(ex.Message, "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
    }

    private async Task BusyAsyncThrowing(string text, Func<Task> action)
    {
        IsBusy = true;
        StatusText = text;
        try
        {
            await action();
            StatusText = "Ready";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadDatabasesAsync(SessionNode session, string? select)
    {
        await session.LoadChildrenAsync(true);
        session.IsExpanded = true;
        var node = select == null ? null : session.Children.OfType<DatabaseNode>().FirstOrDefault(d => d.DatabaseName == select);
        if (node != null) { node.IsSelected = true; SelectedNode = node; }
        else { session.IsSelected = true; SelectedNode = session; }
    }

    /// <summary>Runs the designer's ALTER statements; then reloads the database's tables and shows <paramref name="show"/>.</summary>
    private async Task SaveTableDesignAsync(IReadOnlyList<string> sql, string? show)
    {
        // the table the designer was loaded with (the tree may already show another one)
        if (_designTable is not { } table) return;
        var session = table.Session;
        try
        {
            foreach (var statement in sql) AddLog(JobLogLevel.Info, statement.Replace("\n", " ").Replace("  ", " "));
            await BusyAsyncThrowing("Saving the table…", () => session.RunAsync(async s =>
            {
                foreach (var statement in sql) await s.ExecuteAsync(statement, CancellationToken.None);
                return true;
            }));
            AddLog(JobLogLevel.Info, $"Saved the table {show ?? table.Table.Name}");
        }
        catch (Exception ex)
        {
            AddLog(JobLogLevel.Error, ex.Message);
            MessageBox.Show(ex.Message, "Save table", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (show == null) return;
        var db = table.Database;
        Designer.IsDirty = false;
        await db.LoadChildrenAsync(true);
        var node = db.Children.OfType<TableNode>().FirstOrDefault(n => n.Table.Name == show);
        if (node != null)
        {
            db.IsExpanded = true;
            node.IsSelected = true;
            SelectedNode = node;
        }
        else await LoadContextAsync();
    }

    [RelayCommand]
    private async Task Refresh()
    {
        switch (SelectedNode)
        {
            case null: return;
            case TableNode t:
                await t.Database.LoadChildrenAsync(true);
                break;
            default:
                await SelectedNode.LoadChildrenAsync(true);
                break;
        }
        await LoadContextAsync();
    }

    partial void OnSelectedNodeChanged(TreeNode? value)
    {
        OnPropertyChanged(nameof(CurrentSession));
        OnPropertyChanged(nameof(CurrentDatabase));
        OnPropertyChanged(nameof(CurrentTable));
        OnPropertyChanged(nameof(WindowTitle));
        CreateDatabaseCommand.NotifyCanExecuteChanged();
        ManageUsersCommand.NotifyCanExecuteChanged();
        RenameDatabaseCommand.NotifyCanExecuteChanged();
        DropDatabaseCommand.NotifyCanExecuteChanged();
        if (value is PlaceholderNode) return;
        if (value is SessionNode && SelectedTab > (int)MainTab.Host && SelectedTab < (int)MainTab.Query) SelectedTab = (int)MainTab.Host;
        if (value is DatabaseNode && SelectedTab is (int)MainTab.Host or (int)MainTab.Table or (int)MainTab.Data) SelectedTab = (int)MainTab.Database;
        if (value is TableNode && SelectedTab is (int)MainTab.Host or (int)MainTab.Database) SelectedTab = (int)MainTab.Table;
        _ = LoadContextAsync();
    }

    partial void OnSelectedTabChanged(int value)
    {
        if (value == (int)MainTab.Data && CurrentTable != null && DataView == null) _ = LoadDataAsync();
    }

    private async Task LoadContextAsync()
    {
        var node = SelectedNode;
        if (node == null) return;
        try
        {
            var session = node.Session;
            ServerInfo = $"{session.Profile.Kind}  ·  {session.ServerVersion}  ·  {(session.Profile.Kind == DbKind.Sqlite ? session.Profile.FilePath : session.Profile.Host + ":" + session.Profile.EffectivePort)}"
                         + (session.Profile.Proxy.Kind != ProxyKind.None ? $"  ·  via {session.Profile.Proxy.Kind} {session.Profile.Proxy.Host}" : "");
            if (node is SessionNode s)
            {
                if (!s.Children.Any(c => c is DatabaseNode)) await s.LoadChildrenAsync(false);
                Databases = s.Children.OfType<DatabaseNode>().Select(d => d.DatabaseName).ToList();
            }

            DatabaseNode? db = node switch { DatabaseNode d => d, TableNode t => t.Database, ObjectNode o => o.Database, _ => null };
            if (db != null)
            {
                if (db.Tables.Count == 0) await db.LoadChildrenAsync(true);
                DatabaseTables = db.Tables;
                DatabaseInfo = $"{db.Tables.Count(t => !t.IsView)} tables, {db.Tables.Count(t => t.IsView)} views, " +
                               $"{Converters.BytesToSizeConverter.Format(db.Tables.Sum(t => t.SizeBytes ?? 0))}";
            }

            await Designer.ConfirmLeaveAsync();
            if (node is TableNode tn)
            {
                var designable = TableDesign.Supported(session.Profile.Kind) && !tn.Table.IsView;
                _serverLists.TryGetValue(session, out var lists);
                var (schema, script, collation, newLists) = await session.RunAsync(async c =>
                {
                    var sc = await c.Provider.GetTableSchemaAsync(c.Connection, tn.Database.DatabaseName, tn.Table, CancellationToken.None);
                    var cr = await c.Provider.GetCreateScriptAsync(c.Connection, tn.Database.DatabaseName, tn.Table, CancellationToken.None);
                    string? co = null;
                    (List<string>, Dictionary<string, string>)? li = null;
                    if (designable)
                    {
                        // for the Options tab; a server that refuses these only loses the lists
                        try { co = await TableDesign.TableCollationAsync(c, tn.Database.DatabaseName, tn.Table.Name, CancellationToken.None); }
                        catch (DbException) { }
                        if (lists == default)
                            try { li = await TableDesign.ServerListsAsync(c, CancellationToken.None); }
                            catch (DbException) { }
                    }
                    return (sc, cr, co, li);
                });
                if (newLists is { } nl) _serverLists[session] = lists = nl;
                TableSchema = schema;
                CreateScript = script;
                _designTable = tn;
                Designer.Load(tn.Database.DatabaseName, tn.Table, schema, script, session.Profile.Kind, collation, lists.Engines, lists.Charsets,
                    tn.Database.Tables.Where(t => !t.IsView).Select(t => t.Name).ToList());
                DataView = null;
                _dataSchema = schema;
                _lookups.Clear();
                DataOffset = 0;
                DataFilter = "";
                DataOrderBy = "";
                if (SelectedTab == (int)MainTab.Data) await LoadDataAsync();
            }
            else if (node is ObjectNode on)
            {
                var defs = await session.RunAsync(c => c.Provider.GetObjectsAsync(c.Connection, on.Database.DatabaseName, true, CancellationToken.None));
                CreateScript = defs.FirstOrDefault(o => o.Name == on.Object.Name && o.Type == on.Object.Type)?.Definition ?? "";
                TableSchema = null;
                Designer.Clear();
                SelectedTab = (int)MainTab.Table;
            }
        }
        catch (Exception ex)
        {
            AddLog(JobLogLevel.Error, ex.Message);
        }
    }

    [RelayCommand]
    private void SelectDatabase(string? name)
    {
        if (CurrentSession is not { } s || name == null) return;
        var db = s.Children.OfType<DatabaseNode>().FirstOrDefault(d => d.DatabaseName == name);
        if (db == null) return;
        s.IsExpanded = true;
        db.IsSelected = true;
        SelectedNode = db;
    }

    [RelayCommand]
    private void SelectTable(TableInfo? table)
    {
        if (table == null) return;
        DatabaseNode? db = SelectedNode switch { DatabaseNode d => d, TableNode t => t.Database, _ => null };
        var node = db?.Children.OfType<TableNode>().FirstOrDefault(t => t.Table == table);
        if (node == null) return;
        db!.IsExpanded = true;
        node.IsSelected = true;
        SelectedNode = node;
        SelectedTab = (int)MainTab.Data;
    }

    // ---- data -------------------------------------------------------------------------------

    [RelayCommand]
    private Task LoadData() => LoadDataAsync();

    private async Task LoadDataAsync()
    {
        if (CurrentTable is not { } t) return;
        if (HasDataChanges() && MessageBox.Show("Discard unsaved changes?", "DumpSQL", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await BusyAsync($"Loading {t.Name}…", async () =>
        {
            var sw = Stopwatch.StartNew();
            var order = string.IsNullOrWhiteSpace(DataOrderBy) && _dataSchema?.PrimaryKey is { Count: > 0 } pk
                ? string.Join(", ", pk.Select(t.Session.Provider.Quote))
                : DataOrderBy;
            var dt = await t.Session.RunAsync(s => DataServices.LoadPageAsync(s, t.Database.DatabaseName, t.Table,
                DataFilter, order, DataOffset, PageSize, CancellationToken.None));
            var queryTime = sw.Elapsed;
            CanEditData = !t.Table.IsView && _dataSchema?.PrimaryKey.Count > 0;
            if (DataView?.Table is { } shown && SameColumns(shown, dt))
            {
                // another page of the same table: keep the grid (its columns, their widths, the scroll position and
                // the current column) and only swap the rows; rebuilding the columns is what made paging slow
                DataPageReplacing?.Invoke();
                // the view shows no rows meanwhile: one refresh of the grid instead of one per removed and added row
                var view = DataView!;
                view.RowStateFilter = DataViewRowState.None;
                shown.BeginLoadData();
                shown.Clear();
                foreach (DataRow row in dt.Rows) shown.ImportRow(row);
                shown.EndLoadData();
                shown.AcceptChanges();
                view.RowStateFilter = DataViewRowState.CurrentRows;
                DataPageReplaced?.Invoke();
                dt = shown;
            }
            else
            {
                dt.TableNewRow += (_, _) => OnPropertyChanged(nameof(DataView));
                DataView = dt.DefaultView;
            }
            DataInfo = $"Rows {DataOffset + 1:N0} – {DataOffset + dt.Rows.Count:N0}" +
                       (t.Table.RowCount is { } total ? $" of ~{total:N0}" : "") +
                       $"  ·  {queryTime.TotalSeconds:N2}s" + (CanEditData ? "" : "  ·  read-only (no primary key)");
        });
    }

    // ---- foreign key drop-downs (like HeidiSQL: pick the referenced row by its name) ----------

    private readonly Dictionary<string, Task<ForeignKeyLookup?>> _lookups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Schema of a column of the shown table (null for unknown names).</summary>
    public ColumnInfo? DataColumnInfo(string column) =>
        _dataSchema?.Columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when <paramref name="column"/> of the shown table references another table.</summary>
    public bool HasLookup(string column) => _dataSchema != null && !(CurrentTable?.Table.IsView ?? true) && ForeignKeyLookup.Find(_dataSchema, column) != null;

    /// <summary>Referenced rows whose name (or key) contains <paramref name="search"/>; the current value comes first.</summary>
    public async Task<IReadOnlyList<LookupItem>> LookupAsync(string column, string? search, object? current, CancellationToken ct)
    {
        if (CurrentTable is not { } t || _dataSchema is not { } schema) return [];
        if (!_lookups.TryGetValue(column, out var task)) _lookups[column] = task = CreateLookupAsync(t, schema, column);
        ForeignKeyLookup? lookup;
        try { lookup = await task; }
        catch
        {
            _lookups.Remove(column);
            throw;
        }
        if (lookup == null) return [];
        return await t.Session.RunAsync(s => lookup.SearchAsync(s, search, current, 500, ct), ct);
    }

    private static async Task<ForeignKeyLookup?> CreateLookupAsync(TableNode t, TableSchema schema, string column)
    {
        if (ForeignKeyLookup.Find(schema, column) is not { } fk) return null;
        var database = t.Database.DatabaseName;
        var refSchema = await t.Session.RunAsync(c => c.Provider.GetTableSchemaAsync(c.Connection, database,
            new TableInfo { Schema = fk.RefSchema, Name = fk.RefTable }, CancellationToken.None));
        return new ForeignKeyLookup(t.Session.Provider, database, column, fk, refSchema);
    }

    /// <summary>Raised around swapping the rows of the shown page (the window keeps its scroll position and column).</summary>
    public event Action? DataPageReplacing;
    public event Action? DataPageReplaced;

    private static bool SameColumns(DataTable a, DataTable b) =>
        a.Columns.Count == b.Columns.Count
        && a.Columns.Cast<DataColumn>().Zip(b.Columns.Cast<DataColumn>()).All(p => p.First.ColumnName == p.Second.ColumnName && p.First.DataType == p.Second.DataType);

    private bool HasDataChanges() => DataView?.Table?.GetChanges() != null;

    [RelayCommand]
    private async Task NextPage()
    {
        DataOffset += PageSize;
        await LoadDataAsync();
    }

    [RelayCommand]
    private async Task PreviousPage()
    {
        DataOffset = Math.Max(0, DataOffset - PageSize);
        await LoadDataAsync();
    }

    [RelayCommand]
    private async Task SaveData()
    {
        if (CurrentTable is not { } t || DataView?.Table is not { } dt || _dataSchema == null) return;
        await BusyAsync("Saving…", async () =>
        {
            var n = await t.Session.RunAsync(s => DataServices.SaveChangesAsync(s, t.Database.DatabaseName, _dataSchema, dt, CancellationToken.None));
            AddLog(JobLogLevel.Info, $"{t.Name}: {n} rows saved");
        });
    }

    [RelayCommand]
    private void DiscardData() => DataView?.Table?.RejectChanges();

    [RelayCommand]
    private void DeleteRows(IList? rows)
    {
        if (rows == null || !CanEditData) return;
        var list = rows.OfType<DataRowView>().ToList();
        if (list.Count == 0) return;
        if (MessageBox.Show($"Delete {list.Count} row(s)? (applied when you click Save)", "DumpSQL", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        foreach (var r in list) r.Delete();
    }

    // ---- query ------------------------------------------------------------------------------

    public async Task ExecuteQueryAsync(string sql)
    {
        if (CurrentSession is not { } s)
        {
            MessageBox.Show("Connect to a server first.", "DumpSQL");
            return;
        }
        if (string.IsNullOrWhiteSpace(sql) || IsQueryRunning) return;
        IsQueryRunning = true;
        QueryResults.Clear();
        HasQueryResults = false;
        QueryLogPending.Clear();
        QueryLogCleared?.Invoke();
        _queryCts = new CancellationTokenSource();
        var db = CurrentDatabase;
        try
        {
            QueryLogLine? summary = null;
            var results = await s.RunAsync(c => DataServices.ExecuteScriptAsync(c, db, sql, 100_000, cmd => _queryCommand = cmd,
                line =>
                {
                    QueryLogPending.Enqueue(line);
                    if (line.Kind == QueryLogKind.Summary) summary = line;
                }, _queryCts.Token));
            foreach (var r in results) QueryResults.Add(r);
            HasQueryResults = QueryResults.Count > 0;
            SelectedResult = QueryResults.FirstOrDefault();
            if (summary != null)
                AddLog(summary.Text.StartsWith("/* Done") ? JobLogLevel.Info : JobLogLevel.Error, "Query " + summary.Text.Trim('/', '*', ' '));
        }
        catch (Exception ex)
        {
            QueryLogPending.Enqueue(QueryLog.Error(ex.Message));
            AddLog(JobLogLevel.Error, ex.Message);
        }
        finally
        {
            _queryCommand = null;
            _queryCts.Dispose();
            _queryCts = null;
            IsQueryRunning = false;
        }
    }

    [RelayCommand]
    private void CancelQuery()
    {
        try { _queryCommand?.Cancel(); } catch { }
        _queryCts?.Cancel();
    }

    // ---- jobs ---------------------------------------------------------------------------------

    private JobWizardContext WizardContext()
    {
        var selected = new List<string>();
        if (CurrentTable is { } t) selected.Add(t.Table.DisplayName);
        return new JobWizardContext(CurrentSession?.Profile, CurrentDatabase, selected);
    }

    private async Task ShowWizardAsync(JobWizardKind kind)
    {
        var w = new JobWizardWindow(kind, WizardContext()) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() != true || w.CreatedJob == null) return;
        try
        {
            var vm = JobManager.Add(w.CreatedJob);
            SelectedJob = vm;
            SelectedTab = (int)MainTab.Tasks;
            AddLog(JobLogLevel.Info, $"Job '{vm.Name}' saved to {vm.Job.FilePath}");
            if (w.StartNow) await JobManager.StartAsync(vm);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand] private Task NewBackup() => ShowWizardAsync(JobWizardKind.Backup);
    [RelayCommand] private Task NewRestore() => ShowWizardAsync(JobWizardKind.Restore);
    [RelayCommand] private Task NewTransfer() => ShowWizardAsync(JobWizardKind.Transfer);
    [RelayCommand] private Task ExportToSqlite() => ShowWizardAsync(JobWizardKind.ExportSqlite);
    [RelayCommand] private Task ImportSqlite() => ShowWizardAsync(JobWizardKind.ImportSqlite);
    [RelayCommand] private Task ImportScript() => ShowWizardAsync(JobWizardKind.ImportScript);

    [RelayCommand]
    private void OpenJob()
    {
        var dlg = new OpenFileDialog
        {
            Filter = $"DumpSQL job|*{JobManifest.Extension}|All files|*.*",
            Title = "Open a job (e.g. copied from another computer) to resume it"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            SelectedJob = JobManager.Open(dlg.FileName);
            SelectedTab = (int)MainTab.Tasks;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task StartJob(JobItemViewModel? job)
    {
        job ??= SelectedJob;
        if (job != null) await JobManager.StartAsync(job);
    }

    [RelayCommand]
    private void PauseJob(JobItemViewModel? job)
    {
        job ??= SelectedJob;
        if (job != null) JobManager.Pause(job);
    }

    [RelayCommand]
    private void StopJob(JobItemViewModel? job)
    {
        job ??= SelectedJob;
        if (job != null) JobManager.Stop(job);
    }

    [RelayCommand]
    private void RemoveJob(object? parameter)
    {
        // the selected rows (several with Ctrl / Shift), or one job
        var jobs = parameter switch
        {
            IList list => list.OfType<JobItemViewModel>().ToList(),
            JobItemViewModel j => [j],
            _ => SelectedJob is { } s ? [s] : new List<JobItemViewModel>()
        };
        if (jobs.Count == 0) return;
        var running = jobs.Where(j => j.IsRunning).ToList();
        var remove = jobs.Except(running).ToList();
        if (remove.Count > 1 && MessageBox.Show($"Remove {remove.Count} jobs from the list?\n\nOnly the list changes: the job files and backups stay on disk.",
                "Remove from list", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        foreach (var job in remove)
        {
            try { JobManager.Remove(job); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "DumpSQL"); return; }
        }
        if (running.Count > 0)
            MessageBox.Show($"{(running.Count == 1 ? "A running job was" : $"{running.Count} running jobs were")} not removed: stop {(running.Count == 1 ? "it" : "them")} first.",
                "Remove from list", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    [RelayCommand]
    private void EditJob(JobItemViewModel? job)
    {
        job ??= SelectedJob;
        if (job == null) return;
        if (job.IsRunning)
        {
            MessageBox.Show("Pause or stop the job before editing its settings.", "DumpSQL");
            return;
        }
        var w = new JobSettingsWindow(job.Job) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() == true)
        {
            JobStore.Save(job.Job);
            job.Refresh();
        }
    }

    [RelayCommand]
    private void ExportSingleSql()
    {
        // Pre-fill with the selected backup job's folder (when there is one).
        string? folder = null;
        if (SelectedJob?.Job is { Type: JobType.Backup } j)
            folder = new[] { j.Directory, j.ResolvePath(j.Target.Path) }.FirstOrDefault(p => p != null && BackupLayout.IsBackupFolder(p));
        new ExportSqlWindow(folder) { Owner = Application.Current.MainWindow }.Show();
    }

    [RelayCommand]
    private void OpenJobFolder(JobItemViewModel? job)
    {
        job ??= SelectedJob;
        if (job?.Job is { Type: JobType.Backup, Options.SqlFile: { } sqlFile } && File.Exists(sqlFile))
        {
            // show the SQL file itself (its work folder is gone once it is written)
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{sqlFile}\"") { UseShellExecute = true });
            return;
        }
        var dir = job?.Job.Directory;
        if (dir != null && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void About() => new AboutWindow { Owner = Application.Current.MainWindow }.ShowDialog();

    public bool CanManageUsers => CurrentSession is { } s && Core.Providers.UserAdmin.Supported(s.Profile.Kind);

    /// <summary>Tools → User manager (MySQL, MariaDB, SQL Server).</summary>
    [RelayCommand(CanExecute = nameof(CanManageUsers))]
    private void ManageUsers()
    {
        if (CurrentSession is not { } s || !CanManageUsers) return;
        new UserManagerWindow(new UserManagerViewModel(s)) { Owner = Application.Current.MainWindow }.ShowDialog();
    }

    /// <summary>View menu / Ctrl +, Ctrl -, Ctrl 0.</summary>
    [RelayCommand]
    private void TextSize(string? delta) => UiTheme.ChangeFontSize(int.TryParse(delta, out var d) ? d : 0);

    public bool ConfirmExit()
    {
        if (!JobManager.Jobs.Any(j => j.IsRunning)) return true;
        if (MessageBox.Show("Jobs are running. Stop them and exit? (They can be resumed later.)", "DumpSQL",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
        JobManager.StopAll();
        return true;
    }
}
