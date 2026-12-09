namespace DumpSQL.Core.Models;

/// <summary>Encrypts secrets (passwords) before they are written to disk.</summary>
public interface ISecretProtector
{
    /// <summary>Returns protected text, or null when secrets must not be persisted.</summary>
    string? Protect(string plain);

    /// <summary>Returns the plain secret, or null when it cannot be decrypted (e.g. on another machine).</summary>
    string? Unprotect(string protectedText);
}

/// <summary>Default protector: never writes secrets to disk.</summary>
public sealed class NullSecretProtector : ISecretProtector
{
    public string? Protect(string plain) => null;
    public string? Unprotect(string protectedText) => null;
}

/// <summary>Stores secrets base64 encoded (NOT encrypted). For tests and portable mode only.</summary>
public sealed class PlainSecretProtector : ISecretProtector
{
    public string? Protect(string plain) => "plain:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plain));

    public string? Unprotect(string protectedText) =>
        protectedText.StartsWith("plain:", StringComparison.Ordinal)
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[6..]))
            : null;
}

public static class SecretProtection
{
    public static ISecretProtector Current { get; set; } = new NullSecretProtector();

    internal static string? Protect(string? plain, bool allowed = true) =>
        !allowed || string.IsNullOrEmpty(plain) ? null : Current.Protect(plain);

    internal static string Unprotect(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try { return Current.Unprotect(text) ?? ""; }
        catch { return ""; }
    }
}
