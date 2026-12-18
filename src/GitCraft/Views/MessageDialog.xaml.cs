using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace GitCraft.Views;

public partial class MessageDialog : Window
{
    public MessageDialog(string title, string message, bool isError)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        Title = string.IsNullOrWhiteSpace(title) ? "GitCraft" : title;
        TitleText.Text = Title;
        MessageText.Text = message ?? string.Empty;

        if (isError)
        {
            IconGlyph.Text = "\uEA39";
            IconGlyph.Foreground = FindBrush("Brush.Danger", IconGlyph.Foreground);
            IconBackground.Background = FindBrush("Brush.DangerSoft", IconBackground.Background);
        }
        else
        {
            IconGlyph.Text = "\uE946";
            IconGlyph.Foreground = FindBrush("Brush.Accent", IconGlyph.Foreground);
            IconBackground.Background = FindBrush("Brush.AccentSoft", IconBackground.Background);
        }

        Loaded += (_, _) => Focus();
    }

    private Brush FindBrush(string key, Brush fallback)
        => TryFindResource(key) as Brush ?? fallback;

    private void Close_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, true);

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try
        {
            DragMove();
        }
        catch
        {
            // Ignore early mouse release.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogChrome.CloseWithResult(this, true);
    }
}
