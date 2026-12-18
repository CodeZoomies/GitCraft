using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GitCraft.Services;

namespace GitCraft.Views;

/// <summary>
/// Operation log viewer: the mutating operations GitCraft ran this session, newest first,
/// with text and repository filters, a detail pane for the selected entry, Copy log
/// (for bug reports) and Clear. Entries arrive already redacted by
/// <see cref="OperationLog"/>, so the dialog can show and copy them verbatim; opening
/// it changes nothing by itself. Works with an empty log (welcome screen): the empty
/// state explains that the log only fills once operations run.
/// </summary>
public partial class OperationLogDialog : Window
{
    private readonly OperationLog _log;
    private readonly List<OperationLogEntry> _all = new();
    private List<OperationLogEntry> _filtered = new();
    private bool _applyingFilter;
    private string? _selectedRepoRoot;

    public OperationLogDialog(OperationLog log)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _log = log ?? throw new ArgumentNullException(nameof(log));
        _all.AddRange(_log.Snapshot());

        RebuildRepoFilter();
        ApplyFilter();

        Loaded += (_, _) =>
        {
            if (_filtered.Count > 0)
            {
                EntryList.Focus();
            }
            else
            {
                SearchBox.Focus();
            }
        };
    }

    private OperationLogEntry? SelectedEntry => EntryList.SelectedItem as OperationLogEntry;

    // ────────────────────────────── Filtering ──────────────────────────────

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingFilter) return;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var text = SearchBox.Text.Trim();
        _selectedRepoRoot = (RepoFilterBox.SelectedItem as ComboBoxItem)?.Tag as string;

        _filtered = _all.Where(entry => Matches(entry, text)).ToList();
        EntryList.ItemsSource = _filtered;

        if (_filtered.Count > 0)
        {
            EntryList.SelectedIndex = 0;
        }

        UpdateEmptyState();
        UpdateDetail();
        UpdateHint();

        CopyButton.IsEnabled = _filtered.Count > 0;
        ClearButton.IsEnabled = _all.Count > 0;
    }

    private bool Matches(OperationLogEntry entry, string text)
    {
        if (_selectedRepoRoot is not null
            && !string.Equals(entry.RepoRoot, _selectedRepoRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (text.Length == 0)
        {
            return true;
        }

        return entry.Operation.Contains(text, StringComparison.OrdinalIgnoreCase)
               || entry.CommandLine.Contains(text, StringComparison.OrdinalIgnoreCase)
               || entry.Message.Contains(text, StringComparison.OrdinalIgnoreCase)
               || (entry.RepoRoot?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>Rebuilds the repository filter from the distinct roots currently logged.</summary>
    private void RebuildRepoFilter()
    {
        var roots = new List<string>();
        foreach (var entry in _all)
        {
            if (!string.IsNullOrWhiteSpace(entry.RepoRoot)
                && !roots.Contains(entry.RepoRoot, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(entry.RepoRoot);
            }
        }

        _applyingFilter = true;
        try
        {
            RepoFilterBox.Items.Clear();
            RepoFilterBox.Items.Add(new ComboBoxItem { Content = "All repositories", Tag = null });
            foreach (var root in roots)
            {
                RepoFilterBox.Items.Add(new ComboBoxItem { Content = DisplayName(root), Tag = root, ToolTip = root });
            }

            RepoFilterBox.SelectedIndex = 0;
        }
        finally
        {
            _applyingFilter = false;
        }
    }

    private static string DisplayName(string root)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var index = trimmed.LastIndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        return index >= 0 && index < trimmed.Length - 1 ? trimmed[(index + 1)..] : trimmed;
    }

    // ────────────────────────────── Detail / empty state ──────────────────────────────

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateDetail();

    private void UpdateDetail()
    {
        var entry = SelectedEntry;
        if (entry is null)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        DetailPanel.Visibility = Visibility.Visible;
        DetailTitle.Text = $"{entry.Operation} — {entry.ResultDisplay}";
        DetailMeta.Text =
            $"{entry.DateTimeDisplay} · {entry.DurationDisplay} · {entry.ExitCodeDisplay}"
            + (string.IsNullOrWhiteSpace(entry.RepoRoot) ? string.Empty : $" · {entry.RepoRoot}");
        DetailCommand.Text = string.IsNullOrWhiteSpace(entry.CommandLine)
            ? "No git command was run for this operation."
            : entry.CommandLine;
        DetailMessage.Text = string.IsNullOrWhiteSpace(entry.Message)
            ? "No message."
            : entry.Message;
    }

    private void UpdateEmptyState()
    {
        var isEmpty = _filtered.Count == 0;
        EmptyPanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        DetailPanel.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;

        if (_all.Count == 0)
        {
            EmptyTitle.Text = "No operations yet";
            EmptyBody.Text =
                "GitCraft records the commands it runs in this session — commit, push, pull and friends — "
                + "with any credentials in URLs hidden. Open a repository and make a change to see entries here.";
        }
        else
        {
            EmptyTitle.Text = "No entries match";
            EmptyBody.Text = "Try a different search text, or show all repositories.";
        }
    }

    private void UpdateHint()
    {
        if (_all.Count == 0)
        {
            HintText.Text = "No operations recorded yet. Entries are kept for this session only.";
            return;
        }

        HintText.Text = _filtered.Count == _all.Count
            ? $"{_all.Count} {(_all.Count == 1 ? "entry" : "entries")} · newest first · credentials are hidden."
            : $"Showing {_filtered.Count} of {_all.Count} entries · credentials are hidden.";
    }

    // ────────────────────────────── Actions ──────────────────────────────

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_filtered.Count == 0) return;

        var builder = new StringBuilder();
        builder.AppendLine("GitCraft operation log (credentials hidden)");
        builder.AppendLine();

        foreach (var entry in _filtered)
        {
            builder.AppendLine(
                $"{entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}  "
                + $"{entry.Operation} — {(entry.Success ? "OK" : "FAILED")} "
                + $"({entry.ExitCodeDisplay}, {entry.DurationDisplay})"
                + (string.IsNullOrWhiteSpace(entry.RepoRoot) ? string.Empty : $"  {entry.RepoRoot}"));

            if (!string.IsNullOrWhiteSpace(entry.CommandLine))
            {
                builder.AppendLine(entry.CommandLine);
            }

            if (!string.IsNullOrWhiteSpace(entry.Message))
            {
                builder.AppendLine(entry.Message);
            }

            builder.AppendLine();
        }

        try
        {
            Clipboard.SetText(builder.ToString().TrimEnd());
            HintText.Text = $"Copied {_filtered.Count} {(_filtered.Count == 1 ? "entry" : "entries")} to the clipboard.";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        _all.Clear();
        RebuildRepoFilter();
        SearchBox.Text = string.Empty;
        ApplyFilter();
        HintText.Text = "Log cleared.";
        SearchBox.Focus();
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
            // DragMove can throw when the mouse button is released before the call.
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
