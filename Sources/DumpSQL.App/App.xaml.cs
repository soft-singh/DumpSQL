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
        ProfileStore.Instance.Load();
        DispatcherUnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();
        base.OnStartup(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "DumpSQL - unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
