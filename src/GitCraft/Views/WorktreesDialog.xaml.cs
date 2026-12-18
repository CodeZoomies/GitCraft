using System.IO;
using System.Windows;
using System.Windows.Input;
using GitCraft.Models;
using Microsoft.Win32;

namespace GitCraft.Views;

/// <summary>
/// Worktrees manager: every linked worktree with its branch/HEAD and locked/prunable state.
/// Open as tab, Remove… and Prune return a <see cref="WorktreeActionRequest"/> for the caller
/// to execute (confirmations, busy state and refreshing stay in the view model); the inline
/// add form collects folder + branch choices the same way. Copy path stays in the dialog.
/// Opening the dialog never changes anything by itself.
/// </summary>
public partial class WorktreesDialog : Window
{
    private readonly string _repoRoot;
    private bool _formOpen;
    private bool _pathEdited;
    private bool _updatingPath;

    public WorktreesDialog(
        IReadOnlyList<WorktreeInfo> worktrees,
        string repoRoot,
        IReadOnlyList<string> localBranchNames,
        IReadOnlyList<string> startPoints,
        string defaultStartPoint)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _repoRoot = NormalizeFolder(repoRoot);

        WorktreeList.ItemsSource = worktrees;
        TargetText.Text = string.IsNullOrWhiteSpace(repoRoot)
            ? "Linked worktrees of this repository"
            : $"Linked worktrees · {repoRoot}";
        EmptyPanel.Visibility = worktrees.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // A branch already checked out somewhere would be refused by git, so preselect the
        // first local branch that is free; the user can still pick another and git will say why.
        var checkedOut = new HashSet<string>(
            worktrees.Where(w => w.Branch is not null).Select(w => w.Branch!),
            StringComparer.Ordinal);
        ExistingBranchBox.ItemsSource = localBranchNames;
        ExistingBranchBox.SelectedItem =
            localBranchNames.FirstOrDefault(name => !checkedOut.Contains(name))
            ?? localBranchNames.FirstOrDefault();

        var points = startPoints?.ToList() ?? new List<string> { "HEAD" };
        if (points.Count == 0)
        {
            points.Add("HEAD");
        }

        StartPointBox.ItemsSource = points;
        StartPointBox.SelectedItem = points.FirstOrDefault(p =>
            string.Equals(p, defaultStartPoint, StringComparison.Ordinal)) ?? points[0];

        if (worktrees.Count > 0)
        {
            WorktreeList.SelectedIndex = 0;
        }

        Loaded += (_, _) =>
        {
            if (worktrees.Count > 0)
            {
                WorktreeList.Focus();
            }
            else
            {
                AddButton.Focus();
            }
        };

