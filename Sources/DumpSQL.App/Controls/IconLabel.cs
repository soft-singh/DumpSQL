using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DumpSQL.App.Controls;

/// <summary>A vector icon (Fluent UI geometry from Themes/Icons.xaml) followed by an optional text.</summary>
public sealed class IconLabel : StackPanel
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(Geometry), typeof(IconLabel),
        new PropertyMetadata(null, (d, _) => ((IconLabel)d).Update()));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(IconLabel),
        new PropertyMetadata(null, (d, _) => ((IconLabel)d).Update()));

    public static readonly DependencyProperty IconBrushProperty = DependencyProperty.Register(nameof(IconBrush), typeof(Brush), typeof(IconLabel),
        new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)), (d, _) => ((IconLabel)d).Update()));

    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(nameof(IconSize), typeof(double), typeof(IconLabel),
        new PropertyMetadata(18.0, (d, _) => ((IconLabel)d).Update()));

    private readonly Path _path = new() { Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, SnapsToDevicePixels = true };
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center };

    public IconLabel()
    {
        Orientation = Orientation.Horizontal;
        Children.Add(_path);
        Children.Add(_text);
        Update();
    }

    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public Brush IconBrush { get => (Brush)GetValue(IconBrushProperty); set => SetValue(IconBrushProperty, value); }
    public double IconSize { get => (double)GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }

    private void Update()
    {
        _path.Data = Icon;
        _path.Fill = IconBrush;
        _path.Width = _path.Height = IconSize;
        _path.Visibility = Icon == null ? Visibility.Collapsed : Visibility.Visible;
        _text.Text = Text;
        _text.Visibility = string.IsNullOrEmpty(Text) ? Visibility.Collapsed : Visibility.Visible;
        _text.Margin = new Thickness(Icon == null ? 0 : 6, 0, 0, 0);
    }
}
