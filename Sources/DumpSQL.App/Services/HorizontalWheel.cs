using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DumpSQL.App.Services;

/// <summary>Shift + mouse wheel scrolls sideways, in every window (data grids, query editor, lists).</summary>
public static class HorizontalWheel
{
    public static void Register() =>
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnPreviewMouseWheel));

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || (Keyboard.Modifiers & ModifierKeys.Shift) == 0 || e.Delta == 0) return;
        var sv = InnermostScrollable(e.OriginalSource as DependencyObject);
        if (sv == null) return;
        // three lines per wheel notch, like vertical scrolling
        var lines = Math.Max(1, Math.Abs(e.Delta) / Mouse.MouseWheelDeltaForOneLine) * 3;
        for (var i = 0; i < lines; i++)
        {
            if (e.Delta > 0) sv.LineLeft();
            else sv.LineRight();
        }
        e.Handled = true;
    }

    /// <summary>The nearest ScrollViewer around the mouse that can actually scroll sideways.</summary>
    private static ScrollViewer? InnermostScrollable(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ScrollViewer { ScrollableWidth: > 0 } sv) return sv;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
