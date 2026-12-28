using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using DumpSQL.App.ViewModels;
using DumpSQL.App.Views;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;

namespace DumpSQL.App.Services;

/// <summary>Keeps the list of jobs, runs them, starts scheduled jobs and performs completion actions.</summary>
public sealed class JobManager
{
    private readonly DispatcherTimer _timer;

    public static JobManager Instance { get; } = new();

    private JobManager()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += (_, _) => CheckSchedule();
    }

    public ObservableCollection<JobItemViewModel> Jobs { get; } = [];

    public event Action<string>? Message;

    /// <summary>A job starts running (or resumes): the window shows it.</summary>
    public event Action<JobItemViewModel>? JobStarted;

    public void Load()
    {
        var paths = JsonFile.Load<List<string>>(AppPaths.JobsListFile) ?? [];
        foreach (var p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(p)) continue;
            try
            {
                var job = JobStore.Load(p);
                if (job.IsActive)
                {
                    // the application was closed while the job was running
                    job.Status = JobStatus.Stopped;
                    job.StatusDetail = "Interrupted; can be resumed";
                }
                Jobs.Add(new JobItemViewModel(job));
            }
            catch (Exception ex)
            {
                Message?.Invoke($"Could not load job {p}: {ex.Message}");
            }
        }
        _timer.Start();
        if (AppSettings.Current.ResumeInterruptedJobsOnStart)
            foreach (var j in Jobs.Where(j => j.Job.Status == JobStatus.Stopped && j.Job.StatusDetail == "Interrupted; can be resumed").ToList())
                _ = StartAsync(j);
    }

    private void SaveList() => JsonFile.Save(AppPaths.JobsListFile, Jobs.Select(j => j.Job.FilePath).Where(p => p != null).ToList());

    public JobItemViewModel Add(JobManifest job)
    {
        if (job.FilePath == null) JobStore.Save(job, JobStore.DefaultJobPath(job, AppPaths.JobsDir));
        else JobStore.Save(job);
        var existing = Jobs.FirstOrDefault(j => string.Equals(j.Job.FilePath, job.FilePath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (existing.IsRunning) throw new InvalidOperationException("This job is running.");
            Jobs.Remove(existing);
        }
        var vm = new JobItemViewModel(job);
        Jobs.Add(vm);
        SaveList();
        return vm;
    }

    /// <summary>Opens a job file (e.g. copied from another computer).</summary>
    public JobItemViewModel Open(string path)
    {
        var full = Path.GetFullPath(path);
        var existing = Jobs.FirstOrDefault(j => string.Equals(j.Job.FilePath, full, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        var job = JobStore.Load(full);
        if (job.IsActive) job.Status = JobStatus.Stopped;
        var vm = new JobItemViewModel(job);
        Jobs.Add(vm);
        SaveList();
        return vm;
    }

    public void Remove(JobItemViewModel vm)
    {
        if (vm.IsRunning) throw new InvalidOperationException("Stop the job first.");
        Jobs.Remove(vm);
        SaveList();
    }

    public async Task StartAsync(JobItemViewModel vm)
    {
        if (vm.IsRunning)
        {
            vm.Runner!.Control.Resume();
            JobStarted?.Invoke(vm);
            return;
        }
        if (!EnsureCredentials(vm.Job)) return;
        if (vm.Job.Status == JobStatus.Completed)
        {
            if (MessageBox.Show($"'{vm.Name}' is already completed. Run it again from the beginning?", "DumpSQL",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            vm.Job.ResetProgress();
        }

        var dispatcher = Application.Current.Dispatcher;
        var runner = new JobRunner(vm.Job);
        vm.Runner = runner;
        vm.Cancellation = new CancellationTokenSource();
        runner.Log += (level, msg) => dispatcher.BeginInvoke(() => vm.AddLog(level, msg));
        runner.Progress += p => dispatcher.BeginInvoke(() => vm.Apply(p));
        runner.StatusChanged += (s, d) => dispatcher.BeginInvoke(() =>
        {
            vm.Status = s;
            vm.StatusDetail = d;
        });

        UpdateKeepAwake(true);
        JobStarted?.Invoke(vm);
        try
        {
            await Task.Run(() => runner.RunAsync(vm.Cancellation.Token));
        }
        finally
        {
            vm.Cancellation.Dispose();
            vm.Cancellation = null;
            vm.Refresh();
            UpdateKeepAwake(Jobs.Any(j => j.IsRunning));
        }

        if (vm.Job.Status == JobStatus.Completed) OnCompleted(vm);
        else if (vm.Job.Status == JobStatus.Failed) Message?.Invoke($"Job '{vm.Name}' failed: {vm.Job.LastError}");
    }

    public void Pause(JobItemViewModel vm)
    {
        if (!vm.IsRunning) return;
        if (vm.Runner!.Control.IsPauseRequested) vm.Runner.Control.Resume();
        else vm.Runner.Control.Pause();
    }

    public void Stop(JobItemViewModel vm) => vm.Cancellation?.Cancel();

    public void StopAll()
    {
        foreach (var j in Jobs) j.Cancellation?.Cancel();
    }

    private static void UpdateKeepAwake(bool on) => PowerActions.KeepAwake(on);

    private void CheckSchedule()
    {
        var now = DateTime.UtcNow;
        foreach (var j in Jobs.Where(j => !j.IsRunning && j.Job.Status == JobStatus.Scheduled && j.Job.ScheduledUtc <= now).ToList())
        {
            Message?.Invoke($"Starting scheduled job '{j.Name}'");
            _ = StartAsync(j);
        }
    }

    private void OnCompleted(JobItemViewModel vm)
    {
        Message?.Invoke($"Job '{vm.Name}' completed.");
        var action = vm.Job.CompletionAction;
        if (action == CompletionAction.None) return;
        if (Jobs.Any(j => j.IsRunning))
        {
            Message?.Invoke($"Completion action '{action}' skipped: other jobs are still running.");
            return;
        }
        var w = new CountdownWindow(action) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() == true) PowerActions.Execute(action);
    }

    /// <summary>Asks for passwords that are missing (not saved, or job moved to another computer).</summary>
    private static bool EnsureCredentials(JobManifest job)
    {
        foreach (var ep in new[] { job.Source, job.Target })
        {
            var p = ep.Profile;
            if (p == null || p.Kind == DbKind.Sqlite || p.IntegratedSecurity) continue;
            var needsDb = string.IsNullOrEmpty(p.Password);
            var needsProxy = p.Proxy.Kind != ProxyKind.None && string.IsNullOrEmpty(p.Proxy.Password)
                             && !string.IsNullOrEmpty(p.Proxy.User) && string.IsNullOrEmpty(p.Proxy.PrivateKeyFile) && p.Proxy.Kind == ProxyKind.SshTunnel;
            if (!needsDb && !needsProxy) continue;
            var dlg = new CredentialsWindow(ep.Profile!) { Owner = Application.Current.MainWindow };
            if (dlg.ShowDialog() != true) return false;
            ep.Profile = dlg.Result;
            JobStore.Save(job);
        }
        return true;
    }
}
