using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DumpSQL.App.Services;

/// <summary>Application wide look: text size (View menu, Ctrl +/-) and the DumpSQL icon on every window.</summary>
public static class UiTheme
{
    public const double DefaultFontSize = 14;
    public const double MinFontSize = 11;
    public const double MaxFontSize = 22;

    private static ImageSource? _icon;

    public static double FontSize { get; private set; } = DefaultFontSize;

    public static void Register()
    {
        SetFontSize(AppSettings.Current.UiFontSize, save: false);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            var w = (Window)s;
            if (w.Icon == null) w.Icon = AppIcon;
        }));
    }

    public static ImageSource? AppIcon
    {
        get
        {
            if (_icon != null) return _icon;
            try
            {
                var frame = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/DumpSQL.ico", UriKind.Absolute));
                frame.Freeze();
                _icon = frame;
            }
            catch (Exception) { /* window keeps the default icon */ }
            return _icon;
        }
    }

    public static void SetFontSize(double size, bool save = true)
    {
        if (size <= 0 || double.IsNaN(size)) size = DefaultFontSize;
        size = Math.Clamp(Math.Round(size), MinFontSize, MaxFontSize);
        FontSize = size;
        var r = Application.Current.Resources;
        r["AppFontSize"] = size;
        r["AppSmallFontSize"] = Math.Max(MinFontSize - 1, size - 2);
        r["AppLargeFontSize"] = size + 3;
        r["AppCodeFontSize"] = size;
        r["AppMenuIconSize"] = Math.Round(size + 2);
        if (!save) return;
        AppSettings.Current.UiFontSize = size;
        AppSettings.Current.Save();
    }

    public static void ChangeFontSize(int delta) => SetFontSize(delta == 0 ? DefaultFontSize : FontSize + delta);
}
