using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DumpSQL.Core.Models;
using DumpSQL.Core.Storage;

namespace DumpSQL.App.Services;

public static class AppPaths
{
    /// <summary>Portable mode: a "portable.txt" file next to the exe keeps all settings in the exe folder.</summary>
    public static bool IsPortable => UserData.IsPortable;

    public static string DataDir => UserData.DataDir;

    public static string ProfilesFile => UserData.ProfilesFile;
    public static string JobsListFile => Path.Combine(DataDir, "jobs.json");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    public static string JobsDir => UserData.JobsDir;

    public static string DefaultBackupDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DumpSQL");
}

public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T? Load<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        }
        catch
        {
            return null;
        }
    }

    public static void Save<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, true);
    }
}

public sealed class AppSettings
{
    public int DataPageSize { get; set; } = 1000;
    public bool ResumeInterruptedJobsOnStart { get; set; }
    public string? LastBackupFolder { get; set; }
    /// <summary>Where the last backup to restore (or SQL file to run) was chosen: Browse… opens there.</summary>
    public string? LastRestoreFolder { get; set; }
    /// <summary>User manager: the width of the account list (dragged with the splitter).</summary>
    public double? UserManagerListWidth { get; set; }
    /// <summary>The backup wizard starts with the format chosen last (default: the SQL file).</summary>
    public bool LastBackupBinary { get; set; }
    public WindowPlacement? MainWindow { get; set; }

    /// <summary>
    /// Data tab: the font a column is shown in (text typed in a legacy font such as Kruti Dev), by
    /// "session id/database/table/column" (lower case).
    /// </summary>
    public Dictionary<string, ColumnFont> ColumnFonts { get; set; } = [];

    /// <summary>Text size of the user interface (View menu).</summary>
    public double UiFontSize { get; set; } = UiTheme.DefaultFontSize;

    private static AppSettings? _current;

    public static AppSettings Current => _current ??= JsonFile.Load<AppSettings>(AppPaths.SettingsFile) ?? new AppSettings();

    public void Save() => JsonFile.Save(AppPaths.SettingsFile, this);
}

public sealed class ProfileStore
{
    public static ProfileStore Instance { get; } = new();

    public List<ConnectionProfile> Profiles { get; private set; } = [];

    public void Load() => Profiles = JsonFile.Load<List<ConnectionProfile>>(AppPaths.ProfilesFile) ?? [];

    public void Save() => JsonFile.Save(AppPaths.ProfilesFile, Profiles);
}

/// <summary>Sleep / hibernate / shutdown and keeping the computer awake while jobs run.</summary>
public static partial class PowerActions
{
    [LibraryImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState([MarshalAs(UnmanagedType.Bool)] bool hibernate, [MarshalAs(UnmanagedType.Bool)] bool forceCritical, [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    /// <summary>Prevents automatic sleep while jobs are running (must be called on the UI thread).</summary>
    public static void KeepAwake(bool on)
    {
        try { SetThreadExecutionState(on ? EsContinuous | EsSystemRequired : EsContinuous); } catch { }
    }

    public static void Execute(Core.Engine.CompletionAction action)
    {
        switch (action)
        {
            case Core.Engine.CompletionAction.Sleep:
                SetSuspendState(false, false, false);
                break;
            case Core.Engine.CompletionAction.Hibernate:
                SetSuspendState(true, false, false);
                break;
            case Core.Engine.CompletionAction.Shutdown:
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("shutdown", "/s /t 30 /c \"DumpSQL: task completed\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                break;
        }
    }
}

/// <summary>A column's display font (Data tab).</summary>
public sealed class ColumnFont
{
    public string Family { get; set; } = "";
    /// <summary>Null: the normal text size.</summary>
    public double? Size { get; set; }
}
