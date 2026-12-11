using System.Windows;

namespace DumpSQL.App.Views;

/// <summary>Asks for one line of text (e.g. a database name).</summary>
public partial class InputWindow : Window
{
    private InputWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    /// <returns>The trimmed text, or null when cancelled or left empty.</returns>
    public static string? Ask(Window? owner, string title, string prompt, string value = "", string okText = "OK", string? note = null)
    {
        var w = new InputWindow { Owner = owner, Title = title };
        w.PromptText.Text = prompt;
        w.ValueBox.Text = value;
        w.OkButton.Content = okText;
        if (note != null)
        {
            w.NoteText.Text = note;
            w.NoteText.Visibility = Visibility.Visible;
        }
        return w.ShowDialog() == true && w.ValueBox.Text.Trim() is { Length: > 0 } v ? v : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
