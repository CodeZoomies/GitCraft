using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using GitCraft.Models;
using GitCraft.Services;

namespace GitCraft.ViewModels;

/// <summary>
/// Owns one open repository: its collections, selection state, diff loading and every
/// repository command. Operations are single-flight and cancellation-safe.
/// </summary>
public sealed class RepositoryViewModel : INotifyPropertyChanged
{
    private readonly IGitService _git;
    private readonly IDialogService _dialogs;
    private readonly List<RelayCommandBase> _commands = new();

    private RepositoryInfo? _info;
    private string? _repositoryRoot;
    private bool _isActive;

    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private string _statusMessage = "Ready";
    private bool _statusIsError;
    private bool _hasConflicts;

    private BranchInfo? _selectedBranch;
    private ChangeEntry? _selectedChange;
    private CommitInfo? _selectedCommit;

    private DiffDocument? _diff;
    private IReadOnlyList<DiffLine> _diffLines = Array.Empty<DiffLine>();
    private IReadOnlyList<DiffSideBySideRow> _sideBySideRows = Array.Empty<DiffSideBySideRow>();
    private DiffFileSection? _selectedDiffFile;
    private bool _isSideBySideDiff = true;
    private double _splitLeftColumnWidthPx;
    private double _splitRightColumnWidthPx;

    // Advance width of one character in the diff font (Text.MonoSmall: Font.Mono at 11px,
    // a monospace face), measured once so split-column widths stay cheap to recompute.
    private static readonly double DiffMonoCharWidth = MeasureMonoCharWidth();
    private string _diffTitle = string.Empty;
    private string _diffSubtitle = string.Empty;
    private bool _isDiffLoading;
    private bool _diffIsCommit;
    private int _diffRequestId;
    private CancellationTokenSource? _diffCts;

    // Expanded-context review state (M11a) and the binary/image preview of the current diff (M11c).
    private bool _diffContextExpanded;
    private DiffImagePair? _diffImagePair;
    private ImageSource? _diffImageBeforeSource;
    private ImageSource? _diffImageAfterSource;
    private int _diffImageRequestId;
    private CancellationTokenSource? _diffImageCts;

    private bool _isChangesView = true;
    private bool _isHistoryView;
    private bool _isCommitDiffFocused;
    private bool _isCommitFileTreeView;
    private bool _isUnstagedSectionExpanded = true;
    private bool _isStagedSectionExpanded = true;
    private bool _isLocalBranchesSectionExpanded = true;
    private bool _isRemoteBranchesSectionExpanded = true;
    private bool _isStashesSectionExpanded;
    private bool _isTagsSectionExpanded;
    private string _commitFilter = string.Empty;

    // History paging/filter state. _historyLimit is how many commits the History list asks git
    // for; snapshot reloads fetch at this limit with the active server-side filters, so widening
    // or filtering the list survives refreshes. Reset rule: the limit goes back to the default
    // page whenever the remote-branch setting toggles, whenever a server-side filter (author,
    // path, date) is applied or cleared, and whenever the repository is (re)opened. The
    // client-side text filter never resets it, and neither does an ordinary snapshot refresh.
    private int _historyLimit = HistoryQuery.DefaultMaxCount;
    private string _historyAuthorFilter = string.Empty;
    private string _historyPathFilter = string.Empty;
    private DateTime? _historySinceDate;
    private DateTime? _historyUntilDate;
    private bool _suppressHistoryFilterReload;

    private string _commitMessage = string.Empty;
    private bool _amendCommit;
    private bool _signOff;

    // Committing should work directly: by default every change is staged right before the
    // commit, so users do not have to stage files manually first.
    private bool _stageAllBeforeCommit = true;

    private bool _suppressSelection;
    private bool _refreshPending;
    private bool _autoRefreshRunning;
    private Task _autoRefreshTask = Task.CompletedTask;
    private bool _autoFetchRunning;
    private bool _showRemoteBranches = true;
    private bool _diffIgnoreWhitespace;
    private bool _diffWordWrap;
    private bool _signCommits;
    private string? _commitTemplatePath;
    private string? _externalEditorCommand;
    private UndoOperation? _undo;

    // Git LFS files of the latest snapshot, by repo-relative path (M15). Drives the LFS pill
    // on Changes rows and the pointer explanation in the diff header; rebuilt in ApplySnapshot.
    private readonly Dictionary<string, LfsFileInfo> _lfsFilesByPath = new(StringComparer.Ordinal);
    private LfsFileInfo? _diffLfsFile;
    private LfsPointer? _diffLfsPointer;

    private static readonly Regex CommitShaRegex = new(
        @"\[[^\]\r\n]*?\s(?<sha>[0-9a-fA-F]{7,40})\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SemanticTagRegex = new(
        @"^v?(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public RepositoryViewModel(IGitService git, IDialogService dialogs)
    {
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));

        LocalBranches = new ObservableCollection<BranchNode>();
        RemoteBranches = new ObservableCollection<BranchNode>();
        Stashes = new ObservableCollection<StashEntry>();
        Tags = new ObservableCollection<TagInfo>();
        StagedChanges = new ObservableCollection<ChangeEntry>();
        UnstagedChanges = new ObservableCollection<ChangeEntry>();
        Commits = new ObservableCollection<CommitInfo>();
        DiffFiles = new ObservableCollection<DiffFileSection>();
        CommitFileTreeRoots = new ObservableCollection<CommitFileTreeNode>();
        Reflog = new ObservableCollection<ReflogEntry>();

        CommitsView = CollectionViewSource.GetDefaultView(Commits);
        CommitsView.Filter = FilterCommit;
        // Keep the engine's topological order: the graph requires parents after their children.

        RefreshCommand = Register(new AsyncRelayCommand(_ => RefreshFromCommandAsync(), _ => HasRepository));

        StageChangeCommand = Register(new AsyncRelayCommand(
            p => StageChangeAsync(p as ChangeEntry),
            p => !IsBusy && HasRepository && p is ChangeEntry));
        UnstageChangeCommand = Register(new AsyncRelayCommand(
            p => UnstageChangeAsync(p as ChangeEntry),
            p => !IsBusy && HasRepository && p is ChangeEntry));
        StageAllCommand = Register(new AsyncRelayCommand(
            _ => StageAllAsync(),
            _ => !IsBusy && HasRepository && UnstagedChanges.Count > 0));
        UnstageAllCommand = Register(new AsyncRelayCommand(
            _ => UnstageAllAsync(),
            _ => !IsBusy && HasRepository && StagedChanges.Count > 0));
        StageHunkCommand = Register(new AsyncRelayCommand(
            p => StageHunkAsync(p as DiffLine),
            p => CanApplyHunk(p as DiffLine, stagedDiff: false)));
        UnstageHunkCommand = Register(new AsyncRelayCommand(
            p => UnstageHunkAsync(p as DiffLine),
            p => CanApplyHunk(p as DiffLine, stagedDiff: true)));
        DiscardHunkCommand = Register(new AsyncRelayCommand(
            p => DiscardHunkAsync(p as DiffLine),
            p => CanApplyHunk(p as DiffLine, stagedDiff: false)));
        DiscardChangeCommand = Register(new AsyncRelayCommand(
            p => DiscardChangeAsync(p as ChangeEntry),
            p => !IsBusy && HasRepository && p is ChangeEntry));
        DiscardUnstagedCommand = Register(new AsyncRelayCommand(
            _ => DiscardUnstagedChangesAsync(),
            _ => !IsBusy && HasRepository && UnstagedChanges.Count > 0));
        DiscardAllCommand = Register(new AsyncRelayCommand(
            _ => DiscardAllChangesAsync(),
            _ => !IsBusy && HasRepository && (StagedChanges.Count > 0 || UnstagedChanges.Count > 0)));
        AddToGitIgnoreCommand = Register(new AsyncRelayCommand(
            p => AddToGitIgnoreAsync(p as ChangeEntry),
            p => !IsBusy && HasRepository && p is ChangeEntry change && change.IsUntracked));

        CommitCommand = Register(new AsyncRelayCommand(_ => CommitAsync(), _ => CanCommit));
        PushCommand = Register(new AsyncRelayCommand(_ => PushAsync(), _ => !IsBusy && HasRepository));
        PullCommand = Register(new AsyncRelayCommand(_ => PullAsync(), _ => !IsBusy && HasRepository));
        FetchCommand = Register(new AsyncRelayCommand(_ => FetchAsync(), _ => !IsBusy && HasRepository));
        ShowRemotesCommand = Register(new AsyncRelayCommand(
            _ => ShowRemotesAsync(),
            _ => !IsBusy && HasRepository));
        ShowWorktreesCommand = Register(new AsyncRelayCommand(
            _ => ShowWorktreesAsync(),
            _ => !IsBusy && HasRepository));
        ShowSubmodulesCommand = Register(new AsyncRelayCommand(
            _ => ShowSubmodulesAsync(),
            _ => !IsBusy && HasRepository));

        CheckoutBranchCommand = Register(new AsyncRelayCommand(
            p => CheckoutBranchAsync(p as BranchInfo),
            p => !IsBusy && HasRepository && p is BranchInfo));
        CreateBranchCommand = Register(new AsyncRelayCommand(
            p => CreateBranchAsync(p as BranchInfo),
            _ => !IsBusy && HasRepository));
        DeleteBranchCommand = Register(new AsyncRelayCommand(
            p => DeleteBranchAsync(p as BranchInfo),
            p => !IsBusy && HasRepository && p is BranchInfo b && !b.IsCurrent));
        MergeBranchCommand = Register(new AsyncRelayCommand(
            p => MergeBranchAsync(p as BranchInfo),
            p => !IsBusy && HasRepository && p is BranchInfo b && !b.IsCurrent));
        DeleteMergedBranchesCommand = Register(new AsyncRelayCommand(
            _ => DeleteMergedBranchesAsync(),
            _ => !IsBusy && HasRepository && HasDeletableMergedBranches));
        SetUpstreamCommand = Register(new AsyncRelayCommand(
            p => SetUpstreamAsync(p as BranchInfo),
            p => !IsBusy && HasRepository && p is BranchInfo b && !b.IsRemote));
        UnsetUpstreamCommand = Register(new AsyncRelayCommand(
            p => UnsetUpstreamAsync(p as BranchInfo),
            p => !IsBusy && HasRepository && p is BranchInfo b && !b.IsRemote && !string.IsNullOrEmpty(b.Upstream)));

        CherryPickCommitCommand = Register(new AsyncRelayCommand(
            p => CherryPickCommitAsync(p as CommitInfo),
            p => CanOperateOnCommit(p)));
        RevertCommitCommand = Register(new AsyncRelayCommand(
            p => RevertCommitAsync(p as CommitInfo),
            p => CanOperateOnCommit(p)));
        ResetCommitCommand = Register(new AsyncRelayCommand(
            p => ResetCommitAsync(p as CommitResetRequest),
            p => !IsBusy && HasRepository && p is CommitResetRequest request && request.Commit is not null));
        CheckoutCommitCommand = Register(new AsyncRelayCommand(
            p => CheckoutCommitAsync(p as CommitInfo),
            p => CanOperateOnCommit(p)));
        InteractiveRebaseCommand = Register(new AsyncRelayCommand(
            p => InteractiveRebaseAsync(p as CommitInfo),
            p => CanOperateOnCommit(p)));
        CreateBranchFromCommitCommand = Register(new AsyncRelayCommand(
            p => CreateBranchFromCommitAsync(p as CommitInfo),
            p => CanOperateOnCommit(p)));
        CopyCommitShaCommand = Register(new RelayCommand(
            p => CopyCommitSha(p as CommitInfo),
            p => p is CommitInfo));
        CopyCommitMessageCommand = Register(new RelayCommand(
            p => CopyCommitMessage(p as CommitInfo),
            p => p is CommitInfo));
        ExitCommitDiffFocusCommand = Register(new RelayCommand(
            _ => ExitCommitDiffFocus(),
            _ => _isCommitDiffFocused));
        LoadMoreHistoryCommand = Register(new AsyncRelayCommand(
            _ => LoadMoreHistoryAsync(),
            _ => CanLoadMoreHistory));
        SetHistoryAuthorFilterCommand = Register(new AsyncRelayCommand(
            _ => SetHistoryAuthorFilterAsync(),
            _ => !IsBusy && HasRepository));
        SetHistoryPathFilterCommand = Register(new AsyncRelayCommand(
            _ => SetHistoryPathFilterAsync(),
            _ => !IsBusy && HasRepository));
        ClearHistoryAuthorFilterCommand = Register(new AsyncRelayCommand(
            _ => ClearHistoryAuthorFilterAsync(),
            _ => !IsBusy && HasRepository && HasHistoryAuthorFilter));
        ClearHistoryPathFilterCommand = Register(new AsyncRelayCommand(
            _ => ClearHistoryPathFilterAsync(),
            _ => !IsBusy && HasRepository && HasHistoryPathFilter));
        ClearHistorySinceFilterCommand = Register(new AsyncRelayCommand(
            _ => ClearHistorySinceFilterAsync(),
            _ => !IsBusy && HasRepository && HasHistorySinceFilter));
        ClearHistoryUntilFilterCommand = Register(new AsyncRelayCommand(
            _ => ClearHistoryUntilFilterAsync(),
            _ => !IsBusy && HasRepository && HasHistoryUntilFilter));
        ClearHistoryFiltersCommand = Register(new AsyncRelayCommand(
            _ => ClearHistoryFiltersAsync(),
            _ => !IsBusy && HasRepository && HasActiveHistoryFilters));
        FilterHistoryByFileCommand = Register(new AsyncRelayCommand(
            p => FilterHistoryByFileAsync(p),
            p => !IsBusy && HasRepository && !string.IsNullOrWhiteSpace(ResolveFileHistoryPath(p))));

        ResolveConflictOursCommand = Register(new AsyncRelayCommand(
            p => ResolveConflictAsync(p as ChangeEntry, ConflictResolution.Ours),
            p => CanResolveConflict(p as ChangeEntry)));
        ResolveConflictTheirsCommand = Register(new AsyncRelayCommand(
            p => ResolveConflictAsync(p as ChangeEntry, ConflictResolution.Theirs),
            p => CanResolveConflict(p as ChangeEntry)));
        MarkConflictResolvedCommand = Register(new AsyncRelayCommand(
            p => ResolveConflictAsync(p as ChangeEntry, ConflictResolution.MarkResolved),
            p => CanResolveConflict(p as ChangeEntry)));
        OpenConflictEditorCommand = Register(new AsyncRelayCommand(
            p => OpenConflictEditorAsync(p as ChangeEntry),
            p => CanResolveConflict(p as ChangeEntry)));
        OpenExternalEditorCommand = Register(new RelayCommand(
            p => OpenConflictInExternalEditor(p as ChangeEntry),
            p => CanResolveConflict(p as ChangeEntry)));
        ContinueOperationCommand = Register(new AsyncRelayCommand(
            _ => ContinueOperationAsync(),
            _ => CanContinueOperation));
        AbortOperationCommand = Register(new AsyncRelayCommand(
            _ => AbortOperationAsync(),
            _ => !IsBusy && HasRepository && HasOperationInProgress));

        StashChangesCommand = Register(new AsyncRelayCommand(
            _ => StashChangesAsync(),
            _ => !IsBusy && HasRepository && HasUncommittedChanges));
        ApplyStashCommand = Register(new AsyncRelayCommand(
            p => ApplyStashAsync(p as StashEntry, pop: false),
            p => !IsBusy && HasRepository && p is StashEntry));
        PopStashCommand = Register(new AsyncRelayCommand(
            p => ApplyStashAsync(p as StashEntry, pop: true),
            p => !IsBusy && HasRepository && p is StashEntry));
        DropStashCommand = Register(new AsyncRelayCommand(
            p => DropStashAsync(p as StashEntry),
            p => !IsBusy && HasRepository && p is StashEntry));
        ViewStashCommand = Register(new AsyncRelayCommand(
            p => ViewStashAsync(p as StashEntry),
            p => !IsBusy && HasRepository && p is StashEntry));
        CreateBranchFromStashCommand = Register(new AsyncRelayCommand(
            p => CreateBranchFromStashAsync(p as StashEntry),
            p => !IsBusy && HasRepository && p is StashEntry));

        CreateTagCommand = Register(new AsyncRelayCommand(
            p => CreateTagAsync(p as CommitInfo),
            _ => !IsBusy && HasRepository));
        DeleteTagCommand = Register(new AsyncRelayCommand(
            p => DeleteTagAsync(p as TagInfo),
            p => !IsBusy && HasRepository && p is TagInfo));
        PushTagCommand = Register(new AsyncRelayCommand(
            p => PushTagAsync(p as TagInfo),
            p => !IsBusy && HasRepository && p is TagInfo));
        CheckoutTagCommand = Register(new AsyncRelayCommand(
            p => CheckoutTagAsync(p as TagInfo),
            p => !IsBusy && HasRepository && p is TagInfo));
        CreateBranchFromTagCommand = Register(new AsyncRelayCommand(
            p => CreateBranchFromTagAsync(p as TagInfo),
            p => !IsBusy && HasRepository && p is TagInfo));

        UndoCommand = Register(new AsyncRelayCommand(_ => UndoAsync(), _ => CanUndo));
        ShowReflogCommand = Register(new AsyncRelayCommand(
            _ => ShowReflogAsync(),
            _ => !IsBusy && HasRepository));
        ShowFileHistoryCommand = Register(new AsyncRelayCommand(
            p => ShowFileHistoryAsync(p, startInBlame: false),
            p => CanShowFileHistory(p)));
        ShowBlameCommand = Register(new AsyncRelayCommand(
            p => ShowFileHistoryAsync(p, startInBlame: true),
            p => CanShowFileHistory(p)));
        ExpandDiffContextCommand = Register(new RelayCommand(
            _ => ExpandDiffContext(),
            _ => CanExpandDiffContext));
        OpenDiffImageExternalCommand = Register(new AsyncRelayCommand(
            _ => OpenDiffImageExternallyAsync(),
            _ => HasImagePreview));
        PullSelectedLfsCommand = Register(new AsyncRelayCommand(
            _ => PullSelectedLfsAsync(),
            _ => CanPullDiffLfs));

