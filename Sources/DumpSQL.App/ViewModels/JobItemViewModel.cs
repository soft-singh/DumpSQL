using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DumpSQL.App.Converters;
using DumpSQL.Core.Engine;

namespace DumpSQL.App.ViewModels;

public sealed record LogEntry(DateTime Time, JobLogLevel Level, string Message)
{
    public string TimeText => Time.ToString("HH:mm:ss");
}

/// <summary>A job shown in the task manager.</summary>
public sealed partial class JobItemViewModel : ObservableObject
{
    public JobItemViewModel(JobManifest job)
    {
        Job = job;
        Refresh();
    }

    public JobManifest Job { get; }

    public JobRunner? Runner { get; set; }

    public CancellationTokenSource? Cancellation { get; set; }

    public ObservableCollection<LogEntry> Log { get; } = [];

    public string Name => Job.Name;

    public string TypeText => Job.Type switch
    {
        JobType.Backup => "Backup",
        JobType.Restore => "Restore",
        JobType.Transfer => Job.Target.Profile?.Kind == Core.Models.DbKind.Sqlite ? "Export to SQLite" : "Transfer",
        _ => "Import SQL"
    };

    public string SourceText => Job.Type is JobType.Restore or JobType.ImportScript
        ? Job.Source.Path ?? ""
        : $"{Job.Source.Profile?.Name} / {Job.Source.Database ?? Job.Source.Profile?.FilePath}";

    public string TargetText => Job.Type == JobType.Backup
        ? Job.Options.SqlFile ?? Job.Target.Path ?? ""
        : Job.Target.Profile?.Kind == Core.Models.DbKind.Sqlite
            ? Job.Target.Profile.FilePath
            : $"{Job.Target.Profile?.Name} / {Job.Target.Database ?? Job.Target.Profile?.Database}";

    [ObservableProperty] private JobStatus _status;
    [ObservableProperty] private string? _statusDetail;
    [ObservableProperty] private string? _currentTable;
    [ObservableProperty] private long _rowsDone;
    [ObservableProperty] private long? _rowsTotal;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _speedText = "";
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private string _tablesText = "";
    [ObservableProperty] private string _scheduleText = "";

    public bool IsRunning => Runner?.IsRunning == true;

    public bool IsPaused => Runner?.Control.IsPauseRequested == true;

    public string StatusText => Status switch
    {
        JobStatus.AutoPaused => "Auto-paused",
        JobStatus.WaitingWindow => "Waiting for time window",
        JobStatus.Stopped => "Stopped (resumable)",
        _ => Status.ToString()
    };

    partial void OnStatusChanged(JobStatus value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsPaused));
    }

    public void Refresh()
    {
        Status = Job.Status;
        if (Job.Status == JobStatus.Completed)
        {
            // nothing is being worked on any more
            CurrentTable = "";
            SpeedText = "";
        }
        StatusDetail = Job.StatusDetail ?? Job.LastError;
        RowsDone = Job.RowsDone;
        RowsTotal = Job.RowsTotal;
        var tables = Job.Tables.Where(t => t.Status != TableStatus.Skipped).ToList();
        TablesText = Job.Type == JobType.ImportScript ? "" : $"{tables.Count(t => t.Status == TableStatus.Done)}/{tables.Count}";
        Percent = Job.Status == JobStatus.Completed ? 100
            : RowsTotal is > 0 ? Math.Min(100, 100.0 * RowsDone / RowsTotal.Value)
            : tables.Count > 0 ? 100.0 * tables.Count(t => t.Status == TableStatus.Done) / tables.Count : 0;
        SizeText = BytesToSizeConverter.Format(Job.Tables.Sum(t => t.Bytes));
        ScheduleText = Job.ScheduledUtc is { } s && Job.Status == JobStatus.Scheduled ? s.ToLocalTime().ToString("g") : "";
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(TargetText));
    }

    public void Apply(JobProgress p)
    {
        if (Job.Status == JobStatus.Completed) return; // a late progress report must not bring the last table back
        CurrentTable = p.Table;
        RowsDone = p.TotalRows;
        RowsTotal = p.TotalEstimate;
        if (p.TotalEstimate is > 0) Percent = Math.Min(100, 100.0 * p.TotalRows / p.TotalEstimate.Value);
        else if (p.TablesTotal > 0) Percent = 100.0 * p.TablesDone / p.TablesTotal;
        SpeedText = p.RowsPerSecond > 0 ? $"{p.RowsPerSecond:N0}/s" : "";
        SizeText = BytesToSizeConverter.Format(p.Bytes);
        TablesText = Job.Type == JobType.ImportScript ? "" : $"{p.TablesDone}/{p.TablesTotal}";
    }

    public void AddLog(JobLogLevel level, string message)
    {
        Log.Add(new LogEntry(DateTime.Now, level, message));
        while (Log.Count > 2000) Log.RemoveAt(0);
    }
}
