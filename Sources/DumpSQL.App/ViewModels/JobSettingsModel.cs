using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DumpSQL.Core.Engine;

namespace DumpSQL.App.ViewModels;

public enum StartMode
{
    Now,
    At,
    Manual
}

/// <summary>Throttling, schedule and completion settings shared by the wizard and the job settings dialog.</summary>
public sealed partial class JobSettingsModel : ObservableObject
{
    public JobSettingsModel(ThrottleOptions throttle, JobOptions options)
    {
        Throttle = throttle;
        Options = options;
    }

    public ThrottleOptions Throttle { get; }

    public JobOptions Options { get; }

    public static CompletionAction[] CompletionActions { get; } = Enum.GetValues<CompletionAction>();

    [ObservableProperty] private CompletionAction _completionAction;
    [ObservableProperty] private StartMode _startMode = StartMode.Now;
    [ObservableProperty] private DateTime? _scheduleDate = DateTime.Today;
    [ObservableProperty] private string _scheduleTime = DateTime.Now.AddHours(1).ToString("HH:00");
    [ObservableProperty] private bool _showStartOptions = true;

    public bool StartNow
    {
        get => StartMode == StartMode.Now;
        set { if (value) StartMode = StartMode.Now; }
    }

    public bool StartAt
    {
        get => StartMode == StartMode.At;
        set { if (value) StartMode = StartMode.At; }
    }

    public bool StartManual
    {
        get => StartMode == StartMode.Manual;
        set { if (value) StartMode = StartMode.Manual; }
    }

    partial void OnStartModeChanged(StartMode value)
    {
        OnPropertyChanged(nameof(StartNow));
        OnPropertyChanged(nameof(StartAt));
        OnPropertyChanged(nameof(StartManual));
    }

    public DateTime? ScheduledLocal()
    {
        if (StartMode != StartMode.At || ScheduleDate is null) return null;
        var time = TimeSpan.TryParseExact(ScheduleTime, ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.Zero;
        return ScheduleDate.Value.Date + time;
    }

    public void LoadFrom(JobManifest job)
    {
        CompletionAction = job.CompletionAction;
        if (job.ScheduledUtc is { } s && job.Status == JobStatus.Scheduled)
        {
            StartMode = StartMode.At;
            ScheduleDate = s.ToLocalTime().Date;
            ScheduleTime = s.ToLocalTime().ToString("HH:mm");
        }
        else
        {
            StartMode = StartMode.Manual;
        }
    }

    /// <summary>Applies the schedule; returns true when the job should start immediately.</summary>
    public bool ApplyTo(JobManifest job)
    {
        job.CompletionAction = CompletionAction;
        if (StartMode == StartMode.At && ScheduledLocal() is { } local)
        {
            job.ScheduledUtc = local.ToUniversalTime();
            if (!job.IsActive) job.Status = JobStatus.Scheduled;
            return false;
        }
        job.ScheduledUtc = null;
        if (job.Status == JobStatus.Scheduled) job.Status = JobStatus.New;
        return StartMode == StartMode.Now;
    }
}
