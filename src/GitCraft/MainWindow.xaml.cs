using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GitCraft.Models;
using GitCraft.Services;
using GitCraft.Themes;
using GitCraft.ViewModels;
using GitCraft.Views;
using Microsoft.Win32;

namespace GitCraft;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private IntPtr _windowHandle;
    private RepositoryViewModel? _watchedRepository;

    // Column widths remembered across inspector/focus transitions (the splitters write to
    // the ColumnDefinitions directly, so the current widths are captured before collapsing).
    private double _branchesColumnWidth = 248;
    private double _centerColumnWidth = 420;
    private double _inspectorColumnWidth = 340;

    public MainWindow()
    {
        InitializeComponent();
        CurrentVersionText.Text = $"Version {UpdateService.CurrentVersionText}";

        var git = new GitService();
        var dialogs = new DialogService();
        _viewModel = new MainViewModel(git, dialogs);
        DataContext = _viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        // The background fetch pauses while another application is in front and catches up when
        // GitCraft comes back; the local refresh keeps running while the window is on screen
        // (see Window_StateChanged and the session-lock handler below). Application-level
        // activation, not the window's own: GitCraft's modal dialogs deactivate this window, and
        // treating each dialog close as "came back" would start a refresh and a due fetch right
        // as the dialog's operation begins.
        var application = Application.Current;
        EventHandler onAppActivated = (_, _) =>
        {
            _viewModel.SetWindowActive(true);
            OfferPendingUpdateSoon();
        };
        EventHandler onAppDeactivated = (_, _) => _viewModel.SetWindowActive(false);
        if (application is not null)
        {
            application.Activated += onAppActivated;
            application.Deactivated += onAppDeactivated;
        }

        // Nobody sees a locked screen, so the local refresh pauses with it. SystemEvents may
        // raise this on its own thread; the view model is touched on the dispatcher only.
        SessionSwitchEventHandler onSessionSwitch = (_, args) =>
        {
            bool? locked = args.Reason switch
            {
                SessionSwitchReason.SessionLock => true,
                SessionSwitchReason.SessionUnlock => false,
                _ => null
            };
            if (locked is bool value)
            {
                Dispatcher.BeginInvoke(() => _viewModel.SetSessionLocked(value));
            }
        };
        SystemEvents.SessionSwitch += onSessionSwitch;

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            if (application is not null)
            {
                application.Activated -= onAppActivated;
                application.Deactivated -= onAppDeactivated;
            }

            // A static event: left attached it would keep this window alive.
            SystemEvents.SessionSwitch -= onSessionSwitch;

            ThemeManager.ThemeChanged -= OnThemeChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            DetachWatchedRepository();
        };
    }

    /// <summary>
    /// The main row has four regions (branches, center, commit inspector, diff). Their widths
    /// depend on view-model state the XAML column definitions cannot express, so the active
    /// repository's inspector/focus changes re-lay the columns out here.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveRepository))
        {
            AttachWatchedRepository(_viewModel.ActiveRepository);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsSettingsOpen) && _viewModel.IsSettingsOpen)
        {
            UpdateStartMenuShortcutStatus();
        }
    }

    private void AttachWatchedRepository(RepositoryViewModel? repository)
    {
        if (ReferenceEquals(_watchedRepository, repository)) return;

        DetachWatchedRepository();
        _watchedRepository = repository;
        if (_watchedRepository is not null)
        {
            _watchedRepository.PropertyChanged += OnRepositoryPropertyChanged;
        }

        UpdateMainColumns();
    }

    private void DetachWatchedRepository()
    {
        if (_watchedRepository is not null)
        {
            _watchedRepository.PropertyChanged -= OnRepositoryPropertyChanged;
            _watchedRepository = null;
        }
    }

    private void OnRepositoryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RepositoryViewModel.IsCommitDiffFocused)
            or nameof(RepositoryViewModel.ShowCommitInspector)
            or nameof(RepositoryViewModel.SelectedCommit)
            or nameof(RepositoryViewModel.IsHistoryView)
            or nameof(RepositoryViewModel.IsChangesView))
        {
            UpdateMainColumns();
        }
    }

    private void UpdateMainColumns()
    {
        if (BranchesColumn is null || CenterColumn is null || InspectorColumn is null) return;

        var repository = _viewModel?.ActiveRepository;
        var focused = repository?.IsCommitDiffFocused == true;
        var inspector = repository?.ShowCommitInspector == true;

        if (!focused)
        {
            if (BranchesColumn.ActualWidth >= 170) _branchesColumnWidth = BranchesColumn.ActualWidth;
            if (CenterColumn.ActualWidth >= 200) _centerColumnWidth = CenterColumn.ActualWidth;
        }

        if (InspectorColumn.ActualWidth >= 200) _inspectorColumnWidth = InspectorColumn.ActualWidth;

        BranchesColumn.Width = new GridLength(focused ? 48 : _branchesColumnWidth);
        BranchesColumn.MinWidth = focused ? 48 : 200;
        BranchesColumn.MaxWidth = focused ? 48 : 380;
        BranchSplitterColumn.Width = new GridLength(focused ? 0 : 4);
        BranchSplitter.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;

        CenterColumn.Width = new GridLength(focused ? 0 : _centerColumnWidth);
        CenterColumn.MinWidth = focused ? 0 : 260;
        CenterColumn.MaxWidth = focused ? 0 : 620;
        HistorySplitterColumn.Width = new GridLength(focused ? 0 : 4);
        HistorySplitter.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;

        InspectorColumn.Width = new GridLength(inspector ? _inspectorColumnWidth : 0);
        InspectorColumn.MinWidth = inspector ? 240 : 0;
        InspectorColumn.MaxWidth = inspector ? 480 : 0;
        InspectorSplitterColumn.Width = new GridLength(inspector ? 4 : 0);
        InspectorSplitter.Visibility = inspector ? Visibility.Visible : Visibility.Collapsed;

        DiffColumn.MinWidth = inspector && !focused ? 200 : 220;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        var repository = _viewModel.ActiveRepository;
        if (repository?.IsCommitDiffFocused != true) return;

        // Let Escape keep its meaning inside editable text boxes (search/filter fields).
        if (Keyboard.FocusedElement is TextBox { IsReadOnly: false }) return;

        if (repository.ExitCommitDiffFocusCommand.CanExecute(null))
        {
            repository.ExitCommitDiffFocusCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void CommitFileTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        var repository = _viewModel.ActiveRepository;
        if (repository is null) return;

        if (e.NewValue is CommitFileTreeNode { File: { } file })
        {
            repository.SelectedDiffFile = file;
        }
        else if (e.NewValue is CommitFileTreeNode folder)
        {
            // Folders only expand/collapse; don't leave one highlighted as if it were a file.
            // Deferred: this event fires from inside the folder's GotFocus, and re-selecting the
            // file synchronously makes it grab focus back, which re-selects the folder, and so
            // on until the stack overflows. Normal priority still runs before the next render.
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                folder.IsSelected = false;
                repository.RefreshCommitFileTreeSelection();
            });
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTitleBarTheme(_windowHandle);

    // ────────────────────────────── Window chrome ──────────────────────────────

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero) return;

            _windowHandle = handle;
            ApplyTitleBarTheme(handle);

            var rounded = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));

            // A WindowStyle=None window maximizes to the full monitor by default, which lets the
            // taskbar cover the bottom of the app. Constrain maximize to the monitor work area.
            HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        }
        catch
        {
            // Native chrome is cosmetic; never fail startup for it.
        }
    }

    private static void ApplyTitleBarTheme(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;

        try
        {
            var dark = ThemeManager.Current.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
            {
                // Older Windows 10 builds use attribute 19.
                DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
            }
        }
        catch
        {
            // Native chrome is cosmetic.
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
            // DragMove throws if the button was released before the call.
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeGlyph is not null)
        {
            MaximizeGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        }

        // A minimized window shows nothing, so the local refresh pauses until it is restored.
        _viewModel.SetWindowMinimized(WindowState == WindowState.Minimized);
    }

    // ────────────────────────────── Startup / drag & drop ──────────────────────────────

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AttachWatchedRepository(_viewModel.ActiveRepository);

        try
        {
            ShowFirstRunThemePickerIfNeeded();
            ShowFirstRunRepositoryRootPickerIfNeeded();
            EnsureStartMenuShortcut();
            await _viewModel.InitializeAsync();
        }
        catch
        {
            // The view model reports expected failures through the status bar.
        }

        StartUpdateChecks();
    }

    // ────────────────────────────── Updates ──────────────────────────────

    private readonly UpdateService _updateService = new();
    private DispatcherTimer? _updateTimer;
    private UpdateRelease? _pendingUpdate;
    private bool _updateCheckRunning;
    private bool _updateDialogOpen;

    /// <summary>
    /// Published builds check GitHub for a newer release a few seconds after startup (once the
    /// first-run prompts and the restored tabs are done) and then once a day. A found release
    /// waits until GitCraft is in front, no dialog is open and no operation is running.
    /// </summary>
    private void StartUpdateChecks()
    {
        if (!UpdateService.IsSupported) return;

        _updateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        _updateTimer.Tick += async (_, _) =>
        {
            // First tick after 10 s, then every minute: cheap, because GitHub is asked at most
            // once a day; the ticks only offer a release that had to wait.
            _updateTimer.Interval = TimeSpan.FromMinutes(1);
            await RunUpdateCheckAsync(manual: false);
        };
        _updateTimer.Start();
        Closed += (_, _) => _updateTimer?.Stop();
    }

    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(23);
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;

    private async Task RunUpdateCheckAsync(bool manual)
    {
        if (_updateCheckRunning || _updateDialogOpen) return;

        if (!manual)
        {
            if (!_viewModel.CheckForUpdates) return;

            // Offer a release found earlier that had to wait (busy, dialog open, in the background).
            if (_pendingUpdate is not null)
            {
                TryOfferUpdate(_pendingUpdate, manual: false);
                return;
            }

            if (DateTime.UtcNow - _lastUpdateCheckUtc < UpdateCheckInterval) return;
        }

        _updateCheckRunning = true;
        SetUpdateStatus(manual ? "Checking for updates…" : null);
        try
        {
            var release = await _updateService.CheckAsync();
            // Stamped only when GitHub answered: a failed check must not wait a whole day.
            _lastUpdateCheckUtc = DateTime.UtcNow;

            if (release is null)
            {
                SetUpdateStatus(manual ? $"GitCraft {UpdateService.CurrentVersionText} is the latest version." : null);
                return;
            }

            if (!manual && !UpdateReleaseParser.ShouldOffer(release, _viewModel.SkippedUpdateVersion)) return;

            SetUpdateStatus(manual ? $"GitCraft {release.DisplayVersion} is available." : null);
            TryOfferUpdate(release, manual);
        }
        catch
        {
            // Offline or rate limited: try again in about an hour, not on the next minute tick
            // (GitHub's unauthenticated limit is shared by everyone behind the same address).
            _lastUpdateCheckUtc = DateTime.UtcNow - UpdateCheckInterval + TimeSpan.FromHours(1);
            SetUpdateStatus(manual ? "Couldn't reach GitHub. Check your connection and try again." : null);
        }
        finally
        {
            _updateCheckRunning = false;
        }
    }

    /// <summary>
    /// Shows the update dialog now if it would not interrupt anything; otherwise keeps the
    /// release for the next tick or for when GitCraft comes back to the front. A manual check ("Check now" in Settings) always shows it.
    /// </summary>
    private void TryOfferUpdate(UpdateRelease release, bool manual)
    {
        var interrupting = !IsActive || OwnedWindows.Count > 0 || _viewModel.IsAnyOperationRunning;
        if (!manual && interrupting)
        {
            _pendingUpdate = release;
            return;
        }

        _pendingUpdate = null;
        _updateDialogOpen = true;
        try
        {
            var dialog = new UpdateDialog(release, _updateService, ConfirmRestartForUpdate, _viewModel.SaveSessionNow)
            {
                Owner = this
            };
            dialog.ShowDialog();

            switch (dialog.Result)
            {
                case UpdateDialogResult.Installed:
                    Application.Current.Shutdown();
                    break;
                case UpdateDialogResult.Skip:
                    _viewModel.SkipUpdateVersion(release.DisplayVersion);
                    break;
            }
        }
        finally
        {
            _updateDialogOpen = false;
        }
    }

    /// <summary>Asks before restarting when an operation is running or a commit message would be lost.</summary>
    private bool ConfirmRestartForUpdate()
    {
        if (_viewModel.IsAnyOperationRunning)
        {
            new MessageDialog(
                "Update",
                "A Git operation is still running. Wait for it to finish, then choose Update now again.",
                isError: false)
            {
                Owner = this
            }.ShowDialog();
            return false;
        }

        var unfinished = _viewModel.RepositoriesWithUnfinishedCommitMessage;
        if (unfinished.Count == 0) return true;

        var dialog = new ConfirmDialog(
            "Discard commit messages?",
            "GitCraft restarts to finish the update, and commit messages you haven't committed yet are not kept.\n\n"
                + "Unfinished message in: " + string.Join(", ", unfinished) + "\n\n"
                + "Copy the text first if you need it.",
            "Update anyway",
            destructive: true,
            cancelText: "Cancel")
        {
            Owner = this
        };
        return dialog.ShowDialog() == true;
    }

    /// <summary>Back in front: offer a release that waited, once activation has settled.</summary>
    private void OfferPendingUpdateSoon()
    {
        if (_pendingUpdate is null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (_pendingUpdate is { } pending && !_updateDialogOpen && _viewModel.CheckForUpdates)
            {
                TryOfferUpdate(pending, manual: false);
            }
        }));
    }

    private async void CheckForUpdatesNow_Click(object sender, RoutedEventArgs e)
    {
        if (!UpdateService.IsSupported)
        {
            SetUpdateStatus("This build can't update itself. Updates work in the downloaded GitCraft.exe.");
            return;
        }

        await RunUpdateCheckAsync(manual: true);
    }

    private void SetUpdateStatus(string? text)
    {
        if (UpdateStatusText is null || text is null) return;
        UpdateStatusText.Text = text;
    }

    /// <summary>
    /// On the very first start (no settings file yet, and no theme chosen since), ask the user to
    /// pick a palette with live preview. Confirming persists the pick; skipping keeps the default.
    /// Either way the choice is recorded so the picker is shown only once. Existing installs that
    /// predate the picker report <see cref="MainViewModel.HasChosenTheme"/> as true and skip this.
    /// </summary>
    private void ShowFirstRunThemePickerIfNeeded()
    {
        if (_viewModel.HasChosenTheme) return;

        try
        {
            var dialog = new ThemeWelcomeDialog(_viewModel.SelectedTheme) { Owner = this };
            var confirmed = dialog.ShowDialog() == true;
            _viewModel.CompleteFirstRunThemeSelection(
                confirmed ? dialog.SelectedTheme : ThemeManager.Default);
        }
        catch
        {
            // The picker must never block startup: keep the default theme and don't ask again.
            try
            {
                _viewModel.CompleteFirstRunThemeSelection(ThemeManager.Default);
            }
            catch
            {
                // Persistence is best-effort; the app still starts with the default palette.
            }
        }
    }

    /// <summary>
    /// When no repository root folder has been chosen yet, ask where the user's repositories
    /// live so clones and the repository browser have a home root. Choosing a folder stores it
    /// (creating it if needed); skipping records that the question was asked so it is not
    /// repeated on every start — the folder can still be set later in Settings. Existing
    /// installs that already have a root (or a legacy default clone folder) skip this.
    /// </summary>
    private void ShowFirstRunRepositoryRootPickerIfNeeded()
    {
        if (!_viewModel.NeedsRepositoryRootSelection) return;

        try
        {
            var dialog = new RepositoryRootWelcomeDialog(RepositoryFolderBrowser.SuggestRootFolder())
            {
                Owner = this
            };
            var confirmed = dialog.ShowDialog() == true;
            _viewModel.CompleteFirstRunRepositoryRootSelection(
                confirmed ? dialog.SelectedRoot : null);
        }
        catch
        {
            // The picker must never block startup: record that it was asked and move on.
            try
            {
                _viewModel.CompleteFirstRunRepositoryRootSelection(null);
            }
            catch
            {
                // Persistence is best-effort; the app still starts without a root folder.
            }
        }
    }

    /// <summary>
    /// GitCraft is portable, and Windows Search only finds apps with a Start menu entry. On the
    /// first start of a published build, ask once whether to add a Start menu shortcut. Once one
    /// exists, keep it pointing at this exe (the folder may have been moved or replaced by a
    /// newer version) without asking again. Never blocks startup.
    /// </summary>
    private void EnsureStartMenuShortcut()
    {
        try
        {
            if (!StartMenuShortcut.IsSupported) return;

            if (StartMenuShortcut.Exists())
            {
                if (!StartMenuShortcut.PointsToCurrentExecutable()) StartMenuShortcut.CreateOrUpdate();
                _viewModel.CompleteStartMenuShortcutPrompt();
                return;
            }

            if (_viewModel.HasAnsweredStartMenuShortcut) return;

            var dialog = new ConfirmDialog(
                "Add GitCraft to the Start menu?",
                "GitCraft runs without an installer, so Windows doesn't know about it yet.\n\n"
                    + "Add a Start menu shortcut so you can find GitCraft quickly: press the Windows key, "
                    + "type \"GitCraft\" and press Enter. You can also pin it to Start or the taskbar from there.\n\n"
                    + "No admin rights are needed. You can add or remove the shortcut later in Settings.",
                "Add to Start menu",
                destructive: false,
                cancelText: "Not now")
            {
                Owner = this
            };
            var accepted = dialog.ShowDialog() == true;
            _viewModel.CompleteStartMenuShortcutPrompt();

            if (accepted && StartMenuShortcut.CreateOrUpdate() is { } error)
            {
                new MessageDialog("Start menu shortcut", $"The shortcut could not be created:\n\n{error}", isError: true)
                {
                    Owner = this
                }.ShowDialog();
            }
        }
        catch
        {
            // Best-effort: a missing shortcut must never stop the app from starting.
        }
    }

    private void AddStartMenuShortcut_Click(object sender, RoutedEventArgs e)
    {
        var error = StartMenuShortcut.CreateOrUpdate();
        _viewModel.CompleteStartMenuShortcutPrompt();
        UpdateStartMenuShortcutStatus(error is null ? null : $"Could not create the shortcut: {error}");
    }

    private void RemoveStartMenuShortcut_Click(object sender, RoutedEventArgs e)
    {
        var error = StartMenuShortcut.Remove();
        UpdateStartMenuShortcutStatus(error is null ? null : $"Could not remove the shortcut: {error}");
    }

    /// <summary>Refreshes the Settings card: current state plus which buttons make sense.</summary>
    private void UpdateStartMenuShortcutStatus(string? error = null)
    {
        if (!StartMenuShortcut.IsSupported)
        {
            AddStartMenuShortcutButton.IsEnabled = false;
            RemoveStartMenuShortcutButton.IsEnabled = StartMenuShortcut.Exists();
            StartMenuShortcutStatusText.Text = error
                ?? "Available in the published GitCraft.exe (not in development builds).";
            return;
        }

        var exists = StartMenuShortcut.Exists();
        var current = exists && StartMenuShortcut.PointsToCurrentExecutable();
        AddStartMenuShortcutButton.Content = exists && !current ? "Update shortcut" : "Add to Start menu";
        AddStartMenuShortcutButton.IsEnabled = !current;
        RemoveStartMenuShortcutButton.IsEnabled = exists;
        StartMenuShortcutStatusText.Text = error ?? (current
            ? "GitCraft is in the Start menu. Type \"GitCraft\" in Windows Search to open it."
            : exists
                ? "The shortcut points to another copy of GitCraft.exe."
                : "Not in the Start menu yet.");
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;

            var path = paths[0];
            if (File.Exists(path)) path = Path.GetDirectoryName(path) ?? path;

            await _viewModel.OpenRepositoryAsync(path);
        }
        catch
        {
            // OpenRepositoryAsync already surfaces friendly errors.
        }
    }

    // ────────────────────────────── Search ──────────────────────────────

    private void Find_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = _viewModel.HasRepository;
        e.Handled = true;
    }

    private void Find_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        var repository = _viewModel.ActiveRepository;
        if (repository is null) return;

        // The search box lives in the History panel, which the focused diff collapses.
        if (repository.IsCommitDiffFocused) repository.ExitCommitDiffFocus();
        repository.IsHistoryView = true;
        CommitSearchBox.Focus();
        CommitSearchBox.SelectAll();
        e.Handled = true;
    }

    // ────────────────────────────── Branches ──────────────────────────────

    private void ThemeList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The list never scrolls itself; hand the wheel to the surrounding ScrollViewer.
        if (e.Handled || sender is not UIElement element) return;
        if (VisualTreeHelper.GetParent(element) is not UIElement parent) return;
        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        });
    }

    private void BranchPicker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not RepositoryViewModel repository) return;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            MaxHeight = 420
        };

        foreach (var branch in repository.LocalBranches)
        {
            var item = new MenuItem
            {
                Header = branch.Name,
                IsCheckable = false,
                IsChecked = branch.IsCurrent,
                Tag = branch
            };
            item.Click += (_, _) =>
            {
                if (!branch.IsCurrent && repository.CheckoutBranchCommand.CanExecute(branch))
                {
                    repository.CheckoutBranchCommand.Execute(branch);
                }
            };
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0) return;
        menu.IsOpen = true;
    }

    private void BranchSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyBranchFilter();

    private void ApplyBranchFilter()
    {
        var repository = _viewModel?.ActiveRepository;
        if (repository is null) return;

        var text = BranchSearchBox?.Text?.Trim() ?? string.Empty;

        ApplyBranchFilter(
            CollectionViewSource.GetDefaultView(repository.LocalBranches),
            repository.LocalBranches,
            text);
        ApplyBranchFilter(
            CollectionViewSource.GetDefaultView(repository.RemoteBranches),
            repository.RemoteBranches,
            text);
    }

    /// <summary>
    /// Filters branch rows by name, keeping the ancestors of every match visible so a nested
    /// branch still shows the branch it belongs to.
    /// </summary>
    private static void ApplyBranchFilter(
        System.ComponentModel.ICollectionView view,
        IEnumerable<BranchInfo> branches,
        string text)
    {
        if (text.Length == 0)
        {
            view.Filter = null;
            view.Refresh();
            return;
        }

        var list = branches.ToList();
        var byFullName = list
            .Where(b => !string.IsNullOrEmpty(b.FullName))
            .GroupBy(b => b.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var visible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in list)
        {
            if (!MatchesBranch(branch, text))
            {
                continue;
            }

            BranchInfo? current = branch;
            var guard = 0;
            while (current is not null && guard++ < 64)
            {
                visible.Add(current.FullName);
                if (string.IsNullOrEmpty(current.ParentFullName)
                    || !byFullName.TryGetValue(current.ParentFullName, out var parent))
                {
                    break;
                }

                current = parent;
            }
        }

        view.Filter = item => item is BranchInfo branch && visible.Contains(branch.FullName);
        view.Refresh();
    }

    private static bool MatchesBranch(BranchInfo? branch, string text)
    {
        if (branch is null) return false;
        if (text.Length == 0) return true;

        return branch.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
               || (branch.Upstream?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void BranchList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: BranchInfo branch })
        {
            var repository = _viewModel.ActiveRepository;
            if (repository is not null) repository.SelectedBranch = branch;
        }
    }

    private void BranchList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: BranchInfo branch } listBox) return;
        if (listBox.SelectedItem is null) return;

        var repository = _viewModel.ActiveRepository;
        if (repository is not null && repository.CheckoutBranchCommand.CanExecute(branch))
        {
            repository.CheckoutBranchCommand.Execute(branch);
        }
    }

    private void StashList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: StashEntry stash }) return;

        var repository = _viewModel.ActiveRepository;
        if (repository is not null && repository.ApplyStashCommand.CanExecute(stash))
        {
            repository.ApplyStashCommand.Execute(stash);
        }
    }

    private void TagList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: TagInfo tag }) return;

        var repository = _viewModel.ActiveRepository;
        if (repository is not null && repository.CheckoutTagCommand.CanExecute(tag))
        {
            repository.CheckoutTagCommand.Execute(tag);
        }
    }

    // ────────────────────────────── Changes / commits ──────────────────────────────

    /// <summary>
    /// Changes and the branch sidebar stack ListBoxes that have their own scrolling disabled inside
    /// one outer ScrollViewer. A nested ListBox can consume the wheel before that pane sees it, so
    /// drive the pane directly from the window's preview tunnel. Text editors and the pane's own
    /// scrollbar keep their native wheel behaviour.
    /// </summary>
    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        if (e.OriginalSource is not DependencyObject source) return;
        if (IsInside<TextBoxBase>(source) || IsInside<ScrollBar>(source)) return;

        ScrollViewer? viewer = null;
        if (IsInsideViewer(source, ChangesScrollViewer)) viewer = ChangesScrollViewer;
        else if (IsInsideViewer(source, BranchesScrollViewer)) viewer = BranchesScrollViewer;
        if (viewer is null || viewer.ScrollableHeight <= 0) return;

        var notches = e.Delta / 120.0;
        var lines = SystemParameters.WheelScrollLines;
        var step = lines > 0 ? lines * 16.0 : viewer.ViewportHeight * 0.9;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - (notches * step));
        e.Handled = true;
    }

    private static bool IsInsideViewer(DependencyObject? source, ScrollViewer viewer)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, viewer)) return true;
            source = ParentOf(source);
        }

        return false;
    }

    private static bool IsInside<T>(DependencyObject? source)
        where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T) return true;
            source = ParentOf(source);
        }

        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject? source) =>
        source switch
        {
            ContentElement content =>
                ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent,
            Visual => VisualTreeHelper.GetParent(source),
            _ => null
        };

    private void ChangeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ChangeEntry entry })
        {
            var repository = _viewModel.ActiveRepository;
            if (repository is not null) repository.SelectedChange = entry;
        }
    }

    /// <summary>Switching to another file in a commit should start at the top of that file's diff.</summary>
    private void DiffFileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0) return;

        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() =>
            {
                if (DiffList.Items.Count > 0)
                {
                    DiffList.ScrollIntoView(DiffList.Items[0]);
                }

                if (SideBySideDiffList.Items.Count > 0)
                {
                    SideBySideDiffList.ScrollIntoView(SideBySideDiffList.Items[0]);
                }
            }));
    }

    private void CommitBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;

        e.Handled = true;
        var repository = _viewModel.ActiveRepository;
        if (repository is not null && repository.CommitCommand.CanExecute(null))
        {
            repository.CommitCommand.Execute(null);
        }
    }

    // ────────────────────────────── Settings browse buttons ──────────────────────────────

    private void BrowseGitExecutable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose git.exe",
            Filter = "Git executable (git.exe)|git.exe|Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };
        SetInitialDirectory(dialog, _viewModel.GitExecutablePath);

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.GitExecutablePath = dialog.FileName;
        }
    }

    private void BrowseRepositoryRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose your repositories root folder",
            Multiselect = false
        };
        SetInitialDirectory(_viewModel.RepositoryRootPath, value => dialog.InitialDirectory = value);

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.RepositoryRootPath = dialog.FolderName;
        }
    }

    private void BrowseCommitTemplate_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a commit message template",
            Filter = "Text files (*.txt)|*.txt|Template files|*template*|All files (*.*)|*.*",
            CheckFileExists = true
        };
        SetInitialDirectory(dialog, _viewModel.CommitTemplatePath);

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.CommitTemplatePath = dialog.FileName;
        }
    }

    private void BrowseExternalEditor_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose an editor executable",
            Filter = "Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };
        SetInitialDirectory(dialog, _viewModel.ExternalEditorCommand);

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.ExternalEditorCommand = dialog.FileName;
        }
    }

    private static void SetInitialDirectory(FileDialog dialog, string? currentPath) =>
        SetInitialDirectory(currentPath, value => dialog.InitialDirectory = value);

    private static void SetInitialDirectory(string? currentPath, Action<string> apply)
    {
        if (string.IsNullOrWhiteSpace(currentPath)) return;

        try
        {
            var directory = Directory.Exists(currentPath)
                ? currentPath
                : Path.GetDirectoryName(currentPath);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                apply(directory);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed stored path should not break the picker.
        }
    }

    // ────────────────────────────── Native chrome ──────────────────────────────

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MONITOR_DEFAULTTONEAREST = 0x00000002;

    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            ApplyWorkAreaToMaximize(hwnd, lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Keeps a maximized borderless window inside the monitor's working area so the taskbar
    /// (or a docked app bar) never covers the footer.
    /// </summary>
    private static void ApplyWorkAreaToMaximize(IntPtr hwnd, IntPtr lParam)
    {
        if (lParam == IntPtr.Zero) return;

        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        info.ptMaxPosition.X = monitorInfo.rcWork.Left - monitorInfo.rcMonitor.Left;
        info.ptMaxPosition.Y = monitorInfo.rcWork.Top - monitorInfo.rcMonitor.Top;
        info.ptMaxSize.X = monitorInfo.rcWork.Right - monitorInfo.rcWork.Left;
        info.ptMaxSize.Y = monitorInfo.rcWork.Bottom - monitorInfo.rcWork.Top;
        Marshal.StructureToPtr(info, lParam, false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO monitorInfo);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
