using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DumpSQL.App.Services;

/// <summary>
/// Keeps every window inside the visible work area (small / low resolution screens,
/// high DPI scaling, taskbar), so title bars and buttons are never off screen.
/// </summary>
public static partial class WindowFitter
{
    public static void Register() =>
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            var w = (Window)s;
            Fit(w);
            if (w.SizeToContent != SizeToContent.Manual) w.ContentRendered += FixAutoSize;
        }));

    /// <summary>
    /// WPF sizes an auto-sized (SizeToContent) window before Windows has settled its frame, which leaves empty
    /// strips on the right and bottom edges (most visible with ResizeMode=NoResize). Measuring again once the
    /// content is shown removes them.
    /// </summary>
    private static void FixAutoSize(object? sender, EventArgs e)
    {
        var w = (Window)sender!;
        w.ContentRendered -= FixAutoSize;
        var mode = w.SizeToContent;
        w.SizeToContent = SizeToContent.Manual;
        w.SizeToContent = mode;
        w.InvalidateMeasure();
    }

    public static Rect WorkArea => SystemParameters.WorkArea;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint hwnd, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    /// <summary>Work area (in WPF units) of the monitor showing the window or its owner.</summary>
    public static Rect WorkAreaFor(Window w)
    {
        try
        {
            var source = (Window?)w.Owner ?? w;
            var hwnd = new WindowInteropHelper(source).Handle;
            if (hwnd == 0) hwnd = new WindowInteropHelper(w).Handle;
            var ps = PresentationSource.FromVisual(w) ?? PresentationSource.FromVisual(source);
            if (hwnd == 0 || ps?.CompositionTarget == null) return WorkArea;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* nearest */), ref info)) return WorkArea;
            var m = ps.CompositionTarget.TransformFromDevice;
            var tl = m.Transform(new Point(info.Work.Left, info.Work.Top));
            var br = m.Transform(new Point(info.Work.Right, info.Work.Bottom));
            return new Rect(tl, br);
        }
        catch
        {
            return WorkArea;
        }
    }

    /// <summary>Limits a window's size to the work area and moves it fully on screen.</summary>
    public static void Fit(Window w)
    {
        if (w.WindowState == WindowState.Maximized) return;
        var wa = WorkAreaFor(w);
        if (w.SizeToContent != SizeToContent.Manual)
        {
            // auto-sized dialogs: never grow beyond the screen (content scrolls instead); a small gap
            // above and below keeps tall dialogs from filling small screens edge to edge
            w.MaxWidth = Math.Min(w.MaxWidth, wa.Width);
            w.MaxHeight = Math.Min(w.MaxHeight, wa.Height < 900 ? wa.Height * 0.92 : wa.Height);
        }
        if (w.MinWidth > wa.Width) w.MinWidth = 0;
        if (w.MinHeight > wa.Height) w.MinHeight = 0;
        if (!double.IsNaN(w.Width) && w.Width > wa.Width) w.Width = wa.Width;
        if (!double.IsNaN(w.Height) && w.Height > wa.Height) w.Height = wa.Height;
        w.UpdateLayout();

        var width = Math.Min(w.ActualWidth, wa.Width);
        var height = Math.Min(w.ActualHeight, wa.Height);
        if (w.Owner != null && w.WindowStartupLocation == WindowStartupLocation.CenterOwner && w.Owner.WindowState != WindowState.Minimized)
        {
            // Center on the owner, then clamp.
            var ownerLeft = w.Owner.WindowState == WindowState.Maximized ? wa.Left : w.Owner.Left;
            var ownerTop = w.Owner.WindowState == WindowState.Maximized ? wa.Top : w.Owner.Top;
            var ownerWidth = w.Owner.WindowState == WindowState.Maximized ? wa.Width : w.Owner.ActualWidth;
            var ownerHeight = w.Owner.WindowState == WindowState.Maximized ? wa.Height : w.Owner.ActualHeight;
            w.Left = ownerLeft + (ownerWidth - width) / 2;
            w.Top = ownerTop + (ownerHeight - height) / 2;
        }
        if (double.IsNaN(w.Left) || double.IsNaN(w.Top)) return;
        w.Left = Math.Max(wa.Left, Math.Min(w.Left, wa.Right - width));
        w.Top = Math.Max(wa.Top, Math.Min(w.Top, wa.Bottom - height));
    }

    /// <summary>Initial size of the main window: restore the saved placement, maximize on small screens.</summary>
    public static void PlaceMainWindow(Window w)
    {
        var wa = WorkArea;
        var s = AppSettings.Current;
        var virtualScreen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (s.MainWindow is { Width: > 200, Height: > 150 } p && virtualScreen.Contains(new Point(p.Left + 50, p.Top + 20)))
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = p.Left;
            w.Top = p.Top;
            w.Width = Math.Min(p.Width, virtualScreen.Width);
            w.Height = Math.Min(p.Height, virtualScreen.Height);
            if (p.Maximized) w.WindowState = WindowState.Maximized;
            return;
        }
        // First start: 90% of the screen, maximized when the screen is small.
        if (wa.Width < 1400 || wa.Height < 860)
        {
            w.WindowState = WindowState.Maximized;
        }
        else
        {
            w.Width = Math.Min(1400, wa.Width * 0.9);
            w.Height = Math.Min(900, wa.Height * 0.9);
        }
    }

    public static void SaveMainWindow(Window w)
    {
        var b = w.WindowState == WindowState.Normal ? new Rect(w.Left, w.Top, w.ActualWidth, w.ActualHeight) : w.RestoreBounds;
        AppSettings.Current.MainWindow = new WindowPlacement
        {
            Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height,
            Maximized = w.WindowState == WindowState.Maximized
        };
        try { AppSettings.Current.Save(); } catch { }
    }
}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}
