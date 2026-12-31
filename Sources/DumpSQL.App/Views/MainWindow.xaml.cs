using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DumpSQL.App.Controls;
using DumpSQL.App.Converters;
using DumpSQL.App.Services;
using DumpSQL.App.ViewModels;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;
using DumpSQL.Core.Sql;
using ICSharpCode.AvalonEdit.Highlighting;
using Microsoft.Win32;

namespace DumpSQL.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        WindowFitter.PlaceMainWindow(this);
        DataContext = _vm;
        var sql = HighlightingManager.Instance.GetDefinition("TSQL");
        QueryEditor.SyntaxHighlighting = sql;
        CreateEditor.SyntaxHighlighting = sql;
        QueryEditor.Text = "-- F9: execute all (or selection), Ctrl+F9: statement under cursor\n";
        QueryLogView.SyntaxHighlighting = sql;
        QueryLogView.TextArea.TextView.BackgroundRenderers.Add(new QueryLogRenderer());
        QueryLogView.TextArea.Caret.CaretBrush = System.Windows.Media.Brushes.Transparent;
        _vm.QueryLogCleared += () => QueryLogView.Clear();
        _queryLogTimer.Tick += (_, _) => FlushQueryLog();
        _queryLogTimer.Start();
        _vm.PropertyChanged += Vm_PropertyChanged;
        _vm.DataPageReplacing += RememberDataPosition;
        _vm.DataPageReplaced += RestoreDataPosition;
        _vm.JobShown += job => Dispatcher.BeginInvoke(() =>
        {
            JobGrid.ScrollIntoView(job);
            ScrollJobLogToEnd();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
        // the Options tab is hidden for tables that cannot be edited: do not leave it selected
        _vm.Designer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TableDesignerViewModel.CanEdit) && !_vm.Designer.CanEdit && TableTabs.SelectedIndex == 1)
                TableTabs.SelectedIndex = 0;
        };
        _vm.Designer.Columns.CollectionChanged += (_, _) =>
            Dispatcher.BeginInvoke(RenumberDesignRows, System.Windows.Threading.DispatcherPriority.Loaded);
        // deferred: touching the list's items inside the change can throw "ItemsControl is inconsistent"
        _vm.Log.CollectionChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            FindChild<ScrollViewer>(LogList)?.ScrollToBottom();
        }, System.Windows.Threading.DispatcherPriority.Background);
        Loaded += async (_, _) =>
        {
            JobManager.Instance.Load();
            if (StartupProfile != null) await _vm.ConnectAsync(StartupProfile);
        };
    }

    /// <summary>Session chosen in the session manager at start (null: opened without a connection).</summary>
    public ConnectionProfile? StartupProfile { get; init; }

    // ---- data tab paging: the next page keeps the column and the horizontal scroll ----------------

    private double _dataHorizontalOffset;
    private DataGridColumn? _dataColumn;

    private void RememberDataPosition()
    {
        DataGridMain.CommitEdit(DataGridEditingUnit.Row, true);
        _dataHorizontalOffset = FindChild<ScrollViewer>(DataGridMain)?.HorizontalOffset ?? 0;
        _dataColumn = DataGridMain.CurrentCell.Column;
    }

    private void RestoreDataPosition()
    {
        var sv = FindChild<ScrollViewer>(DataGridMain);
        sv?.ScrollToVerticalOffset(0);
        if (DataGridMain.Items.Count > 0 && DataGridMain.Items[0] is { } first && first != CollectionView.NewItemPlaceholder)
        {
            if (_dataColumn != null && DataGridMain.Columns.Contains(_dataColumn))
            {
                DataGridMain.SelectedItem = first;
                DataGridMain.CurrentCell = new DataGridCellInfo(first, _dataColumn);
            }
            DataGridMain.ScrollIntoView(first);
        }
        // after the rows are laid out: back to the same horizontal place
        Dispatcher.BeginInvoke(() =>
        {
            sv?.ScrollToHorizontalOffset(_dataHorizontalOffset);
            if (_dataColumn != null && DataGridMain.CurrentCell.Column == _dataColumn
                && DataGridMain.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow row
                && _dataColumn.GetCellContent(row)?.Parent is DataGridCell cell)
                cell.Focus();
            sv?.ScrollToHorizontalOffset(_dataHorizontalOffset);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void JobGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None) return;
        _vm.RemoveJobCommand.Execute(JobGrid.SelectedItems);
        e.Handled = true;
    }

    // the selected job's log follows its new lines (unless scrolled up to read older ones)
    private JobItemViewModel? _followedJob;

    private void FollowJobLog()
    {
        if (_followedJob != null) _followedJob.Log.CollectionChanged -= JobLog_CollectionChanged;
        _followedJob = _vm.SelectedJob;
        if (_followedJob != null) _followedJob.Log.CollectionChanged += JobLog_CollectionChanged;
        Dispatcher.BeginInvoke(ScrollJobLogToEnd, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void JobLog_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        // at the end before this line arrived (the scroll extent is updated only at the next layout): keep following
        var sv = FindChild<ScrollViewer>(JobLogList);
        // later: this handler can run before the list box itself has seen the new line, and touching its items now
        // throws "An ItemsControl is inconsistent with its items source"
        if (sv == null || sv.VerticalOffset >= sv.ScrollableHeight - 1)
            Dispatcher.BeginInvoke(ScrollJobLogToEnd, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            if (FindChild<T>(child) is { } found) return found;
        }
        return null;
    }

    private void ScrollJobLogToEnd()
    {
        // to the bottom only: ScrollIntoView also scrolls sideways to show as much of a long line as it can
        FindChild<ScrollViewer>(JobLogList)?.ScrollToBottom();
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedJob)) FollowJobLog();
        if (e.PropertyName == nameof(MainViewModel.CreateScript))
            CreateEditor.Text = _vm.CreateScript;
        // a view, procedure, function or trigger: only its code is there to see
        if (e.PropertyName == nameof(MainViewModel.SelectedNode) && _vm.SelectedNode is ObjectNode)
            TableTabs.SelectedItem = CreateTab;
        if (e.PropertyName == nameof(MainViewModel.HasQueryResults))
        {
            // result grids above the message log only when the query returned rows
            ResultsRow.Height = _vm.HasQueryResults ? new GridLength(3, GridUnitType.Star) : new GridLength(0);
            ResultsSplitterRow.Height = new GridLength(_vm.HasQueryResults ? 5 : 0);
            // the log just got smaller: keep its end (the summary) in view
            Dispatcher.BeginInvoke(() => { FlushQueryLog(); QueryLogView.ScrollToEnd(); }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    // ---- query message log --------------------------------------------------------------------

    private readonly System.Windows.Threading.DispatcherTimer _queryLogTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    /// <summary>Adds the lines the running query produced since the last tick, and follows the end of the log.</summary>
    private void FlushQueryLog()
    {
        if (_vm.QueryLogPending.IsEmpty) return;
        var sb = new System.Text.StringBuilder();
        while (_vm.QueryLogPending.TryDequeue(out var line))
        {
            if (QueryLogView.Document.TextLength > 0 || sb.Length > 0) sb.Append('\n');
            sb.Append(line.Text);
        }
        var view = QueryLogView.TextArea.TextView;
        var atEnd = view.VerticalOffset + view.ActualHeight >= view.DocumentHeight - 2 * view.DefaultLineHeight;
        QueryLogView.Document.Insert(QueryLogView.Document.TextLength, sb.ToString());
        if (atEnd) QueryLogView.ScrollToEnd();
    }

    private void QueryLogSelectAll_Click(object sender, RoutedEventArgs e) => QueryLogView.SelectAll();

    private void QueryLogWrap_Click(object sender, RoutedEventArgs e) => QueryLogView.WordWrap = ((MenuItem)sender).IsChecked;

    private void QueryLogClear_Click(object sender, RoutedEventArgs e) => QueryLogView.Clear();

    private void QueryLogSave_Click(object sender, RoutedEventArgs e)
    {
        FlushQueryLog();
        SaveText("query-log", ".sql", "SQL files|*.sql|Text files|*.txt|All files|*.*", QueryLogView.Text);
    }

    // ---- the message logs (bottom of the window, and a job's log in the Tasks tab) ----

    private static ListBox? LogListOf(object sender) =>
        sender as ListBox ?? ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget as ListBox;

    private static string LogText(IEnumerable entries) =>
        string.Join(Environment.NewLine, entries.OfType<LogEntry>().OrderBy(l => l.Time)
            .Select(l => $"{l.Time:yyyy-MM-dd HH:mm:ss} [{l.Level}] {l.Message}"));

    private void LogCopy_Click(object sender, RoutedEventArgs e)
    {
        if (LogListOf(sender) is not { } list) return;
        var items = list.SelectedItems.Count > 0 ? list.SelectedItems : list.Items;
        var text = string.Join(Environment.NewLine, items.OfType<LogEntry>().Select(l => $"{l.TimeText} {l.Message}"));
        if (text.Length > 0) Clipboard.SetText(text);
    }

    private void LogSelectAll_Click(object sender, RoutedEventArgs e) => LogListOf(sender)?.SelectAll();

    private void LogSave_Click(object sender, RoutedEventArgs e)
    {
        if (LogListOf(sender) is { } list) SaveText("dumpsql-log", ".txt", "Text files|*.txt|Log files|*.log|All files|*.*", LogText(list.Items));
    }

    private void LogList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { LogCopy_Click(sender, e); e.Handled = true; }
    }

    private void SaveText(string name, string ext, string filter, string text)
    {
        var dlg = new SaveFileDialog { Filter = filter, DefaultExt = ext, FileName = $"{name}_{DateTime.Now:dd-MM-yyyy_HHmm}{ext}" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, text, new System.Text.UTF8Encoding(true));
            _vm.AddLog(JobLogLevel.Info, $"Saved {dlg.FileName}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_vm.ConfirmExit()) e.Cancel = true;
        else WindowFitter.SaveMainWindow(this);
        base.OnClosing(e);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Right-click selects the item under the mouse first, so the context menu acts on it.</summary>
    private void Tree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not TreeViewItem)
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        if (d is TreeViewItem item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        _vm.SelectedNode = e.NewValue as TreeNode;

    private void DatabasesGrid_DoubleClick(object sender, MouseButtonEventArgs e) =>
        _vm.SelectDatabaseCommand.Execute(DatabasesGrid.SelectedItem as string);

    private void TablesGrid_DoubleClick(object sender, MouseButtonEventArgs e) =>
        _vm.SelectTableCommand.Execute(TablesGrid.SelectedItem as TableInfo);

    private void NewQuery_Click(object sender, RoutedEventArgs e)
    {
        _vm.SelectedTab = (int)MainTab.Query;
        if (_vm.CurrentTable is { } t && string.IsNullOrWhiteSpace(QueryEditor.Text.Replace("-- F9: execute all (or selection), Ctrl+F9: statement under cursor", "")))
        {
            var p = t.Session.Provider;
            QueryEditor.Text = p.BuildDataSelect(t.Table.Schema, t.Table.Name, null, null, 0, 100);
        }
        QueryEditor.Focus();
    }

    private async void ExecuteQuery_Click(object sender, RoutedEventArgs e)
    {
        var sql = QueryEditor.SelectionLength > 0 ? QueryEditor.SelectedText : QueryEditor.Text;
        await _vm.ExecuteQueryAsync(sql);
    }

    private async void ExecuteCurrent_Click(object sender, RoutedEventArgs e) => await _vm.ExecuteQueryAsync(CurrentStatement());

    /// <summary>The statement around the caret.</summary>
    private string CurrentStatement()
    {
        var text = QueryEditor.Text;
        var caret = QueryEditor.CaretOffset;
        var dialect = _vm.CurrentSession?.Provider.ScriptDialect ?? ScriptDialect.Generic;
        var pos = 0;
        foreach (var st in SqlStatementSplitter.Split(text, dialect))
        {
            var idx = text.IndexOf(st, pos, StringComparison.Ordinal);
            if (idx < 0) continue;
            var end = idx + st.Length;
            if (caret <= end + 1) return st;
            pos = end;
        }
        return text;
    }

    private async void QueryEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F9)
        {
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) await _vm.ExecuteQueryAsync(CurrentStatement());
            else await _vm.ExecuteQueryAsync(QueryEditor.SelectionLength > 0 ? QueryEditor.SelectedText : QueryEditor.Text);
        }
    }

    private void LoadSql_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "SQL files|*.sql|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var info = new FileInfo(dlg.FileName);
        if (info.Length > 20 * 1024 * 1024)
        {
            MessageBox.Show("This file is large. Use Tools > Run/import SQL file, which executes it in small resumable batches.", "DumpSQL");
            return;
        }
        // like HeidiSQL: a file that is not UTF-8 is read as ANSI, so ’ – é are not turned into �
        QueryEditor.Text = ScriptEncoding.ReadAllText(dlg.FileName);
    }

    private void SaveSql_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "SQL files|*.sql|All files|*.*", DefaultExt = ".sql" };
        if (dlg.ShowDialog() == true) File.WriteAllText(dlg.FileName, QueryEditor.Text);
    }

    /// <summary>
    /// Binary columns: read-only hex preview. Foreign key columns: drop-down with the names of the referenced rows.
    /// DATE columns without the time. Underscores in names would become access keys.
    /// </summary>
    private void DataGrid_AutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        var path = (e.Column as DataGridBoundColumn)?.Binding is Binding pb ? pb.Path.Path : e.PropertyName;
        if (e.Column is DataGridBoundColumn && _vm.HasLookup(e.PropertyName))
            e.Column = ForeignKeyColumn(e.PropertyName, path, e.PropertyType);
        e.Column.Header = e.PropertyName.Replace("_", "__");
        if (e.PropertyType == typeof(byte[]) && e.Column is DataGridBoundColumn bc)
        {
            var b = (Binding)bc.Binding;
            bc.Binding = new Binding(b.Path.Path) { Converter = new BinaryPreviewConverter(), Mode = BindingMode.OneWay };
            e.Column.IsReadOnly = true;
        }
        if (e.Column is DataGridTextColumn tc && (e.PropertyType == typeof(DateTime)))
            tc.Binding.StringFormat = _vm.DataColumnInfo(e.PropertyName)?.Generic == GenericType.Date ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFFF";
        if (sender is DataGrid grid) GridColumns.Prepare(grid, e.Column, e.PropertyName);
        if (sender == DataGridMain) PrepareColumnFont(e.Column, e.PropertyName);
    }

    // ---- column fonts (Data tab): text typed in a legacy font such as Kruti Dev ------------------------

    private string? ColumnFontKey(string column) => _vm.CurrentTable is { } t
        ? $"{t.Session.Profile.Id}/{t.Database.DatabaseName}/{t.Table.DisplayName}/{column}".ToLowerInvariant()
        : null;

    private void PrepareColumnFont(DataGridColumn column, string name)
    {
        if (column is not DataGridTextColumn) return;
        if (ColumnFontKey(name) is { } key && AppSettings.Current.ColumnFonts.TryGetValue(key, out var font) && font.Family.Length > 0)
            GridColumns.SetFont(column, new System.Windows.Media.FontFamily(font.Family), font.Size);

        // right-click the header: Font… / Normal font
        var menu = new ContextMenu();
        var choose = new MenuItem { Header = "Font for this column…" };
        MenuIcon.Set(choose, "Icon.Settings");
        choose.Click += (_, _) => ChooseColumnFont(column, name);
        var normal = new MenuItem { Header = "Normal font" };
        normal.Click += (_, _) => ApplyColumnFont(column, name, null, null);
        menu.Items.Add(choose);
        menu.Items.Add(normal);
        menu.Opened += (_, _) => normal.IsEnabled = ColumnFontKey(name) is { } k && AppSettings.Current.ColumnFonts.ContainsKey(k);
        var style = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader),
            TryFindResource(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader)) as Style);
        style.Setters.Add(new Setter(ContextMenuProperty, menu));
        column.HeaderStyle = style;

        // and on the cells' right-click menu
        if (DataGridMain.ContextMenu is { } cells && !cells.Items.OfType<MenuItem>().Any(i => Equals(i.Tag, "column-font")))
        {
            var item = new MenuItem { Header = "Font for this column…", Tag = "column-font" };
            MenuIcon.Set(item, "Icon.Settings");
            item.Click += (_, _) =>
            {
                if (DataGridMain.CurrentCell.Column is DataGridTextColumn c && GridColumns.GetColumnName(c) is { } n) ChooseColumnFont(c, n);
                else MessageBox.Show(this, "Click a cell of a text column first.", "Column font");
            };
            cells.Items.Add(new Separator());
            cells.Items.Add(item);
        }
    }

    private void ChooseColumnFont(DataGridColumn column, string name)
    {
        if (ColumnFontKey(name) is not { } key) return;
        AppSettings.Current.ColumnFonts.TryGetValue(key, out var font);
        var sample = _vm.DataView?.Cast<System.Data.DataRowView>()
            .Select(r => r.Row.Table.Columns.Contains(name) ? r[name] as string : null)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
        if (sample.Length > 200) sample = sample[..200];
        var choice = ColumnFontWindow.Ask(this, name, sample, font?.Family, font?.Size);
        if (choice != null) ApplyColumnFont(column, name, choice.Family, choice.Size);
    }

    private void ApplyColumnFont(DataGridColumn column, string name, string? family, double? size)
    {
        if (ColumnFontKey(name) is not { } key) return;
        if (family == null) AppSettings.Current.ColumnFonts.Remove(key);
        else AppSettings.Current.ColumnFonts[key] = new ColumnFont { Family = family, Size = size };
        AppSettings.Current.Save();
        GridColumns.SetFont(column, family == null ? null : new System.Windows.Media.FontFamily(family), size);
    }

    /// <summary>Shows the key; editing opens a searchable list of the referenced rows ("Name (key)").</summary>
    private DataGridTemplateColumn ForeignKeyColumn(string column, string path, Type type)
    {
        var display = new FrameworkElementFactory(typeof(TextBlock));
        display.SetBinding(TextBlock.TextProperty, new Binding(path) { Mode = BindingMode.OneWay });
        display.SetValue(TextBlock.MarginProperty, new Thickness(2, 0, 2, 0));
        display.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        display.SetValue(TextBlock.ToolTipProperty, "References another table: click again (or F2) to choose by name");

        var editor = new FrameworkElementFactory(typeof(ForeignKeyEditor));
        editor.SetBinding(ForeignKeyEditor.ValueProperty, new Binding(path) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        editor.SetValue(ForeignKeyEditor.SearchProperty,
            new ForeignKeyEditor.SearchHandler((search, current, ct) => _vm.LookupAsync(column, search, current, ct)));
        editor.SetValue(ForeignKeyEditor.ValueTypeProperty, type);

        return new DataGridTemplateColumn
        {
            CellTemplate = new DataTemplate { VisualTree = display },
            CellEditingTemplate = new DataTemplate { VisualTree = editor },
            SortMemberPath = path,
            ClipboardContentBinding = new Binding(path)
        };
    }

    // ---- table designer ------------------------------------------------------------------------

    private void DesignGrid_LoadingRow(object? sender, DataGridRowEventArgs e) => e.Row.Header = (e.Row.GetIndex() + 1).ToString();

    /// <summary>Numbers the rows again after a move (rows are reused, LoadingRow does not run).</summary>
    private void RenumberDesignRows()
    {
        for (var i = 0; i < DesignGrid.Items.Count; i++)
            if (DesignGrid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow row) row.Header = (i + 1).ToString();
    }

    private void DesignGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e) =>
        Dispatcher.BeginInvoke(() => _vm.Designer.Changed(), System.Windows.Threading.DispatcherPriority.Background);

    private void DesignCheck_Click(object sender, RoutedEventArgs e) => _vm.Designer.Changed();

    private void DesignGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || Keyboard.FocusedElement is TextBox or ComboBox) return;
        var d = _vm.Designer;
        switch (e.Key)
        {
            case Key.Up when d.UpCommand.CanExecute(null): d.UpCommand.Execute(null); break;
            case Key.Down when d.DownCommand.CanExecute(null): d.DownCommand.Execute(null); break;
            case Key.Insert: d.AddCommand.Execute(null); break;
            case Key.Delete when d.RemoveCommand.CanExecute(null): d.RemoveCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
        RenumberDesignRows();
        if (d.Selected != null) DesignGrid.ScrollIntoView(d.Selected);
    }

    // drag a row by its number to another place
    private Point _dragStart;
    private DesignColumnDrag? _drag;

    private sealed record DesignColumnDrag(Core.Providers.DesignColumn Column);

    private void DesignRowHeader_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(DesignGrid);
        _drag = (sender as FrameworkElement)?.DataContext is Core.Providers.DesignColumn c ? new DesignColumnDrag(c) : null;
        if (_drag != null) _vm.Designer.Selected = _drag.Column;
    }

    private void DesignRowHeader_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(DesignGrid);
        if (Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var drag = _drag;
        _drag = null;
        DragDrop.DoDragDrop((DependencyObject)sender, drag, DragDropEffects.Move);
    }

    private void DesignGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(DesignColumnDrag)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void DesignGrid_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(DesignColumnDrag)) is not DesignColumnDrag drag) return;
        var hit = e.OriginalSource as DependencyObject;
        while (hit != null && hit is not DataGridRow) hit = System.Windows.Media.VisualTreeHelper.GetParent(hit);
        var index = hit is DataGridRow row ? row.GetIndex() : _vm.Designer.Columns.Count - 1;
        _vm.Designer.MoveTo(drag.Column, index);
        RenumberDesignRows();
        e.Handled = true;
    }
}
