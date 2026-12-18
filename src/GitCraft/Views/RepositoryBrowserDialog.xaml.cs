using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GitCraft.Models;
using GitCraft.Services;
using Microsoft.Win32;

namespace GitCraft.Views;

/// <summary>
/// Repository browser: starting at the repositories root folder, lists its subfolders and
/// marks the ones that are Git repositories (they contain a <c>.git</c> entry). Plain folders
/// can be browsed into to list their subfolders in turn — each level re-checks for
/// repositories — so a repository nested under grouping folders is a few double-clicks away.
/// Opening a repository returns its path for the caller to open as a tab; changing the root
/// inside the browser is reported back even when the dialog is then cancelled.
/// </summary>
public partial class RepositoryBrowserDialog : Window
{
    private readonly List<string> _stack = new();
    private readonly HashSet<string> _openPaths = new(StringComparer.OrdinalIgnoreCase);
    private List<RepositoryFolderEntry> _entries = new();
    private string? _listError;
    private string? _newRoot;
    private bool _updatingFilter;

    public RepositoryBrowserDialog(string rootPath, IReadOnlyList<string> openRepositoryPaths)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        if (openRepositoryPaths is not null)
        {
            foreach (var path in openRepositoryPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    _openPaths.Add(RepositoryFolderBrowser.NormalizeFolder(path));
                }
            }
        }

        _stack.Add(RepositoryFolderBrowser.NormalizeFolder(
            string.IsNullOrWhiteSpace(rootPath) ? RepositoryFolderBrowser.SuggestRootFolder() : rootPath));

        Loaded += (_, _) => FolderList.Focus();

        LoadCurrent();
    }

    /// <summary>The chosen repository and/or new root; null when neither happened.</summary>
    public RepositoryBrowserResult? Result { get; private set; }

    private string CurrentPath => _stack[^1];

    private RepositoryFolderEntry? SelectedEntry => FolderList.SelectedItem as RepositoryFolderEntry;

    // ────────────────────────────── Listing / navigation ──────────────────────────────

    private void LoadCurrent()
    {
        var current = CurrentPath;
        CurrentPathText.Text = current;
        CurrentPathText.ToolTip = current;
        UpButton.IsEnabled = _stack.Count > 1;

        var currentIsRepository = RepositoryFolderBrowser.IsRepositoryFolder(current);
        CurrentRepoBadge.Visibility = currentIsRepository ? Visibility.Visible : Visibility.Collapsed;
        CurrentRepoBadgeText.Text = _openPaths.Contains(current) ? "Repository · Open" : "Repository";

        try
        {
            _entries = RepositoryFolderBrowser.ListSubfolders(current).ToList();
            foreach (var entry in _entries)
            {
                entry.IsOpen = _openPaths.Contains(entry.Path);
            }

            _listError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or PathTooLongException
                                       or ArgumentException)
        {
            _entries = new List<RepositoryFolderEntry>();
            _listError = $"Could not list '{current}': {ex.Message}";
        }

        ApplyFilter();
        UpdateActions();
    }

    private void ApplyFilter()
    {
        if (FolderList is null) return;

        var filter = FilterBox?.Text?.Trim() ?? string.Empty;
        var shown = filter.Length == 0
            ? _entries
            : _entries
                .Where(entry => entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();

        FolderList.ItemsSource = shown;

        var repositories = _entries.Count(entry => entry.IsRepository);
        var folders = _entries.Count - repositories;
        CountsText.Text = _listError is not null
            ? string.Empty
            : $"{repositories} {(repositories == 1 ? "repository" : "repositories")} · "
              + $"{folders} {(folders == 1 ? "folder" : "folders")}";

        if (shown.Count > 0)
        {
            EmptyPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            EmptyPanel.Visibility = Visibility.Visible;
            if (_listError is not null)
            {
                EmptyTitle.Text = "Couldn't list this folder";
                EmptyBody.Text = _listError;
            }
            else if (_entries.Count == 0)
            {
                EmptyTitle.Text = "No subfolders here";
                EmptyBody.Text = "This folder has no subfolders. Go up one level, or change the root folder below.";
            }
            else
            {
                EmptyTitle.Text = "No folders match";
                EmptyBody.Text = $"No subfolder of '{CurrentPath}' matches \"{filter}\". Clear the filter to see them all.";
            }
        }
    }

    private void NavigateInto(RepositoryFolderEntry entry)
    {
        _stack.Add(entry.Path);
        ClearFilter();
        LoadCurrent();
        FolderList.Focus();
    }

    private void GoUp()
    {
        if (_stack.Count <= 1) return;
        _stack.RemoveAt(_stack.Count - 1);
        ClearFilter();
        LoadCurrent();
        FolderList.Focus();
    }

    private void ClearFilter()
    {
        if (FilterBox is null || string.IsNullOrEmpty(FilterBox.Text)) return;

        _updatingFilter = true;
        try
        {
            FilterBox.Text = string.Empty;
        }
        finally
        {
            _updatingFilter = false;
        }
    }

    // ────────────────────────────── Actions ──────────────────────────────

    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateActions();

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingFilter) return;
        ApplyFilter();
        UpdateActions();
    }

    private void FolderList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // The row's chevron button already handled this gesture (browse into).
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;

        var entry = SelectedEntry;
        if (entry is null) return;

        if (entry.IsRepository)
        {
            OpenRepository(entry.Path);
        }
        else
        {
            NavigateInto(entry);
        }
    }

    private void BrowseIntoRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RepositoryFolderEntry entry })
        {
            NavigateInto(entry);
        }
    }

    private void BrowseInto_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedEntry;
        if (entry is not null) NavigateInto(entry);
    }

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadCurrent();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedEntry;
        if (entry?.IsRepository == true)
        {
            OpenRepository(entry.Path);
        }
        else if (entry is null && RepositoryFolderBrowser.IsRepositoryFolder(CurrentPath))
        {
            OpenRepository(CurrentPath);
        }
    }

    private void OpenRepository(string path)
    {
        Result = new RepositoryBrowserResult
        {
            RepositoryPath = RepositoryFolderBrowser.NormalizeFolder(path),
            RepositoryRootPath = _newRoot
        };
        DialogChrome.CloseWithResult(this, true);
    }

    private void ChangeRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose your repositories root folder",
            Multiselect = false
        };

        if (Directory.Exists(CurrentPath))
        {
            dialog.InitialDirectory = CurrentPath;
        }

        if (dialog.ShowDialog(this) != true) return;

        _newRoot = RepositoryFolderBrowser.NormalizeFolder(dialog.FolderName);
        Result = new RepositoryBrowserResult { RepositoryRootPath = _newRoot };

        _stack.Clear();
        _stack.Add(_newRoot);
        ClearFilter();
        LoadCurrent();
        FolderList.Focus();
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Button) return true;
            source = (source as FrameworkElement)?.Parent ?? VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    private void UpdateActions()
    {
        if (OpenButton is null) return;

        var entry = SelectedEntry;
        var currentIsRepository = RepositoryFolderBrowser.IsRepositoryFolder(CurrentPath);

        BrowseIntoButton.IsEnabled = entry is not null;
        OpenButton.IsEnabled = entry?.IsRepository == true
            || (entry is null && currentIsRepository);

        if (entry is not null)
        {
            HintText.Text = entry switch
            {
                _ when entry.IsRepository =>
                    $"'{entry.Name}' is a Git repository. Double-click or choose Open repository to open it"
                    + (entry.HasSubfolders ? " — or browse into it for nested repositories." : "."),
                _ when entry.HasSubfolders =>
                    $"'{entry.Name}' is a folder. Browse into it to list its subfolders and the repositories among them.",
                _ =>
                    $"'{entry.Name}' is not a repository and has no subfolders."
            };
            return;
        }

        HintText.Text = currentIsRepository
            ? "This folder is a Git repository. Open it, or select a subfolder below."
            : _entries.Count == 0
                ? "This folder has no subfolders. Go up one level or change the root folder."
                : "Select a repository to open it, or a folder to browse into it. Double-click does the same.";
    }

    // ────────────────────────────── Chrome ──────────────────────────────

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        // Preserve a root picked inside the browser even when closing without opening.
        if (Result?.RepositoryPath is null && _newRoot is not null)
        {
            Result = new RepositoryBrowserResult { RepositoryRootPath = _newRoot };
        }

        DialogChrome.CloseWithResult(this, false);
    }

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
            Close_Click(CloseButton, new RoutedEventArgs());
            return;
        }

        var inFilter = ReferenceEquals(Keyboard.FocusedElement, FilterBox);

        if (e.Key == Key.Enter && !inFilter)
        {
            var entry = SelectedEntry;
            if (entry is null) return;

            e.Handled = true;
            if (entry.IsRepository)
            {
                OpenRepository(entry.Path);
            }
            else
            {
                NavigateInto(entry);
            }

            return;
        }

        if ((e.Key == Key.Back && !inFilter) || (e.Key == Key.Up && (Keyboard.Modifiers & ModifierKeys.Alt) != 0))
        {
            e.Handled = true;
            GoUp();
        }
    }
}
