using DumpSQL.Core.Formats;

namespace DumpSQL.App.ViewModels;

/// <summary>Choices for the database statements at the start of a single SQL file.</summary>
public sealed record ScriptDatabaseChoice(ScriptDatabaseMode Mode, string Text)
{
    public static ScriptDatabaseChoice[] All { get; } =
    [
        new(ScriptDatabaseMode.CreateIfMissing, "Create if not exists, then USE it"),
        new(ScriptDatabaseMode.DropAndCreate, "Drop and create again, then USE it"),
        new(ScriptDatabaseMode.None, "No database statements")
    ];
}
