using System.Reflection;
using System.Windows;

namespace DumpSQL.App.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var asm = typeof(AboutWindow).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        // strip the "+commit" suffix the SDK appends
        if (info?.IndexOf('+') is > 0 and var plus) info = info[..plus];
        VersionText.Text = "Version " + (info ?? asm.GetName().Version?.ToString());
    }
}
