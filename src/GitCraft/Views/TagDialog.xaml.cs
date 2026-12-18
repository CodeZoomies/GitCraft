using System.Windows;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

public partial class TagDialog : Window
{
    public TagDialog(string suggestedName, string targetDisplay, bool annotatedDefault)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        NameBox.Text = suggestedName ?? string.Empty;
        TargetText.Text = targetDisplay ?? "HEAD";
        AnnotatedBox.IsChecked = annotatedDefault;
        MessageBox.IsEnabled = annotatedDefault;

        Loaded += OnLoaded;
        UpdateValidation();
    }

    /// <summary>The request built when the user confirms; null when cancelled.</summary>
    public TagRequest? Request { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void NameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => UpdateValidation();

    private void AnnotatedBox_Changed(object sender, RoutedEventArgs e)
    {
        if (MessageBox is null) return;
        MessageBox.IsEnabled = AnnotatedBox.IsChecked == true;
        if (AnnotatedBox.IsChecked != true) return;
        if (!MessageBox.IsKeyboardFocusWithin) MessageBox.Focus();
    }

    private void UpdateValidation()
    {
        if (ValidationText is null || CreateButton is null) return;

        var hasName = !string.IsNullOrWhiteSpace(NameBox.Text);
        CreateButton.IsEnabled = hasName;
        ValidationText.Text = hasName ? string.Empty : "Enter a tag name.";
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            UpdateValidation();
            NameBox.Focus();
            return;
        }

        var annotated = AnnotatedBox.IsChecked == true;
        Request = new TagRequest
        {
            Name = name,
            Message = annotated ? MessageBox.Text.Trim() : string.Empty,
            Annotated = annotated
        };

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
            // DragMove can throw when the mouse button is released early.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogChrome.CloseWithResult(this, false);
    }
}
