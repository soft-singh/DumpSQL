using System.Data;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DumpSQL.App.Controls;

/// <summary>
/// Copy and paste in the data grids, like HeidiSQL: Ctrl+C copies the clicked cell (or the selected rows, tab
/// separated), Ctrl+V pastes a value, or a block copied from a grid or a spreadsheet, starting at the clicked cell.
/// The same actions, plus Set NULL, are on the right-click menu.
/// </summary>
public static class GridClipboard
{
    public static void Attach(DataGrid grid)
    {
        grid.PreviewKeyDown += (_, e) => OnKey(grid, e);
        grid.PreviewMouseRightButtonDown += (_, e) => SelectClickedCell(grid, e);
        if (grid.ContextMenu == null) grid.ContextMenu = BuildMenu(grid);
    }

    private static bool Editing(DataGrid grid) =>
        Keyboard.FocusedElement is TextBoxBase or ComboBox && Keyboard.FocusedElement is DependencyObject d && IsInside(d, grid);

    private static bool IsInside(DependencyObject d, DependencyObject ancestor)
    {
        for (var p = d; p != null; p = p is Visual ? VisualTreeHelper.GetParent(p) : LogicalTreeHelper.GetParent(p))
            if (p == ancestor) return true;
        return false;
    }

    private static void OnKey(DataGrid grid, KeyEventArgs e)
    {
        if (Editing(grid)) return; // the cell's text box copies and pastes its own text
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.C && mods == ModifierKeys.Control)
        {
            if (grid.SelectedItems.Count > 1) CopyRows(grid, header: false); else CopyValue(grid);
            e.Handled = true;
        }
        else if (e.Key == Key.C && mods == (ModifierKeys.Control | ModifierKeys.Shift)) { CopyRows(grid, header: true); e.Handled = true; }
        else if ((e.Key == Key.V && mods == ModifierKeys.Control) || (e.Key == Key.Insert && mods == ModifierKeys.Shift))
        {
            Paste(grid);
            e.Handled = true;
        }
    }

    private static void SelectClickedCell(DataGrid grid, MouseButtonEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not DataGridCell) d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        if (d is not DataGridCell cell) return;
        var item = cell.DataContext;
        if (!grid.SelectedItems.Contains(item)) grid.SelectedItem = item;
        grid.CurrentCell = new DataGridCellInfo(item, cell.Column);
        cell.Focus();
    }

    private static ContextMenu BuildMenu(DataGrid grid)
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, string gesture, Action action, string? icon = null)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture };
            if (icon != null) MenuIcon.Set(mi, icon);
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
            return mi;
        }
        Item("Copy", "Ctrl+C", () => CopyValue(grid), "Icon.Copy");
        var copyRows = Item("Copy selected rows", "", () => CopyRows(grid, header: false), "Icon.Copy");
        var copyRowsHeader = Item("Copy selected rows with column names", "Ctrl+Shift+C", () => CopyRows(grid, header: true), "Icon.Table");
        menu.Items.Add(new Separator());
        var paste = Item("Paste", "Ctrl+V", () => Paste(grid), "Icon.Paste");
        var setNull = Item("Set NULL", "", () => SetNull(grid));
        menu.Items.Add(new Separator());
        Item("Select all", "Ctrl+A", grid.SelectAll);
        menu.Opened += (_, _) =>
        {
            var rows = grid.SelectedItems.OfType<DataRowView>().Any();
            copyRows.IsEnabled = copyRowsHeader.IsEnabled = rows;
            paste.IsEnabled = !grid.IsReadOnly && Clipboard.ContainsText();
            setNull.IsEnabled = !grid.IsReadOnly && rows && CurrentColumn(grid) is { AllowDBNull: true, ReadOnly: false };
        };
        return menu;
    }

    // ---- copy --------------------------------------------------------------------

    private static string? ColumnName(DataGridColumn? c) => c == null ? null : GridColumns.GetColumnName(c);

    private static DataColumn? CurrentColumn(DataGrid grid) =>
        grid.ItemsSource is DataView v && ColumnName(grid.CurrentCell.Column) is { } n && v.Table!.Columns.Contains(n) ? v.Table.Columns[n] : null;

    private static void CopyValue(DataGrid grid)
    {
        if (grid.CurrentCell.Item is DataRowView row && ColumnName(grid.CurrentCell.Column) is { } name && row.Row.Table.Columns.Contains(name))
            SetClipboard(Format(row[name], nullText: ""));
        else if (grid.SelectedItems.Count > 0) CopyRows(grid, header: false);
    }

    private static void CopyRows(DataGrid grid, bool header)
    {
        var columns = grid.Columns.Where(c => c.Visibility == Visibility.Visible).OrderBy(c => c.DisplayIndex)
            .Select(ColumnName).OfType<string>().ToList();
        // in the grid's order, not the order they were clicked in
        var rows = grid.Items.OfType<DataRowView>().Where(grid.SelectedItems.Contains).ToList();
        if (rows.Count == 0 || columns.Count == 0) return;
        var sb = new StringBuilder();
        if (header) sb.Append(string.Join('\t', columns)).Append("\r\n");
        foreach (var r in rows)
            sb.Append(string.Join('\t', columns.Select(c => r.Row.Table.Columns.Contains(c) ? Clean(Format(r[c], nullText: "NULL")) : ""))).Append("\r\n");
        SetClipboard(sb.ToString());
    }

    /// <summary>Tabs and line breaks inside a value would break the rows and columns of a copied block.</summary>
    private static string Clean(string s) => s.Replace("\t", " ").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

    public static string Format(object? v, string nullText) => v switch
    {
        null or DBNull => nullText,
        DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "0",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    private static void SetClipboard(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { /* the clipboard is busy (another app has it open) */ }
    }

    // ---- paste -------------------------------------------------------------------

    private static void Paste(DataGrid grid)
    {
        if (grid.IsReadOnly || grid.ItemsSource is not DataView view || !Clipboard.ContainsText()) return;
        var text = Clipboard.GetText();
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 1 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1); // the line break after the last row
        var block = lines.Select(l => l.Split('\t')).ToList();
        if (block.Count == 0) return;

        grid.CommitEdit(DataGridEditingUnit.Row, true);
        var columns = grid.Columns.Where(c => c.Visibility == Visibility.Visible).OrderBy(c => c.DisplayIndex).ToList();
        var startCol = grid.CurrentCell.Column is { } cc ? columns.IndexOf(cc) : 0;
        if (startCol < 0) startCol = 0;
        var rows = grid.Items.OfType<DataRowView>().ToList();
        var errors = new List<string>();

        // one value and several rows selected: into the clicked column of each of them
        if (block.Count == 1 && block[0].Length == 1 && grid.SelectedItems.Count > 1)
        {
            foreach (var r in rows.Where(grid.SelectedItems.Contains)) SetCell(r, columns[startCol], block[0][0], errors);
        }
        else
        {
            var startRow = grid.CurrentCell.Item is DataRowView cr ? rows.IndexOf(cr) : rows.Count;
            if (startRow < 0) startRow = rows.Count;
            for (var i = 0; i < block.Count; i++)
            {
                DataRowView row;
                if (startRow + i < rows.Count) row = rows[startRow + i];
                else if (grid.CanUserAddRows) row = view.AddNew();
                else break;
                for (var j = 0; j < block[i].Length && startCol + j < columns.Count; j++)
                    SetCell(row, columns[startCol + j], block[i][j], errors);
                if (row.IsNew)
                {
                    try { row.EndEdit(); }
                    catch (Exception ex) when (ex is ConstraintException or NoNullAllowedException or ArgumentException)
                    {
                        row.CancelEdit();
                        errors.Add(ex.Message);
                    }
                }
            }
        }
        if (errors.Count > 0)
            MessageBox.Show(Window.GetWindow(grid), "Some values were not pasted:\n\n" + string.Join("\n", errors.Distinct().Take(10)),
                "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void SetNull(DataGrid grid)
    {
        if (grid.IsReadOnly || grid.CurrentCell.Column is not { } column) return;
        var errors = new List<string>();
        foreach (var r in grid.Items.OfType<DataRowView>().Where(grid.SelectedItems.Contains).ToList())
            SetValue(r, column, DBNull.Value, errors);
        if (errors.Count > 0) MessageBox.Show(Window.GetWindow(grid), errors[0], "DumpSQL", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void SetCell(DataRowView row, DataGridColumn column, string text, List<string> errors)
    {
        if (ColumnName(column) is not { } name || !row.Row.Table.Columns.Contains(name)) return;
        var dc = row.Row.Table.Columns[name]!;
        if (TryParse(text, dc, out var value, out var error)) SetValue(row, column, value, errors);
        else errors.Add($"{name}: {error}");
    }

    private static void SetValue(DataRowView row, DataGridColumn column, object value, List<string> errors)
    {
        if (column.IsReadOnly || ColumnName(column) is not { } name || !row.Row.Table.Columns.Contains(name)) return;
        if (row.Row.Table.Columns[name]!.ReadOnly) return;
        var isNew = row.IsNew;
        try
        {
            if (!isNew) row.BeginEdit();
            row[name] = value;
            if (!isNew) row.EndEdit();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidCastException or FormatException or ConstraintException or NoNullAllowedException or ReadOnlyException)
        {
            if (!isNew) row.CancelEdit();
            errors.Add($"{name}: {ex.Message}");
        }
    }

    /// <summary>Text from the clipboard as a value of the column's type; NULL (or nothing, for a column that is not text) is NULL.</summary>
    public static bool TryParse(string text, DataColumn column, out object value, out string? error)
    {
        error = null;
        value = DBNull.Value;
        var type = column.DataType;
        var trimmed = text.Trim();
        if (column.AllowDBNull && (trimmed.Equals("NULL", StringComparison.OrdinalIgnoreCase) || (trimmed.Length == 0 && type != typeof(string))))
            return true;
        if (type == typeof(string)) { value = text; return true; }
        try
        {
            if (type == typeof(bool))
            {
                value = trimmed.ToLowerInvariant() switch
                {
                    "1" or "true" or "yes" or "y" => true,
                    "0" or "false" or "no" or "n" => false,
                    _ => throw new FormatException($"'{trimmed}' is not a yes/no value")
                };
            }
            else if (type == typeof(DateTime))
                value = DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : DateTime.Parse(trimmed, CultureInfo.CurrentCulture);
            else if (type == typeof(DateTimeOffset))
                value = DateTimeOffset.Parse(trimmed, CultureInfo.InvariantCulture);
            else if (type == typeof(TimeSpan))
                value = TimeSpan.Parse(trimmed, CultureInfo.InvariantCulture);
            else if (type == typeof(Guid))
                value = Guid.Parse(trimmed);
            else if (type == typeof(byte[]))
                value = Convert.FromHexString(trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed);
            else
            {
                try { value = Convert.ChangeType(trimmed, type, CultureInfo.InvariantCulture); }
                catch (FormatException) { value = Convert.ChangeType(trimmed, type, CultureInfo.CurrentCulture); }
            }
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            error = $"'{(trimmed.Length > 40 ? trimmed[..40] + "…" : trimmed)}' is not a valid {type.Name}";
            return false;
        }
    }
}
