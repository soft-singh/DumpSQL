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
        Features.ItemsSource = new[]
        {
            "Browse databases, run queries and edit table data; pick foreign keys by name; manage user accounts and privileges.",
            "Backup as compact binary chunks or as one SQL file for any tool, and restore into another engine (e.g. SQL Server → MariaDB), views and procedures included.",
            "Gentle on the server: small chunks, speed limits, time windows and automatic pauses.",
            "Every job can be paused and resumed, even on another computer, and unfinished backups can still be restored.",
            "Scheduled jobs, SQLite export, SOCKS5 proxy and SSH tunnels.",
            "dsql.exe: the same jobs from the command line or from other programs (JSON). See the Docs folder."
        };
    }
}
