using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DumpSQL.App.Controls;

/// <summary>
/// An icon for a menu item from one of the app's geometries: <c>ui:MenuIcon.Icon="{StaticResource Icon.Backup}"
/// ui:MenuIcon.Brush="#FF2563EB"</c>. Its size follows the text size (View → Larger / Smaller text).
/// </summary>
public static class MenuIcon
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(Geometry), typeof(MenuIcon),
        new PropertyMetadata(null, (d, _) => Update(d)));
    public static Geometry? GetIcon(DependencyObject o) => (Geometry?)o.GetValue(IconProperty);
    public static void SetIcon(DependencyObject o, Geometry? v) => o.SetValue(IconProperty, v);

    public static readonly DependencyProperty BrushProperty = DependencyProperty.RegisterAttached("Brush", typeof(Brush), typeof(MenuIcon),
        new PropertyMetadata(null, (d, _) => Update(d)));
    public static Brush? GetBrush(DependencyObject o) => (Brush?)o.GetValue(BrushProperty);
    public static void SetBrush(DependencyObject o, Brush? v) => o.SetValue(BrushProperty, v);

    private static readonly Brush DefaultBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)));

    private static void Update(DependencyObject d)
    {
        if (d is not MenuItem mi) return;
        if (GetIcon(mi) is not { } g) { mi.Icon = null; return; }
        mi.Icon = Make(g, GetBrush(mi));
    }

    /// <summary>Also for menus built in code.</summary>
    public static void Set(MenuItem mi, string geometryKey, Color? color = null)
    {
        if (Application.Current.TryFindResource(geometryKey) is Geometry g)
            mi.Icon = Make(g, color is { } c ? Freeze(new SolidColorBrush(c)) : null);
    }

    private static Path Make(Geometry g, Brush? brush)
    {
        var p = new Path { Data = g, Fill = brush ?? DefaultBrush, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        p.SetResourceReference(FrameworkElement.WidthProperty, "AppMenuIconSize");
        p.SetResourceReference(FrameworkElement.HeightProperty, "AppMenuIconSize");
        return p;
    }

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }
}
