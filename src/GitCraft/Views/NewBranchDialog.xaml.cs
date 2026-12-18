using System.Windows;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

public partial class NewBranchDialog : Window
{
    public NewBranchDialog(string suggestedName, IReadOnlyList<string> startPoints, string defaultStartPoint)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        NameBox.Text = suggestedName ?? string.Empty;

        var points = startPoints?.ToList() ?? new List<string> { "HEAD" };
        if (points.Count == 0) points.Add("HEAD");
        StartPointBox.ItemsSource = points;
        StartPointBox.SelectedItem = points.FirstOrDefault(p =>
            string.Equals(p, defaultStartPoint, StringComparison.Ordinal)) ?? points[0];

        Loaded += OnLoaded;
        UpdateValidation();
    }

    /// <summary>The request built when the user confirms; null when cancelled.</summary>
    public NewBranchRequest? Request { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void NameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => UpdateValidation();

    private void UpdateValidation()
    {
        if (ValidationText is null || CreateButton is null) return;

        var hasName = !string.IsNullOrWhiteSpace(NameBox.Text);
        CreateButton.IsEnabled = hasName;
        ValidationText.Text = hasName ? string.Empty : "Enter a branch name.";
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

        var startPoint = StartPointBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(startPoint)) startPoint = "HEAD";

        Request = new NewBranchRequest
        {
            Name = name,
            StartPoint = startPoint,
            Checkout = CheckoutBox.IsChecked == true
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
