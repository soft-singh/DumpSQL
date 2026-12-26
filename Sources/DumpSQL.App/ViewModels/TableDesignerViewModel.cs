using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.App.ViewModels;

/// <summary>
/// The Table tab's designer (MySQL / MariaDB), like HeidiSQL's: name, comment, columns, options, indexes and foreign
/// keys can be edited; Save runs the ALTER statements. Other engines and views show the structure read-only.
/// </summary>
public sealed partial class TableDesignerViewModel : ObservableObject
{
    private DesignTable _loaded = new();
    private IReadOnlyDictionary<string, string>? _charsets;
    private bool _resetting;

    /// <summary>Runs the statements on the server; with a table name, then shows that table again (set by the main view model).</summary>
    public Func<IReadOnlyList<string>, string?, Task>? SaveHandler { get; set; }

    public ObservableCollection<DesignColumn> Columns { get; } = [];
    public ObservableCollection<DesignIndex> Indexes { get; } = [];
    public ObservableCollection<DesignForeignKey> ForeignKeys { get; } = [];

    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private string _database = "";
    [ObservableProperty] private string _tableName = "";
    [ObservableProperty] private string _comment = "";

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(UpCommand), nameof(DownCommand))]
    private DesignColumn? _selected;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RemoveIndexCommand))]
    private DesignIndex? _selectedIndex;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RemoveForeignKeyCommand))]
    private DesignForeignKey? _selectedForeignKey;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DiscardCommand))]
    private bool _isDirty;

    /// <summary>The ALTER statements Save will run (shown as Save's tooltip).</summary>
    [ObservableProperty] private string _pendingSql = "";

    [ObservableProperty] private string _indexesHeader = "Indexes";
    [ObservableProperty] private string _foreignKeysHeader = "Foreign keys";

    // options
    [ObservableProperty] private string _engine = "";
    [ObservableProperty] private string _collation = "";
    [ObservableProperty] private string _autoIncrement = "";
    [ObservableProperty] private string _avgRowLength = "";
    [ObservableProperty] private string _maxRows = "";
    [ObservableProperty] private bool _checksum;
    [ObservableProperty] private string _rowFormat = "DEFAULT";
    [ObservableProperty] private bool _convertData;

    [ObservableProperty] private IReadOnlyList<string> _engines = [];
    [ObservableProperty] private IReadOnlyList<string> _collations = [];
    [ObservableProperty] private IReadOnlyList<string> _tableNames = [];

    public static IReadOnlyList<string> RowFormats => DesignOptions.RowFormats;
    public static IReadOnlyList<string> IndexKinds => DesignIndex.Kinds;
    public static IReadOnlyList<string> ForeignKeyActions => DesignForeignKey.Actions;

    public static IReadOnlyList<string> CommonTypes { get; } =
    [
        "int", "bigint", "tinyint(1)", "smallint", "decimal(10,2)", "double", "varchar(255)", "char(10)", "text", "mediumtext",
        "longtext", "date", "datetime", "datetime(6)", "timestamp", "time", "blob", "longblob", "json", "enum('a','b')"
    ];

    /// <param name="engines">The server's engines and collations (collation → character set): for the Options tab.</param>
    public void Load(string database, TableInfo table, TableSchema? schema, string createSql, DbKind kind, string? tableCollation,
        IReadOnlyList<string>? engines, IReadOnlyDictionary<string, string>? charsets, IReadOnlyList<string> tableNames)
    {
        Database = database;
        CanEdit = TableDesign.Supported(kind) && !table.IsView && createSql.Length > 0;
        _loaded = CanEdit
            ? TableDesign.TableFromCreate(table.Name, createSql, schema, tableCollation)
            : new DesignTable { Name = table.Name, Comment = table.Comment ?? "" };
        if (!CanEdit) _loaded.Comment = table.Comment ?? "";
        _charsets = charsets;
        Engines = engines ?? [];
        Collations = charsets?.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        TableNames = tableNames;
        IndexesHeader = $"Indexes ({(CanEdit ? _loaded.Indexes.Count : schema?.Indexes.Count ?? 0)})";
        ForeignKeysHeader = $"Foreign keys ({(CanEdit ? _loaded.ForeignKeys.Count : schema?.ForeignKeys.Count ?? 0)})";
        Reset();
    }

    public void Clear()
    {
        CanEdit = false;
        _loaded = new DesignTable();
        Reset();
    }

    private void Reset()
    {
        _resetting = true;
        TableName = _loaded.Name;
        Comment = _loaded.Comment;
        Columns.Clear();
        foreach (var c in _loaded.Columns) Columns.Add(c.Clone());
        Indexes.Clear();
        foreach (var i in _loaded.Indexes) Indexes.Add(i.Clone());
        ForeignKeys.Clear();
        foreach (var f in _loaded.ForeignKeys) ForeignKeys.Add(f.Clone());
        var o = _loaded.Options;
        Engine = o.Engine;
        Collation = o.Collation;
        AutoIncrement = o.AutoIncrement;
        AvgRowLength = o.AvgRowLength;
        MaxRows = o.MaxRows;
        Checksum = o.Checksum;
        RowFormat = o.RowFormat;
        ConvertData = false;
        Selected = null;
        SelectedIndex = null;
        SelectedForeignKey = null;
        _resetting = false;
        Changed();
    }

    partial void OnTableNameChanged(string value) => Changed();
    partial void OnCommentChanged(string value) => Changed();
    partial void OnEngineChanged(string value) => Changed();
    partial void OnCollationChanged(string value) => Changed();
    partial void OnAutoIncrementChanged(string value) => Changed();
    partial void OnAvgRowLengthChanged(string value) => Changed();
    partial void OnMaxRowsChanged(string value) => Changed();
    partial void OnChecksumChanged(bool value) => Changed();
    partial void OnRowFormatChanged(string value) => Changed();
    partial void OnConvertDataChanged(bool value) => Changed();

    /// <summary>Works out what Save would do (called after every edit).</summary>
    public void Changed()
    {
        if (_resetting) return;
        if (!CanEdit) { IsDirty = false; PendingSql = ""; return; }
        IndexesHeader = $"Indexes ({Indexes.Count})";
        ForeignKeysHeader = $"Foreign keys ({ForeignKeys.Count})";
        try
        {
            var sql = Script();
            IsDirty = sql.Count > 0;
            PendingSql = string.Join(";\n", sql) + (sql.Count > 0 ? ";" : "");
        }
        catch (InvalidOperationException ex)
        {
            IsDirty = true;
            PendingSql = "-- " + ex.Message;
        }
    }

    private DesignTable Edited() => new()
    {
        Name = string.IsNullOrWhiteSpace(TableName) ? _loaded.Name : TableName.Trim(),
        Comment = Comment,
        Columns = [.. Columns],
        Indexes = [.. Indexes],
        ForeignKeys = [.. ForeignKeys],
        Options = new DesignOptions
        {
            Engine = Engine ?? "", Collation = Collation ?? "", AutoIncrement = AutoIncrement ?? "", AvgRowLength = AvgRowLength ?? "",
            MaxRows = MaxRows ?? "", Checksum = Checksum, RowFormat = RowFormat ?? "", ConvertData = ConvertData
        }
    };

    private List<string> Script() => TableDesign.AlterScript(Database, _loaded, Edited(), _charsets);

    // ---- columns ----------------------------------------------------------------------------------

    [RelayCommand]
    private void Add()
    {
        var index = Selected is { } s ? Columns.IndexOf(s) + 1 : Columns.Count;
        var n = 1;
        while (Columns.Any(c => c.Name.Equals($"column_{n}", StringComparison.OrdinalIgnoreCase))) n++;
        var column = new DesignColumn { Name = $"column_{n}", Type = "int", Nullable = true, Comment = "" };
        Columns.Insert(index, column);
        Selected = column;
        Changed();
    }

    private bool HasSelection => Selected != null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        if (Selected is not { } s) return;
        var index = Columns.IndexOf(s);
        Columns.Remove(s);
        Selected = Columns.Count == 0 ? null : Columns[Math.Min(index, Columns.Count - 1)];
        Changed();
    }

    private bool CanUp => Selected is { } s && Columns.IndexOf(s) > 0;
    private bool CanDown => Selected is { } s && Columns.IndexOf(s) < Columns.Count - 1;

    [RelayCommand(CanExecute = nameof(CanUp))]
    private void Up() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanDown))]
    private void Down() => Move(1);

    private void Move(int by)
    {
        if (Selected is not { } s) return;
        var i = Columns.IndexOf(s);
        Columns.Move(i, i + by);
        Selected = s;
        UpCommand.NotifyCanExecuteChanged();
        DownCommand.NotifyCanExecuteChanged();
        Changed();
    }

    /// <summary>Moves a column to another place (drag and drop).</summary>
    public void MoveTo(DesignColumn column, int index)
    {
        var from = Columns.IndexOf(column);
        if (from < 0 || index < 0 || index >= Columns.Count || from == index) return;
        Columns.Move(from, index);
        Selected = column;
        Changed();
    }

    // ---- indexes ----------------------------------------------------------------------------------

    [RelayCommand]
    private void AddIndex()
    {
        var column = Selected?.Name ?? Columns.FirstOrDefault()?.Name ?? "";
        var n = 1;
        while (Indexes.Any(i => i.Name.Equals($"ix_{n}", StringComparison.OrdinalIgnoreCase))) n++;
        var ix = new DesignIndex { Name = column.Length > 0 && !Indexes.Any(i => i.Name == "ix_" + column) ? "ix_" + column : $"ix_{n}", Kind = "INDEX", Columns = column };
        Indexes.Add(ix);
        SelectedIndex = ix;
        Changed();
    }

    private bool HasIndex => SelectedIndex != null;

    [RelayCommand(CanExecute = nameof(HasIndex))]
    private void RemoveIndex()
    {
        if (SelectedIndex is not { } ix) return;
        Indexes.Remove(ix);
        SelectedIndex = Indexes.LastOrDefault();
        Changed();
    }

    // ---- foreign keys -------------------------------------------------------------------------------

    [RelayCommand]
    private void AddForeignKey()
    {
        var n = 1;
        var prefix = $"fk_{_loaded.Name}_";
        while (ForeignKeys.Any(f => f.Name.Equals(prefix + n, StringComparison.OrdinalIgnoreCase))) n++;
        var fk = new DesignForeignKey { Name = prefix + n, Columns = Selected?.Name ?? "", RefColumns = "id" };
        ForeignKeys.Add(fk);
        SelectedForeignKey = fk;
        Changed();
    }

    private bool HasForeignKey => SelectedForeignKey != null;

    [RelayCommand(CanExecute = nameof(HasForeignKey))]
    private void RemoveForeignKey()
    {
        if (SelectedForeignKey is not { } fk) return;
        ForeignKeys.Remove(fk);
        SelectedForeignKey = ForeignKeys.LastOrDefault();
        Changed();
    }

    // ---- save ---------------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Discard() => Reset();

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private async Task Save()
    {
        List<string> sql;
        try { sql = Script(); }
        catch (InvalidOperationException ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Save table", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        if (sql.Count == 0 || SaveHandler == null) return;
        var newName = string.IsNullOrWhiteSpace(TableName) ? _loaded.Name : TableName.Trim();
        await SaveHandler(sql, newName);
    }

    /// <summary>Before another table is shown: offers to save unsaved changes.</summary>
    public async Task ConfirmLeaveAsync()
    {
        if (!IsDirty || !CanEdit) return;
        List<string> sql;
        try { sql = Script(); }
        catch (InvalidOperationException) { return; }
        var answer = System.Windows.MessageBox.Show($"The table {_loaded.Name} has changes that are not saved.\n\nSave them now?", "Table",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Yes && SaveHandler != null) await SaveHandler(sql, null);
        IsDirty = false;
    }
}
