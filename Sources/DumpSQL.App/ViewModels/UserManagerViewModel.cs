using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DumpSQL.Core.Engine;
using DumpSQL.Core.Models;
using DumpSQL.Core.Providers;

namespace DumpSQL.App.ViewModels;

/// <summary>An account in the list on the left.</summary>
public sealed partial class UserItem : ObservableObject
{
    public UserItem(DbUserAccount? account, string name, string host, string kind)
    {
        Account = account;
        _name = name;
        _host = host;
        Kind = kind;
    }

    /// <summary>The account on the server (null: added here and not saved yet).</summary>
    public DbUserAccount? Account { get; set; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _host;
    public string Kind { get; set; }
    public bool IsNew => Account == null;
    public string DisplayName => string.IsNullOrEmpty(Name) ? "(unnamed)" : Name;
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DisplayName));
}

/// <summary>A privilege check box in the tree.</summary>
public sealed partial class PrivilegeItem(PrivilegeScopeItem parent, string name, bool granted) : ObservableObject
{
    public PrivilegeScopeItem Parent { get; } = parent;
    public string Name { get; } = name;
    [ObservableProperty] private bool _isChecked = granted;

    partial void OnIsCheckedChanged(bool value) => Parent.ChildChanged();
}

/// <summary>"Global privileges", "Database: x" or "Table: x.y" with its privileges.</summary>
public sealed partial class PrivilegeScopeItem : ObservableObject
{
    private bool _bulk;
    private readonly Action _changed;

    public PrivilegeScopeItem(PrivilegeScope scope, IEnumerable<string> available, Action changed)
    {
        Scope = scope;
        _changed = changed;
        foreach (var p in available.Union(scope.Privileges, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal))
            Items.Add(new PrivilegeItem(this, p, scope.Privileges.Contains(p)));
        _isExpanded = scope.Level != PrivilegeLevel.Global && scope.Privileges.Count > 0;
    }

    public PrivilegeScope Scope { get; }
    public string Header => Scope.DisplayName;
    public ObservableCollection<PrivilegeItem> Items { get; } = [];
    [ObservableProperty] private bool _isExpanded;

    public int GrantedCount => Items.Count(i => i.IsChecked);
    public string CountText => $"{GrantedCount} of {Items.Count}";

    /// <summary>Tri-state: all, none or some of the privileges.</summary>
    public bool? Checked
    {
        get => GrantedCount == 0 ? false : GrantedCount == Items.Count ? true : null;
        set
        {
            var on = value ?? false;
            _bulk = true;
            foreach (var i in Items) i.IsChecked = on;
            _bulk = false;
            ChildChanged();
        }
    }

    internal void ChildChanged()
    {
        if (_bulk) return;
        OnPropertyChanged(nameof(Checked));
        OnPropertyChanged(nameof(GrantedCount));
        OnPropertyChanged(nameof(CountText));
        _changed();
    }

    /// <summary>The scope as edited.</summary>
    public PrivilegeScope ToScope()
    {
        var s = new PrivilegeScope(Scope.Level, Scope.Database, Scope.Table) { DatabaseUser = Scope.DatabaseUser };
        s.Privileges.UnionWith(Items.Where(i => i.IsChecked).Select(i => i.Name));
        return s;
    }
}

/// <summary>Tools → User manager: accounts and their privileges, like HeidiSQL's user manager.</summary>
public sealed partial class UserManagerViewModel : ObservableObject
{
    private readonly SessionNode _session;
    private PrivilegeCatalog? _catalog;
    private List<PrivilegeScope> _loadedScopes = [];
    private bool _loading;

