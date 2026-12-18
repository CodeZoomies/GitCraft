using System.Windows;
using System.Windows.Input;

namespace GitCraft.Views;

public partial class PromptDialog : Window
{
    public PromptDialog(string title, string label, string initialValue)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        Title = string.IsNullOrWhiteSpace(title) ? "GitCraft" : title;
        TitleText.Text = Title;
        LabelText.Text = label ?? string.Empty;
        ValueBox.Text = initialValue ?? string.Empty;

        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    public string? Value { get; private set; }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Value = ValueBox.Text;
        DialogChrome.CloseWithResult(this, true);
    }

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
