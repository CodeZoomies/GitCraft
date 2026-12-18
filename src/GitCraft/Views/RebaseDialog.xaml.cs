using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

/// <summary>
/// Interactive-rebase editor: the commits after the base in todo order (oldest first),
/// one action per row, reorder controls, and a reword prompt when a row becomes Reword.
/// Validates live with <see cref="RebaseTodoEntry.ValidatePlan"/> — the same rules the git
/// service enforces — and hands the edited plan back for the caller to run. Opening the
/// dialog changes nothing; cancelling leaves the repository untouched.
/// </summary>
public partial class RebaseDialog : Window
{
    private readonly ObservableCollection<RebaseRow> _rows = new();
    private bool _promptingForReword;

    public RebaseDialog(RebasePlan plan)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        var entries = plan?.Entries ?? Array.Empty<RebaseTodoEntry>();
        foreach (var entry in entries)
        {
            var row = new RebaseRow(entry);
            row.PropertyChanged += Row_PropertyChanged;
            _rows.Add(row);
        }

        EntryList.ItemsSource = _rows;

        var branch = string.IsNullOrWhiteSpace(plan?.BranchName) ? "the current branch" : plan!.BranchName;
        var baseDisplay = string.IsNullOrWhiteSpace(plan?.BaseShortSha) ? "the base commit" : plan!.BaseShortSha;
        var baseSubject = string.IsNullOrWhiteSpace(plan?.BaseSubject) ? string.Empty : $" \"{plan!.BaseSubject}\"";
        SummaryText.Text =
            $"Rebasing {branch} — replay {entries.Count} {(entries.Count == 1 ? "commit" : "commits")} "
            + $"after {baseDisplay}{baseSubject}.";

        var warning = plan?.PublishedWarningText ?? string.Empty;
        if (warning.Length > 0)
        {
            PublishedWarningText.Text = warning;
            PublishedWarningText.Visibility = Visibility.Visible;
        }

        if (_rows.Count > 0)
        {
            EntryList.SelectedIndex = 0;
        }

