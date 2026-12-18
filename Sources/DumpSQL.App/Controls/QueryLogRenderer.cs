using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Rendering;

namespace DumpSQL.App.Controls;

/// <summary>
/// Paints the result lines of the query message log across the whole width, like HeidiSQL:
/// green for the result of a statement, yellow for warnings, blue for notes, red for errors.
/// </summary>
public sealed class QueryLogRenderer : IBackgroundRenderer
{
    private static readonly (string Prefix, Brush Brush)[] Styles =
    [
        ("/* Info:", Frozen(0xEA, 0xF6, 0xDF)),
        ("/* Warning:", Frozen(0xFF, 0xF1, 0xC2)),
        ("/* Note:", Frozen(0xE6, 0xEF, 0xFB)),
        ("/* Error:", Frozen(0xFC, 0xDA, 0xD7)),
        ("/* Done:", Frozen(0xDD, 0xE8, 0xF7)),
        ("/* Stopped", Frozen(0xFC, 0xDA, 0xD7))
    ];

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (textView.Document == null) return;
        textView.EnsureVisualLines();
        var width = textView.ActualWidth; // the visible width: the colour runs to the right edge
        foreach (var line in textView.VisualLines)
        {
            var doc = line.FirstDocumentLine;
            var text = textView.Document.GetText(doc.Offset, Math.Min(doc.Length, 12));
            var brush = Styles.FirstOrDefault(s => text.StartsWith(s.Prefix, StringComparison.Ordinal)).Brush;
            if (brush == null) continue;
            var y = line.VisualTop - textView.VerticalOffset;
            drawingContext.DrawRectangle(brush, null, new Rect(0, y, width, line.Height));
        }
    }
}
