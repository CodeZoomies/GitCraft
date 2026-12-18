using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

public partial class ReflogDialog : Window
{
    public ReflogDialog(IReadOnlyList<ReflogEntry> entries, string targetDisplay)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        EntryList.ItemsSource = entries;
        TargetText.Text = string.IsNullOrWhiteSpace(targetDisplay)
            ? "HEAD reflog"
            : $"HEAD reflog · {targetDisplay}";

        if (entries.Count > 0)
        {
            EntryList.SelectedIndex = 0;
        }

        Loaded += (_, _) => EntryList.Focus();
    }

    /// <summary>The action chosen by the user; null when the dialog was closed.</summary>
    public ReflogRequest? Request { get; private set; }

    private ReflogEntry? SelectedEntry =>
        (EntryList.SelectedItem as ReflogEntry) ?? EntryList.Items.OfType<ReflogEntry>().FirstOrDefault();

    private void CreateBranchSelected_Click(object sender, RoutedEventArgs e) =>
        Choose(ReflogActionKind.CreateBranch, SelectedEntry);

    private void CreateBranch_Click(object sender, RoutedEventArgs e) =>
        Choose(ReflogActionKind.CreateBranch, EntryFrom(sender));

    private void ResetSoft_Click(object sender, RoutedEventArgs e) =>
        Choose(ReflogActionKind.ResetSoft, EntryFrom(sender));

    private void ResetMixed_Click(object sender, RoutedEventArgs e) =>
        Choose(ReflogActionKind.ResetMixed, EntryFrom(sender));

    private void ResetHard_Click(object sender, RoutedEventArgs e) =>
        Choose(ReflogActionKind.ResetHard, EntryFrom(sender));

    private void Choose(ReflogActionKind action, ReflogEntry? entry)
    {
        entry ??= SelectedEntry;
        if (entry is null)
        {
            return;
        }

        Request = new ReflogRequest(entry, action);
        DialogChrome.CloseWithResult(this, true);
    }

    private static ReflogEntry? EntryFrom(object sender) =>
        (sender as FrameworkElement)?.DataContext as ReflogEntry;

    private void ResetMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || button.ContextMenu is null)
        {
            return;
        }

        var entry = SelectedEntry;
        if (entry is null)
        {
            return;
        }

        // The context menu is opened by a normal click; give it the selected entry so the
        // shared reset handlers can resolve the correct commit.
        button.ContextMenu.DataContext = entry;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = PlacementMode.Top;
        button.ContextMenu.IsOpen = true;
    }

    private void CopySha_Click(object sender, RoutedEventArgs e)
    {
        var entry = EntryFrom(sender) ?? SelectedEntry;
        if (entry is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(entry.Sha);
            HintText.Text = $"Copied {entry.DisplaySha}.";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, false);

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