        OpenInExplorerCommand = Register(new RelayCommand(_ => OpenInExplorer(), _ => HasRepository));
        OpenInTerminalCommand = Register(new RelayCommand(_ => OpenInTerminal(), _ => HasRepository));
        CopyPathCommand = Register(new RelayCommand(p => CopyToClipboard(p as string), _ => true));
    }

    // ────────────────────────────── Public surface (contract) ──────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the diff whitespace preference changes, so the shell can persist it.</summary>
    public event EventHandler? DiffIgnoreWhitespaceChanged;

    /// <summary>Raised when the diff word-wrap preference changes, so the shell can persist it.</summary>
    public event EventHandler? DiffWordWrapChanged;

    /// <summary>Raised when the commit-files tree/list preference changes, so the shell can persist it.</summary>
    public event EventHandler? CommitFileTreeViewChanged;

    /// <summary>
    /// Raised when the user asks to open a linked worktree as a tab, so the shell (which owns
    /// the tabs) can open or focus it. The argument is the worktree folder.
    /// </summary>
    public event EventHandler<string>? OpenRepositoryRequested;

    /// <summary>
    /// Raised after a linked worktree folder was removed, so the shell can close a tab that
    /// was showing it. The argument is the removed folder.
    /// </summary>
    public event EventHandler<string>? WorktreeRemoved;

    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    /// <summary>
    /// Whether the History log includes remote-tracking branches. Remote branches are where most
    /// feature work lives between pull requests, so including them keeps the swimlane graph
    /// showing how branches diverged and merged instead of collapsing to a straight line.
    /// </summary>
    public bool ShowRemoteBranches
    {
        get => _showRemoteBranches;
        set
        {
            if (_showRemoteBranches == value) return;
            _showRemoteBranches = value;
            OnPropertyChanged();
            // A different branch set is a different history: back to the first page.
            ResetHistoryLimit();
        }
    }

    /// <summary>
    /// When true diffs are generated with <c>-w</c> so whitespace-only edits are hidden. The value is
    /// global and persisted by the shell; toggling reloads the current diff immediately.
    /// </summary>
    public bool DiffIgnoreWhitespace
    {
        get => _diffIgnoreWhitespace;
        set
        {
            if (_diffIgnoreWhitespace == value) return;

            _diffIgnoreWhitespace = value;
            OnPropertyChanged();
            RaiseCommands();
            ReloadCurrentDiff();
            DiffIgnoreWhitespaceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// When true long diff lines wrap instead of scrolling sideways. Purely visual (the diff is
    /// not re-fetched); like <see cref="DiffIgnoreWhitespace"/> the value is global and persisted
    /// by the shell.
    /// </summary>
    public bool DiffWordWrap
    {
        get => _diffWordWrap;
        set
        {
            if (_diffWordWrap == value) return;

            _diffWordWrap = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SplitLeftColumnWidth));
            OnPropertyChanged(nameof(SplitRightColumnWidth));
            DiffWordWrapChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// When true the current diff is re-fetched with maximal unchanged context (<c>-U9999</c>, so
    /// hunks grow to whole-file context and neighbouring hunks merge) instead of the usual
    /// <c>-U3</c>. Session-only per tab (not persisted): toggling reloads the current diff, and
    /// hunk stage/unstage/discard stay disabled while expanded because patch text built from an
    /// expanded hunk is not guaranteed to apply back at the default context.
    /// </summary>
    public bool IsDiffContextExpanded
    {
        get => _diffContextExpanded;
        set
        {
            if (_diffContextExpanded == value) return;

            _diffContextExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DiffContextLines));
            RaiseCommands();
            ReloadCurrentDiff();
        }
    }

    /// <summary>Context lines the next diff fetch asks git for (see <see cref="IsDiffContextExpanded"/>).</summary>
    public int DiffContextLines => IsDiffContextExpanded
        ? DiffOptions.MaxContextLines
        : DiffOptions.DefaultContextLines;

    /// <summary>Builds the review options for a diff load from the current toggles.</summary>
    private DiffOptions BuildDiffOptions() => new()
    {
        IgnoreWhitespace = DiffIgnoreWhitespace,
        ContextLines = DiffContextLines
    };

    /// <summary>
    /// When true a commit's changed files are shown as a folder tree instead of the flat
    /// list. Global and persisted by the shell, like <see cref="DiffWordWrap"/>.
    /// </summary>
    public bool IsCommitFileTreeView
    {
        get => _isCommitFileTreeView;
        set
        {
            if (_isCommitFileTreeView == value) return;

            _isCommitFileTreeView = value;
            OnPropertyChanged();
            if (value) ExpandCommitFileTreeAncestorsOfSelectedFile();
            CommitFileTreeViewChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>When true commits are signed (<c>-S</c>) with the user's configured key. Global, set by the shell.</summary>
    public bool SignCommits
    {
        get => _signCommits;
        set => SetField(ref _signCommits, value);
    }

    /// <summary>
    /// Commit-template file used to prefill a new empty draft for this tab. Changing it never
    /// touches an existing draft; prefill only happens on open and after a successful commit.
    /// </summary>
    public string? CommitTemplatePath
    {
        get => _commitTemplatePath;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_commitTemplatePath, normalized, StringComparison.Ordinal)) return;
            _commitTemplatePath = normalized;
            OnPropertyChanged();
        }
    }

    /// <summary>External editor executable for open-file actions, or null for the OS association. Global, set by the shell.</summary>
    public string? ExternalEditorCommand
    {
        get => _externalEditorCommand;
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            if (string.Equals(_externalEditorCommand, normalized, StringComparison.Ordinal)) return;
            _externalEditorCommand = normalized;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Prefills the commit draft from the configured template when the draft is still empty.
    /// Typed text is never overwritten, and a missing template is silently ignored.
    /// </summary>
    internal void PrefillCommitTemplateIfEmpty()
    {
        var prefill = CommitTemplateResolver.ResolvePrefill(
            _commitMessage,
            CommitTemplateResolver.LoadTemplate(CommitTemplatePath));
        if (prefill is not null)
        {
            CommitMessage = prefill;
        }
    }

    /// <summary>
    /// True when the commit box holds text the user typed: not empty and not just the
    /// untouched commit template. Drafts are not saved, so a restart would lose it.
    /// </summary>
    internal bool HasUnfinishedCommitMessage
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_commitMessage)) return false;
            var template = CommitTemplateResolver.LoadTemplate(CommitTemplatePath);
            return template is null
                   || !string.Equals(_commitMessage.Trim(), template.Trim(), StringComparison.Ordinal);
        }
    }

    public async Task OpenRepositoryAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            SetStatus("No folder was selected.", isError: true);
            return;
        }

        if (IsBusy) return;

        var notARepository = false;
        var opened = false;

        IsBusy = true;
        BusyMessage = "Opening repository…";
        try
        {
            string? root;
            var resolveFailed = false;
            try
            {
                root = await _git.FindRepositoryRootAsync(path);
            }
            catch (Exception exception)
            {
                root = null;
                resolveFailed = true;
                SetStatus($"Could not resolve repository: {FirstLine(exception.Message)}", isError: true);
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                if (!resolveFailed)
                {
                    notARepository = true;
                    SetStatus("That folder is not inside a Git repository.", isError: true);
                }
            }
            else
            {
                if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
                {
                    ResetRepositoryState();
                }

                _repositoryRoot = root;
                var snapshot = await _git.GetSnapshotAsync(root, BuildHistoryQuery());
                ApplySnapshot(snapshot);

                // A fresh tab starts with an empty draft, which the commit template may prefill.
                PrefillCommitTemplateIfEmpty();

                IsChangesView = true;
                SelectFirstChangeIfAny();

                opened = true;
                SetStatus($"Opened {RepoName}", isError: false);
                NotifyAllProperties();
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("Open repository was cancelled.", isError: true);
        }
        catch (Exception exception)
        {
            SetStatus($"Could not open repository: {FirstLine(exception.Message)}", isError: true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            RaiseCommands();
        }

        if (notARepository)
        {
            await _dialogs.ShowMessageAsync(
                "Not a Git repository",
                $"\"{path}\" is not inside a Git repository.\n\nChoose a folder that contains a repository, or run \"git init\" there first.",
                isError: true);
        }
        else if (!opened && _repositoryRoot is null)
        {
            // Friendly failure already surfaced in the status bar.
        }
    }

    public bool HasRepository => !string.IsNullOrEmpty(_repositoryRoot) && _info is not null;

    /// <summary>
    /// Silently reloads the repository for the auto-refresh timer. Unlike a user refresh this
    /// never shows the busy overlay, skips itself while another operation runs, and leaves the
    /// open diff (and its scroll position) alone so reading is not interrupted every few seconds.
    /// </summary>
    public Task AutoRefreshAsync()
    {
        if (!HasRepository || IsBusy || _autoRefreshRunning || _autoFetchRunning) return Task.CompletedTask;

        _autoRefreshTask = RunAutoRefreshAsync();
        return _autoRefreshTask;
    }

    private async Task RunAutoRefreshAsync()
    {
        _autoRefreshRunning = true;
        try
        {
            await LoadSnapshotPreservingSelectionAsync(refreshSelectionDiff: false);
        }
        catch (Exception exception)
        {
            SetStatus($"Could not refresh repository: {FirstLine(exception.Message)}", isError: true);
        }
        finally
        {
            _autoRefreshRunning = false;
        }
    }

    /// <summary>
    /// Fetches all remotes without raising the busy overlay or prompting. Returns true when a fetch
    /// brought new refs and the snapshot was reloaded. Network and credential failures stay silent by
    /// design; the next tick simply tries again. A background refresh in flight is waited for
    /// rather than treated as a reason to skip: on a large repository refreshes run often enough
    /// that skipping could postpone the fetch tick after tick.
    /// </summary>
    public async Task<bool> AutoFetchAsync()
    {
        while (_autoRefreshRunning)
        {
            try
            {
                await _autoRefreshTask;
            }
            catch
            {
                // The refresh reports its own failures.
            }
        }

        var root = _repositoryRoot;
        if (!HasRepository || root is null || IsBusy || _autoRefreshRunning || _autoFetchRunning)
        {
            return false;
        }

        _autoFetchRunning = true;
        try
        {
            GitOperationResult result;
            try
            {
                result = await _git.FetchAsync(root);
            }
            catch
            {
                return false;
            }

            if (!result.Success || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Fetch says nothing when no refs changed. When it does report updates, reload the
            // snapshot once (selection and open diff are preserved) and surface a quiet status line.
            var changed = result.Output.Length > 0
                          && !string.Equals(result.Output, "Fetched from all remotes.", StringComparison.Ordinal);
            if (!changed) return false;

            await LoadSnapshotPreservingSelectionAsync(refreshSelectionDiff: false);
            SetStatus("Fetched in background", isError: false);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _autoFetchRunning = false;
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCommit));
            RaiseCommands();
        }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetField(ref _busyMessage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetField(ref _statusIsError, value);
    }

    public string RepoName => _info?.Name ?? string.Empty;

    public string RepoPath => _info?.RootPath ?? _repositoryRoot ?? string.Empty;

    public string CurrentBranch => _info?.CurrentBranch ?? string.Empty;

    public string? UpstreamDisplay => string.IsNullOrWhiteSpace(_info?.Upstream) ? null : _info!.Upstream;

    public bool HasUpstream => !string.IsNullOrWhiteSpace(UpstreamDisplay);

    /// <summary>True when the current branch's configured upstream was deleted on its remote.</summary>
    public bool IsCurrentUpstreamGone =>
        LocalBranches.FirstOrDefault(branch => branch.IsCurrent)?.IsUpstreamGone == true;

    public int AheadCount => _info?.Ahead ?? 0;

    public int BehindCount => _info?.Behind ?? 0;

    public bool IsDetachedHead => _info?.IsDetached ?? false;

    public bool HasConflicts => _hasConflicts;

    /// <summary>
    /// The multi-step operation git is stopped in the middle of (merge, rebase, cherry-pick
    /// or revert), or <see cref="RepositoryOperation.None"/>. The engine detects it from
    /// git's own state files; the view model only presents it.
    /// </summary>
    public RepositoryOperation Operation => _info?.Operation ?? RepositoryOperation.None;

    public bool HasOperationInProgress => Operation != RepositoryOperation.None;

    /// <summary>Paths still carrying unmerged entries, from the latest snapshot.</summary>
    public int ConflictedFileCount => _info?.ConflictedFileCount ?? 0;

    /// <summary>
    /// Continuing only makes sense once every conflicted file has been resolved and staged;
    /// git rejects it earlier, so the banner's Continue button stays disabled until then.
    /// </summary>
    public bool CanContinueOperation =>
        !IsBusy && HasRepository && HasOperationInProgress && ConflictedFileCount == 0;

    /// <summary>Banner text naming the operation in progress and what remains to resolve.</summary>
    public string OperationBannerText
    {
        get
        {
            if (!HasOperationInProgress)
            {
                return string.Empty;
            }

            var name = OperationName(Operation);
            if (ConflictedFileCount == 0)
            {
                return $"{name} in progress — all conflicts are resolved.";
            }

            return ConflictedFileCount == 1
                ? $"{name} in progress — 1 conflicted file remains. Right-click it to edit the conflict."
                : $"{name} in progress — {ConflictedFileCount} conflicted files remain. Right-click a file to edit its conflict.";
        }
    }

    private static string OperationName(RepositoryOperation operation) => operation switch
    {
        RepositoryOperation.Merge => "Merge",
        RepositoryOperation.Rebase => "Rebase",
        RepositoryOperation.CherryPick => "Cherry-pick",
        RepositoryOperation.Revert => "Revert",
        _ => string.Empty
    };

    /// <summary>True when the last GitCraft operation can be undone (or was recorded).</summary>
    public bool HasUndo => _undo is not null;

    /// <summary>Undo is offered only while the repository still matches the recorded state.</summary>
    public bool CanUndo => HasUndo && !IsBusy && HasRepository && IsUndoApplicable(out _);

    public string UndoButtonText => _undo is null ? string.Empty : $"Undo {_undo.Description}";

    public string UndoStatusText
    {
        get
        {
            if (_undo is null)
            {
                return "There is nothing to undo.";
            }

            return IsUndoApplicable(out var reason)
                ? $"Undo {_undo.Description} (soft reset to {ShortSha(_undo.HeadBefore)})"
                : $"Undo unavailable: {reason}";
        }
    }

    public ObservableCollection<BranchNode> LocalBranches { get; }

    public ObservableCollection<BranchNode> RemoteBranches { get; }

    public ObservableCollection<StashEntry> Stashes { get; }

    public ObservableCollection<TagInfo> Tags { get; }

    /// <summary>Entries loaded from the HEAD reflog when the viewer is open.</summary>
    public ObservableCollection<ReflogEntry> Reflog { get; }

    public ObservableCollection<ChangeEntry> StagedChanges { get; }

    public ObservableCollection<ChangeEntry> UnstagedChanges { get; }

    public ObservableCollection<CommitInfo> Commits { get; }

    public ICollectionView CommitsView { get; }

    public string LocalBranchCountText => LocalBranches.Count.ToString();

    public string RemoteBranchCountText => RemoteBranches.Count.ToString();

    public string StashCountText => Stashes.Count.ToString();

    public string StagedCountText => StagedChanges.Count.ToString();

    public string UnstagedCountText => UnstagedChanges.Count.ToString();

    public string CommitCountText => Commits.Count == 1 ? "1 commit" : $"{Commits.Count} commits";

    /// <summary>True when anything is staged or unstaged, i.e. there is uncommitted work.</summary>
    public bool HasUncommittedChanges => StagedChanges.Count > 0 || UnstagedChanges.Count > 0;

    /// <summary>Distinct working-tree files, used for the Changes tab label.</summary>
    public string ChangesCountText
    {
        get
        {
            var count = StagedChanges.Select(c => c.Path)
                .Concat(UnstagedChanges.Select(c => c.Path))
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.Ordinal)
                .Count();
            return count.ToString();
        }
    }

    public BranchInfo? SelectedBranch
    {
        get => _selectedBranch;
        set
        {
            if (ReferenceEquals(_selectedBranch, value)) return;
            _selectedBranch = value;
            OnPropertyChanged();
        }
    }

    public ChangeEntry? SelectedChange
    {
        get => _selectedChange;
        set
        {
            if (ReferenceEquals(_selectedChange, value)) return;
            _selectedChange = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDiffSelection));

            if (_suppressSelection) return;

            if (value is null)
            {
                if (_selectedCommit is null) ClearDiff();
                return;
            }

            if (_selectedCommit is not null)
            {
                _selectedCommit = null;
                OnPropertyChanged(nameof(SelectedCommit));
                OnPropertyChanged(nameof(ShowCommitInspector));
            }

            SetCommitDiffFocused(false);
            _ = LoadChangeDiffSafeAsync(value);
        }
    }

    public CommitInfo? SelectedCommit
    {
        get => _selectedCommit;
        set
        {
            if (ReferenceEquals(_selectedCommit, value)) return;
            _selectedCommit = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDiffSelection));
            OnPropertyChanged(nameof(ShowCommitInspector));

            if (_suppressSelection) return;

            if (value is null)
            {
                if (_selectedChange is null) ClearDiff();
                return;
            }

            if (_selectedChange is not null)
            {
                _selectedChange = null;
                OnPropertyChanged(nameof(SelectedChange));
            }

            // A new commit starts unfocused: the inspector lists its files and the user
            // picks one to open its diff.
            SetCommitDiffFocused(false);
            _ = LoadCommitDiffSafeAsync(value);
        }
    }

    public DiffDocument? Diff => _diff;

    public ObservableCollection<DiffFileSection> DiffFiles { get; }

    public IReadOnlyList<DiffLine> DiffLines => _diffLines;

    /// <summary>Aligned rows for the split (old / new) diff rendering.</summary>
    public IReadOnlyList<DiffSideBySideRow> DiffSideBySideRows => _sideBySideRows;

    /// <summary>
    /// Width of the left half of every split row: half the viewport when wrapping, or the
    /// widest left line (plus line-number column and margins) when not — shared by all rows
    /// so the divider stays aligned while the split view scrolls sideways.
    /// </summary>
    public GridLength SplitLeftColumnWidth =>
        DiffWordWrap ? new GridLength(1, GridUnitType.Star) : new GridLength(_splitLeftColumnWidthPx);

    /// <summary>Width of the right half of every split row; see <see cref="SplitLeftColumnWidth"/>.</summary>
    public GridLength SplitRightColumnWidth =>
        DiffWordWrap ? new GridLength(1, GridUnitType.Star) : new GridLength(_splitRightColumnWidthPx);

    /// <summary>When true the diff is rendered old on the left, new on the right. Selected by default.</summary>
    public bool IsSideBySideDiff
    {
        get => _isSideBySideDiff;
        set
        {
            if (_isSideBySideDiff == value) return;

            _isSideBySideDiff = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowUnifiedDiff));
            OnPropertyChanged(nameof(ShowSideBySideDiff));
            OnPropertyChanged(nameof(HasVisibleDiff));
        }
    }

    /// <summary>
    /// True while a picked commit file's diff owns the widened diff pane (branches and
    /// History collapsed to the left rail). Only commit diffs focus; a working-tree change
    /// keeps the ordinary three-pane layout.
    /// </summary>
    public bool IsCommitDiffFocused => _isCommitDiffFocused;

    /// <summary>
    /// True in History view with a commit selected: the inspector panel to the right of
    /// History (commit details on top, changed files below) is shown.
    /// </summary>
    public bool ShowCommitInspector => _isHistoryView && _selectedCommit is not null;

    /// <summary>Tree form of <see cref="DiffFiles"/> for the inspector's tree presentation.</summary>
    public ObservableCollection<CommitFileTreeNode> CommitFileTreeRoots { get; }

    /// <summary>True when a loaded commit diff is waiting for the user to pick a file.</summary>
    public bool IsCommitDiffAwaitingFileSelection =>
        _diffIsCommit && _diff is not null && _selectedDiffFile is null && _selectedCommit is not null && !IsDiffLoading;

    /// <summary>True when the loaded commit changed no files (empty or merge commit).</summary>
    public bool HasNoCommitFiles =>
        _diffIsCommit && _diff is not null && DiffFiles.Count == 0 && !IsDiffLoading;

    /// <summary>True when a diff body is actually on screen (a commit file is picked).</summary>
    public bool HasVisibleDiff => ShowUnifiedDiff || ShowSideBySideDiff || HasImagePreview;

    private bool IsDiffFileShowing => !_diffIsCommit || _selectedDiffFile is not null;

    public bool ShowUnifiedDiff => HasDiff && IsDiffFileShowing && !IsSideBySideDiff && !HasImagePreview;

    public bool ShowSideBySideDiff => HasDiff && IsDiffFileShowing && IsSideBySideDiff && !HasImagePreview;

    /// <summary>True when the current diff spans more than one file (typically a commit).</summary>
    public bool HasDiffFiles => DiffFiles.Count > 1;

    /// <summary>True when the current commit diff has at least one file to list.</summary>
    public bool HasCommitFiles => _diffIsCommit && DiffFiles.Count > 0;

    /// <summary>"1 file" / "3 files" for the Changed files header pill.</summary>
    public int DiffFileCount => DiffFiles.Count;

    /// <summary>"3 files changed · +12 −4" summary under the Changed files header.</summary>
    public string CommitDiffSummaryText
    {
        get
        {
            if (_diffIsCommit && _diff is not null)
            {
                var files = DiffFiles.Count == 1 ? "1 file changed" : $"{DiffFiles.Count} files changed";
                return $"{files} · +{_diff.Additions} −{_diff.Deletions}";
            }

            return string.Empty;
        }
    }

    /// <summary>Additions of the file being viewed (commit totals until a file is picked).</summary>
    public int DiffHeaderAdditions => _selectedDiffFile?.Additions ?? _diff?.Additions ?? 0;

    /// <summary>Deletions of the file being viewed (commit totals until a file is picked).</summary>
    public int DiffHeaderDeletions => _selectedDiffFile?.Deletions ?? _diff?.Deletions ?? 0;

    /// <summary>Empty-state heading for the diff pane.</summary>
    public string DiffPlaceholderTitle => IsCommitDiffAwaitingFileSelection
        ? (HasNoCommitFiles ? "No files changed" : "No file selected")
        : "No diff selected";

    /// <summary>Empty-state body for the diff pane.</summary>
    public string DiffPlaceholderBody => IsCommitDiffAwaitingFileSelection
        ? (HasNoCommitFiles
            ? "This commit didn't change any files."
            : "Choose a file from Changed files to see its diff.")
        : "Select a changed file or a commit to see its diff.";

    public DiffFileSection? SelectedDiffFile
    {
        get => _selectedDiffFile;
        set
        {
            if (ReferenceEquals(_selectedDiffFile, value)) return;

            _selectedDiffFile = value;
            if (_diffIsCommit)
            {
                // Picking a commit file opens its diff in the focused layout; clearing the
                // pick (Back / rail / Esc) leaves the inspector with nothing selected.
                SetDiffLines(value?.Lines ?? Array.Empty<DiffLine>());
                SetCommitDiffFocused(value is not null);
            }
            else
            {
                SetDiffLines(value is not null ? value.Lines : _diff?.Lines ?? Array.Empty<DiffLine>());
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCommitDiffAwaitingFileSelection));
            OnPropertyChanged(nameof(HasVisibleDiff));
            OnPropertyChanged(nameof(DiffHeaderAdditions));
            OnPropertyChanged(nameof(DiffHeaderDeletions));
            OnPropertyChanged(nameof(DiffPlaceholderTitle));
            OnPropertyChanged(nameof(DiffPlaceholderBody));
            RefreshDiffHeaderForSelection();
            UpdateCommitFileTreeSelection();
            RefreshDiffLfsInfo();
            RefreshDiffImageForSelectedSection();
        }
    }

    /// <summary>Leaves the focused commit diff: restores branches + History and unselects the file.</summary>
    public void ExitCommitDiffFocus()
    {
        if (!_isCommitDiffFocused && _selectedDiffFile is null) return;

        SetCommitDiffFocused(false);
        SelectedDiffFile = null;
    }

    private void SetCommitDiffFocused(bool value)
    {
        if (_isCommitDiffFocused == value) return;

        _isCommitDiffFocused = value;
        OnPropertyChanged(nameof(IsCommitDiffFocused));
        RaiseCommands();
    }

    public string DiffTitle
    {
        get => _diffTitle;
        private set => SetField(ref _diffTitle, value);
    }

    public string DiffSubtitle
    {
        get => _diffSubtitle;
        private set => SetField(ref _diffSubtitle, value);
    }

    public bool HasDiff => _diff is not null && _diff.HasContent;

    /// <summary>True when a file or commit is selected, even if the current diff is empty.</summary>
    public bool HasDiffSelection => _selectedChange is not null || _selectedCommit is not null;

    public bool IsDiffLoading
    {
        get => _isDiffLoading;
        private set
        {
            if (_isDiffLoading == value) return;
            SetField(ref _isDiffLoading, value);

            OnPropertyChanged(nameof(IsCommitDiffAwaitingFileSelection));
            OnPropertyChanged(nameof(HasNoCommitFiles));
            OnPropertyChanged(nameof(DiffPlaceholderTitle));
            OnPropertyChanged(nameof(DiffPlaceholderBody));
        }
    }

    /// <summary>
    /// Before/after payloads of the current diff when it is a binary file, or null for text diffs.
    /// When <see cref="HasImagePreview"/> is true the image pane replaces the text diffs; a non-image
    /// binary keeps its text ("Binary files … differ") and shows <see cref="DiffBinaryInfoText"/>
    /// above it instead.
    /// </summary>
    public DiffImagePair? DiffImage => _diffImagePair;

    /// <summary>Decoded, frozen before-image for the preview pane; null when there is none to show.</summary>
    public ImageSource? DiffImageBeforeSource => _diffImageBeforeSource;

    /// <summary>Decoded, frozen after-image for the preview pane; null when there is none to show.</summary>
    public ImageSource? DiffImageAfterSource => _diffImageAfterSource;

    public bool HasImagePreview => _diffImagePair?.HasImage == true;

    public bool HasBeforeImage => _diffImageBeforeSource is not null;

    public bool HasAfterImage => _diffImageAfterSource is not null;

    /// <summary>True when the current binary diff is not a previewable image (size/type strip shown).</summary>
    public bool HasDiffBinaryInfo => _diffImagePair is not null && !_diffImagePair.HasImage;

    public string DiffBinaryInfoText => _diffImagePair is null
        ? string.Empty
        : _diffImagePair.Message is { } message
            ? $"{message} {_diffImagePair.BinarySummary}"
            : _diffImagePair.BinarySummary;

    public string BeforeImageCaption => _diffImagePair?.Before?.Caption ?? string.Empty;

    public string AfterImageCaption => _diffImagePair?.After?.Caption ?? string.Empty;

    public string BeforeImagePlaceholder => ImagePlaceholderText(_diffImagePair?.Before, _diffImageBeforeSource);

    public string AfterImagePlaceholder => ImagePlaceholderText(_diffImagePair?.After, _diffImageAfterSource);

    /// <summary>
    /// True when the file whose diff is open is tracked by Git LFS (per the latest snapshot).
    /// The diff header then carries an LFS pill instead of presenting pointer text as content.
    /// </summary>
    public bool HasDiffLfsInfo => _diff is not null && _diffLfsFile is not null;

    /// <summary>True when the open diff is a pointer diff (its lines carry the LFS version marker).</summary>
    public bool HasDiffLfsPointer => _diffLfsPointer is not null;

    /// <summary>
    /// Diff-header explanation for the LFS file being viewed: when the diff shows pointer
    /// lines it says so (with the stored object's size when the pointer carried one); a
    /// plain tracked file just names its stored size / download state.
    /// </summary>
    public string DiffLfsInfoText
    {
        get
        {
            if (_diffLfsPointer is { } pointer)
            {
                var size = pointer.HasSize ? $" Object size: {pointer.SizeText}." : string.Empty;
                return $"Stored in Git LFS — this diff shows its pointer file, not the file content.{size}";
            }

            if (_diffLfsFile is { } file)
            {
                var size = file.SizeBytes > 0 ? $" · {file.SizeText}" : string.Empty;
                var state = file.IsDownloaded ? string.Empty : " · object not downloaded yet";
                return $"Tracked by Git LFS{size}{state}";
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// Pulling LFS objects only makes sense for the working tree/index: a commit diff shows a
    /// historical pointer, and <c>git lfs pull</c> fetches the current tree's objects.
    /// </summary>
    public bool ShowPullDiffLfsButton =>
        _diffLfsFile is not null && _selectedChange is not null && !_diffIsCommit;

    public bool CanPullDiffLfs => ShowPullDiffLfsButton && !IsBusy && HasRepository;

    private static string ImagePlaceholderText(DiffImageSide? side, ImageSource? source)
    {
        if (side is null) return "Did not exist";
        if (side.IsTooLarge) return "Too large to preview";
        if (source is not null) return string.Empty;
        return side.IsImage ? "Could not be displayed" : "Not an image";
    }

    public bool IsChangesView
    {
        get => _isChangesView;
        set
        {
            if (_isChangesView == value) return;
            if (value)
            {
                _isChangesView = true;
                _isHistoryView = false;
                OnPropertyChanged(nameof(IsChangesView));
                OnPropertyChanged(nameof(IsHistoryView));
                OnPropertyChanged(nameof(ShowCommitInspector));
                SetCommitDiffFocused(false);

                if (!_suppressSelection)
                {
                    if (_selectedChange is null)
                    {
                        SelectFirstChangeIfAny();
                    }
                    else if (_diffIsCommit)
                    {
                        _ = LoadChangeDiffSafeAsync(_selectedChange);
                    }
                }
            }
            else
            {
                _isChangesView = false;
                if (!_isHistoryView)
                {
                    _isHistoryView = true;
                    OnPropertyChanged(nameof(IsHistoryView));
                }

                OnPropertyChanged(nameof(IsChangesView));
                OnPropertyChanged(nameof(ShowCommitInspector));
            }
        }
    }

    public bool IsHistoryView
    {
        get => _isHistoryView;
        set
        {
            if (_isHistoryView == value) return;
            if (value)
            {
                _isHistoryView = true;
                _isChangesView = false;
                OnPropertyChanged(nameof(IsHistoryView));
                OnPropertyChanged(nameof(IsChangesView));
                OnPropertyChanged(nameof(ShowCommitInspector));

                if (!_suppressSelection)
                {
                    var commit = _selectedCommit ?? CommitsView.Cast<CommitInfo>().FirstOrDefault();
                    if (commit is not null)
                    {
                        if (_selectedCommit is null) SelectedCommit = commit;
                        else if (!_diffIsCommit) _ = LoadCommitDiffSafeAsync(commit);
                    }
                }
            }
            else
            {
                _isHistoryView = false;
                if (!_isChangesView)
                {
                    _isChangesView = true;
                    OnPropertyChanged(nameof(IsChangesView));
                }

                OnPropertyChanged(nameof(IsHistoryView));
                OnPropertyChanged(nameof(ShowCommitInspector));
                SetCommitDiffFocused(false);
            }
        }
    }

    /// <summary>Whether the Unstaged files section is expanded; starts expanded.</summary>
    public bool IsUnstagedSectionExpanded
    {
        get => _isUnstagedSectionExpanded;
        set => SetField(ref _isUnstagedSectionExpanded, value);
    }

    /// <summary>Whether the Staged files section is expanded; starts expanded.</summary>
    public bool IsStagedSectionExpanded
    {
        get => _isStagedSectionExpanded;
        set => SetField(ref _isStagedSectionExpanded, value);
    }

    /// <summary>Whether the sidebar's Local branches section is expanded; starts expanded.</summary>
    public bool IsLocalBranchesSectionExpanded
    {
        get => _isLocalBranchesSectionExpanded;
        set => SetField(ref _isLocalBranchesSectionExpanded, value);
    }

    /// <summary>Whether the sidebar's Remote branches section is expanded; starts expanded.</summary>
    public bool IsRemoteBranchesSectionExpanded
    {
        get => _isRemoteBranchesSectionExpanded;
        set => SetField(ref _isRemoteBranchesSectionExpanded, value);
    }

    /// <summary>
    /// Whether the sidebar's Stashes section is expanded; starts collapsed. The sidebar lists are
    /// not virtualized, so every row of an expanded section is rebuilt each time this tab is
    /// selected: keeping long lists collapsed is what keeps tab switching instant.
    /// </summary>
    public bool IsStashesSectionExpanded
    {
        get => _isStashesSectionExpanded;
        set => SetField(ref _isStashesSectionExpanded, value);
    }

    /// <summary>Whether the sidebar's Tags section is expanded; starts collapsed (see <see cref="IsStashesSectionExpanded"/>).</summary>
    public bool IsTagsSectionExpanded
    {
        get => _isTagsSectionExpanded;
        set => SetField(ref _isTagsSectionExpanded, value);
    }

    /// <summary>
    /// Client-side History text filter (subject/author/SHA/body over the loaded commits).
    /// Changing it never touches the server-side filters or the paging limit.
    /// </summary>
    public string CommitFilter
    {
        get => _commitFilter;
        set
        {
            if (_commitFilter == value) return;
            _commitFilter = value ?? string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveHistoryFilters));
            OnPropertyChanged(nameof(HistoryEmptyTitle));
            OnPropertyChanged(nameof(HistoryEmptyBodyText));
            RaiseCommands();
            CommitsView.Refresh();
        }
    }

    /// <summary>
    /// How many commits the History list currently asks git for: starts at
    /// <see cref="HistoryQuery.DefaultMaxCount"/>, each “Load more” adds a page up to
    /// <see cref="HistoryQuery.MaxMaxCount"/>. Reset to the default page when the
    /// remote-branch setting toggles, when any server-side filter is applied or cleared,
    /// and when the repository is (re)opened; ordinary snapshot refreshes keep it (and
    /// fetch at this limit with the active filters).
    /// </summary>
    public int HistoryLimit
    {
        get => _historyLimit;
        private set
        {
            if (_historyLimit == value) return;
            _historyLimit = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanLoadMoreHistory));
            OnPropertyChanged(nameof(IsHistoryAtCap));
            OnPropertyChanged(nameof(HistorySearchNoteText));
            RaiseCommands();
        }
    }

    /// <summary>
    /// “Load more history” is offered only when the fetched count fills the current limit
    /// (so more, older commits may exist) and the hard cap has not been reached.
    /// </summary>
    public bool CanLoadMoreHistory =>
        HasRepository && !IsBusy
        && _historyLimit < HistoryQuery.MaxMaxCount
        && Commits.Count >= _historyLimit;

    /// <summary>True when the list sits at the hard cap, so the footer shows the cap note instead of the button.</summary>
    public bool IsHistoryAtCap =>
        HasRepository && _historyLimit >= HistoryQuery.MaxMaxCount && Commits.Count >= _historyLimit;

    /// <summary>Server-side author filter (<c>--author</c>), or empty. Applied through the filter commands.</summary>
    public string HistoryAuthorFilter
    {
        get => _historyAuthorFilter;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (_historyAuthorFilter == normalized) return;
            _historyAuthorFilter = normalized;
            NotifyHistoryFilterProperties();
            RaiseCommands();
        }
    }

    /// <summary>Server-side path filter, or empty. Applied through the filter commands.</summary>
    public string HistoryPathFilter
    {
        get => _historyPathFilter;
        set
        {
            var normalized = (value?.Trim() ?? string.Empty).Replace('\\', '/');
            if (_historyPathFilter == normalized) return;
            _historyPathFilter = normalized;
            NotifyHistoryFilterProperties();
            RaiseCommands();
        }
    }

    /// <summary>
    /// Server-side “from” date (inclusive, start of day). Bound to the From date picker;
    /// changing it resets the paging limit and refetches the History list.
    /// </summary>
    public DateTime? HistorySinceDate
    {
        get => _historySinceDate;
        set
        {
            if (_historySinceDate == value) return;
            _historySinceDate = value;
            NotifyHistoryFilterProperties();
            RaiseCommands();
            if (!_suppressHistoryFilterReload)
            {
                ResetHistoryLimit();
                _ = ReloadHistoryCommitsAsync("Loading history…");
            }
        }
    }

    /// <summary>
    /// Server-side “to” date (inclusive, end of day). Bound to the To date picker;
    /// changing it resets the paging limit and refetches the History list.
    /// </summary>
    public DateTime? HistoryUntilDate
    {
        get => _historyUntilDate;
        set
        {
            if (_historyUntilDate == value) return;
            _historyUntilDate = value;
            NotifyHistoryFilterProperties();
            RaiseCommands();
            if (!_suppressHistoryFilterReload)
            {
                ResetHistoryLimit();
                _ = ReloadHistoryCommitsAsync("Loading history…");
            }
        }
    }

    public bool HasHistoryAuthorFilter => !string.IsNullOrWhiteSpace(_historyAuthorFilter);

    public bool HasHistoryPathFilter => !string.IsNullOrWhiteSpace(_historyPathFilter);

    public bool HasHistorySinceFilter => _historySinceDate is not null;

    public bool HasHistoryUntilFilter => _historyUntilDate is not null;

    /// <summary>True when any server-side History filter (author/path/date) is active.</summary>
    public bool HasActiveServerHistoryFilters =>
        HasHistoryAuthorFilter || HasHistoryPathFilter || HasHistorySinceFilter || HasHistoryUntilFilter;

    /// <summary>True when any History filter is active, including the client-side text search.</summary>
    public bool HasActiveHistoryFilters =>
        HasActiveServerHistoryFilters || !string.IsNullOrWhiteSpace(CommitFilter);

    public string HistoryAuthorChipText => $"Author: {_historyAuthorFilter}";

    public string HistoryPathChipText => $"Path: {_historyPathFilter}";

    public string HistorySinceChipText => _historySinceDate is { } since
        ? $"From: {since.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}"
        : string.Empty;

    public string HistoryUntilChipText => _historyUntilDate is { } until
        ? $"To: {until.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}"
        : string.Empty;

    /// <summary>
    /// Explains the reach of the text search: it runs over the loaded rows, so with no
    /// server-side filter it only sees the fetched page(s), and with one it sees the
    /// filtered rows that were loaded.
    /// </summary>
    public string HistorySearchNoteText
    {
        get
        {
            if (!HasRepository || Commits.Count == 0) return string.Empty;
            return HasActiveServerHistoryFilters
                ? "Text search covers these filtered, loaded commits."
                : "Text search covers the loaded commits — load more to search older history.";
        }
    }

    public string HistoryEmptyTitle => HasActiveHistoryFilters ? "No commits match" : "No commits yet";

    public string HistoryEmptyBodyText => HasActiveHistoryFilters
        ? "Clear the filters or load more history to see other commits."
        : "Stage your changes and create the first commit.";

    private void NotifyHistoryFilterProperties()
    {
        OnPropertyChanged(nameof(HistoryAuthorFilter));
        OnPropertyChanged(nameof(HistoryPathFilter));
        OnPropertyChanged(nameof(HasHistoryAuthorFilter));
        OnPropertyChanged(nameof(HasHistoryPathFilter));
        OnPropertyChanged(nameof(HasHistorySinceFilter));
        OnPropertyChanged(nameof(HasHistoryUntilFilter));
        OnPropertyChanged(nameof(HasActiveServerHistoryFilters));
        OnPropertyChanged(nameof(HasActiveHistoryFilters));
        OnPropertyChanged(nameof(HistoryAuthorChipText));
        OnPropertyChanged(nameof(HistoryPathChipText));
        OnPropertyChanged(nameof(HistorySinceChipText));
        OnPropertyChanged(nameof(HistoryUntilChipText));
        OnPropertyChanged(nameof(HistorySinceDate));
        OnPropertyChanged(nameof(HistoryUntilDate));
        OnPropertyChanged(nameof(HistorySearchNoteText));
        OnPropertyChanged(nameof(HistoryEmptyTitle));
        OnPropertyChanged(nameof(HistoryEmptyBodyText));
    }

    /// <summary>Back to the first History page (see the reset rule on <see cref="HistoryLimit"/>).</summary>
    private void ResetHistoryLimit() => HistoryLimit = HistoryQuery.DefaultMaxCount;

    /// <summary>The one query every History fetch uses: current limit, remote-branch setting and server filters.</summary>
    private HistoryQuery BuildHistoryQuery() => new()
    {
        MaxCount = _historyLimit,
        IncludeRemoteBranches = ShowRemoteBranches,
        Text = string.IsNullOrWhiteSpace(_commitFilter) ? null : _commitFilter.Trim(),
        Author = string.IsNullOrWhiteSpace(_historyAuthorFilter) ? null : _historyAuthorFilter.Trim(),
        Path = string.IsNullOrWhiteSpace(_historyPathFilter) ? null : _historyPathFilter.Trim(),
        Since = StartOfDay(_historySinceDate),
        Until = EndOfDay(_historyUntilDate)
    };

    private static DateTimeOffset? StartOfDay(DateTime? date) => date is { } value
        ? new DateTimeOffset(DateTime.SpecifyKind(value.Date, DateTimeKind.Local))
        : null;

    private static DateTimeOffset? EndOfDay(DateTime? date) => date is { } value
        ? new DateTimeOffset(DateTime.SpecifyKind(value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Local))
        : null;

    public string CommitMessage
    {
        get => _commitMessage;
        set
        {
            if (_commitMessage == value) return;
            _commitMessage = value ?? string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCommit));
            RaiseCommands();
        }
    }

    public bool AmendCommit
    {
        get => _amendCommit;
        set
        {
            if (_amendCommit == value) return;
            _amendCommit = value;
            OnPropertyChanged();
        }
    }

    public bool SignOff
    {
        get => _signOff;
        set
        {
            if (_signOff == value) return;
            _signOff = value;
            OnPropertyChanged();
        }
    }

    public bool StageAllBeforeCommit
    {
        get => _stageAllBeforeCommit;
        set
        {
            if (_stageAllBeforeCommit == value) return;
            _stageAllBeforeCommit = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCommit));
            OnPropertyChanged(nameof(CommitButtonText));
            RaiseCommands();
        }
    }

    public bool CanCommit =>
        !IsBusy &&
        HasRepository &&
        !string.IsNullOrWhiteSpace(CommitMessage) &&
        (StagedChanges.Count > 0 || (StageAllBeforeCommit && UnstagedChanges.Count > 0));

    public string CommitButtonText
    {
        get
        {
            var count = CommitFileCount();
            if (count <= 0) return "Commit";
            return count == 1 ? "Commit 1 file" : $"Commit {count} files";
        }
    }

    public ICommand RefreshCommand { get; }

    public ICommand StageChangeCommand { get; }

    public ICommand UnstageChangeCommand { get; }

    public ICommand StageAllCommand { get; }

    public ICommand UnstageAllCommand { get; }

    public ICommand StageHunkCommand { get; }

    public ICommand UnstageHunkCommand { get; }

    public ICommand DiscardHunkCommand { get; }

    public ICommand DiscardChangeCommand { get; }

    public ICommand DiscardUnstagedCommand { get; }

    public ICommand DiscardAllCommand { get; }

    /// <summary>Adds an untracked file to the root <c>.gitignore</c> so it leaves the Unstaged list.</summary>
    public ICommand AddToGitIgnoreCommand { get; }

    public ICommand CommitCommand { get; }

    public ICommand PushCommand { get; }

    public ICommand PullCommand { get; }

    public ICommand FetchCommand { get; }

    /// <summary>Opens the remotes manager; the chosen action runs after the dialog closes.</summary>
    public ICommand ShowRemotesCommand { get; }

    /// <summary>Opens the worktrees manager; the chosen action runs after the dialog closes.</summary>
    public ICommand ShowWorktreesCommand { get; }

    /// <summary>Opens the submodules manager; the chosen action runs after the dialog closes.</summary>
    public ICommand ShowSubmodulesCommand { get; }

    public ICommand CheckoutBranchCommand { get; }

    public ICommand CreateBranchCommand { get; }

    public ICommand DeleteBranchCommand { get; }

    public ICommand MergeBranchCommand { get; }

    /// <summary>Deletes every local branch already merged into the current HEAD (current/default excluded).</summary>
    public ICommand DeleteMergedBranchesCommand { get; }

    /// <summary>Local branches merged into HEAD that the cleanup sweep would delete (default branch excluded).</summary>
    public IReadOnlyList<string> DeletableMergedBranches => GetDeletableMergedBranches();

    /// <summary>True when at least one merged local branch can be cleaned up; drives the header button.</summary>
    public bool HasDeletableMergedBranches => GetDeletableMergedBranches().Count > 0;

    public string DeletableMergedBranchCountText => GetDeletableMergedBranches().Count.ToString();

    public ICommand SetUpstreamCommand { get; }

    public ICommand UnsetUpstreamCommand { get; }

    public ICommand CherryPickCommitCommand { get; }

    public ICommand RevertCommitCommand { get; }

    public ICommand ResetCommitCommand { get; }

    public ICommand CheckoutCommitCommand { get; }

    /// <summary>Opens the interactive-rebase editor replaying the commits after the parameter commit.</summary>
    public ICommand InteractiveRebaseCommand { get; }

    public ICommand CreateBranchFromCommitCommand { get; }

    public ICommand CopyCommitShaCommand { get; }

    /// <summary>Copies the commit's full message (body included) to the clipboard.</summary>
    public ICommand CopyCommitMessageCommand { get; }

    /// <summary>Leaves the focused commit-file diff, restoring branches + History.</summary>
    public ICommand ExitCommitDiffFocusCommand { get; }

    /// <summary>Fetches the next page of older commits, keeping filters and selection.</summary>
    public ICommand LoadMoreHistoryCommand { get; }

    /// <summary>Prompts for a server-side author filter and refetches History.</summary>
    public ICommand SetHistoryAuthorFilterCommand { get; }

    /// <summary>Prompts for a server-side path filter and refetches History.</summary>
    public ICommand SetHistoryPathFilterCommand { get; }

    public ICommand ClearHistoryAuthorFilterCommand { get; }

    public ICommand ClearHistoryPathFilterCommand { get; }

    public ICommand ClearHistorySinceFilterCommand { get; }

    public ICommand ClearHistoryUntilFilterCommand { get; }

    /// <summary>Clears every History filter (text included) and refetches the first page.</summary>
    public ICommand ClearHistoryFiltersCommand { get; }

    /// <summary>Narrows History to commits touching a file (parameter like ShowFileHistoryCommand).</summary>
    public ICommand FilterHistoryByFileCommand { get; }

    public ICommand ResolveConflictOursCommand { get; }

    public ICommand ResolveConflictTheirsCommand { get; }

    public ICommand MarkConflictResolvedCommand { get; }

    public ICommand OpenConflictEditorCommand { get; }

    public ICommand OpenExternalEditorCommand { get; }

    public ICommand ContinueOperationCommand { get; }

    public ICommand AbortOperationCommand { get; }

    public ICommand StashChangesCommand { get; }

    public ICommand ApplyStashCommand { get; }

    public ICommand PopStashCommand { get; }

    public ICommand DropStashCommand { get; }

    /// <summary>Opens the stash detail viewer; the chosen action runs after the dialog closes.</summary>
    public ICommand ViewStashCommand { get; }

    public ICommand CreateBranchFromStashCommand { get; }

    public ICommand CreateTagCommand { get; }

    public ICommand DeleteTagCommand { get; }

    public ICommand PushTagCommand { get; }

    public ICommand CheckoutTagCommand { get; }

    public ICommand CreateBranchFromTagCommand { get; }

    public ICommand UndoCommand { get; }

    public ICommand ShowReflogCommand { get; }

    /// <summary>Opens the file-history viewer for a change/file-chip/diff path (parameter is a <see cref="ChangeEntry"/>, <see cref="DiffFileSection"/> or path string).</summary>
    public ICommand ShowFileHistoryCommand { get; }

    /// <summary>Opens the file-history viewer directly in blame mode.</summary>
    public ICommand ShowBlameCommand { get; }

    /// <summary>Expands the current diff to whole-file context (the per-hunk glyph in the diff header rows).</summary>
    public ICommand ExpandDiffContextCommand { get; }

    /// <summary>Opens the after-side image of the current preview in the external viewer/editor.</summary>
    public ICommand OpenDiffImageExternalCommand { get; }

    /// <summary>Downloads the LFS objects for the file whose change diff is open.</summary>
    public ICommand PullSelectedLfsCommand { get; }

    public ICommand OpenInExplorerCommand { get; }

    public ICommand OpenInTerminalCommand { get; }

    public ICommand CopyPathCommand { get; }

    // ────────────────────────────── Command implementations ──────────────────────────────

    private async Task RefreshFromCommandAsync()
    {
        if (!HasRepository) return;
        if (IsBusy)
        {
            _refreshPending = true;
            return;
        }

        await RunBusyAsync("Refreshing…", async () =>
        {
            await LoadSnapshotPreservingSelectionAsync();
            SetStatus("Repository refreshed.", isError: false);
        });
    }

    private async Task StageChangeAsync(ChangeEntry? entry)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy) return;

        await RunBusyAsync($"Staging {entry.FileName}…", async () =>
        {
            var result = await _git.StageAsync(root, new[] { entry.Path });
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredChangePath: entry.Path, preferredStaged: true);
            SetStatus($"Staged {entry.FileName}", isError: false);
        });
    }

    private async Task UnstageChangeAsync(ChangeEntry? entry)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy) return;

        await RunBusyAsync($"Unstaging {entry.FileName}…", async () =>
        {
            var result = await _git.UnstageAsync(root, new[] { entry.Path });
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredChangePath: entry.Path, preferredStaged: false);
            SetStatus($"Unstaged {entry.FileName}", isError: false);
        });
    }

    private async Task StageAllAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Staging all changes…", async () =>
        {
            var count = UnstagedChanges.Count;
            var result = await _git.StageAllAsync(root);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(count == 1 ? "Staged 1 file" : $"Staged {count} files", isError: false);
        });
    }

    private async Task UnstageAllAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Unstaging all changes…", async () =>
        {
            var count = StagedChanges.Count;
            var result = await _git.UnstageAllAsync(root);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(count == 1 ? "Unstaged 1 file" : $"Unstaged {count} files", isError: false);
        });
    }

    private async Task AddToGitIgnoreAsync(ChangeEntry? entry)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy) return;

        await RunBusyAsync($"Adding {entry.FileName} to .gitignore…", async () =>
        {
            var result = await _git.AddToGitIgnoreAsync(root, entry.Path);
            if (!result.Success)
            {
                SetStatus($"Could not add to .gitignore: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not add to .gitignore", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(result.Message, isError: false);
        });
    }

    private bool CanApplyHunk(DiffLine? line, bool stagedDiff) =>
        !IsBusy
        && HasRepository
        && !_diffIsCommit
        && !DiffIgnoreWhitespace
        && !IsDiffContextExpanded
        && line?.Hunk is { HasPatch: true }
        && _selectedChange is { } change
        && !change.IsUntracked
        && !change.IsConflicted
        && change.IsStaged == stagedDiff;

    private async Task StageHunkAsync(DiffLine? line)
    {
        var root = _repositoryRoot;
        var hunk = line?.Hunk;
        var change = _selectedChange;
        if (root is null || hunk is null || change is null || IsBusy) return;

        await RunBusyAsync("Staging hunk…", async () =>
        {
            var result = await _git.StageHunkAsync(root, hunk);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Could not stage hunk", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredChangePath: change.Path,
                preferredStaged: false,
                fallbackChangeState: true);
            SetStatus("Staged hunk", isError: false);
        });
    }

    private async Task UnstageHunkAsync(DiffLine? line)
    {
        var root = _repositoryRoot;
        var hunk = line?.Hunk;
        var change = _selectedChange;
        if (root is null || hunk is null || change is null || IsBusy) return;

        await RunBusyAsync("Unstaging hunk…", async () =>
        {
            var result = await _git.UnstageHunkAsync(root, hunk);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Could not unstage hunk", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredChangePath: change.Path,
                preferredStaged: true,
                fallbackChangeState: true);
            SetStatus("Unstaged hunk", isError: false);
        });
    }

    private async Task DiscardHunkAsync(DiffLine? line)
    {
        var root = _repositoryRoot;
        var hunk = line?.Hunk;
        var change = _selectedChange;
        if (root is null || hunk is null || change is null || IsBusy) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "Discard hunk",
            "Discard this hunk? The lines in this hunk will be restored to their previous state. "
            + "This cannot be undone.",
            "Discard",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync("Discarding hunk…", async () =>
        {
            var result = await _git.DiscardHunkAsync(root, hunk);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Could not discard hunk", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredChangePath: change.Path,
                preferredStaged: false,
                fallbackChangeState: true);
            SetStatus("Discarded hunk", isError: false);
        });
    }

    private async Task DiscardChangeAsync(ChangeEntry? entry)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "Discard changes",
            $"Discard all changes to \"{entry.Path}\"?\n\nThis cannot be undone.",
            "Discard",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync($"Discarding {entry.FileName}…", async () =>
        {
            var result = await _git.DiscardAsync(root, entry);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Discard failed", result.Message, isError: true);
                return;
            }

            if (ReferenceEquals(_selectedChange, entry) || _selectedChange?.Path == entry.Path)
            {
                _selectedChange = null;
                OnPropertyChanged(nameof(SelectedChange));
                ClearDiff();
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Discarded {entry.FileName}", isError: false);
        });
    }

    private async Task DiscardUnstagedChangesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy || UnstagedChanges.Count == 0) return;

        var count = UnstagedChanges.Count;
        var hasUntracked = UnstagedChanges.Any(c => c.IsUntracked);

        var confirmed = await _dialogs.ConfirmAsync(
            "Discard unstaged changes",
            "Every unstaged change will be reverted"
            + (hasUntracked ? " and untracked files will be deleted" : string.Empty)
            + $".\n\n{FormatFileCount(count)} affected. Staged changes are kept.\n\n"
            + "This cannot be undone.",
            "Discard",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync("Discarding unstaged changes…", async () =>
        {
            var result = await _git.DiscardUnstagedAsync(root);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Discard failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(
                count == 1 ? "Discarded 1 unstaged change" : $"Discarded {count} unstaged changes",
                isError: false);
        });
    }

    private async Task DiscardAllChangesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy || (StagedChanges.Count == 0 && UnstagedChanges.Count == 0)) return;

        var count = StagedChanges.Select(c => c.Path)
            .Concat(UnstagedChanges.Select(c => c.Path))
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .Count();

        var confirmed = await _dialogs.ConfirmAsync(
            "Discard all changes",
            "Every staged and unstaged change will be discarded and untracked files will be deleted, "
            + "returning the working tree to the last commit.\n\n"
            + $"{FormatFileCount(count)} affected. This cannot be undone.",
            "Discard all",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync("Discarding all changes…", async () =>
        {
            var result = await _git.DiscardAllAsync(root);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Discard failed", result.Message, isError: true);
                return;
            }

            _selectedChange = null;
            OnPropertyChanged(nameof(SelectedChange));
            ClearDiff();

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus("Discarded all uncommitted changes", isError: false);
        });
    }

    private static string FormatFileCount(int count) => count == 1 ? "1 file" : $"{count} files";

    private async Task CommitAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        var message = CommitMessage?.Trim() ?? string.Empty;
        if (message.Length == 0)
        {
            SetStatus("Enter a commit message first.", isError: true);
            return;
        }

        if (StagedChanges.Count == 0 && !StageAllBeforeCommit)
        {
            SetStatus("Nothing staged to commit. Stage files first or enable \"Stage all\".", isError: true);
            return;
        }

        if (StagedChanges.Count == 0 && StageAllBeforeCommit && UnstagedChanges.Count == 0)
        {
            SetStatus("There are no changes to commit.", isError: true);
            return;
        }

        var amend = AmendCommit;
        var signOff = SignOff;
        var stageAll = StageAllBeforeCommit;

        await RunBusyAsync("Committing…", async () =>
        {
            if (stageAll && UnstagedChanges.Count > 0)
            {
                var stageResult = await _git.StageAllAsync(root);
                if (!stageResult.Success)
                {
                    SetStatus(stageResult.Message, isError: true);
                    await _dialogs.ShowMessageAsync("Could not stage changes", stageResult.Message, isError: true);
                    return;
                }
            }

            var result = await _git.CommitAsync(root, message, amend, signOff, sign: SignCommits);
            if (!result.Success)
            {
                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync("Commit failed", result.Message, isError: true);
                return;
            }

            var shortSha = ExtractShortSha(result.Output);
            CommitMessage = string.Empty;
            AmendCommit = false;
            SignOff = false;

            // The cleared box is a new empty draft, so the template applies again.
            PrefillCommitTemplateIfEmpty();

            await LoadSnapshotPreservingSelectionAsync();
            if (string.IsNullOrEmpty(shortSha))
            {
                shortSha = ShortSha(_info?.HeadSha ?? string.Empty);
            }

            SetStatus(string.IsNullOrEmpty(shortSha) ? "Commit created." : $"Committed {shortSha}", isError: false);
        }, undoDescription: amend ? "amending the commit" : "committing changes");
    }

    private async Task PushAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Pushing…", async () =>
        {
            var result = await _git.PushAsync(root);
            if (!result.Success)
            {
                SetStatus("Push failed.", isError: true);
                await _dialogs.ShowMessageAsync(
                    "Push failed",
                    result.Message + "\n\nIf this is an authentication problem, sign in with Git Credential Manager and try again.",
                    isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            var target = UpstreamDisplay ?? CurrentBranch;
            var upToDate = result.Output.Contains("Everything up-to-date", StringComparison.OrdinalIgnoreCase);
            SetStatus(
                upToDate ? $"Already up to date with {target}" : $"Pushed to {target}",
                isError: false);
        });
    }

    private async Task PullAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Pulling…", async () =>
        {
            var result = await _git.PullAsync(root);
            if (!result.Success)
            {
                SetStatus("Pull failed.", isError: true);
                await _dialogs.ShowMessageAsync("Pull failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            var target = UpstreamDisplay ?? CurrentBranch;
            SetStatus($"Pulled from {target}", isError: false);
        }, undoDescription: "pulling changes");
    }

    private async Task FetchAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Fetching…", async () =>
        {
            var result = await _git.FetchAsync(root);
            if (!result.Success)
            {
                SetStatus("Fetch failed.", isError: true);
                await _dialogs.ShowMessageAsync("Fetch failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus("Fetched from all remotes", isError: false);
        });
    }

    // ────────────────────────────── Remotes ──────────────────────────────

    /// <summary>
    /// Opens the remotes manager with the remotes as configured right now. The dialog only picks
    /// an action (add/edit carry the entered URL); running it — including the removal
    /// confirmation — happens here so busy state, refresh and status stay identical to the
    /// header Fetch/Push commands. An empty list still opens the dialog so the first remote
    /// can be added.
    /// </summary>
    private async Task ShowRemotesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        IReadOnlyList<RemoteInfo> remotes = Array.Empty<RemoteInfo>();
        await RunBusyAsync("Loading remotes…", async () =>
        {
            remotes = await _git.GetRemotesAsync(root);
        });

        if (!HasRepository || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var targetDisplay = IsDetachedHead
            ? $"detached HEAD at {ShortSha(CurrentBranch)}"
            : string.IsNullOrWhiteSpace(CurrentBranch) ? "HEAD" : CurrentBranch;

        var request = await _dialogs.ShowRemotesDialogAsync(remotes, targetDisplay, canPush: !IsDetachedHead);
        if (request is null) return;

        if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

        switch (request.Action)
        {
            case RemoteActionKind.Add:
                await AddRemoteAsync(request);
                break;
            case RemoteActionKind.EditUrl:
                await EditRemoteUrlAsync(request);
                break;
            case RemoteActionKind.Remove:
                await RemoveRemoteAsync(request);
                break;
            case RemoteActionKind.Fetch:
                await FetchFromRemoteAsync(request);
                break;
            case RemoteActionKind.Push:
                await PushToRemoteAsync(request);
                break;
        }
    }

    private async Task AddRemoteAsync(RemoteRequest request)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync($"Adding remote {request.Name}…", async () =>
        {
            var result = await _git.AddRemoteAsync(root, request.Name, request.Url);
            if (!result.Success)
            {
                SetStatus($"Could not add remote: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not add remote", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Added remote {request.Name}", isError: false);
        });
    }

    private async Task EditRemoteUrlAsync(RemoteRequest request)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync($"Updating remote {request.Name}…", async () =>
        {
            var result = await _git.SetRemoteUrlAsync(root, request.Name, request.Url, request.PushOnly);
            if (!result.Success)
            {
                SetStatus($"Could not update remote URL: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not update remote URL", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(
                request.PushOnly
                    ? $"Updated push URL for {request.Name}"
                    : $"Updated URL for {request.Name}",
                isError: false);
        });
    }

    private async Task RemoveRemoteAsync(RemoteRequest request)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "Remove remote",
            $"Remove remote \"{request.Name}\"?\n\n"
            + "The remote and its remote-tracking branches will be removed from this repository. "
            + "The remote repository itself is not affected.\n\n"
            + "Branches that track this remote will lose their upstream.",
            "Remove",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync($"Removing remote {request.Name}…", async () =>
        {
            var result = await _git.RemoveRemoteAsync(root, request.Name);
            if (!result.Success)
            {
                SetStatus($"Could not remove remote: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not remove remote", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Removed remote {request.Name}", isError: false);
        });
    }

    private async Task FetchFromRemoteAsync(RemoteRequest request)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync($"Fetching from {request.Name}…", async () =>
        {
            var result = await _git.FetchRemoteAsync(root, request.Name);
            if (!result.Success)
            {
                SetStatus("Fetch failed.", isError: true);
                await _dialogs.ShowMessageAsync("Fetch failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Fetched from {request.Name}", isError: false);
        });
    }

    private async Task PushToRemoteAsync(RemoteRequest request)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync($"Pushing {CurrentBranch} to {request.Name}…", async () =>
        {
            var result = await _git.PushToRemoteAsync(root, request.Name);
            if (!result.Success)
            {
                SetStatus("Push failed.", isError: true);
                await _dialogs.ShowMessageAsync("Push failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Pushed {CurrentBranch} to {request.Name}", isError: false);
        });
    }

    // ────────────────────────────── Worktrees ──────────────────────────────

    /// <summary>
    /// Opens the worktrees manager with the worktrees as git reports them right now. The dialog
    /// only picks an action; running it — including the removal confirmation — happens here so
    /// busy state, refresh and status stay identical to the other header commands. Opening a
    /// worktree as a tab goes through <see cref="OpenRepositoryRequested"/> because the shell
    /// owns the tabs.
    /// </summary>
    private async Task ShowWorktreesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        IReadOnlyList<WorktreeInfo> worktrees = Array.Empty<WorktreeInfo>();
        await RunBusyAsync("Loading worktrees…", async () =>
        {
            worktrees = await _git.GetWorktreesAsync(root);
        });

        if (!HasRepository || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var localNames = LocalBranches
            .Select(b => b.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        var startPoints = BuildStartPoints();
        var defaultStart = IsDetachedHead || string.IsNullOrWhiteSpace(CurrentBranch)
            ? "HEAD"
            : CurrentBranch;
        if (!startPoints.Contains(defaultStart, StringComparer.Ordinal))
        {
            startPoints.Insert(0, defaultStart);
        }

        var request = await _dialogs.ShowWorktreesDialogAsync(
            worktrees, root, localNames, startPoints, defaultStart);
        if (request is null) return;

        if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

        switch (request.Action)
        {
            case WorktreeActionKind.Open:
                if (request.Worktree is not null)
                {
                    OpenRepositoryRequested?.Invoke(this, request.Worktree.Path);
                }
                break;
            case WorktreeActionKind.Remove:
                await RemoveWorktreeFromDialogAsync(request);
                break;
            case WorktreeActionKind.Prune:
                await PruneWorktreesAsync();
                break;
            case WorktreeActionKind.Add:
                await AddWorktreeFromDialogAsync(request);
                break;
        }
    }

    private async Task AddWorktreeFromDialogAsync(WorktreeActionRequest request)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Adding worktree…", async () =>
        {
            var result = await _git.AddWorktreeAsync(
                root,
                request.Path ?? string.Empty,
                request.BranchName ?? string.Empty,
                request.CreateBranch,
                request.StartPoint);
            if (!result.Success)
            {
                SetStatus($"Could not add worktree: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not add worktree", result.Message, isError: true);
                return;
            }

            // A new branch (or a branch now checked out elsewhere) changes the sidebar, even
            // though this worktree's own files did not move.
            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Added worktree on branch {request.BranchName}", isError: false);
        });
    }

    private async Task RemoveWorktreeFromDialogAsync(WorktreeActionRequest request)
    {
        var root = _repositoryRoot;
        var worktree = request.Worktree;
        if (root is null || worktree is null || IsBusy) return;

        if (SameFolder(worktree.Path, root))
        {
            SetStatus("Could not remove worktree: it is open in this tab.", isError: true);
            await _dialogs.ShowMessageAsync(
                "Could not remove worktree",
                "This worktree is open in the current tab. Close the tab first, "
                + "then remove the worktree from another one.",
                isError: true);
            return;
        }

        // Git refuses a dirty (or locked) worktree, so work out up front whether removing it
        // means discarding changes — the confirmation has to say so before it happens.
        var force = worktree.IsLocked;
        string? dirtyNote = null;
        if (!worktree.IsPrunable)
        {
            try
            {
                var changes = await _git.GetChangesAsync(worktree.Path);
                if (changes.Count > 0)
                {
                    force = true;
                    dirtyNote = $"{changes.Count} uncommitted {(changes.Count == 1 ? "change" : "changes")}";
                }
            }
            catch
            {
                // If the status cannot be read, git's own refusal (with its message) decides.
            }
        }

        var warning = dirtyNote is not null
            ? $"It has {dirtyNote}. Removing it with force permanently discards them.\n\n"
            : force
                ? "It is locked ("
                    + (string.IsNullOrWhiteSpace(worktree.LockReason) ? "no reason recorded" : worktree.LockReason)
                    + "). Removing it with force overrides the lock.\n\n"
                : string.Empty;

        var confirmed = await _dialogs.ConfirmAsync(
            "Remove worktree",
            $"Remove the worktree at '{worktree.Path}' on branch '{worktree.BranchDisplay}'?\n\n"
            + warning
            + "The folder will be deleted. The branch itself and its commits are kept.",
            force ? "Remove with force" : "Remove",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync("Removing worktree…", async () =>
        {
            var result = await _git.RemoveWorktreeAsync(root, worktree.Path, force);
            if (!result.Success)
            {
                SetStatus($"Could not remove worktree: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not remove worktree", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Removed worktree at '{worktree.FolderName}'", isError: false);
            WorktreeRemoved?.Invoke(this, worktree.Path);
        });
    }

    private async Task PruneWorktreesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Pruning worktrees…", async () =>
        {
            var result = await _git.PruneWorktreesAsync(root);
            if (!result.Success)
            {
                SetStatus($"Could not prune worktrees: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not prune worktrees", result.Message, isError: true);
                return;
            }

            SetStatus(result.Message, isError: false);
        });
    }

    // ────────────────────────────── Submodules ──────────────────────────────

    /// <summary>
    /// Opens the submodules manager with the submodules as git reports them right now. The
    /// dialog only picks an action; running it happens here so busy state, refresh and status
    /// stay identical to the other header commands. Opening a submodule as a tab goes through
    /// <see cref="OpenRepositoryRequested"/> because the shell owns the tabs.
    /// </summary>
    private async Task ShowSubmodulesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        IReadOnlyList<SubmoduleInfo> submodules = Array.Empty<SubmoduleInfo>();
        await RunBusyAsync("Loading submodules…", async () =>
        {
            submodules = await _git.GetSubmodulesAsync(root);
        });

        if (!HasRepository || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var request = await _dialogs.ShowSubmodulesDialogAsync(submodules, root);
        if (request is null) return;

        if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

        switch (request.Action)
        {
            case SubmoduleActionKind.Open:
                if (request.Submodule is { } submodule)
                {
                    OpenRepositoryRequested?.Invoke(
                        this,
                        Path.Combine(root, submodule.Path.Replace('/', Path.DirectorySeparatorChar)));
                }
                break;
            case SubmoduleActionKind.Update:
                await UpdateSubmoduleFromDialogAsync(request.Submodule);
                break;
            case SubmoduleActionKind.UpdateAll:
                await UpdateAllSubmodulesAsync();
                break;
        }
    }

    private async Task UpdateSubmoduleFromDialogAsync(SubmoduleInfo? submodule)
    {
        var root = _repositoryRoot;
        if (root is null || submodule is null || IsBusy) return;

        await RunBusyAsync($"Updating submodule '{submodule.Path}'…", async () =>
        {
            var result = await _git.UpdateSubmoduleAsync(root, submodule.Path);
            if (!result.Success)
            {
                SetStatus($"Could not update submodule: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not update submodule", result.Message, isError: true);
                return;
            }

            // The submodule's own working tree changed; the superproject's snapshot (dirty
            // submodule rows, conflicts) must say so.
            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(result.Message, isError: false);
        });
    }

    private async Task UpdateAllSubmodulesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        await RunBusyAsync("Updating submodules…", async () =>
        {
            var result = await _git.UpdateSubmoduleAsync(root, null);
            if (!result.Success)
            {
                SetStatus($"Could not update submodules: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not update submodules", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(result.Message, isError: false);
        });
    }

    /// <summary>
    /// Downloads the LFS objects for the file whose change diff is open and smudges it into
    /// place, then refreshes so the row/diff stop showing the not-downloaded state.
    /// </summary>
    private async Task PullSelectedLfsAsync()
    {
        var root = _repositoryRoot;
        var file = _diffLfsFile;
        if (root is null || file is null || IsBusy) return;

        await RunBusyAsync("Pulling LFS objects…", async () =>
        {
            var result = await _git.PullLfsFileAsync(root, file.Path);
            if (!result.Success)
            {
                SetStatus($"Could not pull LFS objects: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not pull LFS objects", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Pulled LFS objects for '{file.Path}'", isError: false);
        });
    }

    private static bool SameFolder(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left.Trim()).TrimEnd('/', '\\'),
                Path.GetFullPath(right.Trim()).TrimEnd('/', '\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The worktree, other than this tab's folder, that has <paramref name="branchName"/> checked
    /// out; null when there is none (or worktrees cannot be listed — git's own refusal then explains).
    /// </summary>
    private async Task<WorktreeInfo?> FindOtherWorktreeForBranchAsync(string root, string branchName)
    {
        try
        {
            var worktrees = await _git.GetWorktreesAsync(root);
            return worktrees.FirstOrDefault(w =>
                string.Equals(w.Branch, branchName, StringComparison.Ordinal)
                && !SameFolder(w.Path, root));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Git refuses to check out or delete a branch that another worktree has checked out, with an
    /// error that does not say what to do. Catch that up front and offer the way out: open that
    /// worktree as a tab, or prune it when its folder is gone. Returns true when the action can go on.
    /// </summary>
    private async Task<bool> EnsureBranchNotInOtherWorktreeAsync(string root, string branchName, bool deleting)
    {
        var worktree = await FindOtherWorktreeForBranchAsync(root, branchName);
        if (worktree is null) return true;

        var verb = deleting ? "deleted" : "checked out here";

        if (worktree.IsPrunable)
        {
            var prune = await _dialogs.ConfirmAsync(
                "Branch held by a missing worktree",
                $"\"{branchName}\" cannot be {verb}: it is checked out in a worktree whose folder no longer "
                + $"exists ('{worktree.Path}').\n\n"
                + "Prune worktrees to clear that stale record, then continue?",
                "Prune worktrees");
            if (!prune) return false;

            await PruneWorktreesAsync();
            return await FindOtherWorktreeForBranchAsync(root, branchName) is null;
        }

        var advice = deleting
            ? "Open that worktree and switch it to another branch, then delete the branch. "
              + "If you no longer need the worktree, remove it from Worktrees instead; that frees the branch too."
            : "Open that worktree to work on the branch there, or remove the worktree from Worktrees "
              + "to check the branch out here.";

        SetStatus($"\"{branchName}\" is checked out in the worktree at '{worktree.Path}'.", isError: true);
        var open = await _dialogs.ConfirmAsync(
            "Branch is checked out in another worktree",
            $"\"{branchName}\" cannot be {verb}: it is checked out in the worktree at '{worktree.Path}'. "
            + "A branch can be checked out in only one worktree at a time.\n\n"
            + advice,
            "Open worktree");
        if (open && worktree.CanOpen)
        {
            OpenRepositoryRequested?.Invoke(this, worktree.Path);
        }

        return false;
    }

    private async Task CheckoutBranchAsync(BranchInfo? branch)
    {
        var root = _repositoryRoot;
        if (branch is null || root is null || IsBusy) return;

        var targetName = branch.IsRemote ? LocalNameForRemote(branch.Name) : branch.Name;
        if (!await EnsureBranchNotInOtherWorktreeAsync(root, targetName, deleting: false)) return;

        await RunBusyAsync($"Checking out {targetName}…", async () =>
        {
            var result = await _git.CheckoutBranchAsync(root, branch);
            if (!result.Success)
            {
                SetStatus($"Checkout failed: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Checkout failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredBranchName: targetName);
            SetStatus($"Switched to {CurrentBranch}", isError: false);
        }, undoDescription: $"checking out {targetName}");
    }

    private async Task CreateBranchAsync(BranchInfo? startPoint)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        var startPoints = BuildStartPoints();
        var defaultStart = startPoint?.DisplayName;
        if (string.IsNullOrWhiteSpace(defaultStart))
        {
            // The sidebar selection is the most natural start point when the user
            // opens the dialog from the "New branch" button.
            defaultStart = _selectedBranch?.DisplayName;
        }
        if (string.IsNullOrWhiteSpace(defaultStart))
        {
            defaultStart = IsDetachedHead || string.IsNullOrWhiteSpace(CurrentBranch) ? "HEAD" : CurrentBranch;
        }

        if (!startPoints.Contains(defaultStart!, StringComparer.Ordinal)) startPoints.Insert(0, defaultStart!);

        var suggested = SuggestBranchName(startPoint);
        if (string.IsNullOrWhiteSpace(suggested) || suggested == "branch")
        {
            suggested = SuggestBranchName(_selectedBranch);
        }
        var request = await _dialogs.ShowNewBranchDialogAsync(suggested, startPoints, defaultStart!);
        if (request is null) return;

        await RunBusyAsync($"Creating branch {request.Name}…", async () =>
        {
            var result = await _git.CreateBranchAsync(root, request.Name, request.StartPoint, request.Checkout);
            if (!result.Success)
            {
                SetStatus($"Could not create branch: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not create branch", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredBranchName: request.Checkout ? request.Name : _selectedBranch?.Name);
            SetStatus(
                request.Checkout
                    ? $"Created branch {request.Name} and checked it out"
                    : $"Created branch {request.Name}",
                isError: false);
        });
    }

    private async Task DeleteBranchAsync(BranchInfo? branch)
    {
        var root = _repositoryRoot;
        if (branch is null || root is null || IsBusy) return;

        if (!branch.IsRemote && branch.IsCurrent)
        {
            SetStatus("The current branch cannot be deleted.", isError: true);
            return;
        }

        var isRemote = branch.IsRemote;
        if (!isRemote && !await EnsureBranchNotInOtherWorktreeAsync(root, branch.Name, deleting: true)) return;

        var confirmed = await _dialogs.ConfirmAsync(
            isRemote ? "Delete remote branch" : "Delete branch",
            isRemote
                ? $"Delete remote branch \"{branch.Name}\"?\n\n"
                  + "The branch will be removed from the remote repository. This cannot be undone."
                : $"Delete branch \"{branch.Name}\"?\n\n"
                  + "Commits that exist only on this branch may become unreachable. This cannot be undone.",
            "Delete",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync($"Deleting {branch.Name}…", async () =>
        {
            var result = isRemote
                ? await _git.DeleteRemoteBranchAsync(root, branch)
                : await _git.DeleteBranchAsync(root, branch.Name, force: false);

            // `git branch -d` refuses a branch whose commits are not in HEAD or its upstream. That is
            // common after a squash/rebase merge on the server (the branch then shows "gone"), so offer
            // a force delete instead of a dead-end error.
            if (!isRemote && !result.Success
                && result.Message.Contains("not fully merged", StringComparison.OrdinalIgnoreCase))
            {
                var currentBranch = _info?.CurrentBranch;
                var forceConfirmed = await _dialogs.ConfirmAsync(
                    "Branch not fully merged",
                    $"\"{branch.Name}\" has commits that are not in "
                    + (string.IsNullOrEmpty(currentBranch) ? "the current branch" : $"\"{currentBranch}\"")
                    + (branch.IsUpstreamGone ? " and its remote branch no longer exists." : ".")
                    + "\n\nThis is normal if the branch was squash- or rebase-merged (for example through a pull request): "
                    + "the changes are in the target branch, but under different commits, so Git cannot tell.\n\n"
                    + "If the work was NOT merged, force deleting will discard those commits. "
                    + "You can still restore the branch with Undo right after deleting it.\n\n"
                    + "Force delete the branch anyway?",
                    "Force delete",
                    destructive: true);
                if (!forceConfirmed)
                {
                    SetStatus($"Kept branch {branch.Name}", isError: false);
                    return;
                }

                result = await _git.DeleteBranchAsync(root, branch.Name, force: true);
            }

            if (!result.Success)
            {
                SetStatus($"Could not delete branch: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not delete branch", result.Message, isError: true);
                return;
            }

            if (string.Equals(_selectedBranch?.Name, branch.Name, StringComparison.Ordinal))
            {
                _selectedBranch = null;
                OnPropertyChanged(nameof(SelectedBranch));
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(
                isRemote ? $"Deleted remote branch {branch.Name}" : $"Deleted branch {branch.Name}",
                isError: false);

            if (!isRemote)
            {
                // A local branch delete is exactly reversible: recreate the branch at its old tip.
                SetUndo(new UndoOperation
                {
                    Kind = UndoActionKind.RestoreBranch,
                    Description = $"deleting branch {branch.Name}",
                    HeadBefore = _info?.HeadSha ?? string.Empty,
                    HeadAfter = _info?.HeadSha ?? string.Empty,
                    BranchBefore = _info?.CurrentBranch ?? string.Empty,
                    BranchAfter = _info?.CurrentBranch ?? string.Empty,
                    BranchName = branch.Name,
                    BranchSha = branch.TipSha
                });
            }
        });
    }

    private async Task MergeBranchAsync(BranchInfo? branch)
    {
        var root = _repositoryRoot;
        if (branch is null || root is null || IsBusy) return;

        if (branch.IsCurrent)
        {
            SetStatus("That branch is already checked out.", isError: true);
            return;
        }

        var target = CurrentBranch;
        if (string.IsNullOrWhiteSpace(target))
        {
            SetStatus("There is no current branch to merge into.", isError: true);
            return;
        }

        var request = await _dialogs.ShowMergeDialogAsync(branch.Name, target, branch.IsRemote);
        if (request is null) return;

        if (request.Action == MergeActionKind.Rebase)
        {
            await RunBusyAsync($"Rebasing {branch.Name} onto {target}…", async () =>
            {
                var result = await _git.RebaseBranchOntoAsync(root, branch.Name, target);
                if (!result.Success)
                {
                    await ReportMergeFailureAsync("Rebase failed", result);
                    return;
                }

                await LoadSnapshotPreservingSelectionAsync(preferredBranchName: branch.Name);
                SetStatus(result.Message, isError: false);
            }, undoDescription: $"rebasing {branch.Name} onto {target}");
            return;
        }

        var mode = request.Action switch
        {
            MergeActionKind.Squash => MergeMode.Squash,
            MergeActionKind.NoCommit => MergeMode.NoCommit,
            _ => MergeMode.Merge
        };

        await RunBusyAsync($"Merging {branch.Name}…", async () =>
        {
            var result = await _git.MergeBranchAsync(root, branch.Name, new MergeOptions { Mode = mode });
            if (!result.Success)
            {
                await ReportMergeFailureAsync("Merge failed", result);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            // Squash/no-commit leave the result staged for the Changes composer; the service
            // message says so, so it becomes the status text. A plain merge keeps the
            // long-standing wording.
            SetStatus(
                mode == MergeMode.Merge ? $"Merged {branch.Name} into {CurrentBranch}" : result.Message,
                isError: false);
        }, undoDescription: mode == MergeMode.Merge ? $"merging {branch.Name}" : null);
    }

    private async Task ReportMergeFailureAsync(string title, GitOperationResult result)
    {
        await LoadSnapshotPreservingSelectionAsync();
        SetStatus($"{title}: {FirstLine(result.Message)}", isError: true);
        await _dialogs.ShowMessageAsync(
            title,
            result.Message + (HasOperationInProgress
                ? "\n\nConflicts were detected. Resolve them in the Changes tab, then use Continue in the banner above the changes."
                : string.Empty),
            isError: true);
    }

    /// <summary>
    /// Merged local branches the cleanup sweep would delete: merged into HEAD, not the
    /// current branch and not the default branch. (Branches checked out in a linked
    /// worktree are excluded by the service during the sweep itself.)
    /// </summary>
    private IReadOnlyList<string> GetDeletableMergedBranches()
    {
        var defaultBranch = FindDefaultBranch(LocalBranches, string.Empty);
        return LocalBranches
            .Where(b => b.ShowMergedPill
                        && !string.Equals(b.Name, defaultBranch?.Name, StringComparison.Ordinal))
            .Select(b => b.Name)
            .ToList();
    }

    private async Task DeleteMergedBranchesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        var names = GetDeletableMergedBranches();
        if (names.Count == 0)
        {
            SetStatus("No merged branches to delete.", isError: false);
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "Delete merged branches",
            $"Delete {names.Count} merged {(names.Count == 1 ? "branch" : "branches")}?\n\n"
            + string.Join("\n", names.Select(name => $"• {name}"))
            + "\n\nThe current branch, the default branch and any branch checked out in a "
            + "worktree are never deleted. This cannot be undone.",
            "Delete merged branches",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync("Deleting merged branches…", async () =>
        {
            var result = await _git.DeleteMergedBranchesAsync(root);
            if (!result.Success)
            {
                SetStatus($"Could not delete merged branches: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not delete merged branches", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(result.Message, isError: false);
        });
    }

    private async Task SetUpstreamAsync(BranchInfo? branch)
    {
        var root = _repositoryRoot;
        if (branch is null || root is null || branch.IsRemote || IsBusy) return;

        var candidates = RemoteBranches
            .Select(b => b.Name)
            .Where(name => name.Length > 0 && !name.EndsWith("/HEAD", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var current = branch.Upstream;
        if (!string.IsNullOrWhiteSpace(current) && !candidates.Contains(current, StringComparer.Ordinal))
        {
            candidates.Insert(0, current);
        }

        if (candidates.Count == 0)
        {
            var message = "This repository has no remote-tracking branches to use as an upstream.\n\n"
                          + "Add a remote, then fetch it first.";
            SetStatus("No remote branches are available to set as an upstream.", isError: true);
            await _dialogs.ShowMessageAsync("Set upstream", message, isError: true);
            return;
        }

        var upstream = await _dialogs.ShowSetUpstreamDialogAsync(branch.Name, current, candidates);
        if (string.IsNullOrWhiteSpace(upstream)) return;

        await RunBusyAsync($"Setting upstream for {branch.Name}…", async () =>
        {
            var result = await _git.SetUpstreamAsync(root, branch.Name, upstream);
            if (!result.Success)
            {
                SetStatus($"Could not set upstream: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not set upstream", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredBranchName: branch.Name);
            SetStatus($"Upstream for {branch.Name} set to {upstream}", isError: false);
        });
    }

    private async Task UnsetUpstreamAsync(BranchInfo? branch)
    {
        var root = _repositoryRoot;
        if (branch is null || root is null || branch.IsRemote || IsBusy) return;

        if (string.IsNullOrWhiteSpace(branch.Upstream))
        {
            SetStatus($"{branch.Name} does not have an upstream.", isError: true);
            return;
        }

        await RunBusyAsync($"Removing upstream of {branch.Name}…", async () =>
        {
            var result = await _git.UnsetUpstreamAsync(root, branch.Name);
            if (!result.Success)
            {
                SetStatus($"Could not remove upstream: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not remove upstream", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredBranchName: branch.Name);
            SetStatus($"Removed the upstream of {branch.Name}", isError: false);
        });
    }

    private bool CanOperateOnCommit(object? parameter) =>
        !IsBusy && HasRepository && parameter is CommitInfo;

    private async Task CherryPickCommitAsync(CommitInfo? commit)
    {
        var root = _repositoryRoot;
        if (commit is null || root is null || IsBusy) return;

        var shortSha = DisplaySha(commit);
        var confirmed = await _dialogs.ConfirmAsync(
            "Cherry-pick commit",
            $"Cherry-pick {shortSha} \"{commit.Subject}\" onto \"{CurrentBranch}\"?",
            "Cherry-pick");
        if (!confirmed) return;

        await RunBusyAsync($"Cherry-picking {shortSha}…", async () =>
        {
            var result = await _git.CherryPickAsync(root, commit.Sha);
            if (!result.Success)
            {
                await ReportCommitOperationFailureAsync("Cherry-pick failed", result);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredCommitSha: commit.Sha);
            SetStatus($"Cherry-picked {shortSha} onto {CurrentBranch}", isError: false);
        }, undoDescription: $"cherry-picking {shortSha}");
    }

    private async Task RevertCommitAsync(CommitInfo? commit)
    {
        var root = _repositoryRoot;
        if (commit is null || root is null || IsBusy) return;

        var shortSha = DisplaySha(commit);
        var message = commit.IsMerge
            ? $"Revert merge commit {shortSha} \"{commit.Subject}\"?\n\n"
              + "The first parent will be treated as the mainline, so only the changes merged in by "
              + "this commit are undone."
            : $"Revert {shortSha} \"{commit.Subject}\" and create a new commit that undoes it?";

        var confirmed = await _dialogs.ConfirmAsync("Revert commit", message, "Revert");
        if (!confirmed) return;

        await RunBusyAsync($"Reverting {shortSha}…", async () =>
        {
            var result = await _git.RevertAsync(root, commit.Sha);
            if (!result.Success)
            {
                await ReportCommitOperationFailureAsync("Revert failed", result);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Reverted {shortSha}", isError: false);
        }, undoDescription: $"reverting {shortSha}");
    }

    private async Task ResetCommitAsync(CommitResetRequest? request)
    {
        var root = _repositoryRoot;
        var commit = request?.Commit;
        if (commit is null || root is null || request is null || IsBusy) return;

        var shortSha = DisplaySha(commit);
        var mode = request.Mode;
        var target = IsDetachedHead ? "detached HEAD" : CurrentBranch;

        if (mode is ResetMode.Mixed or ResetMode.Hard)
        {
            var message = mode == ResetMode.Hard
                ? $"Reset \"{target}\" to {shortSha} \"{commit.Subject}\"?\n\n"
                  + "The index and working tree will be reset. Every uncommitted change, staged or "
                  + "unstaged, will be discarded. This cannot be undone."
                : $"Reset \"{target}\" to {shortSha} \"{commit.Subject}\"?\n\n"
                  + "The index will be reset, so staged changes become unstaged. The working tree is kept.";
            var confirmed = await _dialogs.ConfirmAsync(
                "Reset branch",
                message,
                mode == ResetMode.Hard ? "Reset hard" : "Reset mixed",
                destructive: mode == ResetMode.Hard);
            if (!confirmed) return;
        }

        await RunBusyAsync($"Resetting to {shortSha}…", async () =>
        {
            var result = await _git.ResetAsync(root, commit.Sha, mode);
            if (!result.Success)
            {
                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync("Reset failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredCommitSha: commit.Sha);
            SetStatus(
                $"Reset {target} to {shortSha} ({mode.ToString().ToLowerInvariant()})",
                isError: false);
        }, undoDescription: $"resetting to {shortSha} ({mode.ToString().ToLowerInvariant()})");
    }

    private async Task CheckoutCommitAsync(CommitInfo? commit)
    {
        var root = _repositoryRoot;
        if (commit is null || root is null || IsBusy) return;

        var shortSha = DisplaySha(commit);
        await RunBusyAsync($"Checking out {shortSha}…", async () =>
        {
            var result = await _git.CheckoutCommitAsync(root, commit.Sha);
            if (!result.Success)
            {
                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync("Checkout failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredCommitSha: commit.Sha);
            SetStatus($"Checked out {shortSha} (detached HEAD)", isError: false);
        }, undoDescription: $"checking out {shortSha}");
    }

    /// <summary>
    /// Interactive rebase with <paramref name="baseCommit"/> as the base: loads the plan for
    /// <c>base..HEAD</c>, lets the user edit actions/order/messages in the rebase editor,
    /// then runs it. A stopped rebase (conflict or an Edit row) lands on the Changes tab
    /// where the operation banner's Continue/Abort finishes it; a finished one records an
    /// undo like every other HEAD move (<see cref="RunBusyAsync"/> suppresses that while
    /// an operation is still in progress).
    /// </summary>
    private async Task InteractiveRebaseAsync(CommitInfo? baseCommit)
    {
        var root = _repositoryRoot;
        if (baseCommit is null || root is null || IsBusy) return;

        RebasePlan? plan = null;
        await RunBusyAsync("Loading interactive rebase plan…", async () =>
        {
            plan = await _git.GetRebasePlanAsync(root, baseCommit.Sha);
        });

        if (plan is null || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (plan.Error is not null || !plan.CanRebase)
        {
            var message = plan.Error ?? "There are no commits to rebase.";
            SetStatus(FirstLine(message), isError: true);
            await _dialogs.ShowMessageAsync("Interactive rebase", message, isError: true);
            return;
        }

        var entries = await _dialogs.ShowRebaseDialogAsync(plan);
        if (entries is null || entries.Count == 0) return;

        await RunBusyAsync("Interactive rebase…", async () =>
        {
            var result = await _git.StartInteractiveRebaseAsync(root, plan.BaseSha, entries);
            await LoadSnapshotPreservingSelectionAsync();

            if (!result.Success)
            {
                if (HasConflicts)
                {
                    IsChangesView = true;
                    SelectFirstChangeIfAny();
                }

                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync(
                    "Interactive rebase failed",
                    result.Message + (HasOperationInProgress
                        ? "\n\nResolve the conflicted files in the Changes tab, then use Continue in the banner above the changes."
                        : string.Empty),
                    isError: true);
                return;
            }

            if (HasOperationInProgress)
            {
                // Stopped at an Edit row (git exits successfully and waits): show the
                // banner so Continue/Abort is right there.
                IsChangesView = true;
            }

            SetStatus(result.Message, isError: false);
        }, undoDescription: "interactive rebase");
    }

    private async Task CreateBranchFromCommitAsync(CommitInfo? commit)
    {
        var root = _repositoryRoot;
        if (commit is null || root is null || IsBusy) return;

        var shortSha = DisplaySha(commit);
        var startPoints = BuildStartPoints();
        if (!startPoints.Contains(commit.Sha, StringComparer.Ordinal))
        {
            startPoints.Insert(0, commit.Sha);
        }

        var suggestedName = $"commit-{shortSha}";
        var request = await _dialogs.ShowNewBranchDialogAsync(suggestedName, startPoints, commit.Sha);
        if (request is null) return;

        await RunBusyAsync($"Creating branch {request.Name}…", async () =>
        {
            var result = await _git.CreateBranchAsync(root, request.Name, request.StartPoint, request.Checkout);
            if (!result.Success)
            {
                SetStatus($"Could not create branch: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not create branch", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredBranchName: request.Checkout ? request.Name : _selectedBranch?.Name);
            SetStatus(
                request.Checkout
                    ? $"Created branch {request.Name} at {shortSha} and checked it out"
                    : $"Created branch {request.Name} at {shortSha}",
                isError: false);
        });
    }

    private void CopyCommitSha(CommitInfo? commit)
    {
        if (commit is null) return;
        CopyToClipboard(commit.Sha);
    }

    private void CopyCommitMessage(CommitInfo? commit)
    {
        if (commit is null) return;
        CopyToClipboard(commit.FullMessage);
    }

    // ────────────────────────────── History scaling ──────────────────────────────

    /// <summary>
    /// Widens the History limit by one page and refetches just the commit list (the rest of
    /// the snapshot is untouched). The selected commit is preserved by SHA.
    /// </summary>
    private async Task LoadMoreHistoryAsync()
    {
        if (_repositoryRoot is null || IsBusy) return;

        if (_historyLimit >= HistoryQuery.MaxMaxCount)
        {
            SetStatus($"History is capped at {HistoryQuery.MaxMaxCount} commits.", isError: false);
            return;
        }

        HistoryLimit = HistoryQuery.NextMaxCount(_historyLimit);
        await ReloadHistoryCommitsAsync("Loading more history…");

        if (IsHistoryAtCap)
        {
            SetStatus($"History is capped at {HistoryQuery.MaxMaxCount} commits.", isError: false);
        }
    }

    /// <summary>
    /// Refetches the History list for the current query (limit + server filters) without
    /// reloading the whole snapshot. The selected commit is kept by SHA when it is still in
    /// the fetched set (its already-loaded diff stays on screen); when a filter removes it,
    /// the selection clears and, in the History view, the first visible commit is selected.
    /// </summary>
    private async Task ReloadHistoryCommitsAsync(string busyMessage)
    {
        var root = _repositoryRoot;
        if (root is null) return;
        if (IsBusy)
        {
            // The running operation's snapshot (or the pending-refresh tail in RunBusyAsync)
            // rebuilds the History list from the then-current query, so nothing is lost.
            _refreshPending = true;
            return;
        }

        if (_historySinceDate is { } since && _historyUntilDate is { } until && since.Date > until.Date)
        {
            SetStatus("The From date is after the To date, so no commits were loaded.", isError: true);
            await _dialogs.ShowMessageAsync(
                "History filters",
                "The From date is after the To date. Adjust the dates and try again.",
                isError: true);
            return;
        }

        var selectedSha = _selectedCommit?.Sha;
        var wasHistoryView = _isHistoryView;

        await RunBusyAsync(busyMessage, async () =>
        {
            var commits = await _git.GetCommitsAsync(root, BuildHistoryQuery());
            if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

            ReplaceCommits(commits);
            RestoreSelectedCommitAfterHistoryReload(selectedSha, wasHistoryView);
        });
    }

    private void ReplaceCommits(IReadOnlyList<CommitInfo> commits)
    {
        _suppressSelection = true;
        try
        {
            SyncIfChanged(Commits, commits, CommitSignature);
        }
        finally
        {
            _suppressSelection = false;
        }

        OnPropertyChanged(nameof(CommitCountText));
        OnPropertyChanged(nameof(CanLoadMoreHistory));
        OnPropertyChanged(nameof(IsHistoryAtCap));
        OnPropertyChanged(nameof(HistorySearchNoteText));
        RaiseCommands();
    }

    private void RestoreSelectedCommitAfterHistoryReload(string? selectedSha, bool wasHistoryView)
    {
        CommitInfo? restored = string.IsNullOrEmpty(selectedSha)
            ? null
            : Commits.FirstOrDefault(c => string.Equals(c.Sha, selectedSha, StringComparison.Ordinal));

        if (restored is not null)
        {
            // Same commit, new instance (the graph was re-laid out over the full list):
            // keep the diff that is already on screen instead of refetching it.
            _selectedCommit = restored;
            OnPropertyChanged(nameof(SelectedCommit));
            OnPropertyChanged(nameof(ShowCommitInspector));
            return;
        }

        _selectedCommit = null;
        OnPropertyChanged(nameof(SelectedCommit));
        OnPropertyChanged(nameof(ShowCommitInspector));
        OnPropertyChanged(nameof(HasDiffSelection));

        if (wasHistoryView && _selectedChange is null)
        {
            var first = CommitsView.Cast<CommitInfo>().FirstOrDefault();
            if (first is not null)
            {
                SelectedCommit = first;
                return;
            }
        }

        if (selectedSha is not null)
        {
            ClearDiff();
        }
    }

    private async Task SetHistoryAuthorFilterAsync()
    {
        var entered = await _dialogs.PromptAsync(
            "Filter history by author",
            "Author name or email to match (leave empty to clear):",
            _historyAuthorFilter);
        if (entered is null) return;

        var author = entered.Trim();
        if (author.StartsWith("-", StringComparison.Ordinal))
        {
            SetStatus("Could not filter history: the author cannot start with '-'.", isError: true);
            await _dialogs.ShowMessageAsync(
                "History filters",
                "The author filter cannot start with '-'.",
                isError: true);
            return;
        }

        ApplyHistoryAuthorFilter(author);
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    private void ApplyHistoryAuthorFilter(string author)
    {
        HistoryAuthorFilter = author;
        ResetHistoryLimit();
    }

    private async Task SetHistoryPathFilterAsync()
    {
        var entered = await _dialogs.PromptAsync(
            "Filter history by path",
            "Repository path to match, for example src/App.cs (leave empty to clear):",
            _historyPathFilter);
        if (entered is null) return;

        var path = entered.Trim().Replace('\\', '/');
        if (!IsValidHistoryPathFilter(path))
        {
            SetStatus("Could not filter history: the path must stay inside the repository.", isError: true);
            await _dialogs.ShowMessageAsync(
                "History filters",
                "The path filter must stay inside the repository and cannot start with '-'.",
                isError: true);
            return;
        }

        ApplyHistoryPathFilter(path);
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    private void ApplyHistoryPathFilter(string path)
    {
        HistoryPathFilter = path;
        ResetHistoryLimit();
    }

    /// <summary>
    /// The same guards the service enforces (inside the repository, never under <c>.git</c>,
    /// never option-like), checked here so the user gets a sentence instead of an empty list.
    /// Absolute paths inside the repo are left for the service to relativize.
    /// </summary>
    private static bool IsValidHistoryPathFilter(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (path.StartsWith("-", StringComparison.Ordinal)) return false;

        return path.Split('/')
            .All(segment => segment != ".."
                            && !string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase));
    }

    private async Task ClearHistoryAuthorFilterAsync()
    {
        if (!HasHistoryAuthorFilter) return;
        HistoryAuthorFilter = string.Empty;
        ResetHistoryLimit();
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    private async Task ClearHistoryPathFilterAsync()
    {
        if (!HasHistoryPathFilter) return;
        HistoryPathFilter = string.Empty;
        ResetHistoryLimit();
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    private async Task ClearHistorySinceFilterAsync()
    {
        if (!HasHistorySinceFilter) return;
        _suppressHistoryFilterReload = true;
        try
        {
            HistorySinceDate = null;
        }
        finally
        {
            _suppressHistoryFilterReload = false;
        }

        ResetHistoryLimit();
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    private async Task ClearHistoryUntilFilterAsync()
    {
        if (!HasHistoryUntilFilter) return;
        _suppressHistoryFilterReload = true;
        try
        {
            HistoryUntilDate = null;
        }
        finally
        {
            _suppressHistoryFilterReload = false;
        }

        ResetHistoryLimit();
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    /// <summary>Clears every History filter — server-side and text alike — in one refetch.</summary>
    private async Task ClearHistoryFiltersAsync()
    {
        if (!HasActiveHistoryFilters) return;

        _suppressHistoryFilterReload = true;
        try
        {
            HistoryAuthorFilter = string.Empty;
            HistoryPathFilter = string.Empty;
            HistorySinceDate = null;
            HistoryUntilDate = null;
        }
        finally
        {
            _suppressHistoryFilterReload = false;
        }

        CommitFilter = string.Empty;
        ResetHistoryLimit();
        await ReloadHistoryCommitsAsync("Loading history…");
    }

    private async Task FilterHistoryByFileAsync(object? parameter)
    {
        var path = ResolveFileHistoryPath(parameter);
        if (path is null) return;

        await FilterHistoryByThisFileAsync(path);
    }

    /// <summary>
    /// Narrows History to the commits touching one file and switches to the History view.
    /// Used by the file context menus and by the file-history viewer's shortcut.
    /// </summary>
    private async Task FilterHistoryByThisFileAsync(string path)
    {
        if (_repositoryRoot is null || IsBusy) return;

        ApplyHistoryPathFilter(path);
        await ReloadHistoryCommitsAsync("Loading history…");
        IsHistoryView = true;

        if (Commits.Count == 0)
        {
            SetStatus($"No commits touch \"{HistoryPathFilter}\".", isError: false);
        }
    }

    // ────────────────────────────── Reflog and undo ──────────────────────────────

    private bool IsUndoApplicable(out string reason)
    {
        reason = string.Empty;
        var operation = _undo;
        if (operation is null)
        {
            reason = "There is nothing to undo.";
            return false;
        }

        var branchExists = operation.Kind == UndoActionKind.RestoreBranch
                           && !string.IsNullOrEmpty(operation.BranchName)
                           && LocalBranches.Any(b => string.Equals(b.Name, operation.BranchName, StringComparison.Ordinal));

        var applicable = operation.IsApplicable(
            _info?.HeadSha ?? string.Empty,
            _info?.CurrentBranch ?? string.Empty,
            branchExists);
        if (!applicable)
        {
            reason = operation.ExplainInapplicable(branchExists);
        }

        return applicable;
    }

    private void SetUndo(UndoOperation? operation)
    {
        _undo = operation;
        OnPropertyChanged(nameof(HasUndo));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoButtonText));
        OnPropertyChanged(nameof(UndoStatusText));
        RaiseCommands();
    }

    /// <summary>
    /// Called after an operation that may have moved HEAD. Records an undo only when the head or
    /// checked-out branch actually changed, so failed and no-op operations leave no stale button.
    /// </summary>
    private void TryRecordHeadUndo(
        string description,
        string headBefore,
        string branchBefore,
        bool detachedBefore)
    {
        if (!HasRepository || string.IsNullOrEmpty(headBefore))
        {
            return;
        }

        if (HasOperationInProgress)
        {
            // The operation stopped mid-way (e.g. a conflicted rebase that checks its source
            // branch out first): there is nothing safe to undo until it is continued/aborted.
            return;
        }

        var headAfter = _info?.HeadSha ?? string.Empty;
        var branchAfter = _info?.CurrentBranch ?? string.Empty;
        var detachedAfter = _info?.IsDetached ?? false;

        if (string.Equals(headBefore, headAfter, StringComparison.Ordinal)
            && string.Equals(branchBefore, branchAfter, StringComparison.Ordinal)
            && detachedBefore == detachedAfter)
        {
            return;
        }

        var kind = UndoActionKind.ResetHead;
        if (detachedBefore && !detachedAfter)
        {
            // Left a detached HEAD for a branch: go back to the detached commit exactly.
            kind = UndoActionKind.CheckoutDetached;
        }
        else if (detachedBefore && detachedAfter)
        {
            // Detached HEAD moved between commits; check the previous commit out again.
            kind = UndoActionKind.CheckoutDetached;
        }
        else if (!string.Equals(branchBefore, branchAfter, StringComparison.Ordinal))
        {
            // Switched branches (or detached from a branch): check the previous branch out again.
            kind = UndoActionKind.CheckoutBranch;
        }

        SetUndo(new UndoOperation
        {
            Kind = kind,
            Description = description,
            HeadBefore = headBefore,
            HeadAfter = headAfter,
            BranchBefore = branchBefore,
            BranchAfter = branchAfter,
            WasDetachedBefore = detachedBefore,
            WasDetachedAfter = detachedAfter
        });
    }

    private async Task UndoAsync()
    {
        var root = _repositoryRoot;
        var operation = _undo;
        if (root is null || operation is null || IsBusy) return;

        if (!IsUndoApplicable(out var reason))
        {
            SetStatus($"Undo unavailable: {reason}", isError: true);
            return;
        }

        await RunBusyAsync($"Undoing {operation.Description}…", async () =>
        {
            GitOperationResult result;

            switch (operation.Kind)
            {
                case UndoActionKind.CheckoutBranch:
                {
                    var branch = LocalBranches.FirstOrDefault(
                        b => string.Equals(b.Name, operation.BranchBefore, StringComparison.Ordinal));
                    if (branch is null)
                    {
                        SetStatus(
                            $"Branch \"{operation.BranchBefore}\" no longer exists. Restore it from the reflog.",
                            isError: true);
                        await _dialogs.ShowMessageAsync(
                            "Could not undo",
                            $"Branch \"{operation.BranchBefore}\" no longer exists.\n\n"
                            + "Open the reflog to restore the branch or the commit you need.",
                            isError: true);
                        return;
                    }

                    result = await _git.CheckoutBranchAsync(root, branch);
                    break;
                }

                case UndoActionKind.CheckoutDetached:
                    result = await _git.CheckoutCommitAsync(root, operation.HeadBefore);
                    break;

                case UndoActionKind.RestoreBranch:
                {
                    if (string.IsNullOrWhiteSpace(operation.BranchName)
                        || string.IsNullOrWhiteSpace(operation.BranchSha))
                    {
                        SetStatus("This branch delete cannot be undone.", isError: true);
                        return;
                    }

                    result = await _git.CreateBranchAsync(
                        root,
                        operation.BranchName,
                        operation.BranchSha,
                        checkout: false);
                    break;
                }

                default:
                    // Commit, amend, merge, cherry-pick, revert, reset and pull all move HEAD
                    // forward on the same branch; a soft reset returns exactly to the old commit
                    // and keeps the operations' changes staged.
                    result = await _git.ResetAsync(root, operation.HeadBefore, ResetMode.Soft);
                    break;
            }

            if (!result.Success)
            {
                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync("Could not undo", result.Message, isError: true);
                return;
            }

            SetUndo(null);
            await LoadSnapshotPreservingSelectionAsync(preferredBranchName: operation.BranchBefore);
            SetStatus($"Undid {operation.Description}", isError: false);
        });
    }

    private async Task ShowReflogAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        IReadOnlyList<ReflogEntry> entries = Array.Empty<ReflogEntry>();
        await RunBusyAsync("Loading reflog…", async () =>
        {
            entries = await _git.GetReflogAsync(root, 300);

            Reflog.Clear();
            foreach (var entry in entries)
            {
                Reflog.Add(entry);
            }
        });

        if (!HasRepository || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (entries.Count == 0)
        {
            SetStatus("This repository has no reflog entries yet.", isError: false);
            await _dialogs.ShowMessageAsync(
                "Reflog",
                "There are no reflog entries yet. The reflog is filled as commits, checkouts and resets happen.",
                isError: false);
            return;
        }

        var targetDisplay = IsDetachedHead ? $"detached HEAD at {ShortSha(CurrentBranch)}" : CurrentBranch;
        var request = await _dialogs.ShowReflogDialogAsync(entries, targetDisplay);
        if (request is null) return;

        await ApplyReflogRequestAsync(request);
    }

    private async Task ApplyReflogRequestAsync(ReflogRequest request)
    {
        var entry = request.Entry;
        if (entry is null || string.IsNullOrWhiteSpace(entry.Sha))
        {
            return;
        }

        // Reuse the established commit actions so the confirmation rules stay identical.
        var commit = new CommitInfo
        {
            Sha = entry.Sha,
            ShortSha = entry.DisplaySha,
            Subject = entry.ActionDisplay
        };

        switch (request.Action)
        {
            case ReflogActionKind.CreateBranch:
                await CreateBranchFromCommitAsync(commit);
                break;

            case ReflogActionKind.ResetSoft:
                await ResetCommitAsync(new CommitResetRequest(commit, ResetMode.Soft));
                break;

            case ReflogActionKind.ResetMixed:
                await ResetCommitAsync(new CommitResetRequest(commit, ResetMode.Mixed));
                break;

            case ReflogActionKind.ResetHard:
                await ResetCommitAsync(new CommitResetRequest(commit, ResetMode.Hard));
                break;
        }
    }

    // ────────────────────────────── File history and blame ──────────────────────────────

    private bool CanShowFileHistory(object? parameter) =>
        !IsBusy && HasRepository && !string.IsNullOrWhiteSpace(ResolveFileHistoryPath(parameter));

    /// <summary>The repo-relative path a file-history command was invoked for, if it has one.</summary>
    private static string? ResolveFileHistoryPath(object? parameter) => parameter switch
    {
        ChangeEntry change => string.IsNullOrWhiteSpace(change.Path) ? null : change.Path,
        DiffFileSection section => string.IsNullOrWhiteSpace(section.Path) ? null : section.Path,
        string path => string.IsNullOrWhiteSpace(path) ? null : path,
        _ => null
    };

    /// <summary>
    /// Loads the commits that touched the invoked file and opens the history viewer (optionally
    /// straight in blame mode). The viewer loads diffs and blame through callbacks into
    /// <see cref="IGitService"/>; they capture the repository root at open time, which cannot
    /// change while the modal dialog is up.
    /// </summary>
    private async Task ShowFileHistoryAsync(object? parameter, bool startInBlame)
    {
        var root = _repositoryRoot;
        var path = ResolveFileHistoryPath(parameter);
        if (root is null || path is null || IsBusy) return;

        IReadOnlyList<FileHistoryEntry> entries = Array.Empty<FileHistoryEntry>();
        var displayName = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;

        await RunBusyAsync($"Loading history for {displayName}…", async () =>
        {
            entries = await _git.GetFileHistoryAsync(root, path, 200, followRenames: true);
        });

        if (!HasRepository || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (entries.Count == 0)
        {
            var isUntracked = StagedChanges.Concat(UnstagedChanges)
                .Any(c => c.IsUntracked && string.Equals(c.Path, path, StringComparison.Ordinal));
            var message = isUntracked
                ? $"\"{path}\" has no committed history yet. It is untracked, so there is nothing to show."
                : $"No commits touch \"{path}\" yet.";

            SetStatus(FirstLine(message), isError: false);
            await _dialogs.ShowMessageAsync("File history", message, isError: false);
            return;
        }

        var historyRoot = root;
        var historyPath = path;
        await _dialogs.ShowFileHistoryDialogAsync(
            historyPath,
            entries,
            (entry, ct) => _git.GetFileDiffAsync(
                historyRoot,
                entry.Sha,
                entry.Path,
                entry.OldPath,
                BuildDiffOptions(),
                ct),
            ct => _git.GetBlameAsync(historyRoot, historyPath, ct),
            (followRenames, ct) => _git.GetFileHistoryAsync(historyRoot, historyPath, 200, followRenames, ct),
            (entry, ct) => OpenFileAtCommitAsync(historyRoot, entry, ct),
            startInBlame,
            () => FilterHistoryByThisFileAsync(historyPath));
    }

    /// <summary>
    /// Writes the file as it was at one commit to a temp file and opens it in the configured
    /// external editor (or the default editor when none is configured),
    /// so the working tree is never touched. Returns a friendly error message, or null on success.
    /// </summary>
    private async Task<string?> OpenFileAtCommitAsync(string root, FileHistoryEntry entry, CancellationToken cancellationToken)
    {
        var shortSha = ShortSha(entry.Sha);

        try
        {
            var content = await _git.GetFileContentAtCommitAsync(root, entry.Sha, entry.Path, cancellationToken);
            if (content is null)
            {
                return $"Could not open \"{entry.Path}\" at {shortSha}. It may not have existed at that commit, "
                    + "or it is binary or too large to open as text.";
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return "Opening at commit was cancelled.";
            }

            var directory = Path.Combine(Path.GetTempPath(), "GitCraft", "file-history");
            Directory.CreateDirectory(directory);

            var fileName = entry.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "file";
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(invalid, '_');
            }

            if (string.IsNullOrWhiteSpace(fileName)) fileName = "file";
            var tempPath = Path.Combine(directory, $"{shortSha}-{fileName}");

            await File.WriteAllTextAsync(tempPath, content, new System.Text.UTF8Encoding(false), cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                return "Opening at commit was cancelled.";
            }

            if (!ExternalEditorLauncher.TryOpen(ExternalEditorCommand, tempPath, out var usedConfiguredEditor))
            {
                return $"Could not open \"{entry.Path}\" at {shortSha} in an editor.";
            }

            SetStatus($"Opened '{entry.Path}' at {shortSha} in your {EditorKind(usedConfiguredEditor)}.", isError: false);
            return null;
        }
        catch (OperationCanceledException)
        {
            return "Opening at commit was cancelled.";
        }
        catch (Exception exception)
        {
            return $"Could not open \"{entry.Path}\" at {shortSha}: {FirstLine(exception.Message)}";
        }
    }

    /// <summary>
    /// Refreshes after a failed cherry-pick or revert and, when git left conflicts behind,
    /// brings the user to the Changes tab where the existing conflict actions live.
    /// </summary>
    private async Task ReportCommitOperationFailureAsync(string title, GitOperationResult result)
    {
        await LoadSnapshotPreservingSelectionAsync();

        if (HasConflicts)
        {
            IsChangesView = true;
            SelectFirstChangeIfAny();
        }

        SetStatus(FirstLine(result.Message), isError: true);
        await _dialogs.ShowMessageAsync(title, result.Message, isError: true);
    }

    private static string DisplaySha(CommitInfo commit) =>
        string.IsNullOrWhiteSpace(commit.ShortSha) ? ShortSha(commit.Sha) : commit.ShortSha;

    private bool CanResolveConflict(ChangeEntry? entry) =>
        !IsBusy && HasRepository && entry is ChangeEntry change && change.IsConflicted;

    private async Task ResolveConflictAsync(ChangeEntry? entry, ConflictResolution resolution)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy) return;

        if (resolution is ConflictResolution.Ours or ConflictResolution.Theirs)
        {
            var side = resolution == ConflictResolution.Ours ? "your version" : "the incoming version";
            var confirmed = await _dialogs.ConfirmAsync(
                "Resolve conflict",
                $"Use {side} of \"{entry.Path}\"?\n\nAny manual edits to this file will be lost.",
                "Use this version",
                destructive: true);
            if (!confirmed) return;
        }

        await RunBusyAsync("Resolving conflict…", async () =>
        {
            var result = await _git.ResolveConflictAsync(root, entry, resolution);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Could not resolve conflict", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredChangePath: entry.Path,
                preferredStaged: false,
                fallbackChangeState: true);
            SetStatus(FirstLine(result.Message), isError: false);
        });
    }

    /// <summary>
    /// Opens the three-way conflict editor for a conflicted file. After each save the snapshot
    /// reloads and the editor moves on to the next conflicted file, so a whole merge can be
    /// finished without reopening the dialog per file; cancelling stops the tour. Files the
    /// editor cannot handle (binary, or markers that do not parse) fall back to the default
    /// external editor instead.
    /// </summary>
    private async Task OpenConflictEditorAsync(ChangeEntry? entry)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy || !entry.IsConflicted) return;

        IsChangesView = true;

        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Path };
        var current = entry;
        var resolvedCount = 0;

        while (current is not null)
        {
            ConflictVersions? versions = null;
            await RunBusyAsync("Loading conflict…", async () =>
            {
                versions = await _git.GetConflictVersionsAsync(root, current.Path);
            });

            if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (versions is null)
            {
                await OpenExternalEditorForConflictAsync(
                    root,
                    current.Path,
                    "the conflicted versions could not be read");
                return;
            }

            var document = ConflictParser.Parse(versions.WorkingText);
            if (versions.IsBinary || !document.IsWellFormed)
            {
                await OpenExternalEditorForConflictAsync(
                    root,
                    versions.Path,
                    versions.IsBinary
                        ? "the file is binary (or too large to edit as text)"
                        : "its conflict markers could not be parsed");
                return;
            }

            var progress = resolvedCount == 0
                ? $"{ConflictedFileCount} conflicted file{(ConflictedFileCount == 1 ? string.Empty : "s")} remaining"
                : $"{resolvedCount} resolved — next conflicted file";
            var result = await _dialogs.ShowConflictDialogAsync(versions, progress);
            if (result is null)
            {
                SetStatus("Conflict editor closed — the file is unchanged.", isError: false);
                return;
            }

            if (result.OpenInExternalEditor)
            {
                if (TryOpenExternalEditor(root, versions.Path, out var usedConfiguredEditor))
                {
                    SetStatus(
                        $"Opened '{versions.Path}' in your {EditorKind(usedConfiguredEditor)}. Edit it, then choose Mark resolved.",
                        isError: false);
                }

                return;
            }

            var resolvedPath = versions.Path;
            string? failure = null;
            var saved = false;
            await RunBusyAsync("Resolving conflict…", async () =>
            {
                var content = result.DeleteFile
                    ? null
                    : ConvertLineEndings(result.Content ?? string.Empty, versions.LineEnding);
                var write = await _git.WriteResolvedFileAsync(root, resolvedPath, content);
                if (!write.Success)
                {
                    failure = write.Message;
                    SetStatus(FirstLine(write.Message), isError: true);
                    return;
                }

                saved = true;
                await LoadSnapshotPreservingSelectionAsync(
                    preferredChangePath: resolvedPath,
                    preferredStaged: false,
                    fallbackChangeState: true);
                resolvedCount++;
                SetStatus(FirstLine(write.Message), isError: false);
            });

            if (failure is not null)
            {
                await _dialogs.ShowMessageAsync("Could not resolve conflict", failure, isError: true);
                return;
            }

            if (!saved)
            {
                // A concurrent operation won the single-flight guard; do not loop blindly.
                return;
            }

            var next = UnstagedChanges.Concat(StagedChanges)
                .FirstOrDefault(change => change.IsConflicted && !attempted.Contains(change.Path));
            if (next is null)
            {
                if (HasOperationInProgress && ConflictedFileCount == 0)
                {
                    SetStatus("All conflicts resolved — Continue is now enabled.", isError: false);
                }

                return;
            }

            attempted.Add(next.Path);
            current = next;
        }
    }

    private async Task OpenExternalEditorForConflictAsync(string root, string path, string reason)
    {
        var opened = TryOpenExternalEditor(root, path, out var usedConfiguredEditor);
        var editor = EditorKind(usedConfiguredEditor);
        var message = opened
            ? $"\"{path}\" could not be opened in the conflict editor because {reason}.\n\n"
                + $"It was opened in your {editor} instead — edit the file, then choose "
                + "Mark resolved from its context menu."
            : $"\"{path}\" could not be opened in the conflict editor because {reason}, "
                + "and it could not be opened in an editor either. "
                + "Use the keep-ours / keep-theirs actions, or resolve it from a terminal.";

        SetStatus(
            opened ? $"Opened '{path}' in your {editor}." : $"Could not open '{path}'.",
            isError: !opened);
        await _dialogs.ShowMessageAsync("Conflict editor unavailable", message, isError: !opened);
    }

    private void OpenConflictInExternalEditor(ChangeEntry? entry)
    {
        var root = _repositoryRoot;
        if (entry is null || root is null || IsBusy || !entry.IsConflicted) return;

        if (TryOpenExternalEditor(root, entry.Path, out var usedConfiguredEditor))
        {
            SetStatus(
                $"Opened '{entry.Path}' in your {EditorKind(usedConfiguredEditor)}. Edit it, then choose Mark resolved.",
                isError: false);
        }
    }

    private bool TryOpenExternalEditor(string root, string path) =>
        TryOpenExternalEditor(root, path, out _);

    /// <summary>
    /// Opens a repository file in the configured external editor when one is set (and exists),
    /// otherwise through the OS file association. <paramref name="usedConfiguredEditor"/>
    /// distinguishes the two so status messages can name the right editor.
    /// </summary>
    private bool TryOpenExternalEditor(string root, string path, out bool usedConfiguredEditor)
    {
        usedConfiguredEditor = false;
        try
        {
            var fullPath = Path.GetFullPath(Path.Combine(
                root,
                path.Replace('/', Path.DirectorySeparatorChar)));
            if (!ExternalEditorLauncher.TryOpen(ExternalEditorCommand, fullPath, out usedConfiguredEditor))
            {
                SetStatus($"Could not open '{path}' in an editor.", isError: true);
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            SetStatus($"Could not open external editor: {FirstLine(exception.Message)}", isError: true);
            return false;
        }
    }

    /// <summary>"external editor" when the configured editor opened the file, otherwise "default editor".</summary>
    private static string EditorKind(bool usedConfiguredEditor) =>
        usedConfiguredEditor ? "external editor" : "default editor";

    private static string ConvertLineEndings(string text, string lineEnding)
    {
        var normalized = ConflictParser.Normalize(text);
        return string.Equals(lineEnding, "\r\n", StringComparison.Ordinal)
            ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal)
            : normalized;
    }

    private async Task ContinueOperationAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy || !HasOperationInProgress) return;

        var name = OperationName(Operation);
        var lower = name.ToLowerInvariant();

        await RunBusyAsync($"Continuing {lower}…", async () =>
        {
            var result = await _git.ContinueOperationAsync(root);

            // Refresh either way: a successful continue may have created the commit the
            // operation was building, and a failed one may have stopped on the next
            // conflict (e.g. the next commit in a cherry-pick series).
            await LoadSnapshotPreservingSelectionAsync();

            if (!result.Success)
            {
                if (HasConflicts)
                {
                    IsChangesView = true;
                    SelectFirstChangeIfAny();
                }

                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync($"Could not continue {lower}", result.Message, isError: true);
                return;
            }

            SetStatus(
                HasOperationInProgress ? $"{name} continued — still in progress." : $"{name} finished.",
                isError: false);
        });
    }

    private async Task AbortOperationAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy || !HasOperationInProgress) return;

        var name = OperationName(Operation);
        var lower = name.ToLowerInvariant();

        var confirmed = await _dialogs.ConfirmAsync(
            $"Abort {lower}",
            $"Abort the {lower} in progress?\n\n"
            + $"The repository will be restored to its state before the {lower} started, "
            + "and any resolved conflicts will be discarded.\n\nThis cannot be undone.",
            "Abort",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync($"Aborting {lower}…", async () =>
        {
            var result = await _git.AbortOperationAsync(root);
            await LoadSnapshotPreservingSelectionAsync();

            if (!result.Success)
            {
                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync($"Could not abort {lower}", result.Message, isError: true);
                return;
            }

            SetStatus($"{name} aborted.", isError: false);
        });
    }

    private async Task StashChangesAsync()
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy || !HasUncommittedChanges) return;

        var initial = string.IsNullOrWhiteSpace(CurrentBranch)
            ? "WIP"
            : $"WIP on {CurrentBranch}";
        var message = await _dialogs.PromptAsync(
            "Stash changes",
            "Stash message (optional; untracked files are included):",
            initial);
        if (message is null) return;

        var hasUntracked = UnstagedChanges.Any(c => c.IsUntracked);
        await RunBusyAsync("Stashing changes…", async () =>
        {
            var result = await _git.StashAsync(root, message, includeUntracked: true);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Could not stash changes", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();

            // The changes just left the working tree: show where they went. Stash lists stay
            // short, so expanding costs nothing (Tags is left as is; it is the long list).
            IsStashesSectionExpanded = true;
            SetStatus(
                hasUntracked ? "Stashed changes (including untracked files)" : "Stashed changes",
                isError: false);
        });
    }

    private async Task ApplyStashAsync(StashEntry? stash, bool pop)
    {
        var root = _repositoryRoot;
        if (stash is null || root is null || IsBusy) return;

        await RunBusyAsync(pop ? "Popping stash…" : "Applying stash…", async () =>
        {
            var result = await _git.ApplyStashAsync(root, stash, pop);
            if (!result.Success)
            {
                await LoadSnapshotPreservingSelectionAsync();
                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync(
                    pop ? "Could not pop stash" : "Could not apply stash",
                    result.Message,
                    isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus(
                pop ? $"Popped {stash.RefName}" : $"Applied {stash.RefName}",
                isError: false);
        });
    }

    private async Task DropStashAsync(StashEntry? stash)
    {
        var root = _repositoryRoot;
        if (stash is null || root is null || IsBusy) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "Drop stash",
            $"Drop {stash.RefName} — \"{stash.DisplayMessage}\"?\n\nThis cannot be undone.",
            "Drop",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync("Dropping stash…", async () =>
        {
            var result = await _git.DropStashAsync(root, stash);
            if (!result.Success)
            {
                SetStatus(result.Message, isError: true);
                await _dialogs.ShowMessageAsync("Could not drop stash", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Dropped {stash.RefName}", isError: false);
        });
    }

    /// <summary>
    /// Opens the stash detail viewer, which loads what the stash saved through a callback into
    /// <see cref="IGitService.GetStashDiffAsync"/>. The viewer only picks an action; applying,
    /// popping, branching or dropping happens here so confirmations, refresh and status stay
    /// identical to the sidebar commands. Nothing is applied while the viewer is open.
    /// </summary>
    private async Task ViewStashAsync(StashEntry? stash)
    {
        var root = _repositoryRoot;
        if (stash is null || root is null || IsBusy) return;

        var detailRoot = root;
        var request = await _dialogs.ShowStashDetailDialogAsync(
            stash,
            (entry, ct) => _git.GetStashDiffAsync(detailRoot, entry, ct));
        if (request?.Stash is null) return;

        if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

        switch (request.Action)
        {
            case StashDetailActionKind.Apply:
                await ApplyStashAsync(request.Stash, pop: false);
                break;
            case StashDetailActionKind.Pop:
                await ApplyStashAsync(request.Stash, pop: true);
                break;
            case StashDetailActionKind.CreateBranch:
                await CreateBranchFromStashAsync(request.Stash);
                break;
            case StashDetailActionKind.Drop:
                await DropStashAsync(request.Stash);
                break;
        }
    }

    private async Task CreateBranchFromStashAsync(StashEntry? stash)
    {
        var root = _repositoryRoot;
        if (stash is null || root is null || IsBusy) return;

        var name = await _dialogs.PromptAsync(
            "Create branch from stash",
            $"GitCraft will create a branch from the commit {stash.RefName} was based on, check it out, "
            + "and apply the stash to it.\n\n"
            + "On a clean apply the stash entry is removed. If the stash cannot be applied, "
            + "the new branch stays checked out and the stash is kept.\n\n"
            + "Branch name:",
            SuggestStashBranchName(stash));
        if (name is null) return;

        var branchName = name.Trim();
        if (branchName.Length == 0)
        {
            SetStatus("Enter a branch name to create a branch from the stash.", isError: true);
            return;
        }

        await RunBusyAsync($"Creating branch {branchName} from {stash.RefName}…", async () =>
        {
            var result = await _git.CreateBranchFromStashAsync(root, branchName, stash);
            if (!result.Success)
            {
                // git stash branch creates and checks out the branch before applying, so a
                // failure may still have switched branches; refresh so the sidebar is honest,
                // and land on the Changes tab when conflicts were left behind.
                await LoadSnapshotPreservingSelectionAsync(preferredBranchName: branchName);
                if (HasConflicts)
                {
                    IsChangesView = true;
                    SelectFirstChangeIfAny();
                }

                SetStatus(FirstLine(result.Message), isError: true);
                await _dialogs.ShowMessageAsync(
                    "Could not create branch from stash",
                    result.Message,
                    isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredBranchName: branchName);
            SetStatus(
                $"Created branch {branchName} from {stash.RefName} and checked it out; "
                + "the stash was applied and removed",
                isError: false);
        });
    }

    /// <summary>Suggests a branch name for a stash that does not collide with an existing branch.</summary>
    private string SuggestStashBranchName(StashEntry stash)
    {
        var seed = string.IsNullOrWhiteSpace(stash.Branch)
            ? "stash-recovery"
            : $"{stash.Branch.Trim()}-from-stash";

        var candidate = seed;
        var suffix = 2;
        while (LocalBranches.Any(b => string.Equals(b.Name, candidate, StringComparison.Ordinal)))
        {
            candidate = $"{seed}-{suffix}";
            suffix++;
        }

        return candidate;
    }

    // ────────────────────────────── Tags ──────────────────────────────

    private async Task CreateTagAsync(CommitInfo? commit)
    {
        var root = _repositoryRoot;
        if (root is null || IsBusy) return;

        var target = commit?.Sha;
        if (string.IsNullOrWhiteSpace(target))
        {
            target = _info?.HeadSha;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            SetStatus("There are no commits to tag yet.", isError: true);
            return;
        }

        var targetDisplay = commit is null
            ? $"HEAD · {ShortSha(target)}"
            : $"{DisplaySha(commit)} · {commit.Subject}";

        var draft = await _dialogs.ShowTagDialogAsync(
            SuggestTagName(),
            targetDisplay,
            annotatedDefault: false);
        if (draft is null) return;

        var request = new TagRequest
        {
            Name = draft.Name,
            Message = draft.Message,
            Annotated = draft.Annotated,
            Target = target
        };

        await RunBusyAsync($"Creating tag {request.Name}…", async () =>
        {
            var result = await _git.CreateTagAsync(root, request);
            if (!result.Success)
            {
                SetStatus($"Could not create tag: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not create tag", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredCommitSha: commit?.Sha);
            SetStatus(
                request.Annotated ? $"Created annotated tag {request.Name}" : $"Created tag {request.Name}",
                isError: false);
        });
    }

    private async Task DeleteTagAsync(TagInfo? tag)
    {
        var root = _repositoryRoot;
        if (tag is null || root is null || IsBusy) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "Delete tag",
            $"Delete tag \"{tag.Name}\"?\n\n"
            + "The tag is removed from this repository. Commits are not affected.\n"
            + "If the tag was pushed, the copy on the remote stays until it is deleted there too.",
            "Delete tag",
            destructive: true);
        if (!confirmed) return;

        await RunBusyAsync($"Deleting tag {tag.Name}…", async () =>
        {
            var result = await _git.DeleteTagAsync(root, tag.Name);
            if (!result.Success)
            {
                SetStatus($"Could not delete tag: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not delete tag", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync();
            SetStatus($"Deleted tag {tag.Name}", isError: false);
        });
    }

    private async Task PushTagAsync(TagInfo? tag)
    {
        var root = _repositoryRoot;
        if (tag is null || root is null || IsBusy) return;

        var remote = PickRemote();
        if (remote is null)
        {
            SetStatus("This repository has no remotes to push to.", isError: true);
            await _dialogs.ShowMessageAsync(
                "Could not push tag",
                "This repository has no remotes. Add a remote before pushing tags.",
                isError: true);
            return;
        }

        await RunBusyAsync($"Pushing tag {tag.Name}…", async () =>
        {
            var result = await _git.PushTagAsync(root, tag.Name, remote);
            if (!result.Success)
            {
                SetStatus($"Could not push tag: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not push tag", result.Message, isError: true);
                return;
            }

            SetStatus($"Pushed tag {tag.Name} to {remote}", isError: false);
        });
    }

    private async Task CheckoutTagAsync(TagInfo? tag)
    {
        var root = _repositoryRoot;
        if (tag is null || root is null || IsBusy) return;

        await RunBusyAsync($"Checking out {tag.Name}…", async () =>
        {
            var result = await _git.CheckoutCommitAsync(root, tag.TargetSha);
            if (!result.Success)
            {
                SetStatus($"Checkout failed: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Checkout failed", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(preferredCommitSha: tag.TargetSha);
            SetStatus($"Checked out tag {tag.Name} (detached HEAD)", isError: false);
        }, undoDescription: $"checking out tag {tag.Name}");
    }

    private async Task CreateBranchFromTagAsync(TagInfo? tag)
    {
        var root = _repositoryRoot;
        if (tag is null || root is null || IsBusy) return;

        var startPoints = BuildStartPoints();
        if (!startPoints.Contains(tag.TargetSha, StringComparer.Ordinal))
        {
            startPoints.Insert(0, tag.TargetSha);
        }

        var request = await _dialogs.ShowNewBranchDialogAsync(tag.Name, startPoints, tag.TargetSha);
        if (request is null) return;

        await RunBusyAsync($"Creating branch {request.Name}…", async () =>
        {
            var result = await _git.CreateBranchAsync(root, request.Name, request.StartPoint, request.Checkout);
            if (!result.Success)
            {
                SetStatus($"Could not create branch: {FirstLine(result.Message)}", isError: true);
                await _dialogs.ShowMessageAsync("Could not create branch", result.Message, isError: true);
                return;
            }

            await LoadSnapshotPreservingSelectionAsync(
                preferredBranchName: request.Checkout ? request.Name : _selectedBranch?.Name);
            SetStatus(
                request.Checkout
                    ? $"Created branch {request.Name} from tag {tag.Name} and checked it out"
                    : $"Created branch {request.Name} from tag {tag.Name}",
                isError: false);
        });
    }

    /// <summary>Origin when present, otherwise the first configured remote.</summary>
    private string? PickRemote()
    {
        var remotes = _info?.Remotes ?? Array.Empty<string>();
        return remotes.FirstOrDefault(r => string.Equals(r, "origin", StringComparison.OrdinalIgnoreCase))
               ?? remotes.FirstOrDefault();
    }

    /// <summary>Suggests the next patch version based on the numeric tags already present.</summary>
    private string SuggestTagName()
    {
        var best = (Major: 0, Minor: 0, Patch: 0, Found: false);

        foreach (var tag in Tags)
        {
            var match = SemanticTagRegex.Match(tag.Name);
            if (!match.Success) continue;

            if (!int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
                || !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
                || !int.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            {
                // Absurdly large version components are ignored rather than crashing the dialog.
                continue;
            }

            if (!best.Found
                || major > best.Major
                || (major == best.Major && minor > best.Minor)
                || (major == best.Major && minor == best.Minor && patch > best.Patch))
            {
                best = (major, minor, patch, true);
            }
        }

        return best.Found ? $"v{best.Major}.{best.Minor}.{best.Patch + 1}" : "v1.0.0";
    }

    // ────────────────────────────── Snapshot loading ──────────────────────────────

    private async Task LoadSnapshotPreservingSelectionAsync(
        string? preferredChangePath = null,
        bool? preferredStaged = null,
        string? preferredBranchName = null,
        string? preferredCommitSha = null,
        bool refreshSelectionDiff = true,
        bool fallbackChangeState = false)
    {
        var root = _repositoryRoot;
        if (root is null) return;

        var previousChange = _selectedChange;
        var changePath = preferredChangePath ?? previousChange?.Path;
        var changeWasStaged = preferredStaged ?? previousChange?.IsStaged ?? false;
        var commitSha = preferredCommitSha ?? _selectedCommit?.Sha;
        var commitDiffWasFocused = _isCommitDiffFocused;
        var branchName = preferredBranchName ?? _selectedBranch?.Name;

        RepositorySnapshot snapshot;
        try
        {
            snapshot = await _git.GetSnapshotAsync(root, BuildHistoryQuery());
        }
        catch (Exception exception)
        {
            SetStatus($"Could not refresh repository: {FirstLine(exception.Message)}", isError: true);
            return;
        }

        if (!string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

        ApplySnapshot(snapshot);

        if (!string.IsNullOrEmpty(changePath))
        {
            var restored = FindChange(changePath, changeWasStaged);
            if (restored is null && fallbackChangeState)
            {
                // A hunk operation can move the file's only remaining change to the other list
                // (e.g. staging the last unstaged hunk); keep showing it instead of clearing the diff.
                restored = FindChange(changePath, !changeWasStaged);
            }

            _selectedChange = restored;
            _selectedCommit = null;
            OnPropertyChanged(nameof(SelectedChange));
            OnPropertyChanged(nameof(SelectedCommit));
            OnPropertyChanged(nameof(ShowCommitInspector));

            if (restored is not null && refreshSelectionDiff) _ = LoadChangeDiffSafeAsync(restored);
            else if (restored is null) ClearDiff();
        }
        else if (!string.IsNullOrEmpty(commitSha))
        {
            var restored = Commits.FirstOrDefault(c => string.Equals(c.Sha, commitSha, StringComparison.Ordinal));
            _selectedCommit = restored;
            _selectedChange = null;
            OnPropertyChanged(nameof(SelectedCommit));
            OnPropertyChanged(nameof(SelectedChange));
            OnPropertyChanged(nameof(ShowCommitInspector));

            if (restored is not null && refreshSelectionDiff) _ = LoadCommitDiffSafeAsync(restored, preserveFocusedFile: commitDiffWasFocused);
            else if (restored is null) ClearDiff();
        }
        else
        {
            ClearDiff();
        }

        if (!string.IsNullOrEmpty(branchName))
        {
            _selectedBranch =
                LocalBranches.FirstOrDefault(b => string.Equals(b.Name, branchName, StringComparison.Ordinal)) ??
                RemoteBranches.FirstOrDefault(b => string.Equals(b.Name, branchName, StringComparison.Ordinal)) ??
                LocalBranches.FirstOrDefault(b => b.IsCurrent);
            OnPropertyChanged(nameof(SelectedBranch));
        }
        else
        {
            var current = LocalBranches.FirstOrDefault(b => b.IsCurrent);
            if (_selectedBranch is null && current is not null)
            {
                _selectedBranch = current;
                OnPropertyChanged(nameof(SelectedBranch));
            }
            else if (_selectedBranch is not null)
            {
                var stillExists =
                    LocalBranches.FirstOrDefault(b => string.Equals(b.Name, _selectedBranch.Name, StringComparison.Ordinal)) ??
                    RemoteBranches.FirstOrDefault(b => string.Equals(b.Name, _selectedBranch.Name, StringComparison.Ordinal));
                if (stillExists is null)
                {
                    _selectedBranch = current;
                    OnPropertyChanged(nameof(SelectedBranch));
                }
            }
        }
    }

    private void ApplySnapshot(RepositorySnapshot snapshot)
    {
        _info = snapshot.Info ?? new RepositoryInfo();

        // Rebuilt before the change lists are mapped, so AsListEntry can stamp the LFS pill
        // and the diff header below resolves against the freshest list.
        _lfsFilesByPath.Clear();
        foreach (var file in snapshot.LfsFiles ?? Array.Empty<LfsFileInfo>())
        {
            if (!string.IsNullOrWhiteSpace(file.Path))
            {
                _lfsFilesByPath[file.Path] = file;
            }
        }

        _suppressSelection = true;
        try
        {
            var localBranches = BuildBranchTree(snapshot.Branches.Where(b => !b.IsRemote), string.Empty);
            var remoteBranches = BuildRemoteBranchTree(snapshot.Branches.Where(b => b.IsRemote));

            // The engine reports one entry per path with both flags. The two lists need distinct
            // instances so selecting a row always shows the correct (staged vs working) diff.
            var staged = snapshot.Changes
                .Where(c => c.IsStaged)
                .Select(c => AsListEntry(c, staged: true))
                .ToList();
            var unstaged = snapshot.Changes
                .Where(c => c.IsUnstaged)
                .Select(c => AsListEntry(c, staged: false))
                .ToList();

            // Skip replacing a collection whose content did not change. Clearing and refilling a
            // virtualized list resets its scroll offset, which would otherwise jump to the top on
            // every auto-refresh tick even when the repository is idle.
            SyncIfChanged(LocalBranches, localBranches, BranchSignature);
            SyncIfChanged(RemoteBranches, remoteBranches, BranchSignature);
            SyncIfChanged(Stashes, snapshot.Stashes, StashSignature);
            SyncIfChanged(Tags, snapshot.Tags, TagSignature);
            SyncIfChanged(StagedChanges, staged, ChangeSignature);
            SyncIfChanged(UnstagedChanges, unstaged, ChangeSignature);
            SyncIfChanged(Commits, snapshot.Commits, CommitSignature);
            _hasConflicts = snapshot.Changes.Any(c => c.IsConflicted);
        }
        finally
        {
            _suppressSelection = false;
        }

        RefreshDiffLfsInfo();
        NotifyAllProperties();
        RaiseCommands();
    }

    private static void SyncIfChanged<T>(
        ObservableCollection<T> target,
        IReadOnlyList<T> items,
        Func<T, string> signature)
    {
        if (target.Count == items.Count)
        {
            var unchanged = true;
            for (var index = 0; index < items.Count; index++)
            {
                if (string.Equals(signature(target[index]), signature(items[index]), StringComparison.Ordinal))
                {
                    continue;
                }

                unchanged = false;
                break;
            }

            if (unchanged) return;
        }

        Sync(target, items);
    }

    private static string BranchSignature(BranchNode branch) => string.Join(
        '\u001f',
        branch.FullName,
        branch.Name,
        branch.ShortSha,
        branch.TipSha,
        branch.Upstream,
        branch.IsUpstreamGone,
        branch.IsMergedIntoCurrent,
        branch.Ahead,
        branch.Behind,
        branch.IsRemote,
        branch.IsCurrent,
        branch.IsHead,
        branch.ParentFullName,
        branch.Depth,
        branch.IsLastChild,
        branch.HasChildren,
        branch.TreePrefix,
        branch.ParentDisplayName);

    private static string StashSignature(StashEntry stash) => string.Join(
        '\u001f',
        stash.RefName,
        stash.Message,
        stash.Branch,
        stash.TipSha);

    private static string TagSignature(TagInfo tag) => string.Join(
        '\u001f',
        tag.Name,
        tag.TargetSha,
        tag.IsAnnotated,
        tag.Message,
        tag.CreatedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        tag.Creator);

    private static string ChangeSignature(ChangeEntry change) => string.Join(
        '\u001f',
        change.Path,
        change.OriginalPath,
        change.IndexStatus,
        change.WorkTreeStatus,
        change.IsStaged,
        change.IsUnstaged,
        change.IsConflicted,
        change.IsUntracked,
        change.IsLfs,
        (int)change.Kind);

    private static string CommitSignature(CommitInfo commit) => string.Join(
        '\u001f',
        commit.Sha,
        commit.ShortSha,
        commit.Author,
        commit.AuthorEmail,
        commit.Date.UtcDateTime.Ticks,
        commit.Subject,
        commit.Body,
        commit.RefsRaw,
        string.Join(',', commit.Parents),
        commit.Graph.Lane,
        commit.Graph.LaneCount,
        commit.Graph.ColorIndex,
        commit.Graph.IsMerge,
        string.Join(',', commit.Graph.Incoming),
        string.Join(',', commit.Graph.Outgoing),
        string.Join(',', commit.Graph.PassThrough),
        string.Join(',', commit.ContainingBranches));

    private static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    /// <summary>
    /// Flattens the inferred branch parent relationships into display order: the default branch
    /// first, then each branch directly under the branch it was created from.
    /// </summary>
    private static IReadOnlyList<BranchNode> BuildBranchTree(IEnumerable<BranchInfo> source, string groupKey)
    {
        var branches = source.ToList();
        if (branches.Count == 0)
        {
            return Array.Empty<BranchNode>();
        }

        var byFullName = new Dictionary<string, BranchInfo>(StringComparer.Ordinal);
        foreach (var branch in branches)
        {
            if (!string.IsNullOrEmpty(branch.FullName))
            {
                byFullName[branch.FullName] = branch;
            }
        }

        bool HasKnownParent(BranchInfo branch) =>
            !string.IsNullOrEmpty(branch.ParentFullName)
            && !string.Equals(branch.ParentFullName, branch.FullName, StringComparison.Ordinal)
            && byFullName.ContainsKey(branch.ParentFullName);

        var children = new Dictionary<string, List<BranchInfo>>(StringComparer.Ordinal);
        foreach (var branch in branches)
        {
            if (!HasKnownParent(branch))
            {
                continue;
            }

            if (!children.TryGetValue(branch.ParentFullName!, out var list))
            {
                list = new List<BranchInfo>();
                children[branch.ParentFullName!] = list;
            }

            list.Add(branch);
        }

        foreach (var list in children.Values)
        {
            list.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }

        var roots = branches.Where(b => !HasKnownParent(b)).ToList();
        var defaultBranch = FindDefaultBranch(branches, groupKey);

        roots.Sort((a, b) =>
        {
            var aDefault = ReferenceEquals(a, defaultBranch);
            var bDefault = ReferenceEquals(b, defaultBranch);
            if (aDefault != bDefault)
            {
                return aDefault ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        var result = new List<BranchNode>(branches.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        void Add(BranchInfo branch, int depth, bool isLast, string ancestorPrefix)
        {
            if (!visited.Add(branch.FullName))
            {
                return;
            }

            var kids = children.TryGetValue(branch.FullName, out var list)
                ? list
                : new List<BranchInfo>();

            var parentDisplay = HasKnownParent(branch)
                                && byFullName.TryGetValue(branch.ParentFullName!, out var parent)
                ? parent.Name
                : null;

            result.Add(new BranchNode
            {
                Name = branch.Name,
                FullName = branch.FullName,
                ShortSha = branch.ShortSha,
                TipSha = branch.TipSha,
                IsRemote = branch.IsRemote,
                IsCurrent = branch.IsCurrent,
                IsHead = branch.IsHead,
                Upstream = branch.Upstream,
                RemoteName = branch.RemoteName,
                IsUpstreamGone = branch.IsUpstreamGone,
                IsMergedIntoCurrent = branch.IsMergedIntoCurrent,
                Ahead = branch.Ahead,
                Behind = branch.Behind,
                ParentFullName = branch.ParentFullName,
                ParentDisplayName = parentDisplay,
                Depth = depth,
                IsLastChild = isLast,
                HasChildren = kids.Count > 0,
                TreePrefix = depth == 0
                    ? string.Empty
                    : ancestorPrefix + (isLast ? "└─ " : "├─ ")
            });

            var childPrefix = depth == 0
                ? string.Empty
                : ancestorPrefix + (isLast ? "    " : "│   ");

            for (var index = 0; index < kids.Count; index++)
            {
                Add(kids[index], depth + 1, index == kids.Count - 1, childPrefix);
            }
        }

        foreach (var root in roots)
        {
            Add(root, 0, false, string.Empty);
        }

        return result;
    }

    private static IReadOnlyList<BranchNode> BuildRemoteBranchTree(IEnumerable<BranchInfo> source)
    {
        var result = new List<BranchNode>();
        foreach (var group in source
                     .GroupBy(b => b.RemoteName ?? string.Empty)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            result.AddRange(BuildBranchTree(group, group.Key));
        }

        return result;
    }

    private static BranchInfo? FindDefaultBranch(IReadOnlyList<BranchInfo> branches, string groupKey)
    {
        string Leaf(BranchInfo branch)
        {
            var name = branch.Name;
            if (branch.IsRemote && groupKey.Length > 0
                && name.StartsWith(groupKey + "/", StringComparison.Ordinal))
            {
                return name[(groupKey.Length + 1)..];
            }

            return name;
        }

        return branches.FirstOrDefault(b => string.Equals(Leaf(b), "main", StringComparison.OrdinalIgnoreCase))
               ?? branches.FirstOrDefault(b => string.Equals(Leaf(b), "master", StringComparison.OrdinalIgnoreCase))
               ?? branches.FirstOrDefault(b => string.Equals(Leaf(b), "trunk", StringComparison.OrdinalIgnoreCase))
               ?? branches.FirstOrDefault(b => b.IsCurrent);
    }

    /// <summary>
    /// Creates a copy of a change scoped to one list, so <see cref="ChangeEntry.IsStaged"/>
    /// accurately describes the diff the row represents. The LFS pill follows the latest
    /// snapshot's LFS list (the engine stamps it too; the view model recomputes so the pill
    /// is right even for snapshots built without that step).
    /// </summary>
    private ChangeEntry AsListEntry(ChangeEntry entry, bool staged)
    {
        var copy = new ChangeEntry
        {
            Path = entry.Path,
            OriginalPath = entry.OriginalPath,
            IndexStatus = entry.IndexStatus,
            WorkTreeStatus = entry.WorkTreeStatus,
            IsStaged = staged,
            IsUnstaged = !staged,
            IsConflicted = entry.IsConflicted,
            IsUntracked = entry.IsUntracked,
            Kind = entry.Kind
        };
        copy.IsLfs = entry.IsLfs || _lfsFilesByPath.ContainsKey(entry.Path);
        return copy;
    }

    private ChangeEntry? FindChange(string path, bool preferStaged)
    {
        ChangeEntry? staged = StagedChanges.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.Ordinal));
        ChangeEntry? unstaged = UnstagedChanges.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.Ordinal));
        return preferStaged ? staged ?? unstaged : unstaged ?? staged;
    }

    private void SelectFirstChangeIfAny()
    {
        var first = UnstagedChanges.FirstOrDefault(c => c.IsConflicted)
                    ?? UnstagedChanges.FirstOrDefault()
                    ?? StagedChanges.FirstOrDefault();
        if (first is not null)
        {
            SelectedChange = first;
        }
    }

    private void ResetRepositoryState()
    {
        _diffCts?.Cancel();
        _diffCts = null;
        _diffRequestId++;

        LocalBranches.Clear();
        RemoteBranches.Clear();
        Stashes.Clear();
        Tags.Clear();
        Reflog.Clear();
        StagedChanges.Clear();
        UnstagedChanges.Clear();
        Commits.Clear();
        CommitsView.Refresh();

        _selectedBranch = null;
        _selectedChange = null;
        _selectedCommit = null;
        _isCommitDiffFocused = false;
        _hasConflicts = false;
        _refreshPending = false;
        _undo = null;
        _lfsFilesByPath.Clear();

        // A different repository starts with a fresh History: first page, no filters.
        _suppressHistoryFilterReload = true;
        try
        {
            HistoryAuthorFilter = string.Empty;
            HistoryPathFilter = string.Empty;
            HistorySinceDate = null;
            HistoryUntilDate = null;
        }
        finally
        {
            _suppressHistoryFilterReload = false;
        }

        _commitFilter = string.Empty;
        OnPropertyChanged(nameof(CommitFilter));
        CommitsView.Refresh();
        ResetHistoryLimit();

        OnPropertyChanged(nameof(SelectedBranch));
        OnPropertyChanged(nameof(SelectedChange));
        OnPropertyChanged(nameof(SelectedCommit));
        OnPropertyChanged(nameof(ShowCommitInspector));
        OnPropertyChanged(nameof(IsCommitDiffFocused));
        OnPropertyChanged(nameof(HasDiffSelection));
        OnPropertyChanged(nameof(HasUndo));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoButtonText));
        OnPropertyChanged(nameof(UndoStatusText));
        ClearDiff();
    }

    // ────────────────────────────── Diff loading ──────────────────────────────

    private async Task LoadChangeDiffSafeAsync(ChangeEntry entry)
    {
        var root = _repositoryRoot;
        if (root is null) return;

        var previousPath = _selectedDiffFile?.Path;
        var requestId = BeginDiffRequest(entry.Path, "Loading diff…", previousPath, preserveSelection: true);
        var token = _diffCts?.Token ?? CancellationToken.None;

        try
        {
            var document = await _git.GetChangeDiffAsync(
                root,
                entry,
                entry.IsStaged,
                BuildDiffOptions(),
                token);
            if (requestId != _diffRequestId || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

            // Binary changes preview as before/after images: HEAD (or nothing, for a new file) on
            // the old side, the index for a staged change and the working tree otherwise.
            var imagePair = IsBinaryDiff(document.Lines)
                ? await TryGetDiffImagePairAsync(
                    root,
                    entry.Path,
                    entry.IsUntracked ? null : "HEAD",
                    entry.IsStaged ? ":" : null,
                    entry.OriginalPath,
                    token)
                : null;
            if (requestId != _diffRequestId) return;

            SetDiff(document, previousPath);
            SetDiffImagePair(imagePair);
            DiffSubtitle = $"{entry.StatusDescription} · {FormatDiffCounts(document)}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection.
        }
        catch (Exception exception)
        {
            if (requestId == _diffRequestId) SetStatus($"Could not load diff: {FirstLine(exception.Message)}", isError: true);
        }
        finally
        {
            if (requestId == _diffRequestId)
            {
                IsDiffLoading = false;
                RaiseCommands();
            }
        }
    }

    private async Task LoadCommitDiffSafeAsync(CommitInfo commit, bool preserveFocusedFile = false)
    {
        var root = _repositoryRoot;
        if (root is null) return;

        // A fresh commit opens with no file picked (the inspector lists its files); only a
        // reload of the same commit (whitespace toggle, expanded context, snapshot refresh)
        // keeps the file the user had focused.
        var previousPath = preserveFocusedFile ? _selectedDiffFile?.Path : null;
        var requestId = BeginDiffRequest(
            commit.Subject,
            "Loading diff…",
            previousPath,
            preserveFocusedFile);
        _diffIsCommit = true;
        var token = _diffCts?.Token ?? CancellationToken.None;

        try
        {
            var document = await _git.GetCommitDiffAsync(
                root,
                commit.Sha,
                BuildDiffOptions(),
                token);
            if (requestId != _diffRequestId || !string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase)) return;

            // Same binary preview for commits: parent → this commit, using the preserved
            // focused section when there is one. An unfocused commit previews nothing yet.
            var initialSection = preserveFocusedFile
                ? ResolveInitialDiffSection(document, previousPath)
                : null;
            var imagePair = initialSection is not null && IsBinaryDiff(initialSection.Lines)
                ? await TryGetDiffImagePairAsync(
                    root,
                    initialSection.Path,
                    commit.Sha + "^1",
                    commit.Sha,
                    initialSection.OldPath,
                    token)
                : null;
            if (requestId != _diffRequestId) return;

            SetDiff(document, previousPath, preserveFocusedFile);
            SetDiffImagePair(imagePair);
            RefreshDiffHeaderForSelection();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection.
        }
        catch (Exception exception)
        {
            if (requestId == _diffRequestId) SetStatus($"Could not load diff: {FirstLine(exception.Message)}", isError: true);
        }
        finally
        {
            if (requestId == _diffRequestId)
            {
                IsDiffLoading = false;
                RaiseCommands();
            }
        }
    }

    private int BeginDiffRequest(string title, string loadingSubtitle, string? preferredPath = null, bool preserveSelection = false)
    {
        _diffCts?.Cancel();
        _diffCts?.Dispose();
        _diffCts = new CancellationTokenSource();

        var requestId = ++_diffRequestId;
        _diffIsCommit = false;
        DiffTitle = title;
        DiffSubtitle = loadingSubtitle;
        SetDiff(null, preferredPath, preserveSelection);
        IsDiffLoading = true;
        return requestId;
    }

    /// <summary>Reloads the selected change or commit with the current diff options.</summary>
    private void ReloadCurrentDiff()
    {
        if (_selectedChange is { } change)
        {
            _ = LoadChangeDiffSafeAsync(change);
        }
        else if (_selectedCommit is { } commit)
        {
            _ = LoadCommitDiffSafeAsync(commit, preserveFocusedFile: true);
        }
    }

    /// <summary>
    /// Applies a fetched document. Commit diffs start with no file picked unless
    /// <paramref name="preserveSelection"/> keeps the previously focused file (a reload of
    /// the same commit); change diffs keep auto-selecting their single section.
    /// </summary>
    private void SetDiff(DiffDocument? document, string? preferredPath = null, bool preserveSelection = false)
    {
        CancelDiffImageLoad();
        SetDiffImagePair(null);
        _diff = document;

        var expandedFolderPaths = CaptureExpandedFolderPaths();

        DiffFiles.Clear();
        if (document is not null)
        {
            foreach (var section in document.FileSections)
            {
                DiffFiles.Add(section);
            }
        }

        if (_diffIsCommit)
        {
            if (document is not null)
            {
                _selectedDiffFile = preserveSelection && preferredPath is not null
                    ? DiffFiles.FirstOrDefault(section =>
                        string.Equals(section.Path, preferredPath, StringComparison.Ordinal))
                    : null;
                SetCommitDiffFocused(_selectedDiffFile is not null);
                SetDiffLines(_selectedDiffFile?.Lines ?? Array.Empty<DiffLine>());
                RebuildCommitFileTree(expandedFolderPaths);
            }
            else if (!preserveSelection)
            {
                _selectedDiffFile = null;
                SetCommitDiffFocused(false);
                CommitFileTreeRoots.Clear();
                SetDiffLines(Array.Empty<DiffLine>());
            }
            else
            {
                // Reload in flight: keep the focused file and tree so the layout does not bounce.
                SetDiffLines(Array.Empty<DiffLine>());
            }
        }
        else
        {
            // Keep the user on the same file when a reload (for example a whitespace toggle) rebuilds
            // a multi-file diff.
            _selectedDiffFile = preferredPath is null
                ? null
                : DiffFiles.FirstOrDefault(section =>
                    string.Equals(section.Path, preferredPath, StringComparison.Ordinal));

            _selectedDiffFile ??= DiffFiles.Count > 1
                ? DiffFiles[0]
                : DiffFiles.FirstOrDefault();

            SetDiffLines(_selectedDiffFile is not null && DiffFiles.Count > 1
                ? _selectedDiffFile.Lines
                : document?.Lines ?? Array.Empty<DiffLine>());
            CommitFileTreeRoots.Clear();
        }

        RefreshDiffLfsInfo();
        if (document is not null)
        {
            RefreshDiffHeaderForSelection();
        }

        OnPropertyChanged(nameof(Diff));
        OnPropertyChanged(nameof(HasDiff));
        OnPropertyChanged(nameof(HasDiffFiles));
        OnPropertyChanged(nameof(HasCommitFiles));
        OnPropertyChanged(nameof(DiffFileCount));
        OnPropertyChanged(nameof(CommitDiffSummaryText));
        OnPropertyChanged(nameof(HasNoCommitFiles));
        OnPropertyChanged(nameof(IsCommitDiffAwaitingFileSelection));
        OnPropertyChanged(nameof(DiffPlaceholderTitle));
        OnPropertyChanged(nameof(DiffPlaceholderBody));
        OnPropertyChanged(nameof(ShowUnifiedDiff));
        OnPropertyChanged(nameof(ShowSideBySideDiff));
        OnPropertyChanged(nameof(HasVisibleDiff));
        OnPropertyChanged(nameof(DiffHeaderAdditions));
        OnPropertyChanged(nameof(DiffHeaderDeletions));
        OnPropertyChanged(nameof(SelectedDiffFile));
    }

    /// <summary>
    /// Diff header follows the selection: a picked commit file titles the pane with its path,
    /// an unpicked commit with the subject (the file list lives in the inspector).
    /// </summary>
    private void RefreshDiffHeaderForSelection()
    {
        if (_diffIsCommit && _selectedCommit is { } commit && _diff is not null)
        {
            DiffTitle = _selectedDiffFile?.Path ?? commit.Subject;
            DiffSubtitle = $"{commit.ShortSha} · {commit.Author} · {FormatDiffCounts(_diff)}";
        }

        OnPropertyChanged(nameof(DiffHeaderAdditions));
        OnPropertyChanged(nameof(DiffHeaderDeletions));
    }

    private HashSet<string> CaptureExpandedFolderPaths()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in CommitFileTreeRoots)
        {
            CaptureExpandedFolderPaths(node, paths);
        }

        return paths;
    }

    private static void CaptureExpandedFolderPaths(CommitFileTreeNode node, HashSet<string> paths)
    {
        if (node.IsFolder && node.IsExpanded)
        {
            paths.Add(node.FullPath);
        }

        foreach (var child in node.Children)
        {
            CaptureExpandedFolderPaths(child, paths);
        }
    }

    private void RebuildCommitFileTree(HashSet<string> expandedFolderPaths)
    {
        var roots = CommitFileTreeBuilder.Build(
            DiffFiles,
            expandedFolderPaths,
            _selectedDiffFile?.Path);
        CommitFileTreeRoots.Clear();
        foreach (var root in roots)
        {
            CommitFileTreeRoots.Add(root);
        }
    }

    /// <summary>Re-applies the picked file's selection to the tree (after a folder click).</summary>
    public void RefreshCommitFileTreeSelection() => UpdateCommitFileTreeSelection();

    /// <summary>Pushes the picked file into the tree so its leaf shows as selected.</summary>
    private void UpdateCommitFileTreeSelection()
    {
        foreach (var root in CommitFileTreeRoots)
        {
            UpdateCommitFileTreeSelection(root);
        }
    }

    private void UpdateCommitFileTreeSelection(CommitFileTreeNode node)
    {
        if (!node.IsFolder)
        {
            node.IsSelected = ReferenceEquals(node.File, _selectedDiffFile);
        }

        foreach (var child in node.Children)
        {
            UpdateCommitFileTreeSelection(child);
        }
    }

    private void ExpandCommitFileTreeAncestorsOfSelectedFile()
    {
        if (_selectedDiffFile is null) return;

        foreach (var root in CommitFileTreeRoots)
        {
            ExpandCommitFileTreeAncestorsOfSelectedFile(root, _selectedDiffFile.Path);
        }
    }

    private static void ExpandCommitFileTreeAncestorsOfSelectedFile(CommitFileTreeNode node, string filePath)
    {
        if (node.IsFolder
            && filePath.Length > node.FullPath.Length
            && filePath.StartsWith(node.FullPath, StringComparison.Ordinal)
            && filePath[node.FullPath.Length] == '/')
        {
            node.IsExpanded = true;
        }

        foreach (var child in node.Children)
        {
            ExpandCommitFileTreeAncestorsOfSelectedFile(child, filePath);
        }
    }

    /// <summary>
    /// Re-resolves the diff header's LFS state for whatever file is being viewed now: the
    /// selected change's path, or the selected commit-diff section's path. The pointer parse
    /// reads the currently rendered lines, so chip switches and snapshot refreshes both
    /// funnel through here. Pure presentation — a non-LFS file simply clears the strip.
    /// </summary>
    private void RefreshDiffLfsInfo()
    {
        string? path = null;
        if (_selectedChange is not null)
        {
            path = _selectedChange.Path;
        }
        else if (_selectedDiffFile is not null)
        {
            path = _selectedDiffFile.Path;
        }

        _diffLfsFile = path is not null && _lfsFilesByPath.TryGetValue(path, out var file)
            ? file
            : null;
        _diffLfsPointer = _diffLfsFile is not null
            && LfsPointerParser.TryParseDiff(_diffLines, out var pointer)
            ? pointer
            : null;

        OnPropertyChanged(nameof(HasDiffLfsInfo));
        OnPropertyChanged(nameof(HasDiffLfsPointer));
        OnPropertyChanged(nameof(DiffLfsInfoText));
        OnPropertyChanged(nameof(ShowPullDiffLfsButton));
        RaiseCommands();
    }

    /// <summary>Replaces the rendered diff lines and rebuilds the aligned side-by-side rows.</summary>
    private void SetDiffLines(IReadOnlyList<DiffLine> lines)
    {
        _diffLines = lines;
        _sideBySideRows = DiffSideBySideLayout.Build(lines);
        MeasureSplitColumnWidths();
        OnPropertyChanged(nameof(DiffLines));
        OnPropertyChanged(nameof(DiffSideBySideRows));
        OnPropertyChanged(nameof(SplitLeftColumnWidth));
        OnPropertyChanged(nameof(SplitRightColumnWidth));
    }

    /// <summary>
    /// Widest left/right line across the split rows, in pixels including the 46px line-number
    /// column and each side's text margins from the row template (plus slack for font-fallback
    /// rounding). The diff font is monospace, so width is character count times the measured
    /// advance; tabs expand to the next multiple of 8 like the text block renders them.
    /// </summary>
    private void MeasureSplitColumnWidths()
    {
        var leftChars = 0;
        var rightChars = 0;
        foreach (var row in _sideBySideRows)
        {
            if (row.IsSpanning) continue;

            leftChars = Math.Max(leftChars, EffectiveLineLength(row.Left?.Text));
            rightChars = Math.Max(rightChars, EffectiveLineLength(row.Right?.Text));
        }

        _splitLeftColumnWidthPx = 46 + leftChars * DiffMonoCharWidth * 1.05 + 12 + 8;
        _splitRightColumnWidthPx = 46 + rightChars * DiffMonoCharWidth * 1.05 + 28 + 8;
    }

    private static int EffectiveLineLength(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var length = 0;
        foreach (var c in text)
        {
            length += c == '\t' ? 8 - (length % 8) : 1;
        }

        return length;
    }

    private static double MeasureMonoCharWidth()
    {
        var family = new FontFamily("Cascadia Code, Cascadia Mono, Consolas");
        var typeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var formatted = new FormattedText(
            new string('x', 10),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            11,
            Brushes.Black,
            1.0);
        return formatted.Width / 10.0;
    }

    /// <summary>The section a fresh diff opens on: the preferred file when kept, else the first.</summary>
    private static DiffFileSection? ResolveInitialDiffSection(DiffDocument document, string? preferredPath)
    {
        if (preferredPath is not null)
        {
            var preferred = document.FileSections.FirstOrDefault(section =>
                string.Equals(section.Path, preferredPath, StringComparison.Ordinal));
            if (preferred is not null) return preferred;
        }

        return document.FileSections.FirstOrDefault();
    }

    /// <summary>True when a diff body is a binary placeholder ("Binary files … differ") instead of hunks.</summary>
    private static bool IsBinaryDiff(IReadOnlyList<DiffLine> lines) => lines.Any(line =>
        (line.Text.StartsWith("Binary files ", StringComparison.Ordinal)
            && line.Text.EndsWith(" differ", StringComparison.Ordinal))
        || line.Text.StartsWith("GIT binary patch", StringComparison.Ordinal));

    /// <summary>
    /// Fetches one before/after image pair, swallowing failures into null: the text diff stays
    /// usable when a preview cannot be produced, so only cancellation propagates.
    /// </summary>
    private async Task<DiffImagePair?> TryGetDiffImagePairAsync(
        string root,
        string path,
        string? beforeRev,
        string? afterRev,
        string? beforePath,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _git.GetImagePairAsync(root, path, beforeRev, afterRev, beforePath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Reloads the image preview after the user picks another file chip in a multi-file diff.
    /// Text-only selections just clear the previous preview.
    /// </summary>
    private void RefreshDiffImageForSelectedSection()
    {
        CancelDiffImageLoad();
        SetDiffImagePair(null);

        var section = _selectedDiffFile;
        if (section is null || _diff is null || !IsBinaryDiff(section.Lines))
        {
            return;
        }

        var root = _repositoryRoot;
        if (root is null || string.IsNullOrWhiteSpace(section.Path))
        {
            return;
        }

        var requestId = _diffImageRequestId;
        var token = _diffImageCts?.Token ?? CancellationToken.None;
        _ = LoadSelectedSectionImageAsync(root, section, requestId, token);
    }

    private async Task LoadSelectedSectionImageAsync(
        string root,
        DiffFileSection section,
        int requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            string? beforeRev;
            string? afterRev;
            if (_diffIsCommit && _selectedCommit is { } commit)
            {
                beforeRev = commit.Sha + "^1";
                afterRev = commit.Sha;
            }
            else if (!_diffIsCommit && _selectedChange is { } change)
            {
                beforeRev = change.IsUntracked ? null : "HEAD";
                afterRev = change.IsStaged ? ":" : null;
            }
            else
            {
                return;
            }

            var pair = await TryGetDiffImagePairAsync(
                root, section.Path, beforeRev, afterRev, section.OldPath, cancellationToken);
            if (requestId == _diffImageRequestId
                && ReferenceEquals(section, _selectedDiffFile)
                && string.Equals(root, _repositoryRoot, StringComparison.OrdinalIgnoreCase))
            {
                SetDiffImagePair(pair);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection or chip switch.
        }
    }

    private void CancelDiffImageLoad()
    {
        _diffImageRequestId++;
        _diffImageCts?.Cancel();
        _diffImageCts?.Dispose();
        _diffImageCts = new CancellationTokenSource();
    }

    /// <summary>Applies a fetched pair: decodes/frozen bitmaps and refreshes every preview binding.</summary>
    private void SetDiffImagePair(DiffImagePair? pair)
    {
        _diffImagePair = pair;
        _diffImageBeforeSource = CreateFrozenBitmap(pair?.Before);
        _diffImageAfterSource = CreateFrozenBitmap(pair?.After);

        OnPropertyChanged(nameof(DiffImage));
        OnPropertyChanged(nameof(DiffImageBeforeSource));
        OnPropertyChanged(nameof(DiffImageAfterSource));
        OnPropertyChanged(nameof(HasImagePreview));
        OnPropertyChanged(nameof(HasBeforeImage));
        OnPropertyChanged(nameof(HasAfterImage));
        OnPropertyChanged(nameof(HasDiffBinaryInfo));
        OnPropertyChanged(nameof(DiffBinaryInfoText));
        OnPropertyChanged(nameof(BeforeImageCaption));
        OnPropertyChanged(nameof(AfterImageCaption));
        OnPropertyChanged(nameof(BeforeImagePlaceholder));
        OnPropertyChanged(nameof(AfterImagePlaceholder));
        OnPropertyChanged(nameof(ShowUnifiedDiff));
        OnPropertyChanged(nameof(ShowSideBySideDiff));
        RaiseCommands();
    }

    /// <summary>Decodes image bytes off the UI thread's data path: OnLoad + Freeze, null when undecodable.</summary>
    private static ImageSource? CreateFrozenBitmap(DiffImageSide? side)
    {
        if (side is not { IsImage: true })
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(side.Bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            // Undecodable bytes (e.g. a format no Windows codec here supports): the pane falls
            // back to the side's placeholder text instead of losing the whole preview.
            return null;
        }
    }

    private bool CanExpandDiffContext => HasRepository && HasDiffSelection && !IsDiffContextExpanded && !IsDiffLoading;

    private void ExpandDiffContext()
    {
        if (!IsDiffContextExpanded)
        {
            IsDiffContextExpanded = true;
        }
    }

    /// <summary>
    /// Opens the preview's after image externally: the working-tree file itself for an unstaged
    /// change, otherwise the blob bytes written to a temp file (staged/commit previews have no
    /// file on disk). Uses the configured external editor when one is set.
    /// </summary>
    private async Task OpenDiffImageExternallyAsync()
    {
        var pair = _diffImagePair;
        var side = pair?.After is { IsImage: true } after
            ? after
            : pair?.Before is { IsImage: true } before ? before : null;
        if (pair is null || side is null)
        {
            return;
        }

        var root = _repositoryRoot;
        if (root is null)
        {
            return;
        }

        if (!_diffIsCommit
            && _selectedChange is { } change
            && !change.IsStaged
            && ReferenceEquals(side, pair.After)
            && TryOpenExternalEditor(root, pair.Path, out var usedConfiguredEditor))
        {
            SetStatus($"Opened '{pair.Path}' in your {EditorKind(usedConfiguredEditor)}.", isError: false);
            return;
        }

        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "GitCraft", "images");
            Directory.CreateDirectory(directory);

            var fileName = pair.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = "image" + ImageExtension(side.Format);
            }

            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(invalid, '_');
            }

            var tempPath = Path.Combine(directory, fileName);
            await File.WriteAllBytesAsync(tempPath, side.Bytes);

            if (ExternalEditorLauncher.TryOpen(ExternalEditorCommand, tempPath, out var usedEditor))
            {
                SetStatus($"Opened '{pair.Path}' in your {EditorKind(usedEditor)}.", isError: false);
            }
            else
            {
                SetStatus($"Could not open '{pair.Path}'.", isError: true);
            }
        }
        catch (Exception exception)
        {
            SetStatus($"Could not open image: {FirstLine(exception.Message)}", isError: true);
        }
    }

    private static string ImageExtension(string format) => format switch
    {
        "PNG" => ".png",
        "JPEG" => ".jpg",
        "GIF" => ".gif",
        "BMP" => ".bmp",
        "WebP" => ".webp",
        "TIFF" => ".tif",
        "ICO" => ".ico",
        _ => ".img"
    };

    private void ClearDiff()
    {
        _diffCts?.Cancel();
        _diffRequestId++;
        SetCommitDiffFocused(false);
        SetDiff(null);
        _diffIsCommit = false;
        DiffTitle = string.Empty;
        DiffSubtitle = string.Empty;
        IsDiffLoading = false;
    }

    private static string FormatDiffCounts(DiffDocument document)
    {
        var fileCount = document.Files.Count;
        var files = fileCount switch
        {
            0 => string.Empty,
            1 => "1 file · ",
            _ => $"{fileCount} files · "
        };
        return $"{files}+{document.Additions} −{document.Deletions}";
    }

    // ────────────────────────────── Busy / status plumbing ──────────────────────────────

    private async Task RunBusyAsync(string message, Func<Task> action, string? undoDescription = null)
    {
        if (IsBusy) return;

        var headBefore = _info?.HeadSha ?? string.Empty;
        var branchBefore = _info?.CurrentBranch ?? string.Empty;
        var detachedBefore = _info?.IsDetached ?? false;

        IsBusy = true;
        BusyMessage = message;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // Normal when a newer request supersedes this one.
        }
        catch (Exception exception)
        {
            SetStatus($"Something went wrong: {FirstLine(exception.Message)}", isError: true);
        }
        finally
        {
            if (!string.IsNullOrEmpty(undoDescription))
            {
                TryRecordHeadUndo(undoDescription, headBefore, branchBefore, detachedBefore);
            }

            IsBusy = false;
            BusyMessage = string.Empty;
            OnPropertyChanged(nameof(CanCommit));
            OnPropertyChanged(nameof(CommitButtonText));
            RaiseCommands();
        }

        if (_refreshPending && _repositoryRoot is not null)
        {
            _refreshPending = false;
            await RunBusyAsync("Refreshing…", async () => await LoadSnapshotPreservingSelectionAsync());
        }
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = string.IsNullOrWhiteSpace(message) ? (isError ? "The operation failed." : "Ready") : message.Trim();
        StatusIsError = isError;
    }

    /// <summary>Lets the shell report an operation (for example a successful clone) on this tab.</summary>
    public void ReportStatus(string message, bool isError) => SetStatus(message, isError);

    /// <summary>Cancels in-flight diff work before the tab is removed.</summary>
    public void PrepareClose()
    {
        _diffCts?.Cancel();
        _diffCts?.Dispose();
        _diffCts = null;
        _diffRequestId++;
    }

    // ────────────────────────────── Helpers ──────────────────────────────

    private List<string> BuildStartPoints()
    {
        var points = new List<string> { "HEAD" };
        points.AddRange(LocalBranches.Select(b => b.Name));
        points.AddRange(RemoteBranches.Select(b => b.Name));

        return points
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private string SuggestBranchName(BranchInfo? startPoint)
    {
        var seed = startPoint?.Name;
        if (string.IsNullOrWhiteSpace(seed)) seed = CurrentBranch;
        if (string.IsNullOrWhiteSpace(seed) || string.Equals(seed, "HEAD", StringComparison.Ordinal)) seed = "new-branch";

        if (startPoint?.IsRemote == true) seed = LocalNameForRemote(seed);

        // Keep the suggestion valid-ish and not identical to an existing local branch.
        if (LocalBranches.Any(b => string.Equals(b.Name, seed, StringComparison.Ordinal)))
        {
            seed += "-copy";
        }

        return seed;
    }

    private static string LocalNameForRemote(string remoteName)
    {
        var index = remoteName.IndexOf('/');
        return index >= 0 && index < remoteName.Length - 1 ? remoteName[(index + 1)..] : remoteName;
    }

    private int CommitFileCount()
    {
        var entries = StageAllBeforeCommit
            ? StagedChanges.Concat(UnstagedChanges)
            : StagedChanges;

        return entries
            .Select(c => c.Path)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    private bool FilterCommit(object item)
    {
        if (item is not CommitInfo commit) return false;
        if (string.IsNullOrWhiteSpace(CommitFilter)) return true;

        var filter = CommitFilter.Trim();
        return commit.Subject.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || commit.Author.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || commit.Sha.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || commit.ShortSha.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || commit.Body.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private void OpenInExplorer()
    {
        var path = _repositoryRoot;
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            SetStatus($"Could not open Explorer: {FirstLine(exception.Message)}", isError: true);
        }
    }

    private void OpenInTerminal()
    {
        var path = _repositoryRoot;
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // Windows Terminal is not installed; fall back to the classic console host.
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/K")
                {
                    UseShellExecute = true,
                    WorkingDirectory = path
                });
            }
            catch (Exception exception)
            {
                SetStatus($"Could not open terminal: {FirstLine(exception.Message)}", isError: true);
            }
        }
    }

    private void CopyToClipboard(string? text)
    {
        var value = string.IsNullOrWhiteSpace(text) ? _repositoryRoot : text;
        if (string.IsNullOrWhiteSpace(value)) return;

        try
        {
            Clipboard.SetText(value!);
            SetStatus("Copied to clipboard.", isError: false);
        }
        catch (Exception exception)
        {
            SetStatus($"Could not copy to clipboard: {FirstLine(exception.Message)}", isError: true);
        }
    }

    private static string ExtractShortSha(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return string.Empty;
        var match = CommitShaRegex.Match(output);
        return match.Success ? match.Groups["sha"].Value : string.Empty;
    }

    private static string ShortSha(string sha)
        => string.IsNullOrWhiteSpace(sha) ? string.Empty : sha[..Math.Min(7, sha.Length)];

    private static string FirstLine(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Unknown error.";
        var line = message.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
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

    private void NotifyAllProperties()
    {
        OnPropertyChanged(string.Empty);
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CommitButtonText));
        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(HasUncommittedChanges));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(propertyName);
    }
}
