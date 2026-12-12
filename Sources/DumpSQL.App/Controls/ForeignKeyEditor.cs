using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DumpSQL.Core.Providers;

namespace DumpSQL.App.Controls;

/// <summary>
/// Cell editor for a foreign key column: type a name or key, the matching rows of the referenced table are
/// searched on the server and listed as "Name (key)". Up / Down choose, Enter or a click takes the choice,
/// Esc cancels. Typing a key directly also works.
/// </summary>
public sealed class ForeignKeyEditor : Grid
{
    public delegate Task<IReadOnlyList<LookupItem>> SearchHandler(string? search, object? current, CancellationToken ct);

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(object), typeof(ForeignKeyEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    private readonly TextBox _box;
    private readonly Popup _popup;
    private readonly ListBox _list;
    private readonly TextBlock _status;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _cts;
    private bool _typed;
    private bool _picked;
    private bool _cancelled;
    private bool _applied;
    private bool _loading;
    private string? _resultsFor;

    public ForeignKeyEditor()
    {
        _box = new TextBox
        {
            BorderThickness = new Thickness(0),
            Padding = new Thickness(1, 0, 1, 0),
            Margin = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Type a name or key; Up / Down to choose, Enter to take it, Esc to cancel"
        };
        _list = new ListBox
        {
            BorderThickness = new Thickness(0),
            MaxHeight = 280,
            MinWidth = 260,
            Focusable = false,
            DisplayMemberPath = nameof(LookupItem.Text)
        };
        // keep the keyboard focus in the text box (focus moving into the popup would end the cell edit)
        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(FocusableProperty, false));
        _list.ItemContainerStyle = itemStyle;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.PreviewMouseLeftButtonUp += List_MouseUp;

        _status = new TextBlock { Margin = new Thickness(6, 3, 6, 3), Foreground = Brushes.DimGray, Visibility = Visibility.Collapsed };
        var panel = new DockPanel();
        DockPanel.SetDock(_status, Dock.Bottom);
        panel.Children.Add(_status);
        panel.Children.Add(_list);

        _popup = new Popup
        {
            PlacementTarget = _box,
            Placement = PlacementMode.Bottom,
            StaysOpen = true,
            AllowsTransparency = false,
            Child = new Border
            {
                Background = SystemColors.WindowBrush,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
                BorderThickness = new Thickness(1),
                Child = panel
            }
        };

        Children.Add(_box);
        Children.Add(_popup);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _ = RunSearchAsync(_box.Text);
        };
        _box.TextChanged += (_, _) =>
        {
            if (_loading) return;
            _typed = true;
            _picked = false;
            _timer.Stop();
            _timer.Start();
        };
        _box.PreviewKeyDown += Box_PreviewKeyDown;
        _box.LostKeyboardFocus += (_, _) =>
        {
            if (!_list.IsMouseOver) Apply(); // a click into the list is handled by List_MouseUp
        };
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            Apply();
            _popup.IsOpen = false;
            _timer.Stop();
            _cts?.Cancel();
        };
    }

    /// <summary>The cell value (bound to the row).</summary>
    public object? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public static readonly DependencyProperty SearchProperty =
        DependencyProperty.Register(nameof(Search), typeof(SearchHandler), typeof(ForeignKeyEditor));

    public static readonly DependencyProperty ValueTypeProperty =
        DependencyProperty.Register(nameof(ValueType), typeof(Type), typeof(ForeignKeyEditor), new PropertyMetadata(typeof(object)));

    /// <summary>Searches the referenced table.</summary>
    public SearchHandler? Search
    {
        get => (SearchHandler?)GetValue(SearchProperty);
        set => SetValue(SearchProperty, value);
    }

    /// <summary>Type of the grid column; picked keys are converted to it.</summary>
    public Type ValueType
    {
        get => (Type)GetValue(ValueTypeProperty);
        set => SetValue(ValueTypeProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        _box.Text = ToText(Value);
        _loading = false;
        _popup.MinWidth = Math.Max(ActualWidth, 260);
        _box.Focus();
        Keyboard.Focus(_box);
        _box.SelectAll();
        _popup.IsOpen = true;
        _ = RunSearchAsync(null);
    }

    private async Task RunSearchAsync(string? text)
    {
        if (Search == null) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        ShowStatus("Searching…");
        try
        {
            var items = await Search(string.IsNullOrWhiteSpace(text) ? null : text, Value, cts.Token);
            if (cts.IsCancellationRequested) return;
            _list.ItemsSource = items;
            _resultsFor = (text ?? "").Trim();
            LookupItem? select = null;
            if (_typed) select = items.FirstOrDefault();
            else
            {
                var current = ToText(Value);
                select = items.FirstOrDefault(i => i.KeyText == current);
            }
            _list.SelectedItem = select;
            if (select != null) _list.ScrollIntoView(select);
            ShowStatus(items.Count == 0 ? "No matching rows" : items.Count >= 500 ? "First 500 matches; type to narrow down" : null);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested) ShowStatus(ex.Message);
        }
    }

    private void ShowStatus(string? text)
    {
        _status.Text = text ?? "";
        _status.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Box_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
            case Key.Up:
            case Key.PageDown:
            case Key.PageUp:
                if (!_popup.IsOpen) _popup.IsOpen = true;
                Move(e.Key);
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.Tab:
                Apply(); // not handled: the grid then commits the cell as usual
                break;
            case Key.Escape:
                _cancelled = true;
                _popup.IsOpen = false;
                break;
        }
    }

    private void Move(Key key)
    {
        var count = _list.Items.Count;
        if (count == 0) return;
        var step = key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 10, _ => -10 };
        var index = _list.SelectedIndex < 0 ? (step > 0 ? 0 : count - 1) : Math.Clamp(_list.SelectedIndex + step, 0, count - 1);
        _list.SelectedIndex = index;
        _list.ScrollIntoView(_list.SelectedItem);
        _picked = true;
    }

    private void List_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem) d = VisualTreeHelper.GetParent(d);
        if (d is not ListBoxItem { DataContext: LookupItem item }) return;
        _list.SelectedItem = item;
        _picked = true;
        Apply();
        _popup.IsOpen = false;
        // end the cell edit like Enter would
        var p = (DependencyObject)this;
        while (p != null && p is not DataGrid) p = VisualTreeHelper.GetParent(p);
        (p as DataGrid)?.CommitEdit(DataGridEditingUnit.Cell, true);
        e.Handled = true;
    }

    /// <summary>Writes the choice (or the typed key) to <see cref="Value"/>; nothing when the user changed nothing.</summary>
    private void Apply()
    {
        if (_cancelled || _applied) return;
        var text = _box.Text.Trim();
        // after typing, the first match counts only once the list shows the results for the text typed
        if (_list.SelectedItem is LookupItem item && (_picked || _typed && text.Length > 0 && _resultsFor == text))
        {
            _applied = true;
            Value = Convert(item.Key);
            return;
        }
        if (!_typed) return;
        _applied = true;
        if (text.Length == 0)
        {
            Value = DBNull.Value;
            return;
        }
        try { Value = Convert(text); }
        catch { _applied = false; } // not a valid key: keep the old value
    }

    private object Convert(object key)
    {
        if (ValueType == typeof(object) || ValueType.IsInstanceOfType(key)) return key;
        if (ValueType == typeof(Guid)) return key is Guid g ? g : Guid.Parse(System.Convert.ToString(key, CultureInfo.InvariantCulture)!);
        return System.Convert.ChangeType(key, ValueType, CultureInfo.InvariantCulture);
    }

    private static string ToText(object? value) =>
        value is null or DBNull ? "" : System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
}
