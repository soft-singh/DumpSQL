using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DumpSQL.App.Views;

/// <summary>
/// Chooses the font a column is shown in: for text stored in a legacy font's encoding, e.g. Hindi typed in Kruti Dev
/// or Punjabi in AnmolLipi, which is plain ASCII and readable only in that font.
/// </summary>
public partial class ColumnFontWindow : Window
{
    private readonly List<FontFamily> _all;

    public string SampleText { get; }

    private ColumnFontWindow(string sample)
    {
        SampleText = sample;
        InitializeComponent();
        DataContext = this;
        _all = Fonts.SystemFontFamilies.OrderBy(f => f.Source, StringComparer.CurrentCultureIgnoreCase).ToList();
        FontList.ItemsSource = _all;
        SizeBox.ItemsSource = new[] { "", "12", "14", "16", "18", "20", "24" };
        Preview.Text = sample;
    }

    public sealed record Choice(string? Family, double? Size);

    /// <returns>The chosen font (Family null: the normal font), or null when cancelled.</returns>
    public static Choice? Ask(Window? owner, string column, string sample, string? family, double? size)
    {
        var w = new ColumnFontWindow(string.IsNullOrWhiteSpace(sample) ? "AaBbCc 123 ÀÉÎ" : sample)
        {
            Owner = owner,
            Title = $"Font for the column {column}"
        };
        w.PromptText.Text = $"Show the column {column} in this font (for text typed in a legacy font, e.g. Kruti Dev for Hindi). " +
                            "Only the display changes: the stored text stays as it is.";
        w.SizeBox.Text = size?.ToString(CultureInfo.CurrentCulture) ?? "";
        if (family != null && w._all.FirstOrDefault(f => f.Source == family) is { } current)
        {
            w.FontList.SelectedItem = current;
            w.Loaded += (_, _) => w.FontList.ScrollIntoView(current);
        }
        w.Loaded += (_, _) => w.SearchBox.Focus();
        return w.ShowDialog() == true ? w._result : null;
    }

    private Choice? _result;

    private double? Size =>
        double.TryParse(SizeBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var s) && s is >= 6 and <= 72 ? s : null;

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        var selected = FontList.SelectedItem;
        var q = SearchBox.Text.Trim();
        FontList.ItemsSource = q.Length == 0 ? _all : _all.Where(f => f.Source.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        if (selected != null) FontList.SelectedItem = selected;
    }

    private void Font_Changed(object sender, SelectionChangedEventArgs e) => UpdatePreview();
    private void Size_Changed(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        if (Preview == null) return;
        Preview.FontFamily = FontList.SelectedItem as FontFamily ?? FontFamily;
        Preview.FontSize = Size ?? FontSize;
    }

    private void FontList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FontList.SelectedItem != null) Ok_Click(sender, e);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (FontList.SelectedItem is not FontFamily f)
        {
            MessageBox.Show(this, "Choose a font in the list, or Normal font.", Title);
            return;
        }
        _result = new Choice(f.Source, Size);
        DialogResult = true;
    }

    private void Default_Click(object sender, RoutedEventArgs e)
    {
        _result = new Choice(null, null);
        DialogResult = true;
    }
}
