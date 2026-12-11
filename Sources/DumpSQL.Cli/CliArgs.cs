using System.Globalization;
using System.Text.Json;

namespace DumpSQL.Cli;

/// <summary>Command line: a command, positional values and --name value / --name=value / --flag options.</summary>
internal sealed class CliArgs
{
    /// <summary>Options that take no value.</summary>
    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "quiet", "help", "version", "no-data", "no-schema", "no-objects", "no-indexes", "no-foreign-keys",
        "keep-existing", "single-file", "keep-chunks", "create-database", "drop-database", "read-committed", "continue-on-error", "restart", "views"
    };

    public string? Command { get; private set; }
    public List<string> Positional { get; } = [];
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);

    public static CliArgs Parse(IReadOnlyList<string> args)
    {
        var a = new CliArgs();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
            {
                var name = arg[2..];
                string value;
                var eq = name.IndexOf('=');
                if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                else if (Flags.Contains(name)) value = "true";
                else if (i + 1 < args.Count) value = args[++i];
                else throw new UsageException($"--{name} needs a value.");
                a._options[name] = value;
            }
            else if (arg is "-h" or "-?" or "/?") a._options["help"] = "true";
            else if (arg == "-v") a._options["version"] = "true";
            else if (a.Command == null) a.Command = arg.ToLowerInvariant();
            else a.Positional.Add(arg);
        }
        return a;
    }

    /// <summary>
    /// A JSON request: {"command": "backup", "source": "...", "database": "...", "tables": ["a", "b"], "json": true}.
    /// Every property is an option of the command; true/false are flags, arrays become comma separated lists.
    /// </summary>
    public static CliArgs FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new UsageException("The request must be a JSON object.");
        var a = new CliArgs();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            var name = p.Name;
            if (name.Equals("command", StringComparison.OrdinalIgnoreCase)) { a.Command = p.Value.GetString()?.ToLowerInvariant(); continue; }
            if (name.Equals("args", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
            {
                a.Positional.AddRange(p.Value.EnumerateArray().Select(x => x.ToString()));
                continue;
            }
            switch (p.Value.ValueKind)
            {
                case JsonValueKind.True: a._options[name] = "true"; break;
                case JsonValueKind.False: break;
                case JsonValueKind.Null: break;
                case JsonValueKind.Array: a._options[name] = string.Join(",", p.Value.EnumerateArray().Select(x => x.ToString())); break;
                case JsonValueKind.String: a._options[name] = p.Value.GetString()!; break;
                default: a._options[name] = p.Value.GetRawText(); break;
            }
        }
        if (string.IsNullOrEmpty(a.Command)) throw new UsageException("The request has no \"command\".");
        return a;
    }

    public void Set(string name, string value) => _options[name] = value;

    public bool Has(string name) => _options.ContainsKey(name);

    public bool Flag(string name) => _options.TryGetValue(name, out var v) && v is not ("false" or "0" or "no");

    public string? Get(string name) => _options.TryGetValue(name, out var v) ? v : null;

    public string Require(string name, string what) => Get(name) is { Length: > 0 } v ? v : throw new UsageException($"--{name} is required ({what}).");

    public int? Int(string name)
    {
        var v = Get(name);
        if (v == null) return null;
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i >= 0 ? i : throw new UsageException($"--{name}: '{v}' is not a whole number.");
    }

    public double? Double(string name)
    {
        var v = Get(name);
        if (v == null) return null;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0 ? d : throw new UsageException($"--{name}: '{v}' is not a number.");
    }

    public T? Enum<T>(string name) where T : struct, System.Enum
    {
        var v = Get(name);
        if (v == null) return null;
        var norm = v.Replace("-", "").Replace("_", "");
        return System.Enum.TryParse<T>(norm, true, out var e) && System.Enum.IsDefined(e)
            ? e
            : throw new UsageException($"--{name}: '{v}' is not one of: {string.Join(", ", System.Enum.GetNames<T>().Select(n => n.ToLowerInvariant()))}.");
    }

    public List<string>? List(string name) =>
        Get(name) is { } v ? v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : null;

    /// <summary>Options that no command used (probably typing errors).</summary>
    public IEnumerable<string> Names => _options.Keys;
}

internal sealed class UsageException(string message) : Exception(message);
