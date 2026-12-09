using System.Globalization;

namespace DumpSQL.Core.Engine;

/// <summary>Controls how gently a job treats the server.</summary>
public sealed class ThrottleOptions
{
    /// <summary>Rows read per query / written per chunk file.</summary>
    public int ChunkRows { get; set; } = 5000;

    /// <summary>Delay after every chunk.</summary>
    public int DelayBetweenChunksMs { get; set; }

    /// <summary>Automatically pause after this many rows (0 = never).</summary>
    public long PauseAfterRows { get; set; }

    /// <summary>Length of the automatic pause.</summary>
    public double PauseMinutes { get; set; } = 5;

    /// <summary>Upper limit of rows per second (0 = unlimited).</summary>
    public int MaxRowsPerSecond { get; set; }

    /// <summary>Only run between <see cref="WindowStart"/> and <see cref="WindowEnd"/> (local time, "HH:mm").</summary>
    public bool UseTimeWindow { get; set; }
    public string WindowStart { get; set; } = "01:00";
    public string WindowEnd { get; set; } = "06:00";

    /// <summary>Read without taking locks (NOLOCK / READ UNCOMMITTED).</summary>
    public bool ReadUncommitted { get; set; } = true;

    /// <summary>Close connections while paused for longer than this many seconds.</summary>
    public int DisconnectWhenPausedSeconds { get; set; } = 30;

    public ThrottleOptions Clone() => (ThrottleOptions)MemberwiseClone();

    internal static TimeSpan ParseTime(string s) =>
        TimeSpan.TryParseExact(s, ["h\\:mm", "hh\\:mm", "h\\:mm\\:ss", "hh\\:mm\\:ss"], CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.Zero;

    /// <summary>Time to wait until the window opens (zero when inside the window).</summary>
    public TimeSpan TimeUntilWindow(DateTime nowLocal)
    {
        if (!UseTimeWindow) return TimeSpan.Zero;
        var start = ParseTime(WindowStart);
        var end = ParseTime(WindowEnd);
        var now = nowLocal.TimeOfDay;
        bool inside = start <= end ? now >= start && now < end : now >= start || now < end;
        if (inside || start == end) return TimeSpan.Zero;
        var wait = start - now;
        if (wait < TimeSpan.Zero) wait += TimeSpan.FromDays(1);
        return wait;
    }
}

/// <summary>Manual pause/resume of a running job; thread safe.</summary>
public sealed class JobControl
{
    private readonly object _lock = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _pauseRequested;

    public bool IsPauseRequested
    {
        get { lock (_lock) return _pauseRequested; }
    }

    public event Action? Changed;

    public void Pause()
    {
        lock (_lock) _pauseRequested = true;
        Changed?.Invoke();
    }

    /// <summary>Resumes a manual pause and ends any automatic pause / window wait immediately.</summary>
    public void Resume()
    {
        TaskCompletionSource old;
        lock (_lock)
        {
            _pauseRequested = false;
            old = _wake;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
        Changed?.Invoke();
    }

    private Task WakeTask
    {
        get { lock (_lock) return _wake.Task; }
    }

    /// <summary>Waits for the given time; returns true when ended early by <see cref="Resume"/>.</summary>
    internal async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return false;
        var wake = WakeTask;
        var done = await Task.WhenAny(Task.Delay(delay, ct), wake);
        ct.ThrowIfCancellationRequested();
        return done == wake;
    }

    /// <summary>Blocks while a manual pause is requested.</summary>
    internal async Task WaitWhilePausedAsync(CancellationToken ct)
    {
        while (IsPauseRequested)
        {
            var wake = WakeTask;
            await Task.WhenAny(Task.Delay(Timeout.Infinite, ct), wake);
            ct.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>Applies <see cref="ThrottleOptions"/> between chunks.</summary>
internal sealed class Throttler(ThrottleOptions options, JobControl control, IThrottleHost host)
{
    private long _rowsSincePause;
    private long _rowsSinceStart;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public async Task BeforeChunkAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (control.IsPauseRequested)
            {
                host.SetStatus(JobStatus.Paused, "Paused by user");
                await host.SuspendAsync();
                await control.WaitWhilePausedAsync(ct);
                RestartRate();
                host.SetStatus(JobStatus.Running, null);
                continue;
            }
            var wait = _ignoreWindow ? TimeSpan.Zero : options.TimeUntilWindow(DateTime.Now);
            if (wait > TimeSpan.Zero)
            {
                host.SetStatus(JobStatus.WaitingWindow, $"Waiting for time window {options.WindowStart}-{options.WindowEnd} (opens {DateTime.Now + wait:HH:mm})");
                await host.SuspendAsync();
                // Re-check every minute (clock changes, sleep/hibernate). Resume() means "run now anyway".
                if (await control.DelayAsync(wait < TimeSpan.FromMinutes(1) ? wait : TimeSpan.FromMinutes(1), ct))
                    _ignoreWindow = true;
                if (!_ignoreWindow && options.TimeUntilWindow(DateTime.Now) > TimeSpan.Zero) continue;
                RestartRate();
                host.SetStatus(JobStatus.Running, null);
            }
            return;
        }
    }

    private bool _ignoreWindow;

    public async Task AfterChunkAsync(long rows, CancellationToken ct)
    {
        _rowsSincePause += rows;
        _rowsSinceStart += rows;

        if (options.PauseAfterRows > 0 && options.PauseMinutes > 0 && _rowsSincePause >= options.PauseAfterRows)
        {
            _rowsSincePause = 0;
            var duration = TimeSpan.FromMinutes(options.PauseMinutes);
            host.SetStatus(JobStatus.AutoPaused, $"Automatic pause until {DateTime.Now + duration:HH:mm:ss}");
            if (duration.TotalSeconds >= options.DisconnectWhenPausedSeconds) await host.SuspendAsync();
            await control.DelayAsync(duration, ct);
            RestartRate();
            host.SetStatus(JobStatus.Running, null);
        }

        if (options.MaxRowsPerSecond > 0)
        {
            var expected = TimeSpan.FromSeconds((double)_rowsSinceStart / options.MaxRowsPerSecond);
            var ahead = expected - _clock.Elapsed;
            if (ahead > TimeSpan.Zero) await control.DelayAsync(ahead, ct);
        }

        if (options.DelayBetweenChunksMs > 0)
            await control.DelayAsync(TimeSpan.FromMilliseconds(options.DelayBetweenChunksMs), ct);
    }

    private void RestartRate()
    {
        _rowsSinceStart = 0;
        _clock.Restart();
    }
}

internal interface IThrottleHost
{
    void SetStatus(JobStatus status, string? detail);

    /// <summary>Close connections (they reopen lazily).</summary>
    Task SuspendAsync();
}
