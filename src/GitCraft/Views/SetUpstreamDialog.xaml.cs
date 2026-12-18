using System.Windows;
using System.Windows.Input;

namespace GitCraft.Views;

public partial class SetUpstreamDialog : Window
{
    public SetUpstreamDialog(
        string branchName,
        string? currentUpstream,
        IReadOnlyList<string> candidates)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        BranchText.Text = string.IsNullOrWhiteSpace(branchName) ? "(unknown branch)" : branchName;

        var items = candidates?.ToList() ?? new List<string>();
        UpstreamBox.ItemsSource = items;

        if (!string.IsNullOrWhiteSpace(currentUpstream)
            && items.Contains(currentUpstream, StringComparer.Ordinal))
        {
            UpstreamBox.SelectedItem = currentUpstream;
        }
        else if (items.Count > 0)
        {
            UpstreamBox.SelectedIndex = 0;
        }

        Loaded += OnLoaded;
        UpdateValidation();
    }

    /// <summary>The chosen remote-tracking branch; null when cancelled.</summary>
    public string? Upstream { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpstreamBox.Focus();
    }

    private void UpstreamBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => UpdateValidation();

    private void UpdateValidation()
    {
        if (ValidationText is null || ApplyButton is null) return;

        var selected = UpstreamBox?.SelectedItem as string;
        var hasSelection = !string.IsNullOrWhiteSpace(selected);
        ApplyButton.IsEnabled = hasSelection;
        ValidationText.Text = hasSelection ? string.Empty : "Choose an upstream branch.";
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        var selected = (UpstreamBox.SelectedItem as string)?.Trim();
        if (string.IsNullOrWhiteSpace(selected))
        {
            UpdateValidation();
            UpstreamBox.Focus();
            return;
        }

        Upstream = selected;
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
