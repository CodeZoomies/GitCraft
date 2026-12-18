using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>UI dialogs used by the view model (implemented in the WPF layer).</summary>
public interface IDialogService
{
    /// <summary>Shows a folder picker. Returns null when cancelled.</summary>
    string? PickFolder(string title = "Open Git repository", string? initialDirectory = null);

    Task<NewBranchRequest?> ShowNewBranchDialogAsync(
        string suggestedName,
        IReadOnlyList<string> startPoints,
        string defaultStartPoint);

    /// <summary>
    /// Shows the clone dialog. <paramref name="suggestedRoot"/> (the Settings repository root
    /// folder) proposes the parent folder for the new clone; null keeps the built-in suggestion.
    /// Returns null when cancelled.
    /// </summary>
    Task<CloneRequest?> ShowCloneDialogAsync(string? suggestedRoot = null);

    /// <summary>
    /// Shows the repository browser starting at <paramref name="rootPath"/>: subfolders are
    /// listed with repositories (folders containing a <c>.git</c> entry) marked, plain folders
    /// can be browsed into to list their subfolders in turn, and
    /// <paramref name="openRepositoryPaths"/> marks repositories already open in a tab.
    /// Returns the chosen repository (and a new root when the user changed it inside the
    /// browser), or null when closed without either.
    /// </summary>
    Task<RepositoryBrowserResult?> ShowRepositoryBrowserDialogAsync(
        string rootPath,
        IReadOnlyList<string> openRepositoryPaths);

    /// <summary>
    /// Shows the new-tag dialog. The returned request has <see cref="TagRequest.Target"/> empty;
    /// the caller fills in the actual revision to tag.
    /// </summary>
    Task<TagRequest?> ShowTagDialogAsync(string suggestedName, string targetDisplay, bool annotatedDefault);

    /// <summary>
    /// Shows the merge dialog for bringing <paramref name="sourceName"/> into
    /// <paramref name="targetName"/>: merge commit, squash, merge without committing, or
    /// rebasing the source onto the target (local sources only — <paramref name="sourceIsRemote"/>
    /// disables that choice). Returns the chosen action, or null when cancelled; the caller
    /// runs the operation.
    /// </summary>
    Task<MergeRequest?> ShowMergeDialogAsync(
        string sourceName,
        string targetName,
        bool sourceIsRemote);

    /// <summary>
    /// Shows the set-upstream dialog for a local branch. Returns the chosen remote-tracking
    /// branch (for example "origin/main"), or null when cancelled.
    /// </summary>
    Task<string?> ShowSetUpstreamDialogAsync(
        string branchName,
        string? currentUpstream,
        IReadOnlyList<string> candidates);

    /// <summary>
    /// Shows the reflog viewer. The returned request selects an entry and the action to apply
    /// (create a branch or reset); null when the dialog is closed without a choice.
    /// </summary>
    Task<ReflogRequest?> ShowReflogDialogAsync(
        IReadOnlyList<ReflogEntry> entries,
        string targetDisplay);

    /// <summary>
    /// Shows the three-way conflict editor for one file. Returns the merged content (or the
    /// delete/external-editor outcome), or null when the dialog was cancelled.
    /// </summary>
    Task<ConflictDialogResult?> ShowConflictDialogAsync(
        ConflictVersions versions,
        string? progressText = null);

    /// <summary>
    /// Shows the file-history viewer for one path: its commits (selecting one shows that commit's
    /// diff for the file), a blame view, and an "open at commit" action. All data loads through
    /// the supplied callbacks so the dialog itself stays free of repository logic; the
    /// open-at-commit callback returns a friendly error message, or null on success.
    /// When <paramref name="filterByFileAsync"/> is supplied the dialog shows a
    /// “Filter history by this file” button; choosing it closes the dialog and the callback
    /// runs afterwards (so the History list can refetch without a modal in the way).
    /// </summary>
    Task ShowFileHistoryDialogAsync(
        string path,
        IReadOnlyList<FileHistoryEntry> entries,
        Func<FileHistoryEntry, CancellationToken, Task<DiffDocument>> loadDiffAsync,
        Func<CancellationToken, Task<BlameDocument>> loadBlameAsync,
        Func<bool, CancellationToken, Task<IReadOnlyList<FileHistoryEntry>>> reloadHistoryAsync,
        Func<FileHistoryEntry, CancellationToken, Task<string?>> openAtCommitAsync,
        bool startInBlameMode = false,
        Func<Task>? filterByFileAsync = null);