    public UserManagerViewModel(SessionNode session)
    {
        _session = session;
        Kind = session.Profile.Kind;
        UsersView = CollectionViewSource.GetDefaultView(Users);
        UsersView.Filter = o => o is UserItem u && (string.IsNullOrWhiteSpace(Filter)
            || u.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase) || u.Host.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public DbKind Kind { get; }
    public string Title => $"User manager - {_session.Name}";
    public bool HasHosts => UserAdmin.HasHosts(Kind);
    public bool HasTableLevel => UserAdmin.HasTableLevel(Kind);
    public string KindHeader => HasHosts ? "Plugin" : "Type";
    public string PrivilegesHint => HasHosts
        ? "Tick what the account may do: everywhere (global), in a database, or in one table."
        : "Global: server roles of the login. Database: the login's user there and its database roles (no roles: it can only connect).";
    public IReadOnlyList<string> HostChoices { get; } = ["localhost", "%", "127.0.0.1", "::1"];

    public ObservableCollection<UserItem> Users { get; } = [];
    public ICollectionView UsersView { get; }
    public ObservableCollection<PrivilegeScopeItem> Scopes { get; } = [];
    public ObservableCollection<string> Databases { get; } = [];
    public ObservableCollection<string> Tables { get; } = [];

    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private UserItem? _selectedUser;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editHost = "localhost";
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private string? _newObjectDatabase;
    [ObservableProperty] private string? _newObjectTable;

    /// <summary>The password boxes (not bindable in WPF; the window passes them in).</summary>
    public string Password { get; set; } = "";
    public string RepeatPassword { get; set; } = "";

    /// <summary>The window clears its password boxes.</summary>
    public event Action? PasswordsCleared;

    public bool HasSelection => SelectedUser != null;
    public string PasswordHint => SelectedUser is { IsNew: false } ? "Leave empty to keep the current password." : "";

    partial void OnFilterChanged(string value) => UsersView.Refresh();

    partial void OnIsBusyChanged(bool value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        CloneCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        AddObjectCommand.NotifyCanExecuteChanged();
    }
    partial void OnEditNameChanged(string value) { if (!_loading) { MarkDirty(); if (SelectedUser is { IsNew: true } u) u.Name = value; } }
    partial void OnEditHostChanged(string value) { if (!_loading) { MarkDirty(); if (SelectedUser is { IsNew: true } u) u.Host = value; } }

    public void MarkDirty()
    {
        if (_loading) return;
        IsDirty = true;
        SaveCommand.NotifyCanExecuteChanged();
        DiscardCommand.NotifyCanExecuteChanged();
    }

    private void SetStatus(string text, bool error = false)
    {
        Status = text;
        StatusIsError = error;
    }

    private void Log(string sql) => _session.Owner.AddLog(JobLogLevel.Info, sql);

    private Task<T> Run<T>(Func<DbSession, Task<T>> action) => _session.RunAsync(action);

    public async Task LoadAsync(string? select = null, string? selectHost = null)
    {
        IsBusy = true;
        try
        {
            _catalog ??= await Run(s => UserAdmin.GetCatalogAsync(s, CancellationToken.None));
            var users = await Run(s => UserAdmin.ListAsync(s, CancellationToken.None));
            if (Databases.Count == 0)
            {
                var dbs = await Run(s => s.Provider.GetDatabasesAsync(s.Connection, CancellationToken.None));
                foreach (var d in dbs) Databases.Add(d);
            }
            Users.Clear();
            foreach (var u in users) Users.Add(new UserItem(u, u.Name, u.Host, u.Kind));
            SetStatus($"{users.Count} accounts");
            SelectedUser = Users.FirstOrDefault(u => u.Name == select && (selectHost == null || u.Host == selectHost)) ?? Users.FirstOrDefault();
        }
        catch (Exception ex)
        {
            SetStatus("Cannot read the accounts: " + ex.Message + (HasHosts ? " (the login needs read access to mysql.user)" : ""), true);
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Before another account is shown (or the window closes): unsaved changes are saved, dropped or kept (false:
    /// stay on this account).
    /// </summary>
    public async Task<bool> ConfirmLeaveAsync()
    {
        if (!IsDirty || SelectedUser is not { } u) return true;
        var name = string.IsNullOrWhiteSpace(EditName) ? "the new account" : EditName.Trim();
        var answer = System.Windows.MessageBox.Show($"Save the changes to {name}?", "DumpSQL",
            System.Windows.MessageBoxButton.YesNoCancel, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Cancel) return false;
        if (answer == System.Windows.MessageBoxResult.Yes) return await Save();
        if (u.IsNew) Users.Remove(u);
        IsDirty = false;
        return true;
    }

    /// <summary>The same account after the list was reloaded.</summary>
    public UserItem? Find(UserItem? item) =>
        item == null ? null : Users.Contains(item) ? item : Users.FirstOrDefault(u => !u.IsNew && u.Name == item.Name && u.Host == item.Host);

    partial void OnSelectedUserChanged(UserItem? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(PasswordHint));
        CloneCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        AddObjectCommand.NotifyCanExecuteChanged();
        _ = ShowUserAsync(value);
    }

    private async Task ShowUserAsync(UserItem? user, List<PrivilegeScope>? scopes = null)
    {
        _loading = true;
        try
        {
            Scopes.Clear();
            Password = RepeatPassword = "";
            PasswordsCleared?.Invoke();
            EditName = user?.Name ?? "";
            EditHost = user?.Host ?? "";
            if (user == null) { _loadedScopes = []; return; }
            if (scopes == null)
            {
                if (user.Account == null) scopes = [new PrivilegeScope(PrivilegeLevel.Global)];
                else
                {
                    IsBusy = true;
                    try { scopes = await Run(s => UserAdmin.GetPrivilegesAsync(s, user.Account, CancellationToken.None)); }
                    catch (Exception ex)
                    {
                        SetStatus("Cannot read the privileges: " + ex.Message, true);
                        scopes = [];
                    }
                    finally { IsBusy = false; }
                }
                if (SelectedUser != user) return; // another account was clicked meanwhile
                _loadedScopes = user.Account == null ? [] : scopes;
            }
            foreach (var sc in scopes) Scopes.Add(new PrivilegeScopeItem(sc, _catalog?.For(sc.Level) ?? [], MarkDirty));
        }
        finally
        {
            _loading = false;
            IsDirty = user?.IsNew == true;
            SaveCommand.NotifyCanExecuteChanged();
            DiscardCommand.NotifyCanExecuteChanged();
        }
    }

    // ---- commands -------------------------------------------------------------------

    [RelayCommand]
    private async Task Add()
    {
        if (!await ConfirmLeaveAsync()) return;
        var u = new UserItem(null, "", HasHosts ? "localhost" : "", HasHosts ? "" : "SQL Server login");
        Users.Add(u);
        SelectedUser = u;
        SetStatus("Enter a name and a password, tick the privileges, then Save.");
    }

    private bool CanUseSelected() => SelectedUser != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanUseSelected))]
    private async Task Clone()
    {
        if (SelectedUser is not { } from) return;
        var scopes = Scopes.Select(s => { var c = s.ToScope(); c.DatabaseUser = null; return c; }).ToList();
        if (!await ConfirmLeaveAsync()) return;
        var u = new UserItem(null, from.Name + "_copy", from.Host, from.Kind);
        Users.Add(u);
        SelectedUser = u; // shows it with empty global privileges first …
        await ShowUserAsync(u, scopes); // … then the copied ones
        SetStatus($"A copy of {from.Name} with the same privileges: enter a name and a password, then Save.");
    }

