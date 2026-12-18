using System.Windows;
using System.Windows.Input;
using GitCraft.Models;

namespace GitCraft.Views;

/// <summary>
/// Remotes manager: the configured remotes with their fetch and (when different) push URLs,
/// plus Add / Edit URL / Remove / Copy URL / Fetch / Push choices. Add and edit collect their
/// input in an inline form; every action then closes the dialog and returns a
/// <see cref="RemoteRequest"/> for the caller to execute, so confirmations, the busy state
/// and refreshing happen in exactly one place (the view model). Copy URL is the exception:
/// it stays in the dialog. Opening the dialog never changes anything by itself.
/// </summary>
public partial class RemotesDialog : Window
{
    private enum FormMode
    {
        None,
        Add,
        Edit
    }

    private readonly string _targetDisplay;
    private readonly bool _canPush;
    private FormMode _formMode = FormMode.None;

    /// <summary>The remote being edited, when the form is in edit mode.</summary>
    private RemoteInfo? _editingRemote;

    public RemotesDialog(IReadOnlyList<RemoteInfo> remotes, string targetDisplay, bool canPush)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _targetDisplay = string.IsNullOrWhiteSpace(targetDisplay) ? "HEAD" : targetDisplay;
        _canPush = canPush;

        RemoteList.ItemsSource = remotes;
        TargetText.Text = canPush
            ? $"Current branch: {_targetDisplay}"
            : $"Detached HEAD at {_targetDisplay} — check out a branch to push it";
        EmptyPanel.Visibility = remotes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (remotes.Count > 0)
        {
            RemoteList.SelectedIndex = 0;
        }

        Loaded += (_, _) =>
        {
            if (remotes.Count > 0)
            {
                RemoteList.Focus();
            }
            else
            {
                AddButton.Focus();
            }
        };

