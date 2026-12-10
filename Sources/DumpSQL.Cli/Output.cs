using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DumpSQL.Core.Engine;

namespace DumpSQL.Cli;

/// <summary>
/// Text for people, or JSON Lines for programs (--json): one JSON object per line on stdout, each with a "type":
/// log, progress, status, data (answers of sessions/databases/tables/status) and, last, result.
/// </summary>
internal sealed class Output(TextWriter stdout, TextWriter stderr, bool json, bool quiet)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private DateTime _lastProgress = DateTime.MinValue;

    public bool Json => json;

    private void Emit(object value)
    {
        lock (_lock)
        {
            stdout.WriteLine(JsonSerializer.Serialize(value, Options));
            stdout.Flush();
        }
    }

    public void Log(JobLogLevel level, string message)
    {
        if (json) { Emit(new { type = "log", time = DateTime.Now, level = level.ToString().ToLowerInvariant(), message }); return; }
        if (quiet && level == JobLogLevel.Info) return;
        lock (_lock)
        {
            var w = level == JobLogLevel.Info ? stdout : stderr;
            w.WriteLine($"{DateTime.Now:HH:mm:ss} {(level == JobLogLevel.Info ? "" : level.ToString().ToUpperInvariant() + ": ")}{message}");
        }
    }

    public void Info(string message) => Log(JobLogLevel.Info, message);

    public void Progress(JobProgress p)
    {
        var percent = p.TotalEstimate is > 0 ? Math.Min(100, Math.Round(100.0 * p.TotalRows / p.TotalEstimate.Value, 1)) : (double?)null;
        if (json)
        {
            Emit(new
            {
                type = "progress", table = p.Table, tableRows = p.TableRows, tableTotal = p.TableTotal, rows = p.TotalRows, totalRows = p.TotalEstimate,
                percent, bytes = p.Bytes, rowsPerSecond = Math.Round(p.RowsPerSecond, 1), tablesDone = p.TablesDone, tablesTotal = p.TablesTotal
            });
            return;
        }
        if (quiet || DateTime.UtcNow - _lastProgress < TimeSpan.FromSeconds(2)) return;
        _lastProgress = DateTime.UtcNow;
        lock (_lock)
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss}   {p.Table}: {p.TableRows:N0}{(p.TableTotal is { } tt ? $"/{tt:N0}" : "")} rows | total {p.TotalRows:N0}{(percent is { } pc ? $" ({pc}%)" : "")} | {p.RowsPerSecond:N0} rows/s | tables {p.TablesDone}/{p.TablesTotal}"));
    }

    public void Status(JobStatus status, string? detail)
    {
        if (json) { Emit(new { type = "status", status, detail }); return; }
        if (status is JobStatus.AutoPaused or JobStatus.WaitingWindow or JobStatus.Retrying or JobStatus.Paused)
            Info($"[{status}] {detail}");
    }

    /// <summary>Answer of a query command (list of sessions, tables ...).</summary>
    public void Data(string kind, object value, Action<TextWriter> text)
    {
        if (json) { Emit(new { type = "data", kind, data = value }); return; }
        lock (_lock) text(stdout);
    }

    public void Result(object result, string textSummary)
    {
        if (json) { Emit(result); return; }
        lock (_lock) stdout.WriteLine(textSummary);
    }

    public void Error(string message, int exitCode)
    {
        if (json) { Emit(new { type = "result", status = "Error", exitCode, error = message }); return; }
        lock (_lock) stderr.WriteLine("ERROR: " + message);
    }
}
