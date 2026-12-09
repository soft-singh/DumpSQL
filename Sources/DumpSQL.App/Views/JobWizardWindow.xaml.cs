using System.IO;
using System.Windows;
using DumpSQL.App.ViewModels;
using DumpSQL.Core.Engine;

namespace DumpSQL.App.Views;

public partial class JobWizardWindow : Window
{
    private readonly JobWizardViewModel _vm;

    public JobWizardWindow(JobWizardKind kind, JobWizardContext context)
    {
        InitializeComponent();
        _vm = new JobWizardViewModel(kind, context);
        DataContext = _vm;
    }

    public JobManifest? CreatedJob { get; private set; }

    public bool StartNow { get; private set; }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var job = _vm.Build();
            if (job.Type == JobType.Backup && Directory.Exists(job.Target.Path) && Directory.EnumerateFileSystemEntries(job.Target.Path!).Any())
            {
                if (MessageBox.Show($"The folder {job.Target.Path} is not empty. Continue?", "DumpSQL", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }
            StartNow = _vm.Settings.ApplyTo(job);
            if (job.Status == JobStatus.Scheduled && job.ScheduledUtc < DateTime.UtcNow)
            {
                _vm.Error = "The scheduled time is in the past.";
                return;
            }
            CreatedJob = job;
            DialogResult = true;
        }
        catch (InvalidOperationException ex)
        {
            _vm.Error = ex.Message;
        }
    }
}
