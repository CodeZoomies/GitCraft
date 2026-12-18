using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

/// <summary>
/// Viewer for one file's history: the commits that touched it, the diff each one made to it,
/// and a blame view. Data comes from the callbacks supplied by the caller (the repository view
/// model), so this window only owns presentation and load sequencing. Loads are cancelled when
/// superseded or when the dialog closes, and stale results are discarded by request id.
/// </summary>
public partial class FileHistoryDialog : Window
{
    private const string HistoryHint = "Select a commit to see its changes to this file.";
    private const string BlameHint = "Click a line to see the commit that last changed it.";

    private readonly string _path;
    private readonly Func<FileHistoryEntry, CancellationToken, Task<DiffDocument>> _loadDiffAsync;
    private readonly Func<CancellationToken, Task<BlameDocument>> _loadBlameAsync;
    private readonly Func<bool, CancellationToken, Task<IReadOnlyList<FileHistoryEntry>>> _reloadHistoryAsync;
    private readonly Func<FileHistoryEntry, CancellationToken, Task<string?>> _openAtCommitAsync;

    private IReadOnlyList<FileHistoryEntry> _entries;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _linkedCts;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _requestId;
    private bool _closed;
    private bool _suppressFollowToggle = true;
    private bool _followRenames = true;
    private bool _isBlameMode;
    private bool _suppressBlameToggleLoad;
    private bool _blameLoaded;
    private bool _loadingBlame;
    private string? _loadedDiffSha;

    /// <summary>True when the user chose “Filter history by this file” instead of just closing.</summary>
    public bool FilterByFileRequested { get; private set; }

    public FileHistoryDialog(
        string path,
        IReadOnlyList<FileHistoryEntry> entries,
        Func<FileHistoryEntry, CancellationToken, Task<DiffDocument>> loadDiffAsync,
        Func<CancellationToken, Task<BlameDocument>> loadBlameAsync,
        Func<bool, CancellationToken, Task<IReadOnlyList<FileHistoryEntry>>> reloadHistoryAsync,
        Func<FileHistoryEntry, CancellationToken, Task<string?>> openAtCommitAsync,
        bool startInBlameMode = false,
        bool showFilterByFileButton = false)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _path = path ?? string.Empty;
        _entries = entries ?? Array.Empty<FileHistoryEntry>();
        _loadDiffAsync = loadDiffAsync ?? throw new ArgumentNullException(nameof(loadDiffAsync));
        _loadBlameAsync = loadBlameAsync ?? throw new ArgumentNullException(nameof(loadBlameAsync));
        _reloadHistoryAsync = reloadHistoryAsync ?? throw new ArgumentNullException(nameof(reloadHistoryAsync));
        _openAtCommitAsync = openAtCommitAsync ?? throw new ArgumentNullException(nameof(openAtCommitAsync));

        PathText.Text = _path;
        PathText.ToolTip = _path;
        FilterByFileButton.Visibility = showFilterByFileButton ? Visibility.Visible : Visibility.Collapsed;

        EntryList.ItemsSource = _entries;
        UpdateCountText();

        if (_entries.Count > 0)
        {
            EntryList.SelectedIndex = 0;
        }
        else
        {
            ShowDiffEmpty("No commits found", "No commits touch this file yet.");
        }

        if (startInBlameMode)
        {
            BlameToggle.IsChecked = true;
        }

        // The initial checked state (entries were loaded following renames) must not reload.
        _suppressFollowToggle = false;

