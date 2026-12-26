using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using DumpSQL.App.Services;
using DumpSQL.App.ViewModels;

namespace DumpSQL.App.Views;

public partial class UserManagerWindow : Window
{
    private readonly UserManagerViewModel _vm;
    private bool _syncing;
    private bool _closeConfirmed;

    public UserManagerWindow(UserManagerViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        if (!vm.HasHosts) HostColumn.Visibility = Visibility.Collapsed;
        KindColumn.Header = vm.KindHeader;
        vm.PasswordsCleared += () =>
        {
            _syncing = true;
            PasswordBox1.Clear();
            PasswordBox2.Clear();
            _syncing = false;
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UserManagerViewModel.SelectedUser)) ShowSelection();
        };
        // the list's width as the user dragged it last time
        if (AppSettings.Current.UserManagerListWidth is { } w && w > 100 && w < 2000) ListColumn.Width = new GridLength(w);
        Loaded += async (_, _) => await vm.LoadAsync();
        Closed += (_, _) =>
        {
            var width = Math.Round(ListColumn.ActualWidth);
            if (width > 0 && width != AppSettings.Current.UserManagerListWidth)
            {
                AppSettings.Current.UserManagerListWidth = width;
                AppSettings.Current.Save();
            }
        };
    }

    private void ShowSelection()
    {
        _syncing = true;
        UserList.SelectedItem = _vm.SelectedUser;
        if (_vm.SelectedUser != null) UserList.ScrollIntoView(_vm.SelectedUser);
        _syncing = false;
    }

    private async void UserList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        var target = UserList.SelectedItem as UserItem;
        if (target == _vm.SelectedUser) return;
        if (_vm.IsDirty)
        {
            ShowSelection(); // stay on the edited account until the question is answered
            if (!await _vm.ConfirmLeaveAsync()) return;
            target = _vm.Find(target);
        }
        _vm.SelectedUser = target;
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _vm.Password = PasswordBox1.Password;
        _vm.RepeatPassword = PasswordBox2.Password;
        _vm.MarkDirty();
    }

    private static PrivilegeScopeItem? ScopeOf(object sender) => (sender as FrameworkElement)?.DataContext as PrivilegeScopeItem;

    private void ScopeAll_Click(object sender, RoutedEventArgs e) { if (ScopeOf(sender) is { } s) s.Checked = true; }

    private void ScopeNone_Click(object sender, RoutedEventArgs e) { if (ScopeOf(sender) is { } s) s.Checked = false; }

    private void ScopeRemove_Click(object sender, RoutedEventArgs e) => _vm.RemoveScopeCommand.Execute(ScopeOf(sender));

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || !_vm.IsDirty) return;
        e.Cancel = true;
        if (!await _vm.ConfirmLeaveAsync()) return;
        _closeConfirmed = true;
        Close();
    }
}
