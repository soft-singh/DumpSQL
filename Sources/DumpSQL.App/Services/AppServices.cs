using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DumpSQL.Core.Models;

namespace DumpSQL.App.Services;

public static class AppPaths
{
    /// <summary>Portable mode: a "portable.txt" file next to the exe keeps all settings in the exe folder.</summary>
    public static bool IsPortable => File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    public static string DataDir
    {
        get
        {
            var dir = IsPortable
                ? Path.Combine(AppContext.BaseDirectory, "Data")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DumpSQL");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ProfilesFile => Path.Combine(DataDir, "sessions.json");
    public static string JobsListFile => Path.Combine(DataDir, "jobs.json");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    public static string JobsDir
    {
        get
        {
            var d = Path.Combine(DataDir, "Jobs");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static string DefaultBackupDir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DumpSQL");
            return d;
        }
    }
}

/// <summary>Encrypts passwords with Windows DPAPI (current user).</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DumpSQL/secrets/v1");

    public string? Protect(string plain)
    {
        if (AppPaths.IsPortable) return new PlainSecretProtector().Protect(plain);
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
        return "dpapi:" + Convert.ToBase64String(data);
    }

    public string? Unprotect(string protectedText)
    {
        if (protectedText.StartsWith("plain:", StringComparison.Ordinal)) return new PlainSecretProtector().Unprotect(protectedText);
        if (!protectedText.StartsWith("dpapi:", StringComparison.Ordinal)) return null;
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(protectedText[6..]), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (CryptographicException)
        {
            return null; // other user / other computer
        }
    }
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
    public WindowPlacement? MainWindow { get; set; }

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