        UpdateMode();
        UpdateSuggestedPath();
        UpdateValidation();
        UpdateActions();
    }

    /// <summary>The action chosen by the user; null when the dialog was closed.</summary>
    public WorktreeActionRequest? Request { get; private set; }

    private WorktreeInfo? SelectedWorktree => WorktreeList.SelectedItem as WorktreeInfo;

    private bool CreateBranch => CreateBranchBox.IsChecked == true;

    // ────────────────────────────── Actions ──────────────────────────────

    private void WorktreeList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => UpdateActions();

    private void WorktreeList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_formOpen && SelectedWorktree?.CanOpen == true)
        {
            Open_Click(OpenButton, new RoutedEventArgs());
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var worktree = SelectedWorktree;
        if (worktree is null || !worktree.CanOpen) return;
        Choose(new WorktreeActionRequest { Action = WorktreeActionKind.Open, Worktree = worktree });
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var worktree = SelectedWorktree;
        if (worktree is null || !worktree.CanRemove) return;
        Choose(new WorktreeActionRequest { Action = WorktreeActionKind.Remove, Worktree = worktree });
    }

    private void Prune_Click(object sender, RoutedEventArgs e) =>
        Choose(new WorktreeActionRequest { Action = WorktreeActionKind.Prune });

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        var worktree = SelectedWorktree;
        if (worktree is null || string.IsNullOrWhiteSpace(worktree.Path)) return;

        try
        {
            Clipboard.SetText(worktree.Path);
            HintText.Text = $"Copied {worktree.Path}.";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private void Choose(WorktreeActionRequest request)
    {
        Request = request;
        DialogChrome.CloseWithResult(this, true);
    }

    // ────────────────────────────── Add form ──────────────────────────────

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        _formOpen = true;
        FormPanel.Visibility = Visibility.Visible;
        UpdateValidation();
        UpdateActions();
        PathBox.Focus();
        PathBox.SelectAll();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the new worktree folder (a new or empty folder outside this repository)",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _pathEdited = true;
        SetPath(dialog.FolderName);
    }

    private void CreateBranchBox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateMode();
        UpdateSuggestedPath();
        UpdateValidation();
    }

    private void PathBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_updatingPath)
        {
            _pathEdited = true;
        }

        UpdateValidation();
    }

    private void BranchNameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateSuggestedPath();
        UpdateValidation();
    }

    private void ExistingBranchBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateSuggestedPath();
        UpdateValidation();
    }

    private void UpdateMode()
    {
        // The checkbox's initial IsChecked raises this while the XAML is still loading,
        // before the elements below exist.
        if (CreateBranchBox is null || BranchNameLabel is null || BranchNameBox is null
            || StartPointLabel is null || StartPointBox is null
            || ExistingBranchLabel is null || ExistingBranchBox is null)
        {
            return;
        }

        var create = CreateBranch;
        BranchNameLabel.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        BranchNameBox.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        StartPointLabel.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        StartPointBox.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        ExistingBranchLabel.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
        ExistingBranchBox.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Suggests a sibling folder ("repo-feature") until the user types their own path.</summary>
    private void UpdateSuggestedPath()
    {
        if (_pathEdited || PathBox is null || BranchNameBox is null || ExistingBranchBox is null) return;

        var branch = CreateBranch
            ? BranchNameBox.Text.Trim()
            : ExistingBranchBox.SelectedItem as string ?? string.Empty;
        SetPath(SuggestFolder(branch));
    }

    private string SuggestFolder(string branchName)
    {
        var folderName = string.IsNullOrWhiteSpace(_repoRoot)
            ? "repository"
            : new DirectoryInfo(_repoRoot).Name;
        var leaf = SanitizeFolderLeaf(branchName);
        var name = leaf.Length == 0 ? $"{folderName}-worktree" : $"{folderName}-{leaf}";
        var parent = string.IsNullOrWhiteSpace(_repoRoot)
            ? null
            : Path.GetDirectoryName(_repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(parent) ? name : Path.Combine(parent, name);
    }

    private static string SanitizeFolderLeaf(string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            return string.Empty;
        }

        var leaf = branchName.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            leaf = leaf.Replace(invalid, '-');
        }

        leaf = leaf.Replace('/', '-').Replace('\\', '-');
        return leaf.Trim('.', '-');
    }

    private void SetPath(string path)
    {
        _updatingPath = true;
        try
        {
            PathBox.Text = path;
        }
        finally
        {
            _updatingPath = false;
        }
    }

    private void UpdateValidation()
    {
        if (FormValidationText is null || FormSaveButton is null) return;

        string? error = null;
        var path = PathBox.Text.Trim();

        if (path.Length == 0)
        {
            error = "Choose a folder for the new worktree.";
        }
        else if (!TryNormalizeFolder(path, out var folder))
        {
            error = "Choose an absolute folder path (use Browse…).";
        }
        else if (FolderOverlapsRepository(folder))
        {
            error = "Choose a folder outside this repository.";
        }
        else if (File.Exists(folder))
        {
            error = "That path is a file. Choose a folder.";
        }
        else if (Directory.Exists(folder) && HasEntries(folder))
        {
            error = "That folder already exists and is not empty. Choose a new or empty folder.";
        }
        else if (CreateBranch)
        {
            var name = BranchNameBox.Text.Trim();
            if (name.Length == 0)
            {
                error = "Enter a name for the new branch.";
            }
            else if (name.StartsWith('-') || name.Any(char.IsWhiteSpace))
            {
                error = "Branch names cannot contain spaces or start with '-'.";
            }
        }
        else if (ExistingBranchBox.SelectedItem is null)
        {
            error = "Pick an existing branch to check out.";
        }

        FormValidationText.Text = error ?? string.Empty;
        FormSaveButton.IsEnabled = error is null;
    }

    private void FormSave_Click(object sender, RoutedEventArgs e)
    {
        if (!_formOpen) return;

        UpdateValidation();
        if (!FormSaveButton.IsEnabled) return;

        var branchName = CreateBranch
            ? BranchNameBox.Text.Trim()
            : ExistingBranchBox.SelectedItem as string ?? string.Empty;
        if (branchName.Length == 0) return;

        Request = new WorktreeActionRequest
        {
            Action = WorktreeActionKind.Add,
            Path = NormalizeFolder(PathBox.Text),
            BranchName = branchName,
            CreateBranch = CreateBranch,
            StartPoint = CreateBranch ? StartPointBox.SelectedItem as string : null
        };

        DialogChrome.CloseWithResult(this, true);
    }

    private void FormCancel_Click(object sender, RoutedEventArgs e) => HideForm();

    private void HideForm()
    {
        _formOpen = false;
        FormPanel.Visibility = Visibility.Collapsed;
        UpdateActions();
        WorktreeList.Focus();
    }

    // ────────────────────────────── Enablement / hint ──────────────────────────────

    private void UpdateActions()
    {
        if (AddButton is null) return;

        var worktree = SelectedWorktree;
        var formOpen = _formOpen;

        AddButton.IsEnabled = !formOpen;
        OpenButton.IsEnabled = worktree?.CanOpen == true && !formOpen;
        RemoveButton.IsEnabled = worktree?.CanRemove == true && !formOpen;
        CopyButton.IsEnabled = worktree is not null && !formOpen;
        PruneButton.IsEnabled = !formOpen
            && WorktreeList.Items.OfType<WorktreeInfo>().Any(w => w.IsPrunable);

        if (formOpen) return;

        if (worktree is null)
        {
            HintText.Text = WorktreeList.Items.Count == 0
                ? "Add a worktree to get started."
                : "Select a worktree to open or remove it.";
        }
        else if (worktree.IsPrunable)
        {
            HintText.Text = "This worktree's folder no longer exists. Prune clears its registration.";
        }
        else if (worktree.IsMain)
        {
            HintText.Text = "The main worktree is this repository itself; it cannot be removed.";
        }
        else if (worktree.IsLocked)
        {
            HintText.Text = string.IsNullOrWhiteSpace(worktree.LockReason)
                ? "This worktree is locked against removal."
                : $"This worktree is locked: {worktree.LockReason}";
        }
        else
        {
            HintText.Text = $"On branch {worktree.BranchDisplay} · {worktree.Path}";
        }
    }

    // ────────────────────────────── Helpers ──────────────────────────────

    private bool FolderOverlapsRepository(string folder)
    {
        if (string.IsNullOrWhiteSpace(_repoRoot)) return false;
        return IsSameOrInside(_repoRoot, folder) || IsSameOrInside(folder, _repoRoot);
    }

    private static bool IsSameOrInside(string root, string candidate)
    {
        var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var trimmedCandidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(trimmedRoot, trimmedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmedCandidate.StartsWith(
            trimmedRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryNormalizeFolder(string path, out string folder)
    {
        folder = string.Empty;
        var trimmed = path.Trim();
        if (trimmed.Length == 0
            || trimmed.StartsWith('-')
            || !Path.IsPathRooted(trimmed))
        {
            return false;
        }

        try
        {
            folder = NormalizeFolder(trimmed);
            return folder.Length > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string NormalizeFolder(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return full.Length > 3
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static bool HasEntries(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            return true;
        }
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
            if (_formOpen)
            {
                HideForm();
            }
            else
            {
                DialogChrome.CloseWithResult(this, false);
            }

            return;
        }

        if (e.Key == Key.Enter && _formOpen && FormSaveButton.IsEnabled)
        {
            e.Handled = true;
            FormSave_Click(FormSaveButton, new RoutedEventArgs());
        }
    }
}
