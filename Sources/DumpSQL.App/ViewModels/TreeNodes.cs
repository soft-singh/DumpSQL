using System.Collections.ObjectModel;
using System.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.App.ViewModels;

public abstract partial class TreeNode : ObservableObject
{
    protected TreeNode(TreeNode? parent)
    {
        Parent = parent;
    }

    public TreeNode? Parent { get; }

    public ObservableCollection<TreeNode> Children { get; } = [];

    public abstract string Name { get; }

    /// <summary>Key of the vector icon (Themes/Icons.xaml, without the "Icon." prefix).</summary>
    public virtual string? IconKey => null;

    public virtual System.Windows.Media.Geometry? Icon =>
        IconKey != null ? System.Windows.Application.Current?.TryFindResource("Icon." + IconKey) as System.Windows.Media.Geometry : null;

    public virtual Brush GlyphBrush => Brushes.Gray;

    protected static Brush Rgb(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public virtual string? Detail => null;

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLoading;

    protected bool Loaded { get; set; }

    public SessionNode Session => this as SessionNode ?? Parent!.Session;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !Loaded) _ = LoadChildrenAsync(false);
    }

    protected void AddPlaceholder() => Children.Add(new PlaceholderNode(this));

    public async Task LoadChildrenAsync(bool force)
    {
        if (IsLoading || (Loaded && !force)) return;
        IsLoading = true;
        try
        {
            var items = await FetchChildrenAsync();
            Children.Clear();
            foreach (var c in items) Children.Add(c);
            Loaded = true;
        }
        catch (Exception ex)
        {
            Session.Owner.AddLog(Core.Engine.JobLogLevel.Error, $"{Name}: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    protected virtual Task<IReadOnlyList<TreeNode>> FetchChildrenAsync() => Task.FromResult<IReadOnlyList<TreeNode>>([]);
}

public sealed class PlaceholderNode(TreeNode parent) : TreeNode(parent)
{
    public override string Name => "Loading…";
}

/// <summary>A connected server (or SQLite file).</summary>
public sealed class SessionNode : TreeNode
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DbSession? _db;

    public SessionNode(MainViewModel owner, ConnectionProfile profile) : base(null)
    {
        Owner = owner;
        Profile = profile;
        AddPlaceholder();
    }

    public MainViewModel Owner { get; }

    public ConnectionProfile Profile { get; }

    public IDbProvider Provider => DbProviders.Get(Profile.Kind);

    public string ServerVersion { get; private set; } = "";

    public override string Name => Profile.Name;


    public override System.Windows.Media.Geometry? Icon => Services.EngineIcons.Icon(Profile.Kind);

    public override Brush GlyphBrush => Services.EngineIcons.Brush(Profile.Kind);

    public override string? Detail => Profile.Kind == DbKind.Sqlite ? System.IO.Path.GetFileName(Profile.FilePath) : Profile.Host;

    public async Task ConnectAsync(CancellationToken ct)
    {
        _db = await ConnectionFactory.OpenAsync(Profile, null, ct);
        ServerVersion = await _db.Provider.GetServerVersionAsync(_db.Connection, ct);
    }

    /// <summary>Runs an operation on the session's connection (serialized; reconnects when needed).</summary>
    public async Task<T> RunAsync<T>(Func<DbSession, Task<T>> action, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_db == null || _db.Connection.State != ConnectionState.Open)
            {
                if (_db != null) await _db.DisposeAsync();
                _db = await ConnectionFactory.OpenAsync(Profile, null, ct);
            }
            return await action(_db);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (_db != null) await _db.DisposeAsync();
            _db = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    protected override async Task<IReadOnlyList<TreeNode>> FetchChildrenAsync()
    {
        var dbs = await RunAsync(s => s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None));
        if (!string.IsNullOrEmpty(Profile.Database) && dbs.Contains(Profile.Database))
            dbs = [Profile.Database, .. dbs.Where(d => d != Profile.Database)];
        return dbs.Select(d => (TreeNode)new DatabaseNode(this, d)).ToList();
    }
}

public sealed class DatabaseNode : TreeNode
{
    public DatabaseNode(SessionNode parent, string name) : base(parent)
    {
        DatabaseName = name;
        AddPlaceholder();
    }

    public string DatabaseName { get; }

    public List<TableInfo> Tables { get; private set; } = [];

    public override string Name => DatabaseName;

    public override string IconKey => "Database";

    public override Brush GlyphBrush => DatabaseBrush;

    /// <summary>The colourful database icon (App.xaml), the same everywhere.</summary>
    public static Brush DatabaseBrush =>
        System.Windows.Application.Current?.TryFindResource("DatabaseBrush") as Brush ?? Rgb(0x25, 0x63, 0xEB);

    protected override async Task<IReadOnlyList<TreeNode>> FetchChildrenAsync()
    {
        var (tables, objects) = await Session.RunAsync(async s =>
        {
            var t = await s.Provider.GetTablesAsync(s.Connection, DatabaseName, CancellationToken.None);
            List<DbObjectInfo> o;
            try { o = await s.Provider.GetObjectsAsync(s.Connection, DatabaseName, false, CancellationToken.None); }
            catch { o = []; }
            return (t, o);
        });
        Tables = tables;
        var list = new List<TreeNode>();
        list.AddRange(tables.Where(t => !t.IsView).Select(t => new TableNode(this, t)));
        list.AddRange(tables.Where(t => t.IsView).Select(t => new TableNode(this, t)));
        list.AddRange(objects.Where(o => o.Type != "VIEW").Select(o => new ObjectNode(this, o)));
        return list;
    }
}

public sealed class TableNode(DatabaseNode parent, TableInfo table) : TreeNode(parent)
{
    public TableInfo Table { get; } = table;

    public DatabaseNode Database => (DatabaseNode)Parent!;

    public override string Name => Table.DisplayName;

    public override string IconKey => Table.IsView ? "View" : "Table";

    public override Brush GlyphBrush => Table.IsView ? Rgb(0x7C, 0x3A, 0xED) : Rgb(0x08, 0x91, 0xB2);

    public override string? Detail => Table.RowCount is { } r ? r.ToString("N0") : null;
}

public sealed class ObjectNode(DatabaseNode parent, DbObjectInfo obj) : TreeNode(parent)
{
    public DbObjectInfo Object { get; } = obj;

    public DatabaseNode Database => (DatabaseNode)Parent!;

    public override string Name => Object.DisplayName;

    public override string IconKey => Object.Type switch { "TRIGGER" => "Trigger", "FUNCTION" => "Function", _ => "Procedure" };

    public override Brush GlyphBrush => Rgb(0xD9, 0x77, 0x06);

    public override string? Detail => Object.Type.ToLowerInvariant();
}