    [RelayCommand(CanExecute = nameof(CanUseSelected))]
    private async Task Delete()
    {
        if (SelectedUser is not { } u) return;
        if (u.Account == null)
        {
            Users.Remove(u);
            SelectedUser = Users.FirstOrDefault();
            return;
        }
        if (System.Windows.MessageBox.Show($"Delete the account {Describe(u.Account)}?\n\nIt can no longer log in. This cannot be undone.", "DumpSQL",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes) return;
        IsBusy = true;
        try
        {
            var scopes = _loadedScopes;
            await Run(async s => { await UserAdmin.DropAsync(s, u.Account, scopes, Log, CancellationToken.None); return true; });
            IsDirty = false;
            Users.Remove(u);
            SelectedUser = Users.FirstOrDefault();
            SetStatus($"Deleted {Describe(u.Account)}");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
        finally { IsBusy = false; }
    }

    private string Describe(DbUserAccount a) => HasHosts ? $"'{a.Name}'@'{a.Host}'" : a.Name;

    private bool CanSave() => SelectedUser != null && IsDirty && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    public async Task<bool> Save()
    {
        if (SelectedUser is not { } u) return true;
        if (Password != RepeatPassword) { SetStatus("The two passwords are not the same.", true); return false; }
        if (string.IsNullOrWhiteSpace(EditName)) { SetStatus("Enter a user name.", true); return false; }
        var change = new UserChange
        {
            Original = u.Account,
            OriginalScopes = _loadedScopes,
            Name = EditName.Trim(),
            Host = HasHosts ? (string.IsNullOrWhiteSpace(EditHost) ? "%" : EditHost.Trim()) : "",
            Password = u.IsNew || Password.Length > 0 ? Password : null,
            // an empty table scope that was only added here is nothing to save
            Scopes = Scopes.Select(s => s.ToScope()).ToList()
        };
        List<string> sql;
        try { sql = UserAdmin.Script(Kind, change); }
        catch (InvalidOperationException ex) { SetStatus(ex.Message, true); return false; }

        IsBusy = true;
        try
        {
            await Run(async s => { await UserAdmin.SaveAsync(s, sql, Log, CancellationToken.None); return true; });
            IsDirty = false;
            SetStatus(sql.Count == 0 ? "Nothing to change." : $"Saved {change.Name}: {sql.Count} statement{(sql.Count == 1 ? "" : "s")} (see the log).");
            IsBusy = false;
            await LoadAsync(change.Name, change.Host);
            return true;
        }
        catch (Exception ex)
        {
            SetStatus("Not saved: " + ex.Message, true);
            return false;
        }
        finally
        {
            IsBusy = false;
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanDiscard() => SelectedUser != null && IsDirty;

    [RelayCommand(CanExecute = nameof(CanDiscard))]
    public void Discard()
    {
        if (SelectedUser is not { } u) return;
        if (u.IsNew)
        {
            Users.Remove(u);
            IsDirty = false;
            SelectedUser = Users.FirstOrDefault();
            return;
        }
        u.Name = u.Account!.Name;
        u.Host = u.Account.Host;
        _ = ShowUserAsync(u, _loadedScopes.Select(s => s.Clone()).ToList());
        SetStatus("Changes discarded.");
    }

    partial void OnNewObjectDatabaseChanged(string? value)
    {
        Tables.Clear();
        NewObjectTable = null;
        if (value == null || !HasTableLevel) return;
        _ = LoadTablesAsync(value);
    }

    private async Task LoadTablesAsync(string database)
    {
        try
        {
            var tables = await Run(s => s.Provider.GetTablesAsync(s.Connection, database, CancellationToken.None));
            if (NewObjectDatabase != database) return;
            Tables.Add("(whole database)");
            foreach (var t in tables) Tables.Add(t.Name);
            NewObjectTable = Tables[0];
        }
        catch (Exception) { /* the database alone can still be added */ }
    }

    [RelayCommand(CanExecute = nameof(CanUseSelected))]
    private void AddObject()
    {
        if (NewObjectDatabase is not { } db) { SetStatus("Choose a database first.", true); return; }
        var table = NewObjectTable is { } t && t != "(whole database)" ? t : null;
        var scope = table == null
            ? new PrivilegeScope(PrivilegeLevel.Database, HasHosts ? UserAdmin.EscapePattern(db) : db)
            : new PrivilegeScope(PrivilegeLevel.Table, db, table);
        var existing = Scopes.FirstOrDefault(s => s.Scope.Key == scope.Key);
        if (existing == null)
        {
            existing = new PrivilegeScopeItem(scope, _catalog?.For(scope.Level) ?? [], MarkDirty);
            Scopes.Add(existing);
            MarkDirty();
            if (!HasHosts) SetStatus($"Saving gives the login a user in {db}; tick its database roles.");
        }
        existing.IsExpanded = true;
    }

    /// <summary>Right-click → Remove: on MySQL all its privileges are revoked; on SQL Server the login's user is dropped from that database.</summary>
    [RelayCommand]
    private void RemoveScope(PrivilegeScopeItem? item)
    {
        if (item == null || item.Scope.Level == PrivilegeLevel.Global) return;
        Scopes.Remove(item);
        MarkDirty();
    }
}