        Loaded += (_, _) =>
        {
            if (_isBlameMode)
            {
                BlameList.Focus();
            }
            else
            {
                EntryList.Focus();
            }
        };
    }

    // ────────────────────────────── History list ──────────────────────────────

    private FileHistoryEntry? SelectedEntry => EntryList.SelectedItem as FileHistoryEntry;

    private void UpdateCountText()
    {
        var count = _entries.Count;
        CountText.Text = count == 1 ? "1 commit" : $"{count} commits";
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateOpenAtCommitButton();
        if (_isBlameMode || _closed) return;

        var entry = SelectedEntry;
        if (entry is not null)
        {
            _ = LoadDiffAsync(entry);
        }
    }

    private void UpdateOpenAtCommitButton()
    {
        OpenAtCommitButton.IsEnabled = !_isBlameMode && SelectedEntry is not null;
    }

    private async Task ReloadHistoryAsync(bool followRenames)
    {
        var previousSha = SelectedEntry?.Sha;
        var (requestId, token) = BeginLoad();

        FollowCheckBox.IsEnabled = false;
        HintText.Text = followRenames
            ? "Loading history, following renames…"
            : "Loading history for this name only…";

        try
        {
            var entries = await _reloadHistoryAsync(followRenames, token);
            if (!IsCurrent(requestId)) return;

            _entries = entries ?? Array.Empty<FileHistoryEntry>();
            EntryList.ItemsSource = _entries;
            UpdateCountText();
            _loadedDiffSha = null;

            if (_entries.Count == 0)
            {
                EntryList.SelectedItem = null;
                DiffList.ItemsSource = null;
                DiffTitleText.Text = string.Empty;
                DiffSubtitleText.Text = string.Empty;
                ShowDiffEmpty("No commits found", "No commits touch this file under this name.");
                HintText.Text = "No commits touch this file under this name.";
                UpdateOpenAtCommitButton();
                if (_isBlameMode && !_blameLoaded)
                {
                    _ = LoadBlameAsync();
                }

                return;
            }

            var selected = (previousSha is null
                    ? null
                    : _entries.FirstOrDefault(e => string.Equals(e.Sha, previousSha, StringComparison.Ordinal)))
                ?? _entries[0];

            // Assigning the item raises SelectionChanged, which loads the diff (unless blame is
            // showing, in which case the diff loads when the user switches back).
            EntryList.SelectedItem = selected;
            EntryList.ScrollIntoView(selected);
            HintText.Text = _isBlameMode ? BlameHint : HistoryHint;

            // The reload superseded any blame load still in flight; restart it in blame mode.
            if (_isBlameMode && !_blameLoaded)
            {
                _ = LoadBlameAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer load or by closing.
        }
        catch (Exception exception)
        {
            if (!IsCurrent(requestId)) return;
            ShowDiffEmpty("Could not load history", FirstLine(exception.Message));
            HintText.Text = $"Could not load history: {FirstLine(exception.Message)}";
        }
        finally
        {
            if (IsCurrent(requestId))
            {
                FollowCheckBox.IsEnabled = true;
            }
        }
    }

    // ────────────────────────────── Diff loading ──────────────────────────────

    private async Task LoadDiffAsync(FileHistoryEntry entry)
    {
        if (_closed) return;

        // Re-selecting the commit whose diff is already on screen (for example returning from
        // blame) should not refetch it.
        if (string.Equals(_loadedDiffSha, entry.Sha, StringComparison.Ordinal)
            && DiffList.ItemsSource is not null)
        {
            HintText.Text = HistoryHint;
            return;
        }

        var (requestId, token) = BeginLoad();

        DiffTitleText.Text = entry.Subject;
        DiffSubtitleText.Text = $"{entry.ShortSha} · {entry.Author} · {entry.KindText} — {entry.PathDisplay}";
        DiffList.ItemsSource = null;
        DiffEmptyPanel.Visibility = Visibility.Collapsed;
        DiffLoadingPanel.Visibility = Visibility.Visible;
        HintText.Text = $"Loading diff for {entry.ShortSha}…";

        try
        {
            var document = await _loadDiffAsync(entry, token);
            if (!IsCurrent(requestId)) return;

            _loadedDiffSha = entry.Sha;
            if (document.HasContent)
            {
                DiffList.ItemsSource = document.Lines;
                DiffEmptyPanel.Visibility = Visibility.Collapsed;
                HintText.Text = FormatCounts(document.Additions, document.Deletions);
            }
            else
            {
                DiffList.ItemsSource = null;
                ShowDiffEmpty(
                    "No diff for this commit",
                    "This commit did not change this file, or the change cannot be shown as text.");
                HintText.Text = $"No diff for {entry.ShortSha} in this file.";
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection.
        }
        catch (Exception exception)
        {
            if (!IsCurrent(requestId)) return;
            _loadedDiffSha = entry.Sha;
            ShowDiffEmpty("Could not load diff", FirstLine(exception.Message));
            HintText.Text = $"Could not load diff: {FirstLine(exception.Message)}";
        }
        finally
        {
            if (IsCurrent(requestId))
            {
                DiffLoadingPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowDiffEmpty(string title, string body)
    {
        DiffEmptyTitle.Text = title;
        DiffEmptyBody.Text = body;
        DiffEmptyPanel.Visibility = Visibility.Visible;
        DiffLoadingPanel.Visibility = Visibility.Collapsed;
    }

    private static string FormatCounts(int additions, int deletions) =>
        $"+{additions} −{deletions}";

    // ────────────────────────────── Blame ──────────────────────────────

    private void BlameToggle_Changed(object sender, RoutedEventArgs e) =>
        SetBlameMode(BlameToggle.IsChecked == true, loadDiffOnExit: !_suppressBlameToggleLoad);

    /// <summary>
    /// Switches between the history/diff view and blame. Returning to history reloads the selected
    /// commit's diff when blame navigation did not already load it.
    /// </summary>
    private void SetBlameMode(bool blame, bool loadDiffOnExit = true)
    {
        if (_isBlameMode == blame && !blame)
        {
            // Already in history mode; a redundant uncheck changes nothing.
            return;
        }

        _isBlameMode = blame;

        HistoryPanel.Visibility = blame ? Visibility.Collapsed : Visibility.Visible;
        DiffPanel.Visibility = blame ? Visibility.Collapsed : Visibility.Visible;
        BlamePanel.Visibility = blame ? Visibility.Visible : Visibility.Collapsed;
        UpdateOpenAtCommitButton();

        if (blame)
        {
            HintText.Text = BlameHint;
            if (!_blameLoaded && !_loadingBlame)
            {
                _ = LoadBlameAsync();
            }
        }
        else
        {
            var entry = SelectedEntry;
            if (loadDiffOnExit && entry is not null
                && !string.Equals(_loadedDiffSha, entry.Sha, StringComparison.Ordinal))
            {
                _ = LoadDiffAsync(entry);
            }
            else if (entry is not null)
            {
                HintText.Text = HistoryHint;
            }
        }
    }

    private async Task LoadBlameAsync()
    {
        var (requestId, token) = BeginLoad();
        _loadingBlame = true;

        BlameList.ItemsSource = null;
        BlameEmptyPanel.Visibility = Visibility.Collapsed;
        BlameLoadingPanel.Visibility = Visibility.Visible;
        BlameStatusText.Text = "Loading blame…";
        HintText.Text = "Loading blame…";

        try
        {
            var document = await _loadBlameAsync(token);
            if (!IsCurrent(requestId)) return;

            _blameLoaded = true;
            if (document.HasBlame)
            {
                BlameList.ItemsSource = document.Lines;
                BlameEmptyPanel.Visibility = Visibility.Collapsed;
                BlameStatusText.Text = document.IsTruncated
                    ? $"First {document.Lines.Count} lines"
                    : $"{document.Lines.Count} lines";
                HintText.Text = document.IsTruncated
                    ? $"Showing the first {document.Lines.Count} lines — this file is longer."
                    : BlameHint;
            }
            else
            {
                BlameList.ItemsSource = null;
                BlameEmptyTitle.Text = "Blame unavailable";
                BlameEmptyBody.Text = string.IsNullOrWhiteSpace(document.Message)
                    ? "This file has no lines to blame."
                    : document.Message;
                BlameEmptyPanel.Visibility = Visibility.Visible;
                BlameStatusText.Text = string.Empty;
                HintText.Text = BlameEmptyBody.Text;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer load or by closing.
        }
        catch (Exception exception)
        {
            if (!IsCurrent(requestId)) return;
            _blameLoaded = true;
            BlameEmptyTitle.Text = "Could not load blame";
            BlameEmptyBody.Text = FirstLine(exception.Message);
            BlameEmptyPanel.Visibility = Visibility.Visible;
            BlameStatusText.Text = string.Empty;
            HintText.Text = $"Could not load blame: {FirstLine(exception.Message)}";
        }
        finally
        {
            // Always clear the flag: a reload superseding this load must not leave blame
            // thinking a load is still running (the restart above handles re-loading).
            _loadingBlame = false;
            if (IsCurrent(requestId))
            {
                BlameLoadingPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void BlameList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_closed || !_isBlameMode) return;
        if (BlameList.SelectedItem is not BlameLine line) return;

        if (line.IsUncommitted)
        {
            HintText.Text = "That line is not committed yet — it exists only in your working tree.";
            return;
        }

        // Leave blame mode without the toggle handler immediately loading the previously
        // selected entry's diff; the blame line's own commit is loaded instead below.
        _suppressBlameToggleLoad = true;
        try
        {
            BlameToggle.IsChecked = false;
        }
        finally
        {
            _suppressBlameToggleLoad = false;
        }

        var entry = _entries.FirstOrDefault(e =>
            string.Equals(e.Sha, line.Sha, StringComparison.OrdinalIgnoreCase));
        if (entry is not null)
        {
            if (!ReferenceEquals(SelectedEntry, entry))
            {
                EntryList.SelectedItem = entry;
                EntryList.ScrollIntoView(entry);
            }
            else
            {
                _ = LoadDiffAsync(entry);
            }

            return;
        }

        // The blamed commit is not in the (capped) history list; diff it directly under the
        // file's current name.
        EntryList.SelectedItem = null;
        var synthetic = new FileHistoryEntry
        {
            Commit = new CommitInfo
            {
                Sha = line.Sha,
                ShortSha = line.DisplaySha,
                Author = line.Author,
                AuthorEmail = line.AuthorEmail,
                Date = line.Date,
                Subject = line.Summary
            },
            Path = _path
        };
        _ = LoadDiffAsync(synthetic);
    }

    // ────────────────────────────── Toolbar / row actions ──────────────────────────────

    private void FollowCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFollowToggle || _closed) return;

        var follow = FollowCheckBox.IsChecked == true;
        if (follow == _followRenames) return;
        _followRenames = follow;

        _ = ReloadHistoryAsync(follow);
    }

    private void OpenAtCommit_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedEntry;
        if (entry is not null)
        {
            _ = OpenAtCommitAsync(entry);
        }
    }

    private void OpenAtCommitEntry_Click(object sender, RoutedEventArgs e)
    {
        var entry = EntryFrom(sender) ?? SelectedEntry;
        if (entry is not null)
        {
            _ = OpenAtCommitAsync(entry);
        }
    }

    private async Task OpenAtCommitAsync(FileHistoryEntry entry)
    {
        HintText.Text = $"Opening \"{entry.Path}\" at {entry.ShortSha}…";

        try
        {
            var error = await _openAtCommitAsync(entry, _lifetimeCts.Token);
            if (_closed) return;

            HintText.Text = string.IsNullOrWhiteSpace(error)
                ? $"Opened \"{entry.Path}\" at {entry.ShortSha} in your default editor."
                : error;
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                HintText.Text = "Opening at commit was cancelled.";
            }
        }
        catch (Exception exception)
        {
            if (!_closed)
            {
                HintText.Text = $"Could not open at commit: {FirstLine(exception.Message)}";
            }
        }
    }

    private void CopySha_Click(object sender, RoutedEventArgs e)
    {
        var entry = EntryFrom(sender) ?? SelectedEntry;
        if (entry is null) return;

        try
        {
            Clipboard.SetText(entry.Sha);
            HintText.Text = $"Copied {entry.ShortSha}.";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        var entry = EntryFrom(sender) ?? SelectedEntry;
        if (entry is null) return;

        try
        {
            Clipboard.SetText(entry.Path);
            HintText.Text = $"Copied \"{entry.Path}\".";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private static FileHistoryEntry? EntryFrom(object sender) =>
        (sender as FrameworkElement)?.DataContext as FileHistoryEntry;

    // ────────────────────────────── Chrome / lifetime ──────────────────────────────

    private (int RequestId, CancellationToken Token) BeginLoad()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();

        // A load started for one purpose supersedes any other, so blame/diff/reload never race.
        _linkedCts?.Dispose();
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token, _lifetimeCts.Token);
        return (++_requestId, _linkedCts.Token);
    }

    private bool IsCurrent(int requestId) => !_closed && requestId == _requestId;

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _requestId++;
        try
        {
            _loadCts?.Cancel();
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed during shutdown.
        }
    }

    private void FilterByFile_Click(object sender, RoutedEventArgs e)
    {
        FilterByFileRequested = true;
        DialogChrome.CloseWithResult(this, true);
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

    private static string FirstLine(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Unknown error.";
        var line = message.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return line.Length == 0 ? "Unknown error." : line[0];
    }
}
