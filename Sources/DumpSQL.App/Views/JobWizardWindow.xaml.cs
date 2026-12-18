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
        if (_vm.ShowSourceTree)
        {
            // room for the database tree on the left, like HeidiSQL's table tools
            SidebarColumn.Width = new GridLength(320);
            SidebarSplitterColumn.Width = new GridLength(5);
            OptionsScroll.MinHeight = Math.Min(440, SystemParameters.WorkArea.Height * 0.6); // the tree needs some height
            Width = Math.Min(Width + 325, SystemParameters.WorkArea.Width * 0.95);
        }
    }

    public JobManifest? CreatedJob { get; private set; }

    public bool StartNow { get; private set; }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var job = _vm.Build();
            if (job.Type == JobType.Backup && job.Options.SqlFile is { } sqlFile)
            {
                // like HeidiSQL: the file is replaced; an unfinished backup into it is started again
                if (File.Exists(sqlFile)
                    && MessageBox.Show($"{sqlFile} already exists. Replace it?", "DumpSQL", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                if (Directory.Exists(job.Target.Path))
                {
                    if (MessageBox.Show($"An unfinished backup into this file exists ({job.Target.Path}).\n\nStart again from the beginning? " +
                                        "(To continue it instead, cancel and use File → Open job file.)", "DumpSQL", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                        return;
                    Directory.Delete(job.Target.Path!, recursive: true);
                }
            }
            else if (job.Type == JobType.Backup && Directory.Exists(job.Target.Path) && Directory.EnumerateFileSystemEntries(job.Target.Path!).Any())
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
