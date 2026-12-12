using System.Windows;
using System.Windows.Threading;
using DumpSQL.App.Services;
using DumpSQL.Core.Models;
using DumpSQL.Core.Storage;

namespace DumpSQL.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        SecretProtection.Current = new DpapiSecretProtector();
        UiTheme.Register();
        WindowFitter.Register();
        HorizontalWheel.Register();
        ProfileStore.Instance.Load();
        DispatcherUnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();
        base.OnStartup(e);

        // Like HeidiSQL: only the session manager first; the main window opens once a session is chosen.
        var sessions = new Views.SessionManagerWindow { IsStartup = true };
        if (sessions.ShowDialog() != true)
        {
            Shutdown();
            return;
        }
        var main = new Views.MainWindow { StartupProfile = sessions.SelectedProfile };
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "DumpSQL - unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
