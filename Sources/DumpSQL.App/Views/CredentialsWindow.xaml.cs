using System.Windows;
using System.Windows.Controls;
using DumpSQL.App.Services;
using DumpSQL.Core.Models;

namespace DumpSQL.App.Views;

/// <summary>Asks for credentials missing in a job (passwords are not portable between computers).</summary>
public partial class CredentialsWindow : Window
{
    private ConnectionProfile _profile;

    public CredentialsWindow(ConnectionProfile profile)
    {
        InitializeComponent();
        _profile = profile.Clone();
        Info.Text = $"The job needs the password for session '{profile.Name}' ({profile.Kind}). " +
                    "Passwords are encrypted for the computer/user that created the job.";
        Saved.ItemsSource = ProfileStore.Instance.Profiles.Where(p => p.Kind == profile.Kind || (p.Kind is DbKind.MySql or DbKind.MariaDb && profile.Kind is DbKind.MySql or DbKind.MariaDb)).ToList();
        Saved.SelectedItem = ProfileStore.Instance.Profiles.FirstOrDefault(p => p.Id == profile.Id);
        Fill();
    }

    public ConnectionProfile? Result { get; private set; }

    private void Fill()
    {
        HostBox.Text = _profile.Host;
        UserBox.Text = _profile.User;
        PasswordBox.Password = _profile.Password;
        ProxyPasswordBox.Password = _profile.Proxy.Password;
        var proxy = _profile.Proxy.Kind != ProxyKind.None ? Visibility.Visible : Visibility.Collapsed;
        ProxyLabel.Visibility = ProxyPasswordBox.Visibility = proxy;
    }

    private void Saved_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Saved.SelectedItem is not ConnectionProfile p) return;
        _profile = p.Clone();
        Fill();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        _profile.Host = HostBox.Text.Trim();
        _profile.User = UserBox.Text.Trim();
        _profile.Password = PasswordBox.Password;
        _profile.Proxy.Password = ProxyPasswordBox.Password;
        Result = _profile;
        DialogResult = true;
    }
}
