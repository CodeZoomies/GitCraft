using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace GitCraft.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmText, bool destructive, string? cancelText = null)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = string.IsNullOrWhiteSpace(confirmText) ? "Confirm" : confirmText;
        IconGlyph.Text = destructive ? "\uE7BA" : "?";
        ConfirmButton.IsDefault = true;
        if (!string.IsNullOrWhiteSpace(cancelText)) CancelButton.Content = cancelText;

        if (destructive)
        {
            ApplyResource(ConfirmButton, "Style", "Button.Danger");
            ApplyResource(IconBackground, "Background", "Brush.DangerSoft");
            IconGlyph.Foreground = FindBrush("Brush.Danger", IconGlyph.Foreground);
        }
        else
        {
            ApplyResource(ConfirmButton, "Style", "Button.Primary");
            ApplyResource(IconBackground, "Background", "Brush.AccentSoft");
            IconGlyph.Foreground = FindBrush("Brush.Accent", IconGlyph.Foreground);
        }

        Loaded += (_, _) => ConfirmButton.Focus();
    }

    private void ApplyResource(FrameworkElement element, string property, string key)
    {
        var value = TryFindResource(key);
        if (value is null) return;

        switch (property)
        {
            case "Style" when value is Style style:
                element.Style = style;
                break;
            case "Background" when value is Brush brush && element is System.Windows.Controls.Border border:
                border.Background = brush;
                break;
        }
    }

    private Brush FindBrush(string key, Brush fallback)
        => TryFindResource(key) as Brush ?? fallback;

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, true);

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, false);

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
        DialogChrome.CloseWithResult(this, false);
    }
}
