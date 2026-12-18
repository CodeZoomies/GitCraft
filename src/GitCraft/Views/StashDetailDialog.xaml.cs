using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

/// <summary>
/// Viewer for one stash: the message and branch it was saved on, what it saved (tracked
/// changes plus files that were untracked at the time), and the actions that act on it.
/// The diff loads through the caller's callback, so this window owns only presentation.
/// Choosing an action closes the dialog and returns it to the caller, which performs the
/// operation with the same confirmations as the sidebar commands; viewing never applies
/// anything by itself.
/// </summary>
public partial class StashDetailDialog : Window
{
    private readonly StashEntry _stash;
    private readonly Func<StashEntry, CancellationToken, Task<DiffDocument>> _loadDiffAsync;

    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _requestId;
    private bool _closed;

    public StashDetailDialog(
        StashEntry stash,
        Func<StashEntry, CancellationToken, Task<DiffDocument>> loadDiffAsync)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _stash = stash ?? throw new ArgumentNullException(nameof(stash));
        _loadDiffAsync = loadDiffAsync ?? throw new ArgumentNullException(nameof(loadDiffAsync));

        RefText.Text = _stash.RefName;
        MessageText.Text = _stash.DisplayMessage;
        MessageText.ToolTip = _stash.DisplayMessage;

        var meta = _stash.RefName;
        if (!string.IsNullOrWhiteSpace(_stash.Branch))
        {
            meta += $" · {_stash.Branch}";
        }

        if (!string.IsNullOrWhiteSpace(_stash.TipSha))
        {
            meta += $" · {ShortSha(_stash.TipSha)}";
        }

        MetaText.Text = meta;
        MetaText.ToolTip = meta;

        Loaded += (_, _) => _ = LoadDiffAsync();
    }

    /// <summary>The action chosen by the user; null when the dialog was closed.</summary>
    public StashDetailRequest? Request { get; private set; }

    // ────────────────────────────── Diff loading ──────────────────────────────

    private async Task LoadDiffAsync()
    {
        var (requestId, token) = BeginLoad();

        DiffList.ItemsSource = null;
        DiffEmptyPanel.Visibility = Visibility.Collapsed;
        DiffLoadingPanel.Visibility = Visibility.Visible;
        DiffTitleText.Text = string.Empty;
        DiffSubtitleText.Text = string.Empty;
        HintText.Text = "Loading stash…";

        try
        {
            var document = await _loadDiffAsync(_stash, token);
            if (!IsCurrent(requestId)) return;

            if (!document.HasContent)
            {
                DiffList.ItemsSource = null;
                ShowDiffEmpty(
                    "No changes to show",
                    "This stash has no tracked or untracked changes to show. It may hold only "
                    + "changes git cannot render as a text diff.");
                HintText.Text = "This stash has no changes to show.";
                return;
            }

            ShowDocument(document);
        }
        catch (OperationCanceledException)
        {
            // The dialog is closing.
        }
        catch (Exception exception)
        {
            if (!IsCurrent(requestId)) return;
            ShowDiffEmpty("Could not load stash", FirstLine(exception.Message));
            HintText.Text = $"Could not load stash: {FirstLine(exception.Message)}";
        }
        finally
        {
            if (IsCurrent(requestId))
            {
                DiffLoadingPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowDocument(DiffDocument document)
    {
        DiffEmptyPanel.Visibility = Visibility.Collapsed;

        var sections = document.FileSections;
        if (sections.Count > 1)
        {
            ChipsBorder.Visibility = Visibility.Visible;
            FileChipList.ItemsSource = sections;
            // Selecting the first chip raises SelectionChanged, which shows its lines.
            FileChipList.SelectedIndex = 0;
        }
        else if (sections.Count == 1)
        {
            ChipsBorder.Visibility = Visibility.Collapsed;
            FileChipList.ItemsSource = null;
            ShowSection(sections[0]);
        }
        else
        {
            // A diff with lines but no per-file sections (for example a binary-only stash):
            // show everything that was parsed under one heading.
            ChipsBorder.Visibility = Visibility.Collapsed;
            FileChipList.ItemsSource = null;
            DiffList.ItemsSource = document.Lines;
            DiffTitleText.Text = "All changes";
            DiffSubtitleText.Text = string.Empty;
        }

        HintText.Text = FormatSummary(document);
    }

    private void ShowSection(DiffFileSection section)
    {
        DiffList.ItemsSource = section.Lines;
        DiffTitleText.Text = section.Path;
        DiffSubtitleText.Text = section.HasCounts
            ? $"+{section.Additions} −{section.Deletions}"
            : string.Empty;
    }

    private void FileChipList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_closed) return;
        if (FileChipList.SelectedItem is DiffFileSection section)
        {
            ShowSection(section);
        }
    }

    private void ShowDiffEmpty(string title, string body)
    {
        DiffEmptyTitle.Text = title;
        DiffEmptyBody.Text = body;
        DiffEmptyPanel.Visibility = Visibility.Visible;
        DiffLoadingPanel.Visibility = Visibility.Collapsed;
    }

    private static string FormatSummary(DiffDocument document)
    {
        var files = document.FileSections.Count;
        var fileText = files == 1 ? "1 file" : $"{files} files";
        return $"{fileText} · +{document.Additions} −{document.Deletions}";
    }

    // ────────────────────────────── Actions ──────────────────────────────

    private void Apply_Click(object sender, RoutedEventArgs e) =>
        Choose(StashDetailActionKind.Apply);

    private void Pop_Click(object sender, RoutedEventArgs e) =>
        Choose(StashDetailActionKind.Pop);

    private void CreateBranch_Click(object sender, RoutedEventArgs e) =>
        Choose(StashDetailActionKind.CreateBranch);

    private void Drop_Click(object sender, RoutedEventArgs e) =>
        Choose(StashDetailActionKind.Drop);

    private void Choose(StashDetailActionKind action)
    {
        Request = new StashDetailRequest(_stash, action);
        DialogChrome.CloseWithResult(this, true);
    }

    // ────────────────────────────── Chrome / lifetime ──────────────────────────────

    private (int RequestId, CancellationToken Token) BeginLoad()
    {
        _requestId++;
        return (_requestId, _lifetimeCts.Token);
    }

    private bool IsCurrent(int requestId) => !_closed && requestId == _requestId;

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _requestId++;
        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed during shutdown.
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

    private static string ShortSha(string sha) => sha.Length <= 7 ? sha : sha[..7];

    private static string FirstLine(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Unknown error.";
        var line = message.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return line.Length == 0 ? "Unknown error." : line[0];
    }
}
