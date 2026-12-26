using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.App.ViewModels;

/// <summary>
/// The Table tab's designer (MySQL / MariaDB): name, comment and the columns, which can be edited, added, removed and
/// moved; Save runs one ALTER TABLE. Other engines and views show the structure read-only.
/// </summary>
public sealed partial class TableDesignerViewModel : ObservableObject
{
    private List<DesignColumn> _loaded = [];
    private string _loadedName = "";
    private string _loadedComment = "";

    /// <summary>Runs the statements on the server; with a table name, then shows that table again (set by the main view model).</summary>
    public Func<IReadOnlyList<string>, string?, Task>? SaveHandler { get; set; }

    public ObservableCollection<DesignColumn> Columns { get; } = [];

    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private string _database = "";
    [ObservableProperty] private string _tableName = "";
    [ObservableProperty] private string _comment = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(UpCommand), nameof(DownCommand))]
    private DesignColumn? _selected;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DiscardCommand))]
    private bool _isDirty;

    /// <summary>The ALTER statements Save will run (shown under the grid).</summary>
    [ObservableProperty] private string _pendingSql = "";

    public static IReadOnlyList<string> CommonTypes { get; } =
    [
        "int", "bigint", "tinyint(1)", "smallint", "decimal(10,2)", "double", "varchar(255)", "char(10)", "text", "mediumtext",
        "longtext", "date", "datetime", "datetime(6)", "timestamp", "time", "blob", "longblob", "json", "enum('a','b')"
    ];

    public void Load(string database, TableInfo table, TableSchema? schema, string createSql, DbKind kind)
    {
        Database = database;
        _loadedName = table.Name;
        _loadedComment = table.Comment ?? "";
        CanEdit = TableDesign.Supported(kind) && !table.IsView && createSql.Length > 0;
        _loaded = CanEdit ? TableDesign.FromCreateTable(createSql, schema) : [];
        Reset();
    }

    public void Clear()
    {
        CanEdit = false;
        _loaded = [];
        Reset();
    }

    private void Reset()
    {
        TableName = _loadedName;
        Comment = _loadedComment;
        Columns.Clear();
        foreach (var c in _loaded) Columns.Add(c.Clone());
        Selected = null;
        Changed();
    }

    partial void OnTableNameChanged(string value) => Changed();
    partial void OnCommentChanged(string value) => Changed();

    /// <summary>Works out what Save would do (called after every edit).</summary>
    public void Changed()
    {
        if (!CanEdit) { IsDirty = false; PendingSql = ""; return; }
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

    private List<string> Script() =>
        TableDesign.AlterScript(Database, _loadedName, _loaded, Columns, TableName, _loadedComment, Comment);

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
        var newName = string.IsNullOrWhiteSpace(TableName) ? _loadedName : TableName.Trim();
        await SaveHandler(sql, newName);
    }

    /// <summary>Before another table is shown: offers to save unsaved changes (the table stays where it is in the tree).</summary>
    public async Task ConfirmLeaveAsync()
    {
        if (!IsDirty || !CanEdit) return;
        List<string> sql;
        try { sql = Script(); }
        catch (InvalidOperationException) { return; }
        var answer = System.Windows.MessageBox.Show($"The table {_loadedName} has changes that are not saved.\n\nSave them now?", "Table",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Yes && SaveHandler != null) await SaveHandler(sql, null);
        IsDirty = false;
    }
}
