using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// High-level Git operations used by the application. Implemented by <see cref="GitService"/>
/// on top of the git CLI.
/// </summary>
public interface IGitService
{
    /// <summary>
    /// The session operation log: one entry per mutating operation this service ran
    /// (commit, push, stage, …) with its redacted command line(s). In-memory only —
    /// never persisted — and read-only polling (snapshots, diffs) is not recorded, so
    /// background refreshes cannot evict the operations a user would look for.
    /// </summary>
    OperationLog Log { get; }

    /// <summary>
    /// The git executable configured in Settings (null = usual PATH/Program Files resolution).
    /// The shell sets this at startup and on every Settings change; a configured path that does
    /// not exist is skipped by the runner in favour of those fallbacks.
    /// </summary>
    string? GitExecutablePath { get; set; }

    /// <summary>True when <paramref name="path"/> is inside a non-bare git working tree.</summary>
    Task<bool> IsRepositoryAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Returns the repository root for any folder/file inside it, or null.</summary>
    Task<string?> FindRepositoryRootAsync(string path, CancellationToken cancellationToken = default);

    Task<RepositoryInfo> GetRepositoryInfoAsync(string root, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChangeEntry>> GetChangesAsync(string root, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(string root, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StashEntry>> GetStashesAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>Lists local tags, peeling annotated tags to the commit they point at.</summary>
    Task<IReadOnlyList<TagInfo>> GetTagsAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the HEAD reflog, newest first. Entries can be used to restore commits that a reset
    /// moved away from. Returns an empty list for an empty repository or a missing reflog.
    /// </summary>
    Task<IReadOnlyList<ReflogEntry>> GetReflogAsync(
        string root,
        int maxEntries = 300,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CommitInfo>> GetCommitsAsync(
        string root,
        int maxCount = 200,
        bool includeRemoteBranches = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches commits for a <see cref="HistoryQuery"/>: author, path and date range narrow the
    /// set on the git side, while <see cref="HistoryQuery.Text"/> is ignored here (the History
    /// text search runs client-side over the returned rows). Invalid filter values — a leading
    /// <c>-</c>, a path outside the repository, <c>Since</c> after <c>Until</c> — return an
    /// empty list rather than reaching the command line. The old
    /// <see cref="GetCommitsAsync(string,int,bool,CancellationToken)"/> overload delegates here.
    /// </summary>
    Task<IReadOnlyList<CommitInfo>> GetCommitsAsync(
        string root,
        HistoryQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a commit-graph file (<c>git commit-graph write --reachable --changed-paths</c>)
    /// when the repository has none, at most once per repository per session. It is a local
    /// cache that makes history, ahead/behind counts and branch parentage much faster on large
    /// repositories. Skipped for shallow clones, empty repositories and when
    /// <c>core.commitGraph</c> is false. True when a file was written.
    /// </summary>
    Task<bool> EnsureCommitGraphAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>Loads info, changes, branches and commits in one pass. Never throws for a valid repo.</summary>
    Task<RepositorySnapshot> GetSnapshotAsync(
        string root,
        int maxCommits = 200,
        bool includeRemoteBranches = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Snapshot whose commits come from <paramref name="query"/> (paging limit and server-side
    /// History filters included), so a refresh keeps the History list the user widened or
    /// filtered instead of snapping back to the first page. The count-based overload delegates here.
    /// Branches, tags, stashes and history are reused from the previous snapshot of the same
    /// repository while its refs, HEAD and stash list are unchanged, so an idle refresh only
    /// re-reads the working tree.
    /// </summary>
    Task<RepositorySnapshot> GetSnapshotAsync(
        string root,
        HistoryQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>Diff for a working-tree or staged change. Untracked files are rendered as new files.</summary>
    Task<DiffDocument> GetChangeDiffAsync(
        string root,
        ChangeEntry entry,
        bool staged,
        DiffOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Diff introduced by a commit (first parent for merges).</summary>
    Task<DiffDocument> GetCommitDiffAsync(
        string root,
        string sha,
        DiffOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits that touched <paramref name="path"/>, newest first, each annotated with how it
    /// changed the file. With <paramref name="followRenames"/> the walk continues across renames
    /// into the file's previous names; each entry keeps the path the file had at that commit.
    /// Empty for untracked files and repositories without commits.
    /// </summary>
    Task<IReadOnlyList<FileHistoryEntry>> GetFileHistoryAsync(
        string root,
        string path,
        int maxCount = 200,
        bool followRenames = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Diff one commit made to one file. <paramref name="oldPath"/> is the file's previous name
    /// when the commit renamed it, so the rename itself is shown instead of a delete plus an add.
    /// Merges are diffed against their first parent.
    /// </summary>
    Task<DiffDocument> GetFileDiffAsync(
        string root,
        string sha,
        string path,
        string? oldPath = null,
        DiffOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Per-line attribution for a file (<c>git blame</c>). Binary, oversized, untracked or missing
    /// files return a document whose <see cref="BlameDocument.Message"/> explains why instead of
    /// lines. Very long files are capped and marked <see cref="BlameDocument.IsTruncated"/>.
    /// </summary>
    Task<BlameDocument> GetBlameAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Text content of a file at a commit (<c>git show &lt;sha&gt;:&lt;path&gt;</c>), or null when the
    /// file did not exist there, is binary, or is too large to open as text.
    /// </summary>
    Task<string?> GetFileContentAtCommitAsync(
        string root,
        string sha,
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Before/after payloads of a binary file change for the diff pane's image preview
    /// (<c>git show &lt;rev&gt;:&lt;path&gt;</c> as raw bytes; formats are detected from magic bytes
    /// in <see cref="DiffImageParser"/>, never from the extension, and each side is capped at
    /// 20 MB — an oversized side comes back flagged with its real size instead of bytes).
    /// <paramref name="beforeRev"/> null means the file did not exist on the old side;
    /// <paramref name="afterRev"/> null means the working-tree file, and the exact rev
    /// <c>":"</c> means the staged (index) blob. Other revs must be <c>HEAD</c> or a hex object
    /// id with an optional <c>^</c>/<c>^1</c>/<c>~1</c> suffix; <paramref name="beforePath"/>
    /// overrides the old side's path for renames. Returns null for an invalid path/revision or
    /// when neither side exists at the given revisions. Non-image binaries still return their
    /// sides (format "Unknown", no image) so the UI can show size/type information.
    /// </summary>
    Task<DiffImagePair?> GetImagePairAsync(
        string root,
        string path,
        string? beforeRev,
        string? afterRev,
        string? beforePath = null,
        CancellationToken cancellationToken = default);

    Task<GitOperationResult> StageAsync(string root, IEnumerable<string> paths, CancellationToken cancellationToken = default);
    Task<GitOperationResult> UnstageAsync(string root, IEnumerable<string> paths, CancellationToken cancellationToken = default);
    Task<GitOperationResult> StageAllAsync(string root, CancellationToken cancellationToken = default);
    Task<GitOperationResult> UnstageAllAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>Stages a single hunk from an unstaged working-tree diff.</summary>
    Task<GitOperationResult> StageHunkAsync(string root, DiffHunk hunk, CancellationToken cancellationToken = default);

    /// <summary>Unstages a single hunk from the index.</summary>
    Task<GitOperationResult> UnstageHunkAsync(string root, DiffHunk hunk, CancellationToken cancellationToken = default);

    /// <summary>Discards a single hunk from the working tree.</summary>
    Task<GitOperationResult> DiscardHunkAsync(string root, DiffHunk hunk, CancellationToken cancellationToken = default);

    /// <summary>Restores the file to HEAD (or deletes an untracked file).</summary>
    Task<GitOperationResult> DiscardAsync(string root, ChangeEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverts every unstaged working-tree change and deletes untracked files. Staged changes are kept.
    /// </summary>
    Task<GitOperationResult> DiscardUnstagedAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverts every staged and unstaged change and deletes untracked files, leaving the working tree
    /// exactly at HEAD. This is the "start over from the last commit" action.
    /// </summary>
    Task<GitOperationResult> DiscardAllAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits with <paramref name="message"/>. <paramref name="sign"/> adds <c>-S</c> so the
    /// commit is GPG-signed with the user's configured key; <paramref name="signOff"/> adds the
    /// <c>--signoff</c> trailer. Signing failures surface as a normal git failure.
    /// </summary>
    Task<GitOperationResult> CommitAsync(string root, string message, bool amend = false, bool signOff = false, bool sign = false, CancellationToken cancellationToken = default);

    Task<GitOperationResult> PushAsync(string root, CancellationToken cancellationToken = default);
    Task<GitOperationResult> PullAsync(string root, bool rebase = false, CancellationToken cancellationToken = default);
    Task<GitOperationResult> FetchAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the configured remotes with their fetch URL and effective push URL
    /// (<c>git remote get-url [--push]</c> per remote). Empty for a repository without remotes.
    /// <see cref="RepositoryInfo.Remotes"/> still carries just the names for existing callers.
    /// </summary>
    Task<IReadOnlyList<RemoteInfo>> GetRemotesAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>Adds a remote (<c>git remote add</c>). Duplicate names and invalid names/URLs fail friendly.</summary>
    Task<GitOperationResult> AddRemoteAsync(string root, string name, string url, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a remote and its remote-tracking branches from this repository
    /// (<c>git remote remove</c>). The remote repository itself is not affected.
    /// </summary>
    Task<GitOperationResult> RemoveRemoteAsync(string root, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes a remote's URL (<c>git remote set-url [--push]</c>). With <paramref name="pushOnly"/>
    /// only the push URL changes and fetches keep using the existing fetch URL.
    /// </summary>
    Task<GitOperationResult> SetRemoteUrlAsync(string root, string name, string url, bool pushOnly = false, CancellationToken cancellationToken = default);

    /// <summary>Fetches one remote, pruning its deleted remote-tracking branches.</summary>
    Task<GitOperationResult> FetchRemoteAsync(string root, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes the current branch to the same-named branch on <paramref name="remote"/>
    /// (<c>git push &lt;remote&gt; HEAD</c>). The configured upstream is left unchanged, so this
    /// never repoints tracking the way the header Push button's first push does.
    /// </summary>
    Task<GitOperationResult> PushToRemoteAsync(string root, string remote, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a root-anchored entry for <paramref name="path"/> (a repo-relative or absolute path inside
    /// the repository) to the root <c>.gitignore</c>, creating the file when missing. Tracked files are
    /// refused (gitignore cannot untrack them), as are paths outside the repository; an entry that is
    /// already listed (under any equivalent spelling) succeeds without adding a duplicate.
    /// </summary>
    Task<GitOperationResult> AddToGitIgnoreAsync(string root, string path, CancellationToken cancellationToken = default);

    /// <summary>Stashes all changes, optionally including untracked files.</summary>
    Task<GitOperationResult> StashAsync(
        string root,
        string? message = null,
        bool includeUntracked = true,
        CancellationToken cancellationToken = default);

    /// <summary>Applies a stash, or pops it when <paramref name="pop"/> is true.</summary>
    Task<GitOperationResult> ApplyStashAsync(
        string root,
        StashEntry stash,
        bool pop = false,
        CancellationToken cancellationToken = default);

    Task<GitOperationResult> DropStashAsync(string root, StashEntry stash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Diff saved in a stash (<c>git stash show -p --include-untracked</c>), so files that were
    /// untracked when the stash was made are shown as new files instead of being omitted.
    /// Loading the diff never applies anything. Returns an empty document for an invalid stash
    /// reference or when git cannot produce a diff.
    /// </summary>
    Task<DiffDocument> GetStashDiffAsync(
        string root,
        StashEntry stash,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a branch at the commit the stash was based on, checks it out and applies the
    /// stash to it (<c>git stash branch</c>). On a clean apply git removes the stash entry.
    /// When the stash cannot be applied (for example a conflicting local change), the new
    /// branch has already been created and checked out and the stash entry is kept; the
    /// failure message says so.
    /// </summary>
    Task<GitOperationResult> CreateBranchFromStashAsync(
        string root,
        string name,
        StashEntry stash,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a lightweight or annotated tag at <see cref="TagRequest.Target"/>.</summary>
    Task<GitOperationResult> CreateTagAsync(string root, TagRequest request, CancellationToken cancellationToken = default);

    /// <summary>Deletes a local tag.</summary>
    Task<GitOperationResult> DeleteTagAsync(string root, string name, CancellationToken cancellationToken = default);

    /// <summary>Pushes one local tag to a remote.</summary>
    Task<GitOperationResult> PushTagAsync(
        string root,
        string name,
        string remote = "origin",
        CancellationToken cancellationToken = default);

    /// <summary>Clones <paramref name="url"/> into the new folder <paramref name="destination"/>.</summary>
    Task<GitOperationResult> CloneAsync(string url, string destination, CancellationToken cancellationToken = default);

    Task<GitOperationResult> CheckoutBranchAsync(string root, BranchInfo branch, CancellationToken cancellationToken = default);
    Task<GitOperationResult> CreateBranchAsync(string root, string name, string? startPoint = null, bool checkout = true, CancellationToken cancellationToken = default);
    Task<GitOperationResult> DeleteBranchAsync(string root, string branchName, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>Deletes a remote-tracking branch from its remote (git push &lt;remote&gt; --delete).</summary>
    Task<GitOperationResult> DeleteRemoteBranchAsync(string root, BranchInfo branch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes <paramref name="upstream"/> (a remote-tracking branch such as "origin/main") the
    /// upstream of the local <paramref name="branchName"/>.
    /// </summary>
    Task<GitOperationResult> SetUpstreamAsync(
        string root,
        string branchName,
        string upstream,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the configured upstream of a local branch.</summary>
    Task<GitOperationResult> UnsetUpstreamAsync(string root, string branchName, CancellationToken cancellationToken = default);

    /// <summary>Merges <paramref name="branchName"/> into the current branch with a merge commit.</summary>
    Task<GitOperationResult> MergeBranchAsync(string root, string branchName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges <paramref name="branchName"/> into the current branch honoring
    /// <paramref name="options"/>: <see cref="MergeMode.Squash"/> and
    /// <see cref="MergeMode.NoCommit"/> leave the result staged for the Changes composer
    /// instead of committing. Conflicts surface through the in-progress operation banner.
    /// </summary>
    Task<GitOperationResult> MergeBranchAsync(
        string root,
        string branchName,
        MergeOptions? options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rebases the local branch <paramref name="branchName"/> onto
    /// <paramref name="ontoBranch"/> (<c>git rebase</c>). The source branch is checked out
    /// first and stays checked out afterwards — including when the rebase stops on conflicts,
    /// so it can be resolved and continued there. The result message names the branch that
    /// is now checked out.
    /// </summary>
    Task<GitOperationResult> RebaseBranchOntoAsync(
        string root,
        string branchName,
        string ontoBranch,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every local branch already merged into the current HEAD, except the current
    /// branch, the default branch and any branch checked out in a linked worktree. Each
    /// deletion is its own <c>git branch -d</c>; a branch that fails to delete is reported
    /// in the message without stopping the sweep. The message lists the deleted branches.
    /// </summary>
    Task<GitOperationResult> DeleteMergedBranchesAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every worktree of the repository (<c>git worktree list --porcelain</c>), main
    /// worktree first: folder, branch, HEAD, locked/prunable state. Empty when git cannot
    /// list worktrees or <paramref name="root"/> is not a repository folder.
    /// </summary>
    Task<IReadOnlyList<WorktreeInfo>> GetWorktreesAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a linked worktree at <paramref name="path"/> (<c>git worktree add</c>). With
    /// <paramref name="createBranch"/> the branch is created first (<c>-b</c>, at
    /// <paramref name="startPoint"/> when given, else HEAD); without it the existing local
    /// branch <paramref name="branchName"/> is checked out there. The folder must be absolute
    /// and outside this repository's tree (and outside every existing worktree); a branch
    /// already checked out somewhere else fails friendly, as git refuses it too.
    /// </summary>
    Task<GitOperationResult> AddWorktreeAsync(
        string root,
        string path,
        string branchName,
        bool createBranch,
        string? startPoint = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the linked worktree at <paramref name="path"/> (<c>git worktree remove</c>).
    /// The main worktree cannot be removed. Git refuses a worktree with modified or untracked
    /// files (and a locked one) unless <paramref name="force"/> is set; a locked worktree is
    /// removed with the double force git requires.
    /// </summary>
    Task<GitOperationResult> RemoveWorktreeAsync(
        string root,
        string path,
        bool force = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears stale worktree registrations whose folders no longer exist
    /// (<c>git worktree prune</c>). The message counts what was pruned.
    /// </summary>
    Task<GitOperationResult> PruneWorktreesAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the repository's submodules (<c>git submodule status --recursive</c>) with each
    /// one's state (not initialized / in sync / out of date / conflicted) and, for top-level
    /// submodules, the name and URL from <c>.gitmodules</c>. A repository without submodules
    /// returns an empty list — never an error.
    /// </summary>
    Task<IReadOnlyList<SubmoduleInfo>> GetSubmodulesAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clones/updates one submodule at the commit the superproject recorded
    /// (<c>git submodule update --init --recursive -- &lt;path&gt;</c>), or every submodule
    /// recursively when <paramref name="path"/> is null. Nested paths run inside their parent
    /// submodule, which is the only level git accepts them at. The user's own protocol
    /// configuration is respected — local-path URLs are not force-allowed here.
    /// </summary>
    Task<GitOperationResult> UpdateSubmoduleAsync(
        string root,
        string? path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// True when <c>git lfs version</c> succeeds on this machine. Probed once per session
    /// (and re-probed when the configured git executable changes); failures are never cached
    /// as a permanent "no".
    /// </summary>
    Task<bool> IsLfsAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the files Git LFS tracks in the current tree (<c>git lfs ls-files --json</c>).
    /// Empty — never an error — when LFS is unavailable, absent from the repository, or
    /// listing fails, so it can ride along on every snapshot refresh.
    /// </summary>
    Task<IReadOnlyList<LfsFileInfo>> GetLfsFilesAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the LFS objects for one tracked file (<c>git lfs pull --include=&lt;path&gt;</c>)
    /// and smudges it into place. Fails friendly when LFS is not installed or the path is not
    /// inside the repository.
    /// </summary>
    Task<GitOperationResult> PullLfsFileAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds the interactive-rebase plan for replaying <c>baseSha..HEAD</c> (oldest first):
    /// the commits, the branch being rewritten, and how many of them are already on the
    /// upstream (the editor's force-push warning). When a rebase cannot start — detached
    /// HEAD, tracked changes, a merge commit in the range, an operation already in
    /// progress, an empty range — the returned plan carries <see cref="RebasePlan.Error"/>
    /// instead of entries. Read-only; never touches the repository.
    /// </summary>
    Task<RebasePlan> GetRebasePlanAsync(
        string root,
        string baseSha,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs an interactive rebase (<c>git rebase -i baseSha</c>) fed with
    /// <paramref name="entries"/> as the todo plan: rows may be reordered, dropped,
    /// squashed/fixed-up into the previous kept commit, reworded with their prepared
    /// <see cref="RebaseTodoEntry.Message"/>, or stopped at with Edit. Guards refuse
    /// (repo untouched) a dirty tracked tree (untracked files may stay), a detached HEAD,
    /// a base that is not an ancestor of HEAD, a range containing a merge commit, a plan
    /// that does not match <c>baseSha..HEAD</c> exactly, and any plan
    /// <see cref="RebaseTodoEntry.ValidatePlan"/> rejects. On conflict — or at an Edit
    /// stop — the rebase stays in progress for the operation banner (Continue/Abort) and
    /// the prepared reword/squash messages are still applied when it continues.
    /// </summary>
    Task<GitOperationResult> StartInteractiveRebaseAsync(
        string root,
        string baseSha,
        IReadOnlyList<RebaseTodoEntry> entries,
        CancellationToken cancellationToken = default);

    /// <summary>Applies the changes introduced by a commit onto the current branch.</summary>
    Task<GitOperationResult> CherryPickAsync(string root, string sha, CancellationToken cancellationToken = default);

    /// <summary>Creates a new commit that undoes the changes introduced by <paramref name="sha"/>.</summary>
    Task<GitOperationResult> RevertAsync(string root, string sha, CancellationToken cancellationToken = default);

    /// <summary>Moves the current branch (or detached HEAD) to a commit using soft, mixed or hard reset.</summary>
    Task<GitOperationResult> ResetAsync(string root, string sha, ResetMode mode, CancellationToken cancellationToken = default);

    /// <summary>Checks out a commit in detached-HEAD mode.</summary>
    Task<GitOperationResult> CheckoutCommitAsync(string root, string sha, CancellationToken cancellationToken = default);

    /// <summary>Resolves a conflicted file by choosing one side or marking it resolved.</summary>
    Task<GitOperationResult> ResolveConflictAsync(
        string root,
        ChangeEntry entry,
        ConflictResolution resolution,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Continues the merge, rebase, cherry-pick or revert git stopped in the middle of
    /// (detected from the repository state, see <see cref="RepositoryInfo.Operation"/>).
    /// Runs no editor, so the default commit messages are accepted as-is. Fails cleanly
    /// when no operation is in progress or conflicts remain unresolved.
    /// </summary>
    Task<GitOperationResult> ContinueOperationAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Aborts the operation in progress, restoring the state from before it started.
    /// Fails cleanly when no operation is in progress.
    /// </summary>
    Task<GitOperationResult> AbortOperationAsync(
        string root,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the three indexed versions of a conflicted file — base (<c>:1:</c>), ours
    /// (<c>:2:</c>) and theirs (<c>:3:</c>) via <c>git show</c> — plus the working-tree text.
    /// A stage that does not exist (add/add has no base, delete/modify lacks the deleting
    /// side) comes back as null. Returns null when the path is not a conflicted file in the
    /// repository, so callers can fall back to an external editor.
    /// </summary>
    Task<ConflictVersions?> GetConflictVersionsAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the resolved content of a conflicted file (keeping a UTF-8 BOM when the file
    /// had one, or when <paramref name="content"/> starts with U+FEFF) and stages it with
    /// <c>git add</c> so the conflict clears. A null <paramref name="content"/> instead
    /// deletes the file and stages the deletion. Content that still contains conflict
    /// markers is refused.
    /// </summary>
    Task<GitOperationResult> WriteResolvedFileAsync(
        string root,
        string path,
        string? content,
        CancellationToken cancellationToken = default);
}
