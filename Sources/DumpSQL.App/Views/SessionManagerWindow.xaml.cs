using System.Windows;
using System.Windows.Controls;
using DumpSQL.App.Services;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;
using Microsoft.Win32;

namespace DumpSQL.App.Views;

public partial class SessionManagerWindow : Window
{
    private readonly List<ConnectionProfile> _profiles;
    private ConnectionProfile? _current;

    public SessionManagerWindow()
    {
        InitializeComponent();
        KindBox.ItemsSource = Enum.GetValues<DbKind>();
        ProxyKindBox.ItemsSource = Enum.GetValues<ProxyKind>();
        _profiles = ProfileStore.Instance.Profiles.Select(p => p.Clone()).ToList();
        RefreshList();
        if (_profiles.Count > 0) ProfileList.SelectedIndex = 0;
        else New_Click(this, new RoutedEventArgs());
    }

    public ConnectionProfile? SelectedProfile { get; private set; }

    /// <summary>
    /// Shown at program start, before the main window: centred on the screen, in the taskbar, and with a
    /// button to open DumpSQL without connecting (for jobs, backup files and SQLite files).
    /// </summary>
    public bool IsStartup
    {
        get => _isStartup;
        init
        {
            _isStartup = value;
            if (!value) return;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            Title = "DumpSQL - Session manager";
            CloseButton.Content = "Exit";
            SkipButton.Visibility = Visibility.Visible;
        }
    }

    private readonly bool _isStartup;

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        SelectedProfile = null;
        DialogResult = true;
    }

    private void RefreshList()
    {
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = _profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void Commit()
    {
        if (_current == null) return;
        _current.Password = PasswordBox.Password;
        _current.Proxy.Password = ProxyPasswordBox.Password;
    }

    private void Show(ConnectionProfile? p)
    {
        Commit();
        _current = p;
        _shownKind = p?.Kind; // before the binding fires KindBox_SelectionChanged
        Editor.DataContext = null;
        Editor.DataContext = p;
        Editor.IsEnabled = p != null;
        PasswordBox.Password = p?.Password ?? "";
        ProxyPasswordBox.Password = p?.Proxy.Password ?? "";
        if (p is { Port: 0 } && ConnectionProfile.DefaultPort(p.Kind) > 0) SetPort(ConnectionProfile.DefaultPort(p.Kind));
        UpdateVisibility();
        TestResult.Text = "";
    }

    private DbKind? _shownKind;

    private void SetPort(int port)
    {
        if (_current == null) return;
        _current.Port = port;
        PortBox.Text = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Server type changed: put in its default port (and user) unless the user typed another one.</summary>
    private void ApplyKindDefaults()
    {
        if (_current == null || _current.Kind == _shownKind) return;
        var old = _shownKind;
        _shownKind = _current.Kind;
        int.TryParse(PortBox.Text, out var typed);
        var oldDefault = old is { } o ? ConnectionProfile.DefaultPort(o) : 0;
        if (typed == 0 || typed == oldDefault) SetPort(ConnectionProfile.DefaultPort(_current.Kind));
        var user = UserBox.Text.Trim();
        var newUser = _current.Kind switch { DbKind.SqlServer => "sa", DbKind.MySql or DbKind.MariaDb => "root", _ => user };
        if (user is "" or "sa" or "root" && newUser != user)
        {
            _current.User = newUser;
            UserBox.Text = newUser;
        }
    }

    private void UpdateVisibility()
    {
        var kind = _current?.Kind ?? DbKind.MySql;
        var sqlite = kind == DbKind.Sqlite;
        var server = sqlite ? Visibility.Collapsed : Visibility.Visible;
        foreach (var e in new UIElement[] { HostLabel, HostBox, PortLabel, PortBox, UserLabel, UserBox, DbLabel, DbBox, ProxyGroup, AdvancedGroup })
            e.Visibility = server;
        FileLabel.Visibility = FilePanel.Visibility = sqlite ? Visibility.Visible : Visibility.Collapsed;
        WinAuth.Visibility = kind == DbKind.SqlServer ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingIcon) Show(ProfileList.SelectedItem as ConnectionProfile);
    }

    private bool _refreshingIcon;

    private void KindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_current != null && KindBox.SelectedItem is DbKind k && _current.Kind != k)
        {
            _current.Kind = k;
            // the list shows the engine logo: redraw it (profiles do not raise change notifications)
            _refreshingIcon = true;
            try { ProfileList.Items.Refresh(); ProfileList.SelectedItem = _current; }
            finally { _refreshingIcon = false; }
        }
        ApplyKindDefaults();
        UpdateVisibility();
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var p = new ConnectionProfile { Name = "New session", Kind = DbKind.MySql, User = "root", Port = ConnectionProfile.DefaultPort(DbKind.MySql) };
        _profiles.Add(p);
        RefreshList();
        ProfileList.SelectedItem = p;
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        Commit();
        var p = _current.Clone();
        p.Id = Guid.NewGuid();
        p.Name += " (copy)";
        _profiles.Add(p);
        RefreshList();
        ProfileList.SelectedItem = p;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        if (MessageBox.Show($"Delete session '{_current.Name}'?", "DumpSQL", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _profiles.Remove(_current);
        _current = null;
        RefreshList();
        ProfileList.SelectedIndex = _profiles.Count > 0 ? 0 : -1;
        SaveAll();
    }

    private void SaveAll()
    {
        Commit();
        ProfileStore.Instance.Profiles.Clear();
        ProfileStore.Instance.Profiles.AddRange(_profiles.Select(p => p.Clone()));
        ProfileStore.Instance.Save();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        var sel = _current;
        RefreshList();
        ProfileList.SelectedItem = sel;
        TestResult.Text = "Saved.";
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        Commit();
        TestResult.Text = "Connecting…";
        try
        {
            var version = await ConnectionFactory.TestAsync(_current.Clone(), CancellationToken.None);
            TestResult.Text = "✔ " + version;
        }
        catch (Exception ex)
        {
            TestResult.Text = "✖ " + ex.Message;
            TestResult.ToolTip = ex.Message;
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        SaveAll();
        SelectedProfile = _current.Clone();
        DialogResult = true;
    }

    private void ProfileList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => Open_Click(sender, e);

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var dlg = new OpenFileDialog { Filter = "SQLite database|*.db;*.sqlite;*.sqlite3;*.db3|All files|*.*", CheckFileExists = false };
        if (dlg.ShowDialog() != true) return;
        _current.FilePath = dlg.FileName;
        if (_current.Name == "New session") _current.Name = System.IO.Path.GetFileName(dlg.FileName);
        Show(_current);
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var dlg = new OpenFileDialog { Filter = "Private key|*.*" };
        if (dlg.ShowDialog() != true) return;
        Commit();
        _current.Proxy.PrivateKeyFile = dlg.FileName;
        Show(_current);
    }
}