        Loaded += (_, _) => EntryList.Focus();
        UpdateValidation();
    }

    /// <summary>The edited plan when confirmed; null when cancelled.</summary>
    public IReadOnlyList<RebaseTodoEntry>? Entries { get; private set; }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RebaseRow.ActionText) && sender is RebaseRow row)
        {
            if (row.Entry.Action == RebaseAction.Reword && !_promptingForReword)
            {
                PromptForReword(row);
            }
        }

        UpdateValidation();
    }

    /// <summary>
    /// Asks for the new message when a row becomes Reword (prefilled with any prepared or
    /// original message so the body survives). Cancelling — or confirming an empty
    /// message — puts the row back to Pick rather than leaving a reword with no message.
    /// </summary>
    private void PromptForReword(RebaseRow row)
    {
        if (!TryPromptForMessage(row, out var message) || string.IsNullOrWhiteSpace(message))
        {
            _promptingForReword = true;
            try
            {
                row.ActionText = "Pick";
            }
            finally
            {
                _promptingForReword = false;
            }

            return;
        }

        row.Entry.Message = message;
        row.NotifyMessageChanged();
    }

    private bool TryPromptForMessage(RebaseRow row, out string? message)
    {
        _promptingForReword = true;
        try
        {
            var initial = !string.IsNullOrWhiteSpace(row.Entry.Message)
                ? row.Entry.Message
                : !string.IsNullOrWhiteSpace(row.Entry.OriginalMessage)
                    ? row.Entry.OriginalMessage
                    : row.Entry.Subject;
            var prompt = new MessagePromptDialog(
                "Reword commit",
                $"New message for {row.DisplaySha} \"{row.Subject}\":",
                initial)
            {
                Owner = this
            };
            var accepted = prompt.ShowDialog() == true;
            message = prompt.Value;
            return accepted;
        }
        finally
        {
            _promptingForReword = false;
        }
    }

    private void EditMessage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RebaseRow row) return;
        if (TryPromptForMessage(row, out var message) && !string.IsNullOrWhiteSpace(message))
        {
            row.Entry.Message = message;
            row.NotifyMessageChanged();
        }

        UpdateValidation();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) =>
        MoveRow(RowFrom(sender), -1);

    private void MoveDown_Click(object sender, RoutedEventArgs e) =>
        MoveRow(RowFrom(sender), +1);

    private static RebaseRow? RowFrom(object sender) =>
        (sender as FrameworkElement)?.DataContext as RebaseRow;

    private void MoveRow(RebaseRow? row, int delta)
    {
        if (row is null) return;
        var index = _rows.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _rows.Count) return;

        _rows.Move(index, target);
        EntryList.SelectedItem = row;
        EntryList.ScrollIntoView(row);
        UpdateValidation();
    }

    private void EntryList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Alt) return;

        if (e.Key == Key.Up)
        {
            e.Handled = true;
            MoveRow(EntryList.SelectedItem as RebaseRow, -1);
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            MoveRow(EntryList.SelectedItem as RebaseRow, +1);
        }
    }

    private void UpdateValidation()
    {
        if (HintText is null || ConfirmButton is null) return;

        var error = RebaseTodoEntry.ValidatePlan(_rows.Select(row => row.Entry).ToList());
        ConfirmButton.IsEnabled = error is null;
        if (error is not null)
        {
            HintText.Text = error;
            if (TryFindResource("Brush.Danger") is System.Windows.Media.Brush danger)
            {
                HintText.Foreground = danger;
            }
        }
        else
        {
            HintText.Text =
                "Rebasing rewrites these commits, so anything already pushed needs a force push afterwards.";
            if (TryFindResource("Brush.TextMuted") is System.Windows.Media.Brush muted)
            {
                HintText.Foreground = muted;
            }
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var entries = new List<RebaseTodoEntry>(_rows.Count);
        foreach (var row in _rows)
        {
            entries.Add(new RebaseTodoEntry
            {
                Sha = row.Entry.Sha,
                ShortSha = row.Entry.ShortSha,
                Subject = row.Entry.Subject,
                Action = row.Entry.Action,
                Message = row.Entry.Action is RebaseAction.Reword or RebaseAction.Squash
                    ? row.Entry.Message
                    : null,
                OriginalMessage = row.Entry.OriginalMessage
            });
        }

        if (RebaseTodoEntry.ValidatePlan(entries) is not null) return;

        Entries = entries;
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

    /// <summary>One editable todo row: wraps a plan entry and mirrors its action as picker text.</summary>
    private sealed class RebaseRow : INotifyPropertyChanged
    {
        private static readonly string[] SharedActionNames =
            { "Pick", "Reword", "Squash", "Fixup", "Drop", "Edit" };

        private string _actionText;

        public RebaseRow(RebaseTodoEntry entry)
        {
            Entry = entry;
            _actionText = entry.Action.ToString();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public RebaseTodoEntry Entry { get; }

        public IReadOnlyList<string> ActionNames => SharedActionNames;

        public string DisplaySha => Entry.DisplaySha;

        public string Subject => Entry.Subject;

        public string ActionText
        {
            get => _actionText;
            set
            {
                if (_actionText == value) return;
                _actionText = value;
                Entry.Action = Enum.TryParse<RebaseAction>(value, ignoreCase: true, out var action)
                    ? action
                    : RebaseAction.Pick;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MessageHint));
            }
        }

        public string MessageHint => Entry.Action switch
        {
            RebaseAction.Reword => string.IsNullOrWhiteSpace(Entry.Message)
                ? "New message needed"
                : $"New message: {FirstLine(Entry.Message)}",
            RebaseAction.Squash => "Combines into the commit above (messages combined)",
            RebaseAction.Fixup => "Folds into the commit above, keeping its message",
            RebaseAction.Drop => "Left out of the rewritten history",
            RebaseAction.Edit => "Stops the rebase at this commit",
            _ => string.Empty
        };

        public void NotifyMessageChanged() => OnPropertyChanged(nameof(MessageHint));

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        private static string FirstLine(string text)
        {
            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            var index = normalized.IndexOf('\n');
            return (index >= 0 ? normalized[..index] : normalized).Trim();
        }
    }
}
