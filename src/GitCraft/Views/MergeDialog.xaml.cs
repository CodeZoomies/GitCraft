using System.Windows;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

public partial class MergeDialog : Window
{
    private readonly string _sourceName;
    private readonly string _targetName;

    public MergeDialog(string sourceName, string targetName, bool sourceIsRemote)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _sourceName = string.IsNullOrWhiteSpace(sourceName) ? "(unknown branch)" : sourceName.Trim();
        _targetName = string.IsNullOrWhiteSpace(targetName) ? "(current branch)" : targetName.Trim();

        SummaryText.Text = $"{_sourceName} → {_targetName}";
        MergeDetail.Text = $"Create a merge commit bringing \"{_sourceName}\" into \"{_targetName}\".";
        // Plainly: a rebase checks the source branch out and leaves it checked out, because
        // that is where a conflicted rebase has to be resolved.
        RebaseDetail.Text =
            $"Replay the commits on \"{_sourceName}\" on top of \"{_targetName}\" instead of merging. "
            + $"\"{_sourceName}\" is checked out to run the rebase and stays checked out afterwards.";

        if (sourceIsRemote)
        {
            RebaseRadio.IsEnabled = false;
            RebaseRemoteNote.Visibility = Visibility.Visible;
        }

        Loaded += OnLoaded;
        UpdateConfirmButton();
    }

    /// <summary>The choice built when the user confirms; null when cancelled.</summary>
    public MergeRequest? Request { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MergeRadio.Focus();
    }

    private void Action_Checked(object sender, RoutedEventArgs e) => UpdateConfirmButton();

    private MergeActionKind SelectedAction =>
        RebaseRadio.IsChecked == true ? MergeActionKind.Rebase
        : SquashRadio.IsChecked == true ? MergeActionKind.Squash
        : NoCommitRadio.IsChecked == true ? MergeActionKind.NoCommit
        : MergeActionKind.Merge;

    private void UpdateConfirmButton()
    {
        if (ConfirmButton is null) return;

        var (content, toolTip) = SelectedAction switch
        {
            MergeActionKind.Rebase => ("Rebase", $"Rebase \"{_sourceName}\" onto \"{_targetName}\" (Enter)"),
            MergeActionKind.Squash => ("Squash merge", $"Squash \"{_sourceName}\" into the index (Enter)"),
            MergeActionKind.NoCommit => ("Merge without committing", $"Merge \"{_sourceName}\" without committing (Enter)"),
            _ => ("Merge", $"Merge \"{_sourceName}\" into \"{_targetName}\" (Enter)")
        };
        ConfirmButton.Content = content;
        ConfirmButton.ToolTip = toolTip;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Request = new MergeRequest(_sourceName, _targetName, SelectedAction);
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
