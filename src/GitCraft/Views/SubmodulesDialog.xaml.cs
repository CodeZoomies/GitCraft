using System.Windows;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

/// <summary>
/// Submodules manager: every submodule with its path, URL and state (not initialized /
/// initialized / out of date / conflicted). Update, Update all and Open as tab return a
/// <see cref="SubmoduleActionRequest"/> for the caller to execute (busy state, refreshing
/// and status stay in the view model); Copy URL stays in the dialog. Opening the dialog
/// never changes anything by itself.
/// </summary>
public partial class SubmodulesDialog : Window
{
    public SubmodulesDialog(IReadOnlyList<SubmoduleInfo> submodules, string repoRoot)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        SubmoduleList.ItemsSource = submodules;
        TargetText.Text = string.IsNullOrWhiteSpace(repoRoot)
            ? "Submodules of this repository"
            : $"Submodules · {repoRoot}";
        EmptyPanel.Visibility = submodules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (submodules.Count > 0)
        {
            SubmoduleList.SelectedIndex = 0;
        }

        Loaded += (_, _) =>
        {
            if (submodules.Count > 0)
            {
                SubmoduleList.Focus();
            }
            else
            {
                CloseButton.Focus();
            }
        };

        UpdateActions();
    }

    /// <summary>The action chosen by the user; null when the dialog was closed.</summary>
    public SubmoduleActionRequest? Request { get; private set; }

    private SubmoduleInfo? SelectedSubmodule => SubmoduleList.SelectedItem as SubmoduleInfo;

    // ────────────────────────────── Actions ──────────────────────────────

    private void SubmoduleList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => UpdateActions();

    private void SubmoduleList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var submodule = SelectedSubmodule;
        if (submodule is null) return;

        if (submodule.CanOpen)
        {
            Open_Click(OpenButton, new RoutedEventArgs());
        }
        else if (submodule.NeedsUpdate)
        {
            Update_Click(UpdateButton, new RoutedEventArgs());
        }
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        var submodule = SelectedSubmodule;
        if (submodule is null) return;
        Choose(new SubmoduleActionRequest { Action = SubmoduleActionKind.Update, Submodule = submodule });
    }

    private void UpdateAll_Click(object sender, RoutedEventArgs e) =>
        Choose(new SubmoduleActionRequest { Action = SubmoduleActionKind.UpdateAll });

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var submodule = SelectedSubmodule;
        if (submodule is null || !submodule.CanOpen) return;
        Choose(new SubmoduleActionRequest { Action = SubmoduleActionKind.Open, Submodule = submodule });
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        var submodule = SelectedSubmodule;
        if (submodule is null || string.IsNullOrWhiteSpace(submodule.Url)) return;

        try
        {
            Clipboard.SetText(submodule.Url);
            HintText.Text = $"Copied the URL for {submodule.Path}.";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private void Choose(SubmoduleActionRequest request)
    {
        Request = request;
        DialogChrome.CloseWithResult(this, true);
    }

    // ────────────────────────────── Enablement / hint ──────────────────────────────

    private void UpdateActions()
    {
        if (UpdateButton is null) return;

        var submodule = SelectedSubmodule;
        var hasSelection = submodule is not null;

        UpdateAllButton.IsEnabled = SubmoduleList.Items.Count > 0;
        UpdateButton.IsEnabled = hasSelection;
        OpenButton.IsEnabled = submodule?.CanOpen == true;
        CopyButton.IsEnabled = hasSelection && !string.IsNullOrWhiteSpace(submodule!.Url);

        if (submodule is null)
        {
            HintText.Text = SubmoduleList.Items.Count == 0
                ? "This repository has no submodules."
                : "Select a submodule to update or open it.";
            return;
        }

        HintText.Text = submodule.State switch
        {
            SubmoduleState.Uninitialized =>
                $"'{submodule.Path}' is not initialized yet. Update clones it at the recorded commit.",
            SubmoduleState.OutOfDate =>
                $"'{submodule.Path}' is checked out at a different commit than recorded. Update checks the recorded commit out.",
            SubmoduleState.Conflicted =>
                $"'{submodule.Path}' has unresolved conflicts. Open it as a tab to resolve them there.",
            _ => $"'{submodule.Path}' is initialized"
                 + (string.IsNullOrWhiteSpace(submodule.Describe) ? "." : $" ({submodule.Describe}).")
        };
    }

    // ────────────────────────────── Chrome ──────────────────────────────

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
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogChrome.CloseWithResult(this, false);
        }
    }
}
