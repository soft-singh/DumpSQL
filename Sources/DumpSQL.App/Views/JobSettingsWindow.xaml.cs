using System.Windows;
using DumpSQL.App.ViewModels;
using DumpSQL.Core.Engine;

namespace DumpSQL.App.Views;

public partial class JobSettingsWindow : Window
{
    private readonly JobManifest _job;
    private readonly JobSettingsModel _model;
    private readonly ThrottleOptions _throttle;
    private readonly JobOptions _options;

    public JobSettingsWindow(JobManifest job)
    {
        InitializeComponent();
        _job = job;
        _throttle = job.Throttle.Clone();
        _options = new JobOptions { RowsPerInsert = job.Options.RowsPerInsert, RetryCount = job.Options.RetryCount, RetryDelaySeconds = job.Options.RetryDelaySeconds };
        _model = new JobSettingsModel(_throttle, _options);
        _model.LoadFrom(job);
        Panel.DataContext = _model;
        NameBox.Text = job.Name;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        _job.Name = NameBox.Text.Trim().Length > 0 ? NameBox.Text.Trim() : _job.Name;
        _job.Throttle = _throttle;
        _job.Options.RowsPerInsert = Math.Max(1, _options.RowsPerInsert);
        _job.Options.RetryCount = _options.RetryCount;
        _job.Options.RetryDelaySeconds = _options.RetryDelaySeconds;
        if (ResetBox.IsChecked == true) _job.ResetProgress();
        _model.ApplyTo(_job);
        DialogResult = true;
    }
}
