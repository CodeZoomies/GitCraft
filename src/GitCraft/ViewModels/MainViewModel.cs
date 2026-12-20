using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using GitCraft.Models;
using GitCraft.Services;
using GitCraft.Themes;

namespace GitCraft.ViewModels;

/// <summary>
/// The workspace shell: owns the open repository tabs, which one is active, and the
/// open/clone/recent commands. Each tab keeps its own <see cref="RepositoryViewModel"/>
/// so switching preserves selection, scroll position and draft commit messages.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged
{
    private const string AppName = "GitCraft";
    private const string WelcomeStatus = "Open a repository to get started.";

    private readonly IGitService _git;
    private readonly IDialogService _dialogs;
    private readonly RecentRepositoriesStore _recentStore;
    private readonly List<RelayCommandBase> _commands = new();
    private readonly DispatcherTimer _autoRefreshTimer;
    private readonly DispatcherTimer _autoFetchTimer;

    private AppSettings _settings;
    private RepositoryViewModel? _activeRepository;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private string _statusMessage = "Ready";
    private bool _statusIsError;
    private bool _initialized;
    private bool _suppressSessionSave;
    private bool _isSettingsOpen;
    private bool _autoFetchRunning;
    private bool _autoFetchPending;
    private bool _isWindowActive = true;
    private bool _isWindowMinimized;
    private bool _isSessionLocked;
    private string? _reportedMissingGitExecutable;

    public MainViewModel(IGitService git, IDialogService dialogs)
        : this(git, dialogs, new RecentRepositoriesStore())
    {
    }

    internal MainViewModel(IGitService git, IDialogService dialogs, RecentRepositoriesStore recentStore)
    {
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _recentStore = recentStore ?? throw new ArgumentNullException(nameof(recentStore));
        _settings = _recentStore.LoadAppSettings();
        ThemeManager.Apply(_settings.ThemeId);
        _git.GitExecutablePath = _settings.GitExecutablePath;

        Repositories = new ObservableCollection<RepositoryViewModel>();
        RecentRepositories = new ObservableCollection<string>();

        _autoRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_settings.NormalizedAutoRefreshSeconds)
        };
        _autoRefreshTimer.Tick += OnAutoRefreshTick;
        UpdateAutoRefreshTimer();

        _autoFetchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_settings.NormalizedAutoFetchSeconds)
        };
        _autoFetchTimer.Tick += OnAutoFetchTick;
        UpdateAutoFetchTimer();

        OpenRepositoryCommand = Register(new AsyncRelayCommand(_ => OpenRepositoryInteractiveAsync(), _ => !IsBusy));
        CloneRepositoryCommand = Register(new AsyncRelayCommand(_ => CloneRepositoryInteractiveAsync(), _ => !IsBusy));
        BrowseRepositoriesCommand = Register(new AsyncRelayCommand(_ => BrowseRepositoriesInteractiveAsync(), _ => !IsBusy));
        OpenRecentCommand = Register(new AsyncRelayCommand(
            p => p is string path ? OpenRepositoryAsync(path) : Task.CompletedTask,
            p => !IsBusy && p is string));
        CloseRepositoryCommand = Register(new RelayCommand(
            p => CloseRepository(p as RepositoryViewModel),
            _ => Repositories.Count > 0));
        NextRepositoryCommand = Register(new RelayCommand(_ => Cycle(1), _ => Repositories.Count > 1));
        PreviousRepositoryCommand = Register(new RelayCommand(_ => Cycle(-1), _ => Repositories.Count > 1));
        ActivateTabCommand = Register(new RelayCommand(p => ActivateTab(p), _ => Repositories.Count > 0));
        OpenSettingsCommand = Register(new RelayCommand(_ => IsSettingsOpen = true));
        CloseSettingsCommand = Register(new RelayCommand(_ => IsSettingsOpen = false));
        ShowOperationLogCommand = Register(new AsyncRelayCommand(
            _ => _dialogs.ShowOperationLogDialogAsync(_git.Log),
            _ => true));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<RepositoryViewModel> Repositories { get; }

    public ObservableCollection<string> RecentRepositories { get; }

    public bool HasRecentRepositories => RecentRepositories.Count > 0;

    public bool HasRepository => ActiveRepository is not null;

    public bool IsBusy => _isBusy || (_activeRepository?.IsBusy ?? false);

    public string BusyMessage => _isBusy ? _busyMessage : _activeRepository?.BusyMessage ?? string.Empty;

    public string StatusMessage => _activeRepository?.StatusMessage ?? _statusMessage;

    public bool StatusIsError => _activeRepository?.StatusIsError ?? _statusIsError;

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set
        {
            if (_isSettingsOpen == value) return;
            _isSettingsOpen = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<int> AutoRefreshIntervalOptions => AppSettings.AutoRefreshIntervalOptions;

    /// <summary>Every palette offered in Settings.</summary>
    public IReadOnlyList<ThemeDefinition> Themes => ThemeManager.Themes;

    /// <summary>The active palette. Changing it applies the theme immediately and persists the choice.</summary>
    public ThemeDefinition SelectedTheme
    {
        get => ThemeManager.Find(_settings.ThemeId);
        set
        {
            if (value is null) return;

            var current = ThemeManager.Find(_settings.ThemeId);
            if (ReferenceEquals(current, value)) return;

            _settings = _settings with { ThemeId = value.Id, HasChosenTheme = true };
            ThemeManager.Apply(value);
            OnPropertyChanged();
            PersistSettings();
        }
    }

    /// <summary>False only until the first-run theme picker has been completed or dismissed.</summary>
    public bool HasChosenTheme => _settings.HasChosenTheme;

    /// <summary>
    /// Records the outcome of the first-run theme picker: applies the chosen palette (the default
    /// when the picker was dismissed) and persists it so the picker is never shown again.
    /// </summary>
    public void CompleteFirstRunThemeSelection(ThemeDefinition? chosen)
    {
        var theme = chosen ?? ThemeManager.Default;
        _settings = _settings with { ThemeId = theme.Id, HasChosenTheme = true };
        ThemeManager.Apply(theme);
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(HasChosenTheme));
        PersistSettings();
    }

    public bool AutoRefreshEnabled
    {
        get => _settings.AutoRefreshEnabled;
        set
        {
            if (_settings.AutoRefreshEnabled == value) return;
            _settings = _settings with { AutoRefreshEnabled = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoRefreshStatusText));
            PersistSettings();
            UpdateAutoRefreshTimer();
        }
    }

    public int AutoRefreshIntervalSeconds
    {
        get => _settings.NormalizedAutoRefreshSeconds;
        set
        {
            var normalized = Math.Clamp(
                value,
                AppSettings.MinAutoRefreshSeconds,
                AppSettings.MaxAutoRefreshSeconds);
            if (_settings.NormalizedAutoRefreshSeconds == normalized) return;

            _settings = _settings with { AutoRefreshIntervalSeconds = normalized };
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoRefreshStatusText));
            PersistSettings();
            UpdateAutoRefreshTimer();
        }
    }

    public string AutoRefreshStatusText => AutoRefreshEnabled
        ? $"Every {AutoRefreshIntervalSeconds} seconds"
        : "Auto-refresh is off";

    public IReadOnlyList<int> AutoFetchIntervalOptions => AppSettings.AutoFetchIntervalOptions;

    public bool AutoFetchEnabled
    {
        get => _settings.AutoFetchEnabled;
        set
        {
            if (_settings.AutoFetchEnabled == value) return;
            _settings = _settings with { AutoFetchEnabled = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoFetchStatusText));
            PersistSettings();
            UpdateAutoFetchTimer();
        }
    }

    public int AutoFetchIntervalSeconds
    {
        get => _settings.NormalizedAutoFetchSeconds;
        set
        {
            var normalized = Math.Clamp(
                value,
                AppSettings.MinAutoFetchSeconds,
                AppSettings.MaxAutoFetchSeconds);
            if (_settings.NormalizedAutoFetchSeconds == normalized) return;

            _settings = _settings with { AutoFetchIntervalSeconds = normalized };
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoFetchStatusText));
            PersistSettings();
            UpdateAutoFetchTimer();
        }
    }

    public string AutoFetchStatusText => AutoFetchEnabled
        ? $"Every {FormatIntervalSeconds(AutoFetchIntervalSeconds)}"
        : "Auto-fetch is off";

    /// <summary>
    /// When true the History graph also shows remote-tracking branches. The setting is global and
    /// applies to every open repository immediately.
    /// </summary>
    public bool ShowRemoteBranches
    {
        get => _settings.ShowRemoteBranches;
        set
        {
            if (_settings.ShowRemoteBranches == value) return;
            _settings = _settings with { ShowRemoteBranches = value };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.ShowRemoteBranches = value;
                _ = repository.AutoRefreshAsync();
            }
        }
    }

    /// <summary>
    /// Explicit <c>git.exe</c> from Settings (blank = automatic resolution). Applied to the git
    /// service immediately; a missing path falls back and is reported once in the status bar.
    /// </summary>
    public string GitExecutablePath
    {
        get => _settings.GitExecutablePath ?? string.Empty;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_settings.GitExecutablePath, normalized, StringComparison.Ordinal)) return;

            _settings = _settings with { GitExecutablePath = normalized };
            OnPropertyChanged();
            PersistSettings();
            _git.GitExecutablePath = normalized;
            ReportMissingGitExecutableIfConfigured();
        }
    }

    /// <summary>
    /// Local root folder containing the user's repositories. New clones are suggested inside
    /// it and the repository browser starts there. Changing it (including clearing it) marks
    /// the first-run question as answered and keeps the legacy
    /// <see cref="DefaultCloneDirectory"/> in sync so older settings stay consistent.
    /// </summary>
    public string RepositoryRootPath
    {
        get => _settings.EffectiveRepositoryRootPath ?? string.Empty;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_settings.EffectiveRepositoryRootPath, normalized, StringComparison.Ordinal)
                && _settings.HasChosenRepositoryRoot)
            {
                return;
            }

            _settings = _settings with
            {
                RepositoryRootPath = normalized,
                DefaultCloneDirectory = normalized,
                HasChosenRepositoryRoot = true
            };
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultCloneDirectory));
            OnPropertyChanged(nameof(HasChosenRepositoryRoot));
            OnPropertyChanged(nameof(NeedsRepositoryRootSelection));
            PersistSettings();
        }
    }

    /// <summary>False only until the first-run root-folder picker has been completed or dismissed.</summary>
    public bool HasChosenRepositoryRoot =>
        _settings.HasChosenRepositoryRoot || _settings.EffectiveRepositoryRootPath is not null;

    /// <summary>True while no root folder is set and the user has not been asked for one yet.</summary>
    public bool NeedsRepositoryRootSelection =>
        !HasChosenRepositoryRoot && _settings.EffectiveRepositoryRootPath is null;

    /// <summary>
    /// Records the outcome of the first-run root-folder picker: stores the chosen folder
    /// (creating it is the picker's job) or records that the user skipped it, so the picker
    /// is shown only once. The folder can still be set or changed later in Settings.
    /// </summary>
    public void CompleteFirstRunRepositoryRootSelection(string? rootPath)
    {
        var normalized = AppSettings.NormalizeOptionalPath(rootPath);
        _settings = _settings with
        {
            RepositoryRootPath = normalized,
            DefaultCloneDirectory = normalized,
            HasChosenRepositoryRoot = true
        };
        OnPropertyChanged(nameof(RepositoryRootPath));
        OnPropertyChanged(nameof(DefaultCloneDirectory));
        OnPropertyChanged(nameof(HasChosenRepositoryRoot));
        OnPropertyChanged(nameof(NeedsRepositoryRootSelection));
        PersistSettings();
    }

    /// <summary>
    /// Folder suggested by the Clone dialog. Kept in sync with
    /// <see cref="RepositoryRootPath"/>; the clone suggestion prefers the repository root.
    /// </summary>
    public string DefaultCloneDirectory
    {
        get => _settings.DefaultCloneDirectory ?? string.Empty;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_settings.DefaultCloneDirectory, normalized, StringComparison.Ordinal)) return;

            _settings = _settings with
            {
                DefaultCloneDirectory = normalized,
                RepositoryRootPath = normalized
            };
            OnPropertyChanged();
            OnPropertyChanged(nameof(RepositoryRootPath));
            OnPropertyChanged(nameof(HasChosenRepositoryRoot));
            OnPropertyChanged(nameof(NeedsRepositoryRootSelection));
            PersistSettings();
        }
    }

    /// <summary>
    /// Commit-template file (blank = none). Applies to panes opened from now on and to the next
    /// empty draft in open tabs; existing typed drafts are never overwritten.
    /// </summary>
    public string CommitTemplatePath
    {
        get => _settings.CommitTemplatePath ?? string.Empty;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_settings.CommitTemplatePath, normalized, StringComparison.Ordinal)) return;

            _settings = _settings with { CommitTemplatePath = normalized };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.CommitTemplatePath = normalized;
            }
        }
    }

    /// <summary>False only until the first-run "add to Start menu" prompt has been answered.</summary>
    public bool HasAnsweredStartMenuShortcut => _settings.HasAnsweredStartMenuShortcut;

    /// <summary>Records that the Start menu prompt was answered (either way) so it is asked only once.</summary>
    public void CompleteStartMenuShortcutPrompt()
    {
        if (_settings.HasAnsweredStartMenuShortcut) return;

        _settings = _settings with { HasAnsweredStartMenuShortcut = true };
        OnPropertyChanged(nameof(HasAnsweredStartMenuShortcut));
        PersistSettings();
    }

    /// <summary>When true every commit is signed (<c>-S</c>). Applies to every open repository immediately.</summary>
    public bool SignCommits
    {
        get => _settings.SignCommits;
        set
        {
            if (_settings.SignCommits == value) return;

            _settings = _settings with { SignCommits = value };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.SignCommits = value;
            }
        }
    }

    /// <summary>
    /// External editor executable for open-file actions (blank = OS file association). Applies
    /// to every open repository immediately.
    /// </summary>
    public string ExternalEditorCommand
    {
        get => _settings.ExternalEditorCommand ?? string.Empty;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_settings.ExternalEditorCommand, normalized, StringComparison.Ordinal)) return;

            _settings = _settings with { ExternalEditorCommand = normalized };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.ExternalEditorCommand = normalized;
            }
        }
    }

    /// <summary>When true long diff lines wrap instead of scrolling sideways. Global; every open tab follows.</summary>
    public bool DiffWordWrap
    {
        get => _settings.DiffWordWrap;
        set
        {
            if (_settings.DiffWordWrap == value) return;

            _settings = _settings with { DiffWordWrap = value };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.DiffWordWrap = value;
            }
        }
    }

    /// <summary>When true commit changed-files show as a folder tree instead of a flat list. Global; every open tab follows.</summary>
    public bool CommitFilesTreeView
    {
        get => _settings.CommitFilesTreeView;
        set
        {
            if (_settings.CommitFilesTreeView == value) return;

            _settings = _settings with { CommitFilesTreeView = value };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.IsCommitFileTreeView = value;
            }
        }
    }

    /// <summary>When true diffs omit whitespace-only edits. Global; mirrors the per-tab header toggle for Settings.</summary>
    public bool DiffIgnoreWhitespace
    {
        get => _settings.DiffIgnoreWhitespace;
        set
        {
            if (_settings.DiffIgnoreWhitespace == value) return;

            _settings = _settings with { DiffIgnoreWhitespace = value };
            OnPropertyChanged();
            PersistSettings();

            foreach (var repository in Repositories)
            {
                repository.DiffIgnoreWhitespace = value;
            }
        }
    }

    public string WindowTitle => ActiveRepository is { HasRepository: true } repo
        ? $"{AppName} — {repo.RepoName}"
        : AppName;

    public string RepoName => ActiveRepository?.RepoName ?? string.Empty;

    public string RepoPath => ActiveRepository?.RepoPath ?? string.Empty;

    public string CurrentBranch => ActiveRepository?.CurrentBranch ?? string.Empty;

    public int AheadCount => ActiveRepository?.AheadCount ?? 0;

    public int BehindCount => ActiveRepository?.BehindCount ?? 0;

    public string StagedCountText => ActiveRepository?.StagedCountText ?? "0";

    public RepositoryViewModel? ActiveRepository
    {
        get => _activeRepository;
        set
        {
            if (ReferenceEquals(_activeRepository, value)) return;

            if (_activeRepository is not null)
            {
                _activeRepository.PropertyChanged -= OnActiveRepositoryPropertyChanged;
                _activeRepository.IsActive = false;
            }

            _activeRepository = value;

            if (_activeRepository is not null)
            {
                _activeRepository.IsActive = true;
                _activeRepository.PropertyChanged += OnActiveRepositoryPropertyChanged;
            }

            OnPropertyChanged();
            RaiseChromeChanged();
            SaveSession();

            // Background tabs are never refreshed, so a tab can be minutes out of date when it
            // is selected (an agent committed in that repository meanwhile). Catch it up now
            // instead of on the next tick; an unchanged repository costs one cheap snapshot.
            // A tab that is still opening has no repository yet and is skipped.
            if (IsWindowOnScreen
                && _settings.AutoRefreshEnabled
                && _activeRepository is { HasRepository: true, IsBusy: false } selected)
            {
                _ = selected.AutoRefreshAsync();
            }
        }
    }

    public ICommand OpenRepositoryCommand { get; }

    public ICommand CloneRepositoryCommand { get; }

    /// <summary>Opens the repository browser at the configured root folder.</summary>
    public ICommand BrowseRepositoriesCommand { get; }

    public ICommand OpenRecentCommand { get; }

    public ICommand CloseRepositoryCommand { get; }

    public ICommand NextRepositoryCommand { get; }

    public ICommand PreviousRepositoryCommand { get; }

    public ICommand ActivateTabCommand { get; }

    public ICommand OpenSettingsCommand { get; }

    public ICommand CloseSettingsCommand { get; }

    /// <summary>
    /// Opens the session operation log. Lives on the shell (not the repository) so the
    /// status-bar Log button works on the welcome screen too; the log itself is shared
    /// across tabs because the one <see cref="IGitService"/> is.
    /// </summary>
    public ICommand ShowOperationLogCommand { get; }

    // Commands used by window-level keyboard shortcuts; they follow the active tab.
    public ICommand? RefreshCommand => ActiveRepository?.RefreshCommand;

    public ICommand? CommitCommand => ActiveRepository?.CommitCommand;

    public ICommand? OpenInExplorerCommand => ActiveRepository?.OpenInExplorerCommand;

    public ICommand? OpenInTerminalCommand => ActiveRepository?.OpenInTerminalCommand;

    // Undo lives on the active repository but is shown in the shell-owned status bar,
    // so it forwards like the rest of the chrome.
    public ICommand? UndoCommand => ActiveRepository?.UndoCommand;

    public bool HasUndo => ActiveRepository?.HasUndo ?? false;

    public string UndoButtonText => ActiveRepository?.UndoButtonText ?? string.Empty;

    // ────────────────────────────── Updates ──────────────────────────────

    /// <summary>When true GitCraft checks GitHub for a newer release at startup and once a day.</summary>
    public bool CheckForUpdates
    {
        get => _settings.CheckForUpdates;
        set
        {
            if (_settings.CheckForUpdates == value) return;

            _settings = _settings with { CheckForUpdates = value };
            OnPropertyChanged();
            PersistSettings();
        }
    }

    /// <summary>The release version the user chose to skip, or null.</summary>
    public string? SkippedUpdateVersion => _settings.SkippedUpdateVersion;

    /// <summary>Records "Skip this version" so that release is not offered again.</summary>
    public void SkipUpdateVersion(string version)
    {
        _settings = _settings with { SkippedUpdateVersion = AppSettings.NormalizeOptionalPath(version) };
        PersistSettings();
    }

    /// <summary>True while any tab (not only the active one) or the shell is running an operation.</summary>
    public bool IsAnyOperationRunning => _isBusy || Repositories.Any(r => r.IsBusy);

    /// <summary>Names of the tabs whose commit box holds typed text that a restart would lose.</summary>
    public IReadOnlyList<string> RepositoriesWithUnfinishedCommitMessage =>
        Repositories.Where(r => r.HasUnfinishedCommitMessage)
            .Select(r => Path.GetFileName(r.RepoPath.TrimEnd('\\', '/')))
            .ToList();

    /// <summary>Saves the open tabs now, so a restart (for an update) reopens them.</summary>
    public void SaveSessionNow() => SaveSession();

    public string UndoStatusText => ActiveRepository?.UndoStatusText ?? string.Empty;

    // ────────────────────────────── Startup / session ──────────────────────────────

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;

        LoadRecentRepositories();

        var workspace = _recentStore.LoadWorkspace();
        if (workspace is not null)
        {
            if (workspace.OpenRepositories.Count > 0)
            {
                await RestoreWorkspaceAsync(workspace);
            }
            else
            {
                SetShellStatus(WelcomeStatus, isError: false);
            }

            ReportMissingGitExecutableIfConfigured();
            return;
        }

        // No saved workspace yet (first run of this version): keep the old behaviour and
        // reopen the most recent repository.
        if (RecentRepositories.Count > 0)
        {
            var candidate = RecentRepositories[0];
            try
            {
                if (Directory.Exists(candidate) && await _git.IsRepositoryAsync(candidate))
                {
                    await OpenRepositoryAsync(candidate);
                }
            }
            catch
            {
                // Fall through to the welcome screen.
            }
        }

        if (Repositories.Count == 0)
        {
            SetShellStatus(WelcomeStatus, isError: false);
        }

        ReportMissingGitExecutableIfConfigured();
    }

    private async Task RestoreWorkspaceAsync(WorkspaceState workspace)
    {
        _suppressSessionSave = true;
        SetShellBusy(true, "Restoring repositories…");
        try
        {
            foreach (var path in workspace.OpenRepositories)
            {
                if (!Directory.Exists(path)) continue;

                try
                {
                    if (!await _git.IsRepositoryAsync(path)) continue;
                }
                catch
                {
                    continue;
                }

                var repository = CreateRepository();
                await repository.OpenRepositoryAsync(path);

                if (repository.HasRepository && FindByRoot(repository.RepoPath) is null)
                {
                    Repositories.Add(repository);
                    _recentStore.Add(repository.RepoPath);
                }
            }

            LoadRecentRepositories();

            var active = workspace.ActiveRepository is null
                ? null
                : FindByRoot(workspace.ActiveRepository);

            ActiveRepository = active ?? Repositories.FirstOrDefault();
        }
        finally
        {
            SetShellBusy(false, string.Empty);
            _suppressSessionSave = false;
            SaveSession();
        }

        if (Repositories.Count == 0)
        {
            SetShellStatus(WelcomeStatus, isError: false);
        }
    }

    // ────────────────────────────── Open / clone / close ──────────────────────────────

    public async Task OpenRepositoryAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            SetShellStatus("No folder was selected.", isError: true);
            return;
        }

        if (_isBusy) return;

        var alreadyOpen = Repositories.FirstOrDefault(r => SamePath(r.RepoPath, path));
        if (alreadyOpen is not null)
        {
            ActiveRepository = alreadyOpen;
            return;
        }

        SetShellBusy(true, "Opening repository…");
        try
        {
            var repository = CreateRepository();
            await repository.OpenRepositoryAsync(path);

            if (!repository.HasRepository)
            {
                if (ActiveRepository is null)
                {
                    SetShellStatus(repository.StatusMessage, repository.StatusIsError);
                }

                return;
            }

            var duplicate = FindByRoot(repository.RepoPath);
            if (duplicate is not null)
            {
                ActiveRepository = duplicate;
                return;
            }

            Repositories.Add(repository);
            _recentStore.Add(repository.RepoPath);
            LoadRecentRepositories();
            ActiveRepository = repository;
        }
        catch (Exception exception)
        {
            SetShellStatus($"Could not open repository: {FirstLine(exception.Message)}", isError: true);
        }
        finally
        {
            SetShellBusy(false, string.Empty);
        }
    }

    private async Task OpenRepositoryInteractiveAsync()
    {
        if (IsBusy) return;

        var folder = _dialogs.PickFolder("Open Git repository", _settings.EffectiveRepositoryRootPath);
        if (string.IsNullOrWhiteSpace(folder)) return;

        await OpenRepositoryAsync(folder);
    }

    private async Task BrowseRepositoriesInteractiveAsync()
    {
        if (IsBusy) return;

        var root = _settings.EffectiveRepositoryRootPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            // No usable root yet: ask for one first (this also covers a root deleted since
            // it was chosen). Cancelling leaves the stored setting untouched.
            var picked = _dialogs.PickFolder("Choose your repositories root folder", root);
            if (string.IsNullOrWhiteSpace(picked)) return;

            RepositoryRootPath = picked;
            root = picked;
        }

        var openPaths = Repositories
            .Select(repository => repository.RepoPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();
        var result = await _dialogs.ShowRepositoryBrowserDialogAsync(root, openPaths);
        if (result is null) return;

        // A root chosen inside the browser is explicit even if the dialog was then cancelled.
        if (!string.IsNullOrWhiteSpace(result.RepositoryRootPath))
        {
            RepositoryRootPath = result.RepositoryRootPath;
        }

        if (!string.IsNullOrWhiteSpace(result.RepositoryPath))
        {
            await OpenRepositoryAsync(result.RepositoryPath);
        }
    }

    private async Task CloneRepositoryInteractiveAsync()
    {
        if (IsBusy) return;

        var request = await _dialogs.ShowCloneDialogAsync(_settings.EffectiveRepositoryRootPath);
        if (request is null) return;

        GitOperationResult result;
        SetShellBusy(true, $"Cloning {request.Url}…");
        try
        {
            result = await _git.CloneAsync(request.Url, request.Destination);
        }
        catch (OperationCanceledException)
        {
            SetShellStatus("Clone was cancelled.", isError: true);
            return;
        }
        catch (Exception exception)
        {
            result = GitOperationResult.Fail(FirstLine(exception.Message));
        }
        finally
        {
            SetShellBusy(false, string.Empty);
        }

        if (!result.Success)
        {
            SetShellStatus($"Clone failed: {FirstLine(result.Message)}", isError: true);
            await _dialogs.ShowMessageAsync("Clone failed", result.Message, isError: true);
            return;
        }

        await OpenRepositoryAsync(request.Destination);

        if (ActiveRepository is not null && SamePath(ActiveRepository.RepoPath, request.Destination))
        {
            ActiveRepository.ReportStatus($"Cloned {ActiveRepository.RepoName}", isError: false);
        }
    }

    private void CloseRepository(RepositoryViewModel? repository)
    {
        repository ??= ActiveRepository;
        if (repository is null) return;

        if (repository.IsBusy)
        {
            repository.ReportStatus("Wait for the current operation to finish before closing this tab.", isError: true);
            return;
        }

        var index = Repositories.IndexOf(repository);
        if (index < 0) return;

        var wasActive = ReferenceEquals(repository, ActiveRepository);
        Repositories.RemoveAt(index);
        repository.DiffIgnoreWhitespaceChanged -= OnRepositoryDiffIgnoreWhitespaceChanged;
        repository.DiffWordWrapChanged -= OnRepositoryDiffWordWrapChanged;
        repository.CommitFileTreeViewChanged -= OnRepositoryCommitFileTreeViewChanged;
        repository.OpenRepositoryRequested -= OnRepositoryOpenRequested;
        repository.WorktreeRemoved -= OnRepositoryWorktreeRemoved;
        repository.PrepareClose();

        if (wasActive)
        {
            ActiveRepository = Repositories.Count == 0
                ? null
                : Repositories[Math.Min(index, Repositories.Count - 1)];
        }

        if (Repositories.Count == 0)
        {
            SetShellStatus(WelcomeStatus, isError: false);
        }

        SaveSession();
    }

    // ────────────────────────────── Tab switching ──────────────────────────────

    private void Cycle(int delta)
    {
        if (Repositories.Count < 2) return;

        var index = ActiveRepository is null ? 0 : Repositories.IndexOf(ActiveRepository);
        if (index < 0) index = 0;

        index = (index + delta + Repositories.Count) % Repositories.Count;
        ActiveRepository = Repositories[index];
    }

    private void ActivateTab(object? parameter)
    {
        if (Repositories.Count == 0) return;

        int index;
        if (parameter is int value)
        {
            index = value;
        }
        else if (parameter is string text && int.TryParse(text, out var parsed))
        {
            index = parsed;
        }
        else
        {
            return;
        }

        // Ctrl+9 in a browser-like tab strip jumps to the last tab.
        if (index == 8 && Repositories.Count < 9)
        {
            index = Repositories.Count - 1;
        }

        if (index < 0 || index >= Repositories.Count) return;
        ActiveRepository = Repositories[index];
    }

    // ────────────────────────────── Chrome / status plumbing ──────────────────────────────

    private void OnActiveRepositoryPropertyChanged(object? sender, PropertyChangedEventArgs e)
        => RaiseChromeChanged();

    private void RaiseChromeChanged()
    {
        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(RepoName));
        OnPropertyChanged(nameof(RepoPath));
        OnPropertyChanged(nameof(CurrentBranch));
        OnPropertyChanged(nameof(AheadCount));
        OnPropertyChanged(nameof(BehindCount));
        OnPropertyChanged(nameof(StagedCountText));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(StatusIsError));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(BusyMessage));
        OnPropertyChanged(nameof(RefreshCommand));
        OnPropertyChanged(nameof(CommitCommand));
        OnPropertyChanged(nameof(OpenInExplorerCommand));
        OnPropertyChanged(nameof(OpenInTerminalCommand));
        OnPropertyChanged(nameof(UndoCommand));
        OnPropertyChanged(nameof(HasUndo));
        OnPropertyChanged(nameof(UndoButtonText));
        OnPropertyChanged(nameof(UndoStatusText));
        RaiseCommands();
    }

    private void SetShellBusy(bool busy, string message)
    {
        var normalized = message ?? string.Empty;
        if (_isBusy == busy && string.Equals(_busyMessage, normalized, StringComparison.Ordinal)) return;

        _isBusy = busy;
        _busyMessage = normalized;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(BusyMessage));
        RaiseCommands();
    }

    private void SetShellStatus(string message, bool isError)
    {
        _statusMessage = string.IsNullOrWhiteSpace(message)
            ? (isError ? "The operation failed." : "Ready")
            : message.Trim();
        _statusIsError = isError;
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(StatusIsError));
    }

    private void LoadRecentRepositories()
    {
        var paths = _recentStore.Load();
        RecentRepositories.Clear();
        foreach (var path in paths)
        {
            RecentRepositories.Add(path);
        }

        OnPropertyChanged(nameof(HasRecentRepositories));
    }

    private void SaveSession()
    {
        if (_suppressSessionSave) return;

        _recentStore.SaveWorkspace(
            Repositories.Select(r => r.RepoPath).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
            ActiveRepository?.RepoPath);
    }

    // ────────────────────────────── Settings / auto-refresh ──────────────────────────────

    private void PersistSettings() => _recentStore.SaveAppSettings(_settings);

    private RepositoryViewModel CreateRepository()
    {
        var repository = new RepositoryViewModel(_git, _dialogs)
        {
            ShowRemoteBranches = _settings.ShowRemoteBranches,
            DiffIgnoreWhitespace = _settings.DiffIgnoreWhitespace,
            DiffWordWrap = _settings.DiffWordWrap,
            IsCommitFileTreeView = _settings.CommitFilesTreeView,
            SignCommits = _settings.SignCommits,
            CommitTemplatePath = _settings.CommitTemplatePath,
            ExternalEditorCommand = _settings.ExternalEditorCommand
        };

        repository.DiffIgnoreWhitespaceChanged += OnRepositoryDiffIgnoreWhitespaceChanged;
        repository.DiffWordWrapChanged += OnRepositoryDiffWordWrapChanged;
        repository.CommitFileTreeViewChanged += OnRepositoryCommitFileTreeViewChanged;
        repository.OpenRepositoryRequested += OnRepositoryOpenRequested;
        repository.WorktreeRemoved += OnRepositoryWorktreeRemoved;
        return repository;
    }

    /// <summary>
    /// A repository tab asked to open a linked worktree folder as a tab. Delegates to the
    /// normal open path, which focuses the existing tab when the folder is already open.
    /// </summary>
    private void OnRepositoryOpenRequested(object? sender, string path)
    {
        _ = OpenRepositoryAsync(path);
    }

    /// <summary>
    /// A repository tab removed a linked worktree folder. If another tab was showing that
    /// folder it now points at a deleted directory, so close it; the tab that performed the
    /// removal is never the one closed (removing your own worktree is refused earlier).
    /// </summary>
    private void OnRepositoryWorktreeRemoved(object? sender, string path)
    {
        var tab = Repositories.FirstOrDefault(r =>
            !ReferenceEquals(r, sender) && SamePath(r.RepoPath, path));
        if (tab is not null)
        {
            CloseRepository(tab);
        }
    }

    private void OnRepositoryDiffIgnoreWhitespaceChanged(object? sender, EventArgs e)
    {
        if (sender is not RepositoryViewModel source) return;

        var value = source.DiffIgnoreWhitespace;
        if (_settings.DiffIgnoreWhitespace != value)
        {
            _settings = _settings with { DiffIgnoreWhitespace = value };
            OnPropertyChanged(nameof(DiffIgnoreWhitespace));
            PersistSettings();
        }

        // The preference is global: keep every open tab consistent.
        foreach (var repository in Repositories)
        {
            if (!ReferenceEquals(repository, source))
            {
                repository.DiffIgnoreWhitespace = value;
            }
        }
    }

    private void OnRepositoryDiffWordWrapChanged(object? sender, EventArgs e)
    {
        if (sender is not RepositoryViewModel source) return;

        var value = source.DiffWordWrap;
        if (_settings.DiffWordWrap != value)
        {
            _settings = _settings with { DiffWordWrap = value };
            OnPropertyChanged(nameof(DiffWordWrap));
            PersistSettings();
        }

        // The preference is global: keep every open tab consistent.
        foreach (var repository in Repositories)
        {
            if (!ReferenceEquals(repository, source))
            {
                repository.DiffWordWrap = value;
            }
        }
    }

    private void OnRepositoryCommitFileTreeViewChanged(object? sender, EventArgs e)
    {
        if (sender is not RepositoryViewModel source) return;

        var value = source.IsCommitFileTreeView;
        if (_settings.CommitFilesTreeView != value)
        {
            _settings = _settings with { CommitFilesTreeView = value };
            OnPropertyChanged(nameof(CommitFilesTreeView));
            PersistSettings();
        }

        // The preference is global: keep every open tab consistent.
        foreach (var repository in Repositories)
        {
            if (!ReferenceEquals(repository, source))
            {
                repository.IsCommitFileTreeView = value;
            }
        }
    }

    /// <summary>
    /// Tells the user (once per distinct missing path) that the configured git executable was
    /// not found and the usual fallback will be used instead. Fixing or clearing the setting
    /// re-arms the notice.
    /// </summary>
    private void ReportMissingGitExecutableIfConfigured()
    {
        var path = _settings.GitExecutablePath;
        if (path is null) return;

        if (File.Exists(path))
        {
            _reportedMissingGitExecutable = null;
            return;
        }

        if (string.Equals(_reportedMissingGitExecutable, path, StringComparison.OrdinalIgnoreCase)) return;
        _reportedMissingGitExecutable = path;

        var message = $"Git executable not found at '{path}'. Using the git found on your system instead.";
        if (ActiveRepository is not null)
        {
            ActiveRepository.ReportStatus(message, isError: true);
        }
        else
        {
            SetShellStatus(message, isError: true);
        }
    }

    private void UpdateAutoRefreshTimer()
    {
        if (!_settings.AutoRefreshEnabled)
        {
            _autoRefreshTimer.Stop();
            return;
        }

        _autoRefreshTimer.Interval = TimeSpan.FromSeconds(_settings.NormalizedAutoRefreshSeconds);
        if (!_autoRefreshTimer.IsEnabled) _autoRefreshTimer.Start();
    }

    /// <summary>
    /// True while the window can be seen: not minimized and the session not locked. GitCraft
    /// does not need to be the app in front: it often sits beside a terminal where an agent
    /// commits, switches and deletes branches, and should show that as it happens.
    /// </summary>
    private bool IsWindowOnScreen => !_isWindowMinimized && !_isSessionLocked;

    /// <summary>
    /// Called when GitCraft as a whole gains or loses activation (minimizing deactivates it too;
    /// moving between GitCraft's own windows and dialogs does not).
    /// While GitCraft is in the background the fetch timer keeps ticking but does no work, so
    /// there is no reason to contact the server; the local refresh keeps running while the
    /// window is on screen. Coming back catches up once, immediately, instead of waiting for the
    /// next tick.
    /// </summary>
    public void SetWindowActive(bool active)
    {
        if (_isWindowActive == active) return;
        _isWindowActive = active;
        if (active) CatchUp();
    }

    /// <summary>Called when the main window is minimized or restored; a minimized window pauses the local refresh.</summary>
    public void SetWindowMinimized(bool minimized)
    {
        if (_isWindowMinimized == minimized) return;
        _isWindowMinimized = minimized;
        if (!minimized) CatchUp();
    }

    /// <summary>Called when the Windows session is locked or unlocked; a locked screen pauses the local refresh.</summary>
    public void SetSessionLocked(bool locked)
    {
        if (_isSessionLocked == locked) return;
        _isSessionLocked = locked;
        if (!locked) CatchUp();
    }

    /// <summary>
    /// Refreshes the active repository right away (and starts a due fetch when GitCraft is in
    /// front) after the window became visible or active again.
    /// </summary>
    private void CatchUp()
    {
        if (!IsWindowOnScreen) return;

        var repository = ActiveRepository;
        if (repository is null || !repository.HasRepository || repository.IsBusy) return;

        if (_settings.AutoRefreshEnabled)
        {
            _ = repository.AutoRefreshAsync();
        }

        // The fetch waits for that refresh to finish, then runs.
        if (_isWindowActive) TryStartPendingAutoFetch(repository);
    }

    private void OnAutoRefreshTick(object? sender, EventArgs e)
    {
        if (!IsWindowOnScreen) return;

        var repository = ActiveRepository;
        if (repository is null || !repository.HasRepository || repository.IsBusy) return;

        // A fetch that could not start on its own tick (an operation was running) goes first;
        // it reloads the snapshot itself when it brings anything new. Only while GitCraft is in
        // front: the fetch contacts the server.
        if (_isWindowActive && TryStartPendingAutoFetch(repository)) return;

        if (!_settings.AutoRefreshEnabled) return;

        // Silent background reload: the busy overlay must not appear every few seconds.
        _ = repository.AutoRefreshAsync();
    }

    private void UpdateAutoFetchTimer()
    {
        if (!_settings.AutoFetchEnabled)
        {
            _autoFetchTimer.Stop();
            return;
        }

        _autoFetchTimer.Interval = TimeSpan.FromSeconds(_settings.NormalizedAutoFetchSeconds);
        if (!_autoFetchTimer.IsEnabled) _autoFetchTimer.Start();
    }

    private void OnAutoFetchTick(object? sender, EventArgs e)
    {
        if (!_settings.AutoFetchEnabled || _autoFetchRunning) return;

        // Due now; runs as soon as it can (window back in front, operation finished) instead
        // of silently waiting a whole interval for the next tick.
        _autoFetchPending = true;
        if (!_isWindowActive) return;

        var repository = ActiveRepository;
        if (repository is null || !repository.HasRepository || repository.IsBusy) return;

        TryStartPendingAutoFetch(repository);
    }

    /// <summary>Starts the due background fetch for <paramref name="repository"/>, if one is due and none runs.</summary>
    private bool TryStartPendingAutoFetch(RepositoryViewModel repository)
    {
        if (!_autoFetchPending || !_settings.AutoFetchEnabled || _autoFetchRunning) return false;
        if (!repository.HasRepository || repository.IsBusy) return false;

        _autoFetchPending = false;
        _autoFetchRunning = true;
        _ = AutoFetchForActiveAsync(repository);
        return true;
    }

    private async Task AutoFetchForActiveAsync(RepositoryViewModel repository)
    {
        try
        {
            // Background fetch never shows the busy overlay and never prompts. Failures
            // (offline, authentication) stay silent and are retried on the next tick.
            await repository.AutoFetchAsync();
        }
        catch
        {
            // Deliberately silent.
        }
        finally
        {
            _autoFetchRunning = false;
        }
    }

    private static string FormatIntervalSeconds(int seconds) =>
        seconds >= 60 && seconds % 60 == 0
            ? $"{seconds / 60} {(seconds == 60 ? "minute" : "minutes")}"
            : $"{seconds} seconds";

    // ────────────────────────────── Helpers ──────────────────────────────

    private RepositoryViewModel? FindByRoot(string path)
        => Repositories.FirstOrDefault(r => SamePath(r.RepoPath, path));

    private static bool SamePath(string left, string right)
    {
        // Git reports worktree folders with forward slashes while tab paths use backslashes,
        // so normalize separators before comparing spellings of the same folder.
        static string Trim(string value) => value
            .Trim()
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd('\\', '/');

        return string.Equals(Trim(left), Trim(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string FirstLine(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Unknown error.";
        var line = message.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return line.Length == 0 ? "Unknown error." : line[0];
    }

    private TCommand Register<TCommand>(TCommand command) where TCommand : RelayCommandBase
    {
        _commands.Add(command);
        return command;
    }

    private void RaiseCommands()
    {
        foreach (var command in _commands)
        {
            command.RaiseCanExecuteChanged();
        }

        CommandManager.InvalidateRequerySuggested();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