        UpdateActions();
    }

    /// <summary>The action chosen by the user; null when the dialog was closed.</summary>
    public RemoteRequest? Request { get; private set; }

    private RemoteInfo? SelectedRemote => RemoteList.SelectedItem as RemoteInfo;

    private bool IsFormOpen => _formMode != FormMode.None;

    private void RemoteList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => UpdateActions();

    private void RemoteList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedRemote is not null && !IsFormOpen)
        {
            OpenEditForm(SelectedRemote);
        }
    }

    // ────────────────────────────── Actions ──────────────────────────────

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        _editingRemote = null;
        _formMode = FormMode.Add;
        FormTitle.Text = "Add remote";
        FormSaveButton.Content = "Add remote";
        NameBox.IsEnabled = true;
        NameBox.Text = string.Empty;
        UrlBox.Text = string.Empty;
        PushOnlyBox.Visibility = Visibility.Collapsed;
        PushOnlyBox.IsChecked = false;
        ShowForm();
        NameBox.Focus();
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRemote is not null)
        {
            OpenEditForm(SelectedRemote);
        }
    }

    private void OpenEditForm(RemoteInfo remote)
    {
        _editingRemote = remote;
        _formMode = FormMode.Edit;
        FormTitle.Text = $"Edit \"{remote.Name}\"";
        FormSaveButton.Content = "Save URL";
        NameBox.IsEnabled = false;
        NameBox.Text = remote.Name;
        UrlBox.Text = remote.Url;
        PushOnlyBox.Visibility = Visibility.Visible;
        PushOnlyBox.IsChecked = false;
        ShowForm();
        UrlBox.Focus();
        UrlBox.SelectAll();
    }

    private void Remove_Click(object sender, RoutedEventArgs e) =>
        Choose(new RemoteRequest { Action = RemoteActionKind.Remove, Name = SelectedRemote?.Name ?? string.Empty });

    private void Fetch_Click(object sender, RoutedEventArgs e) =>
        Choose(new RemoteRequest { Action = RemoteActionKind.Fetch, Name = SelectedRemote?.Name ?? string.Empty });

    private void Push_Click(object sender, RoutedEventArgs e) =>
        Choose(new RemoteRequest { Action = RemoteActionKind.Push, Name = SelectedRemote?.Name ?? string.Empty });

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        var remote = SelectedRemote;
        if (remote is null || string.IsNullOrWhiteSpace(remote.DisplayUrl)) return;

        try
        {
            Clipboard.SetText(remote.DisplayUrl);
            HintText.Text = $"Copied the fetch URL for {remote.Name}.";
        }
        catch (Exception exception)
        {
            HintText.Text = $"Could not copy: {exception.Message}";
        }
    }

    private void Choose(RemoteRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) return;
        Request = request;
        DialogChrome.CloseWithResult(this, true);
    }

    // ────────────────────────────── Add / edit form ──────────────────────────────

    private void ShowForm()
    {
        FormPanel.Visibility = Visibility.Visible;
        UpdateValidation();
        UpdateActions();
    }

    private void HideForm()
    {
        _formMode = FormMode.None;
        _editingRemote = null;
        FormPanel.Visibility = Visibility.Collapsed;
        UpdateActions();
        RemoteList.Focus();
    }

    private void Form_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => UpdateValidation();

    private void PushOnlyBox_Changed(object sender, RoutedEventArgs e)
    {
        // Loading the URL for the side being edited, so Save never silently reuses the other side's.
        if (_editingRemote is null || UrlBox is null) return;
        UrlBox.Text = PushOnlyBox.IsChecked == true ? _editingRemote.PushUrlDisplay : _editingRemote.DisplayUrl;
    }

    private void UpdateValidation()
    {
        if (FormValidationText is null || FormSaveButton is null) return;

        var name = NameBox.Text.Trim();
        var url = UrlBox.Text.Trim();
        string? error = null;

        if (_formMode == FormMode.Add)
        {
            if (name.Length == 0) error = "Enter a remote name.";
            else if (name.StartsWith('-')) error = "Remote names cannot start with '-'.";
            else if (name.Any(char.IsWhiteSpace)) error = "Remote names cannot contain spaces.";
        }

        if (error is null)
        {
            if (url.Length == 0) error = "Enter a remote URL.";
            else if (url.StartsWith('-')) error = "That URL is not valid.";
        }

        FormValidationText.Text = error ?? string.Empty;
        FormSaveButton.IsEnabled = error is null;
    }

    private void FormSave_Click(object sender, RoutedEventArgs e)
    {
        if (!IsFormOpen) return;

        var name = _formMode == FormMode.Edit
            ? (_editingRemote?.Name ?? string.Empty)
            : NameBox.Text.Trim();
        var url = UrlBox.Text.Trim();

        if (name.Length == 0 || url.Length == 0)
        {
            UpdateValidation();
            return;
        }

        Request = new RemoteRequest
        {
            Action = _formMode == FormMode.Edit ? RemoteActionKind.EditUrl : RemoteActionKind.Add,
            Name = name,
            Url = url,
            PushOnly = _formMode == FormMode.Edit && PushOnlyBox.IsChecked == true
        };

        DialogChrome.CloseWithResult(this, true);
    }

    private void FormCancel_Click(object sender, RoutedEventArgs e) => HideForm();

    // ────────────────────────────── Enablement / hint ──────────────────────────────

    private void UpdateActions()
    {
        if (AddButton is null) return;

        var hasSelection = SelectedRemote is not null;
        var formOpen = IsFormOpen;

        AddButton.IsEnabled = !formOpen;
        EditButton.IsEnabled = hasSelection && !formOpen;
        RemoveButton.IsEnabled = hasSelection && !formOpen;
        CopyButton.IsEnabled = hasSelection && !formOpen;
        FetchButton.IsEnabled = hasSelection && !formOpen;
        PushButton.IsEnabled = hasSelection && _canPush && !formOpen;

        if (formOpen) return;

        var remote = SelectedRemote;
        if (remote is null)
        {
            HintText.Text = RemoteList.Items.Count == 0
                ? "Add a remote to get started."
                : "Select a remote to edit, remove, fetch or push to it.";
        }
        else if (remote.HasSeparatePushUrl)
        {
            HintText.Text = "This remote pushes to a different URL than it fetches from.";
        }
        else
        {
            HintText.Text = "Fetch and push use the same URL.";
            HintText.ToolTip = remote.DisplayUrl;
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
            if (IsFormOpen)
            {
                HideForm();
            }
            else
            {
                DialogChrome.CloseWithResult(this, false);
            }

            return;
        }

        if (e.Key == Key.Enter && IsFormOpen && FormSaveButton.IsEnabled)
        {
            e.Handled = true;
            FormSave_Click(FormSaveButton, new RoutedEventArgs());
        }
    }
}