    /// <summary>
    /// Shows the stash detail viewer: what the stash saved (tracked and untracked files),
    /// loaded through the supplied callback so the dialog stays free of repository logic.
    /// Returns the action the user chose (apply, pop, create a branch or drop), or null when
    /// the dialog was closed without a choice.
    /// </summary>
    Task<StashDetailRequest?> ShowStashDetailDialogAsync(
        StashEntry stash,
        Func<StashEntry, CancellationToken, Task<DiffDocument>> loadDiffAsync);

    /// <summary>
    /// Shows the remotes manager: the configured remotes with their fetch/push URLs, plus
    /// add/edit/remove/fetch/push choices. Returns the action the user chose (add and edit
    /// carry the entered URL), or null when the dialog was closed without a choice; the
    /// caller runs the operation, including the removal confirmation.
    /// <paramref name="targetDisplay"/> names the current branch for the push action, and
    /// <paramref name="canPush"/> is false while HEAD is detached.
    /// </summary>
    Task<RemoteRequest?> ShowRemotesDialogAsync(
        IReadOnlyList<RemoteInfo> remotes,
        string targetDisplay,
        bool canPush);

    /// <summary>
    /// Shows the worktrees manager: every linked worktree with its branch/HEAD and
    /// locked/prunable state, plus Open / Remove / Prune choices and an inline add form
    /// (folder, new-or-existing branch, start point for a new one). Returns the chosen
    /// action; the caller runs it (including the removal confirmation).
    /// <paramref name="repoRoot"/> anchors the add form's outside-the-repository check,
    /// <paramref name="localBranchNames"/> fills the existing-branch picker and
    /// <paramref name="startPoints"/> the new-branch start-point picker.
    /// </summary>
    Task<WorktreeActionRequest?> ShowWorktreesDialogAsync(
        IReadOnlyList<WorktreeInfo> worktrees,
        string repoRoot,
        IReadOnlyList<string> localBranchNames,
        IReadOnlyList<string> startPoints,
        string defaultStartPoint);

    /// <summary>
    /// Shows the submodules manager: every submodule with its path, URL and state
    /// (not initialized / initialized / out of date / conflicted), plus Update, Update all
    /// and Open-as-tab choices. Returns the chosen action; the caller runs it (including
    /// any confirmation). <paramref name="repoRoot"/> only labels the dialog; opening a
    /// submodule as a tab is resolved by the caller.
    /// </summary>
    Task<SubmoduleActionRequest?> ShowSubmodulesDialogAsync(
        IReadOnlyList<SubmoduleInfo> submodules,
        string repoRoot);

    /// <summary>
    /// Shows the interactive-rebase editor for <paramref name="plan"/>: the commits after
    /// the base in todo order, an action per row (pick / reword / squash / fixup / drop /
    /// edit), reorder controls, and the already-published warning when the plan is not
    /// local-only. Returns the edited plan entries (Reword rows carry their prepared
    /// message), or null when cancelled; the caller runs the rebase. The dialog validates
    /// live with the same rules the git service enforces.
    /// </summary>
    Task<IReadOnlyList<RebaseTodoEntry>?> ShowRebaseDialogAsync(RebasePlan plan);

    /// <summary>
    /// Shows the operation log viewer: the mutating operations run this session, newest
    /// first, with text and repository filters. Entries reach the dialog already redacted
    /// by <see cref="OperationLog"/>, so it can display and copy them verbatim; Clear
    /// empties the underlying log. Works with an empty log (welcome screen) too.
    /// </summary>
    Task ShowOperationLogDialogAsync(OperationLog log);

    Task<bool> ConfirmAsync(string title, string message, string confirmText, bool destructive = false);

    Task ShowMessageAsync(string title, string message, bool isError = false);

    Task<string?> PromptAsync(string title, string label, string initialValue = "");
}
