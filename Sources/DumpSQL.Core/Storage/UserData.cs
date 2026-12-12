using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DumpSQL.Core.Models;

namespace DumpSQL.Core.Storage;

/// <summary>Where DumpSQL.exe and dsql.exe keep sessions, settings and jobs (shared by both).</summary>
public static class UserData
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

    public static string JobsDir
    {
        get
        {
            var d = Path.Combine(DataDir, "Jobs");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>The sessions saved in the session manager.</summary>
    public static List<ConnectionProfile> LoadProfiles()
    {
        try
        {
            return File.Exists(ProfilesFile)
                ? JsonSerializer.Deserialize<List<ConnectionProfile>>(File.ReadAllText(ProfilesFile), JsonOptions) ?? []
                : [];
        }
        catch
        {
            return [];
        }
    }
}

/// <summary>Encrypts passwords with Windows DPAPI (current user). In portable mode they are only Base64 encoded.</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DumpSQL/secrets/v1");

    public string? Protect(string plain)
    {
        if (UserData.IsPortable || !OperatingSystem.IsWindows()) return new PlainSecretProtector().Protect(plain);
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
        return "dpapi:" + Convert.ToBase64String(data);
    }

    public string? Unprotect(string protectedText)
    {
        if (protectedText.StartsWith("plain:", StringComparison.Ordinal)) return new PlainSecretProtector().Unprotect(protectedText);
        if (!protectedText.StartsWith("dpapi:", StringComparison.Ordinal) || !OperatingSystem.IsWindows()) return null;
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
