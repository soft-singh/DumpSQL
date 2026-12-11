using System.Diagnostics;
using System.IO;
using System.Windows;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Formats;
using DumpSQL.Core.Models;
using Microsoft.Win32;

namespace DumpSQL.App.Views;

/// <summary>Converts a backup folder (many chunk files) into one .sql script.</summary>
public partial class ExportSqlWindow : Window
{
    private CancellationTokenSource? _cts;
    private string? _lastOutput;

    public ExportSqlWindow(string? backupFolder = null)
    {
        InitializeComponent();
        if (!string.IsNullOrEmpty(backupFolder)) FolderBox.Text = backupFolder;
        else LoadFolder();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select the backup folder (contains backup.json)" };
        if (Directory.Exists(FolderBox.Text)) dlg.InitialDirectory = FolderBox.Text;
        if (dlg.ShowDialog(this) == true) FolderBox.Text = dlg.FolderName;
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "SQL script|*.sql|Gzip compressed SQL script|*.sql.gz|All files|*.*",
            DefaultExt = ".sql",
            FileName = Path.GetFileName(OutputBox.Text),
            InitialDirectory = Path.GetDirectoryName(OutputBox.Text) is { Length: > 0 } d && Directory.Exists(d) ? d : ""
        };
        if (dlg.ShowDialog(this) == true) OutputBox.Text = dlg.FileName;
    }

    private void FolderBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => LoadFolder();

    private void LoadFolder()
    {
        DialectBox.ItemsSource = null;
        ExportButton.IsEnabled = false;
        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0 || !BackupLayout.IsBackupFolder(folder))
        {
            InfoText.Text = folder.Length == 0 ? "Choose a backup folder made by DumpSQL." : "This folder has no backup.json: it is not a DumpSQL backup folder.";
            return;
        }
        try
        {
            var info = new BackupLayout(folder).LoadInfo()!;
            var rows = info.Tables.Sum(t => t.Rows);
            InfoText.Text = $"{info.SourceKind} database '{info.SourceDatabase}', {info.Format} format" +
                            (info.Format == BackupFormat.Sql ? $" ({info.SqlDialect} SQL)" : "") +
                            $", {info.Tables.Count} tables, {rows:N0} rows" + (info.Complete ? "" : " — backup not complete, existing chunks are used");
            var dialects = BackupSqlExporter.AvailableDialects(info);
            DialectBox.ItemsSource = dialects;
            DialectBox.SelectedItem = BackupSqlExporter.DefaultDialect(info);
            if (DialectBox.SelectedIndex < 0) DialectBox.SelectedIndex = 0;
            DbNameBox.Text = info.SourceDatabase ?? "";
            var name = string.IsNullOrWhiteSpace(info.SourceDatabase) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))) : info.SourceDatabase;
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))) ?? folder;
            OutputBox.Text = Path.Combine(parent, name + ".sql");
            ExportButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            InfoText.Text = "Cannot read backup.json: " + ex.Message;
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var folder = FolderBox.Text.Trim();
        var output = OutputBox.Text.Trim();
        if (output.Length == 0) { StatusText.Text = "Choose an output file."; return; }
        if (!long.TryParse(MaxRowsBox.Text.Trim(), out var maxRows) || maxRows < 0) { StatusText.Text = "Rows per table must be 0 or a positive number."; return; }
        if (File.Exists(output) && MessageBox.Show(this, $"{output}\n\nalready exists. Replace it?", "DumpSQL", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var options = new SqlExportOptions
        {
            Dialect = DialectBox.SelectedItem as DbKind?,
            IncludeSchema = SchemaCheck.IsChecked == true,
            IncludeData = DataCheck.IsChecked == true,
            IncludeObjects = ObjectsCheck.IsChecked == true,
            DropExisting = DropCheck.IsChecked == true,
            MaxRowsPerTable = maxRows,
            Database = (DbModeBox.SelectedItem as ViewModels.ScriptDatabaseChoice)?.Mode ?? ScriptDatabaseMode.None,
            DatabaseName = string.IsNullOrWhiteSpace(DbNameBox.Text) ? null : DbNameBox.Text.Trim()
        };
        if (options.Database != ScriptDatabaseMode.None && options.DatabaseName == null)
        {
            StatusText.Text = "Enter the database name, or choose 'No database statements'.";
            return;
        }
        _cts = new CancellationTokenSource();
        SetBusy(true);
        var progress = new Progress<string>(s => StatusText.Text = s);
        try
        {
            var r = await Task.Run(() => BackupSqlExporter.ExportAsync(folder, output, options, progress, _cts.Token));
            _lastOutput = output;
            StatusText.Text = $"Created {output}\n{r.Tables} tables, {r.Rows:N0} rows, {FormatSize(r.Bytes)} ({r.Dialect} SQL).";
            ShowButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Error: " + ex.Message;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = !busy;
        CloseButton.Content = busy ? "Cancel" : "Close";
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { _cts.Cancel(); return; }
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cts?.Cancel();
        base.OnClosing(e);
    }

    private void Show_Click(object sender, RoutedEventArgs e)
    {
        if (_lastOutput != null && File.Exists(_lastOutput))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastOutput}\"") { UseShellExecute = true });
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1 << 30 ? $"{bytes / (double)(1 << 30):N2} GB" : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):N1} MB" : $"{bytes / 1024.0:N0} KB";

    private void DbModeBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DbNameBox != null) DbNameBox.IsEnabled = (DbModeBox.SelectedItem as ViewModels.ScriptDatabaseChoice)?.Mode != ScriptDatabaseMode.None;
    }

    /// <summary>A SQLite file is the database: no database statements.</summary>
    private void DialectBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DatabasePanel != null) DatabasePanel.IsEnabled = DialectBox.SelectedItem as DbKind? != DbKind.Sqlite;
    }
}
