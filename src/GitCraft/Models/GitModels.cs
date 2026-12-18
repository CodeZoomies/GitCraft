using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace GitCraft.Models;

/// <summary>
/// A multi-step operation git stopped in the middle of, so HEAD does not yet reflect the
/// finished result. Detected from the state files git leaves in its git directory
/// (<c>MERGE_HEAD</c>, <c>rebase-merge/</c>, <c>CHERRY_PICK_HEAD</c>, <c>REVERT_HEAD</c>).
/// </summary>
public enum RepositoryOperation
{
    None,
    Merge,
    Rebase,
    CherryPick,
    Revert
}

/// <summary>Basic information about the open repository and its HEAD.</summary>
public sealed class RepositoryInfo
{
    public string RootPath { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string CurrentBranch { get; init; } = string.Empty;
    public string HeadSha { get; init; } = string.Empty;
    public string? Upstream { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
    public bool IsDetached { get; init; }
    public IReadOnlyList<string> Remotes { get; init; } = Array.Empty<string>();

    /// <summary>The operation in progress, if git is stopped mid-merge/rebase/cherry-pick/revert.</summary>
    public RepositoryOperation Operation { get; init; } = RepositoryOperation.None;

    /// <summary>Distinct paths with unmerged entries in the index. Independent of <see cref="Operation"/>:
    /// a stash apply can leave conflicts behind with no operation in progress.</summary>
    public int ConflictedFileCount { get; init; }

    public bool HasCommits => !string.IsNullOrEmpty(HeadSha);

    public bool HasOperationInProgress => Operation != RepositoryOperation.None;
}

public enum ChangeKind
{
    Modified,
    Added,
    Deleted,
    Renamed,
    Copied,
    Untracked,
    Conflicted,
    TypeChanged,
    Unknown
}

/// <summary>A single working-tree/index change. A path can be both staged and unstaged.</summary>
public sealed class ChangeEntry
{
    public string Path { get; init; } = string.Empty;
    public string? OriginalPath { get; init; }
    public char IndexStatus { get; init; } = ' ';
    public char WorkTreeStatus { get; init; } = ' ';
    public bool IsStaged { get; init; }
    public bool IsUnstaged { get; init; }
    public bool IsConflicted { get; init; }
    public bool IsUntracked { get; init; }
    public ChangeKind Kind { get; init; } = ChangeKind.Unknown;

    /// <summary>
    /// True when this path is tracked by Git LFS in the current tree (its stored form is a small
    /// pointer file). Filled by the git service during a snapshot (and copied by the view model);
    /// standalone change lists that never asked about LFS leave it false.
    /// </summary>
    public bool IsLfs { get; internal set; }

    public string FileName
    {
        get
        {
            if (string.IsNullOrEmpty(Path)) return Path;
            var trimmed = Path.TrimEnd('/');
            var index = trimmed.LastIndexOf('/');
            return index >= 0 ? trimmed[(index + 1)..] : trimmed;
        }
    }

    public string DirectoryPath
    {
        get
        {
            var index = Path.LastIndexOf('/');
            return index > 0 ? Path[..index] : string.Empty;
        }
    }

    public string StatusLetter => IsConflicted ? "!" : Kind switch
    {
        ChangeKind.Modified => "M",
        ChangeKind.Added => "A",
        ChangeKind.Deleted => "D",
        ChangeKind.Renamed => "R",
        ChangeKind.Copied => "C",
        ChangeKind.Untracked => "?",
        ChangeKind.Conflicted => "!",
        ChangeKind.TypeChanged => "T",
        _ => "M"
    };

    public string StatusText => Kind switch
    {
        ChangeKind.Modified => "Modified",
        ChangeKind.Added => "Added",
        ChangeKind.Deleted => "Deleted",
        ChangeKind.Renamed => "Renamed",
        ChangeKind.Copied => "Copied",
        ChangeKind.Untracked => "Untracked",
        ChangeKind.Conflicted => "Conflicted",
        ChangeKind.TypeChanged => "Type changed",
        _ => "Changed"
    };

    public string StatusDescription
    {
        get
        {
            if (IsConflicted) return "Merge conflict";
            var scope = IsStaged && IsUnstaged ? "Staged + unstaged" : IsStaged ? "Staged" : "Not staged";
            var rename = OriginalPath is null ? string.Empty : $" (from {OriginalPath})";
            var lfs = IsLfs ? " · Git LFS" : string.Empty;
            return $"{StatusText}{rename} · {scope}{lfs}";
        }
    }
}

public class BranchInfo
{
    public string Name { get; init; } = string.Empty;
    public string FullName { get; init; } = string.Empty;
    public string ShortSha { get; init; } = string.Empty;

    /// <summary>Full commit id of the branch tip, used to build the branch tree.</summary>
    public string TipSha { get; init; } = string.Empty;

    public bool IsRemote { get; init; }
    public bool IsCurrent { get; init; }
    public bool IsHead { get; init; }
    public string? Upstream { get; init; }
    public string? RemoteName { get; init; }

    /// <summary>
    /// True when an upstream is configured but its remote-tracking ref no longer exists,
    /// typically after the remote branch was deleted and a fetch pruned it.
    /// </summary>
    public bool IsUpstreamGone { get; init; }

    /// <summary>
    /// True for a local branch whose tip is already reachable from the current HEAD
    /// (<c>git branch --merged HEAD</c>), so merging it would be a no-op. Remote branches
    /// are not checked and stay false. The current branch itself reports true; callers that
    /// offer cleanup should still exclude it (and the default branch).
    /// </summary>
    public bool IsMergedIntoCurrent { get; internal set; }

    /// <summary>
    /// Commits on this local branch that its upstream has not seen yet. Zero when the branch
    /// has no upstream (or the upstream is gone); filled by the git service for local branches.
    /// </summary>
    public int Ahead { get; internal set; }

    /// <summary>
    /// Commits on this branch's upstream that the branch has not seen yet. Zero when the branch
    /// has no upstream (or the upstream is gone); filled by the git service for local branches.
    /// </summary>
    public int Behind { get; internal set; }

    /// <summary>True when ahead/behind counts against the upstream are worth showing.</summary>
    public bool HasAheadBehind => Ahead > 0 || Behind > 0;

    /// <summary>Compact ahead/behind text for a branch row: "↑2 ↓1" (empty when in sync).</summary>
    public string AheadBehindText
    {
        get
        {
            if (Ahead <= 0 && Behind <= 0) return string.Empty;
            var parts = new List<string>(2);
            if (Ahead > 0) parts.Add($"↑{Ahead}");
            if (Behind > 0) parts.Add($"↓{Behind}");
            return string.Join(" ", parts);
        }
    }

    /// <summary>
    /// Whether the sidebar's muted "merged" pill applies: a local, non-current branch that is
    /// already merged into the current HEAD.
    /// </summary>
    public bool ShowMergedPill => IsMergedIntoCurrent && !IsCurrent && !IsRemote;

    /// <summary>
    /// Full ref name of the branch this branch was created from, when it can be inferred
    /// from the commit graph. Null for a top-level/root branch.
    /// </summary>
    public string? ParentFullName { get; internal set; }

    /// <summary>Remote branches are commonly addressed as "origin/feature".</summary>
    public string DisplayName => Name;
}

/// <summary>One entry from <c>git stash list</c>.</summary>
public sealed class StashEntry
{
    /// <summary>Zero-based stash index; newest stash is 0.</summary>
    public int Index { get; init; }

    /// <summary>Selector such as "stash@{0}".</summary>
    public string RefName { get; init; } = string.Empty;

    /// <summary>User-visible stash message without git's "WIP on branch:" prefix.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Branch the stash was created on, when git recorded it.</summary>
    public string Branch { get; init; } = string.Empty;

    /// <summary>Commit the stash points at.</summary>
    public string TipSha { get; init; } = string.Empty;

    public string DisplayMessage => string.IsNullOrWhiteSpace(Message) ? RefName : Message;

    public string BranchDisplay => string.IsNullOrWhiteSpace(Branch) ? RefName : Branch;
}

/// <summary>
/// One entry from <c>git for-each-ref refs/tags</c>. Annotated tags point at a tag object; the
/// target commit is peeled so both kinds can be shown and checked out the same way.
/// </summary>
public sealed class TagInfo
{
    public string Name { get; init; } = string.Empty;

    /// <summary>Commit (or other object) the tag ultimately points at.</summary>
    public string TargetSha { get; init; } = string.Empty;

    public string TargetShortSha { get; init; } = string.Empty;
    public bool IsAnnotated { get; init; }

    /// <summary>Annotated tag message subject; empty for lightweight tags.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Tagger date for annotated tags. Lightweight tags do not record one.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Tagger name for annotated tags. Lightweight tags do not record one.</summary>
    public string? Creator { get; init; }

    public string TargetDisplay => string.IsNullOrWhiteSpace(TargetShortSha) ? TargetSha : TargetShortSha;

    public string KindText => IsAnnotated ? "Annotated tag" : "Lightweight tag";

    public string DetailText => string.IsNullOrWhiteSpace(Message) ? KindText : Message;

    public string RowToolTip
    {
        get
        {
            var summary = $"{KindText} at {TargetDisplay}";
            return string.IsNullOrWhiteSpace(Message) ? $"{Name}\n{summary}" : $"{Name}\n{summary}\n{Message}";
        }
    }
}

/// <summary>
/// One configured remote: its fetch URL and where pushes go. Git stores a separate push URL
/// only when one was set explicitly; otherwise <see cref="PushUrl"/> reports the fetch URL,
/// which is what <c>git remote get-url --push</c> answers too.
/// </summary>
public sealed class RemoteInfo
{
    public string Name { get; init; } = string.Empty;

    /// <summary>URL fetches (and pulls) use.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Effective push URL; equals <see cref="Url"/> when no separate push URL is configured.</summary>
    public string PushUrl { get; init; } = string.Empty;

    public bool HasSeparatePushUrl => !string.Equals(Url, PushUrl, StringComparison.Ordinal);

    /// <summary>Fetch URL, falling back to the push URL when a remote reports only one of them.</summary>
    public string DisplayUrl => !string.IsNullOrWhiteSpace(Url) ? Url : PushUrl;

    public string PushUrlDisplay => !string.IsNullOrWhiteSpace(PushUrl) ? PushUrl : Url;

    public string ToolTip => HasSeparatePushUrl
        ? $"{Name}\nFetch: {Url}\nPush: {PushUrl}"
        : $"{Name}\n{Url}";
}

/// <summary>What the user chose to do with a remote in the remotes dialog.</summary>
public enum RemoteActionKind
{
    Add,
    EditUrl,
    Remove,
    Fetch,
    Push
}

/// <summary>
/// The action chosen in the remotes dialog. For <see cref="RemoteActionKind.Add"/> and
/// <see cref="RemoteActionKind.EditUrl"/>, <see cref="Url"/> carries the entered URL;
/// <see cref="PushOnly"/> marks an edit of the push URL instead of the fetch URL.
/// </summary>
public sealed class RemoteRequest
{
    public RemoteActionKind Action { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public bool PushOnly { get; init; }
}

/// <summary>Details entered in the new-tag dialog.</summary>
public sealed class TagRequest
{
    public string Name { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;

    /// <summary>Commit, branch, tag or <c>HEAD</c> that the tag should point at.</summary>
    public string Target { get; init; } = "HEAD";

    public bool Annotated { get; init; }
}

/// <summary>One entry from the repository's HEAD reflog.</summary>
public sealed class ReflogEntry
{
    /// <summary>Full commit id the reflog entry points at.</summary>
    public string Sha { get; init; } = string.Empty;

    /// <summary>Abbreviated commit id as reported by git.</summary>
    public string ShortSha { get; init; } = string.Empty;

    /// <summary>Selector such as <c>HEAD@{0}</c> or <c>main@{3}</c>.</summary>
    public string Selector { get; init; } = string.Empty;

    /// <summary>Reflog subject, for example "commit: Add a feature".</summary>
    public string Action { get; init; } = string.Empty;

    public DateTimeOffset? Date { get; init; }

    /// <summary>True when the selector belongs to the HEAD reflog rather than a branch reflog.</summary>
    public bool IsHead { get; init; }

    public string DisplaySha => string.IsNullOrWhiteSpace(ShortSha)
        ? (Sha.Length <= 7 ? Sha : Sha[..7])
        : ShortSha;

    public string ActionDisplay => string.IsNullOrWhiteSpace(Action) ? "No description" : Action;

    public string DateDisplay => Date?.ToLocalTime().ToString("MMM d, yyyy · HH:mm", CultureInfo.InvariantCulture)
        ?? string.Empty;

    public string ToolTip => string.IsNullOrWhiteSpace(ActionDisplay)
        ? $"{Selector} · {Sha}"
        : $"{Selector} · {Sha}\n{ActionDisplay}\n{DateDisplay}";
}

public enum ReflogActionKind
{
    CreateBranch,
    ResetSoft,
    ResetMixed,
    ResetHard
}

/// <summary>The action chosen in the reflog viewer for one entry.</summary>
public sealed record ReflogRequest(ReflogEntry Entry, ReflogActionKind Action);

/// <summary>What the user chose to do with a stash from the stash detail viewer.</summary>
public enum StashDetailActionKind
{
    Apply,
    Pop,
    CreateBranch,
    Drop
}

/// <summary>The action chosen in the stash detail viewer for one stash.</summary>
public sealed record StashDetailRequest(StashEntry Stash, StashDetailActionKind Action);

/// <summary>What an in-app undo should do to put the repository back where it was.</summary>
public enum UndoActionKind
{
    /// <summary>Move HEAD back with a soft reset; committed changes stay staged.</summary>
    ResetHead,

    /// <summary>Check out the branch that was active before the operation.</summary>
    CheckoutBranch,

    /// <summary>Return to the detached commit that was checked out before.</summary>
    CheckoutDetached,

    /// <summary>Recreate a local branch that was deleted.</summary>
    RestoreBranch
}

/// <summary>
/// The only operations GitCraft offers to undo: ones it initiated itself and can reverse exactly.
/// <see cref="IsApplicable"/> protects against undoing after the repository moved on.
/// </summary>
public sealed record UndoOperation
{
    public UndoActionKind Kind { get; init; }
    public string Description { get; init; } = string.Empty;
    public string HeadBefore { get; init; } = string.Empty;
    public string HeadAfter { get; init; } = string.Empty;
    public string BranchBefore { get; init; } = string.Empty;
    public string BranchAfter { get; init; } = string.Empty;
    public bool WasDetachedBefore { get; init; }
    public bool WasDetachedAfter { get; init; }

    /// <summary>Branch name for <see cref="UndoActionKind.RestoreBranch"/>.</summary>
    public string? BranchName { get; init; }

    /// <summary>Commit the deleted branch pointed at.</summary>
    public string? BranchSha { get; init; }

    /// <summary>
    /// True when the recorded state still matches the repository. HEAD must not have moved since
    /// the operation; a deleted branch must still be gone.
    /// </summary>
    public bool IsApplicable(string currentHead, string currentBranch, bool branchExists)
    {
        if (!string.Equals(HeadAfter, currentHead, StringComparison.Ordinal))
        {
            return false;
        }

        return Kind switch
        {
            UndoActionKind.RestoreBranch => !branchExists,
            UndoActionKind.CheckoutBranch => string.Equals(BranchAfter, currentBranch, StringComparison.Ordinal),
            _ => true
        };
    }

    /// <summary>Human-readable explanation when <see cref="IsApplicable"/> is false.</summary>
    public string ExplainInapplicable(bool branchExists) => Kind == UndoActionKind.RestoreBranch && branchExists
        ? $"Branch \"{BranchName}\" already exists."
        : "The repository changed after this operation.";
}

/// <summary>Details entered in the clone dialog.</summary>
public sealed class CloneRequest
{
    public string Url { get; init; } = string.Empty;
    public string Destination { get; init; } = string.Empty;
}

/// <summary>
/// One subfolder listed by the repository browser. <see cref="IsRepository"/> is true when the
/// folder contains a <c>.git</c> entry — a directory in a normal clone, or a file in a linked
/// worktree/submodule. <see cref="HasSubfolders"/> marks folders the browser can drill into.
/// </summary>
public sealed class RepositoryFolderEntry
{
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public bool IsRepository { get; init; }
    public bool HasSubfolders { get; init; }

    /// <summary>True when this repository is already open in a tab. Set by the browser dialog.</summary>
    public bool IsOpen { get; internal set; }

    public string ToolTip => IsRepository
        ? $"{Name}\n{Path}\nGit repository — double-click to open it."
        : HasSubfolders
            ? $"{Name}\n{Path}\nFolder — double-click to browse inside it."
            : $"{Name}\n{Path}";
}

/// <summary>
/// What the repository browser handed back: the repository the user chose to open
/// (<see cref="RepositoryPath"/>, null when closed without opening one) and, when the root
/// folder was changed inside the browser, the new root (<see cref="RepositoryRootPath"/>).
/// The root is reported even when the dialog was then cancelled, since picking it was explicit.
/// </summary>
public sealed class RepositoryBrowserResult
{
    public string? RepositoryPath { get; init; }
    public string? RepositoryRootPath { get; init; }
}

/// <summary>One rendered line segment in a commit-graph row.</summary>
public readonly record struct GraphLine(int Lane, int ColorIndex);

/// <summary>
/// Precomputed swimlane data for one commit row. Each row draws the lines entering from the top,
/// the commit dot, and the lines leaving toward its parents at the bottom.
/// </summary>
public sealed class CommitGraphRow
{
    public static CommitGraphRow Empty { get; } = new();

    public int Lane { get; init; }
    public int LaneCount { get; init; } = 1;
    public int ColorIndex { get; init; }
    public bool IsMerge { get; init; }
    public IReadOnlyList<GraphLine> Incoming { get; init; } = Array.Empty<GraphLine>();
    public IReadOnlyList<GraphLine> Outgoing { get; init; } = Array.Empty<GraphLine>();
    public IReadOnlyList<GraphLine> PassThrough { get; init; } = Array.Empty<GraphLine>();
}

public sealed class CommitInfo
{
    public string Sha { get; init; } = string.Empty;
    public string ShortSha { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string AuthorEmail { get; init; } = string.Empty;
    public DateTimeOffset Date { get; init; }
    public string Subject { get; init; } = string.Empty;

    /// <summary>
    /// The full commit message exactly as git reports it (<c>%B</c>): the subject line,
    /// followed by the body and any trailers, verbatim apart from CRLF-to-LF normalization.
    /// Empty for commits constructed without a message (for example file-history entries,
    /// which never fetch one). <see cref="Subject"/> stays the first line.
    /// </summary>
    public string Body { get; init; } = string.Empty;

    /// <summary>The message with the subject line removed, for display under the subject.</summary>
    public string BodyOnly
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Body))
            {
                return string.Empty;
            }

            var newline = Body.IndexOf('\n');
            if (newline < 0)
            {
                // No body beyond a single line; if that line is not the subject, show it all.
                return string.Equals(Body, Subject, StringComparison.Ordinal) ? string.Empty : Body;
            }

            return Body[(newline + 1)..].Trim('\n');
        }
    }

    public bool HasBody => !string.IsNullOrWhiteSpace(BodyOnly);

    /// <summary>Full message to copy: <see cref="Body"/> when present, otherwise just the subject.</summary>
    public string FullMessage => string.IsNullOrWhiteSpace(Body) ? Subject : Body;

    public string RefsRaw { get; init; } = string.Empty;
    public IReadOnlyList<string> Parents { get; init; } = Array.Empty<string>();

    /// <summary>Swimlane layout for the History graph, filled by <c>CommitGraphLayout</c>.</summary>
    public CommitGraphRow Graph { get; internal set; } = CommitGraphRow.Empty;

    /// <summary>
    /// Local branches whose history contains this commit, current branch first. Git does not store the
    /// branch a commit was created on, so "contained by" is the closest accurate answer.
    /// </summary>
    public IReadOnlyList<string> ContainingBranches { get; internal set; } = Array.Empty<string>();

    public bool IsMerge => Parents.Count > 1;

    public IReadOnlyList<string> Refs => string.IsNullOrWhiteSpace(RefsRaw)
        ? Array.Empty<string>()
        : RefsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Containing branches that are not already shown as a ref badge on this commit.</summary>
    public IReadOnlyList<string> BranchChips => ContainingBranches
        .Where(branch => !Refs.Any(reference => string.Equals(
            NormalizeRef(reference),
            branch,
            StringComparison.Ordinal)))
        .ToList();

    public bool HasBranchChips => BranchChips.Count > 0;

    private static string NormalizeRef(string reference)
    {
        var value = reference.Trim();
        if (value.StartsWith("HEAD -> ", StringComparison.Ordinal))
        {
            value = value[8..];
        }

        return value.StartsWith("tag: ", StringComparison.OrdinalIgnoreCase) ? string.Empty : value;
    }

    public bool IsHead => Refs.Any(r =>
        r.Equals("HEAD", StringComparison.Ordinal) || r.StartsWith("HEAD ->", StringComparison.Ordinal));

    public string RelativeDate
    {
        get
        {
            var date = Date.ToLocalTime();
            var now = DateTimeOffset.Now;
            var span = now - date;
            if (span < TimeSpan.Zero) return "just now";
            if (span < TimeSpan.FromMinutes(1)) return "just now";
            if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes}m ago";
            if (span < TimeSpan.FromDays(1)) return $"{(int)span.TotalHours}h ago";
            if (span < TimeSpan.FromDays(7)) return $"{(int)span.TotalDays}d ago";
            if (date.Year == now.Year) return date.ToString("MMM d", CultureInfo.InvariantCulture);
            return date.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        }
    }

    public string DateDisplay => Date.ToLocalTime().ToString("MMM d, yyyy · HH:mm", CultureInfo.InvariantCulture);

    public string AuthorInitials
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Author)) return "?";
            var parts = Author.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1) return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
            return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[^1][0]));
        }
    }
}

/// <summary>
/// How a History commit list should be fetched. <see cref="Author"/>, <see cref="Path"/> and
/// <see cref="Since"/>/<see cref="Until"/> narrow the fetched set server-side (they become
/// <c>git log</c> arguments); <see cref="Text"/> is carried for the caller but deliberately not
/// passed to git — the History text search keeps its subject/author/SHA/body semantics and runs
/// client-side over the fetched rows, exactly as it did when the cap was a fixed 200.
/// </summary>
public sealed class HistoryQuery
{
    /// <summary>Commits fetched by one History load before paging grows it. The standing default.</summary>
    public const int DefaultMaxCount = 200;

    /// <summary>How many older commits one “Load more history” step adds.</summary>
    public const int PageSize = 200;

    /// <summary>Hard cap on how many commits one History list may hold.</summary>
    public const int MaxMaxCount = 2000;

    /// <summary>Clamps a requested count into 1..<see cref="MaxMaxCount"/> (non-positive means the default page).</summary>
    public static int ClampMaxCount(int maxCount) =>
        maxCount <= 0 ? DefaultMaxCount : Math.Min(maxCount, MaxMaxCount);

    /// <summary>
    /// The limit after one “Load more” step: one page more than <paramref name="currentLimit"/>,
    /// never past <see cref="MaxMaxCount"/>. A non-positive limit starts from the default page.
    /// </summary>
    public static int NextMaxCount(int currentLimit)
    {
        var current = currentLimit <= 0 ? DefaultMaxCount : currentLimit;
        return Math.Min(MaxMaxCount, current + PageSize);
    }

    public int MaxCount { get; init; } = DefaultMaxCount;

    public bool IncludeRemoteBranches { get; init; } = true;

    /// <summary>
    /// Client-side text filter text, carried so snapshot-style callers can build one query
    /// object. The git service does not turn this into a <c>git log</c> argument.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>Server-side <c>--author</c> pattern. Null/blank means no author filter.</summary>
    public string? Author { get; init; }

    /// <summary>Server-side pathspec (no <c>--follow</c>). Null/blank means no path filter.</summary>
    public string? Path { get; init; }

    /// <summary>Server-side <c>--since</c> instant (inclusive). Null means unbounded.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Server-side <c>--until</c> instant (inclusive). Null means unbounded.</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>True when any server-side filter (author/path/date) is set.</summary>
    public bool HasServerFilters =>
        !string.IsNullOrWhiteSpace(Author)
        || !string.IsNullOrWhiteSpace(Path)
        || Since is not null
        || Until is not null;
}

public enum DiffLineKind
{
    Meta,
    FileHeader,
    HunkHeader,
    Addition,
    Deletion,
    Context,
    NoNewline
}

/// <summary>
/// A run of text inside a diff line. <see cref="Changed"/> marks the part that differs from the
/// paired line on the other side of a change, so the UI can emphasize it.
/// </summary>
public readonly record struct DiffSegment(string Text, bool Changed);

/// <summary>A single rendered diff line, with 1-based old/new line numbers when applicable.</summary>
public sealed class DiffLine
{
    public string Text { get; init; } = string.Empty;
    public DiffLineKind Kind { get; init; }
    public int? OldLineNumber { get; init; }
    public int? NewLineNumber { get; init; }

    /// <summary>Original unified-diff line (including its +, -, or space prefix).</summary>
    public string RawText { get; init; } = string.Empty;

    /// <summary>
    /// Intra-line highlight runs for paired addition/deletion lines. Empty when the line has no
    /// counterpart or when the whole line is uninteresting (headers, context, identical text).
    /// </summary>
    public IReadOnlyList<DiffSegment> Segments { get; internal set; } = Array.Empty<DiffSegment>();

    /// <summary>The hunk this line belongs to, when it is part of one.</summary>
    public DiffHunk? Hunk { get; internal set; }

    public string Marker => Kind switch
    {
        DiffLineKind.Addition => "+",
        DiffLineKind.Deletion => "-",
        DiffLineKind.NoNewline => "\\",
        _ => " "
    };

    public bool HasOldLine => OldLineNumber.HasValue;
    public bool HasNewLine => NewLineNumber.HasValue;
}

/// <summary>
/// One unified-diff hunk. Keeps the raw patch text so a single hunk can be applied to the
/// index or working tree for stage/unstage/discard.
/// </summary>
public sealed class DiffHunk
{
    public int Index { get; init; }
    public string Header { get; init; } = string.Empty;
    public IReadOnlyList<DiffLine> Lines { get; init; } = Array.Empty<DiffLine>();

    /// <summary>Original content lines, each retaining its diff prefix.</summary>
    public IReadOnlyList<string> RawLines { get; init; } = Array.Empty<string>();

    /// <summary>File-level header lines ("diff --git", modes, ---/+++) needed to apply this hunk.</summary>
    public IReadOnlyList<string> FileHeaderLines { get; init; } = Array.Empty<string>();

    public bool HasPatch => FileHeaderLines.Count > 0 && Header.Length > 0;
}

/// <summary>One file inside a parsed diff, with its own lines, hunks and line counts.</summary>
public sealed class DiffFileSection
{
    public string Path { get; init; } = string.Empty;

    /// <summary>
    /// The path on the old side of the diff (from the <c>---</c> header), when the file was
    /// renamed or copied. Null for creations, deletions and unparsed sections, so callers can
    /// tell "same path on both sides" from "the old side used another name".
    /// </summary>
    public string? OldPath { get; init; }

    public IReadOnlyList<DiffLine> Lines { get; init; } = Array.Empty<DiffLine>();
    public IReadOnlyList<DiffHunk> Hunks { get; init; } = Array.Empty<DiffHunk>();
    public int Additions { get; init; }
    public int Deletions { get; init; }

    /// <summary>
    /// What happened to this file in the diff (added / modified / deleted / renamed / copied),
    /// read from the section's "new file mode" / "deleted file mode" / rename-copy headers.
    /// </summary>
    public ChangeKind Kind { get; init; } = ChangeKind.Modified;

    public bool HasCounts => Additions > 0 || Deletions > 0;

    /// <summary>Last path segment — the name a file list shows in full size.</summary>
    public string FileName
    {
        get
        {
            if (string.IsNullOrEmpty(Path)) return Path;
            var trimmed = Path.TrimEnd('/');
            var index = trimmed.LastIndexOf('/');
            return index >= 0 ? trimmed[(index + 1)..] : trimmed;
        }
    }

    /// <summary>Everything before the last segment, or empty for a file at the repository root.</summary>
    public string DirectoryPath
    {
        get
        {
            var index = Path.LastIndexOf('/');
            return index > 0 ? Path[..index] : string.Empty;
        }
    }

    public string StatusLetter => Kind switch
    {
        ChangeKind.Added => "A",
        ChangeKind.Deleted => "D",
        ChangeKind.Renamed => "R",
        ChangeKind.Copied => "C",
        ChangeKind.TypeChanged => "T",
        _ => "M"
    };

    public string StatusText => Kind switch
    {
        ChangeKind.Added => "Added",
        ChangeKind.Deleted => "Deleted",
        ChangeKind.Renamed => "Renamed",
        ChangeKind.Copied => "Copied",
        ChangeKind.TypeChanged => "Type changed",
        _ => "Modified"
    };
}

/// <summary>
/// One node of the changed-files tree shown for a commit: either a folder (aggregating the
/// files beneath it) or a single changed file. <see cref="IsExpanded"/>/<see cref="IsSelected"/>
/// are bound two-way to the TreeViewItem so the view model can expand and select by path.
/// </summary>
public sealed class CommitFileTreeNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isSelected;

    /// <summary>Folder segment or file name shown on the row.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Full repo-relative path (folder prefix for folders, file path for files).</summary>
    public string FullPath { get; init; } = string.Empty;

    public bool IsFolder { get; init; }

    /// <summary>The changed file behind a leaf node; null for folders.</summary>
    public DiffFileSection? File { get; init; }

    public ObservableCollection<CommitFileTreeNode> Children { get; } = new();

    /// <summary>Changed files at or below this node (filled in by the tree builder).</summary>
    public int FileCount { get; internal set; }

    public int Additions { get; internal set; }

    public int Deletions { get; internal set; }

    public string? AdditionsText => Additions > 0 ? $"+{Additions}" : null;

    public string? DeletionsText => Deletions > 0 ? $"−{Deletions}" : null;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetField(ref _isExpanded, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// One visual row of a side-by-side diff: the old line on the left and the new line on the right.
/// Headers and meta lines do not belong to either side and span the whole row instead.
/// </summary>
public sealed class DiffSideBySideRow
{
    public DiffLine? Left { get; init; }
    public DiffLine? Right { get; init; }
    public DiffLine? Spanning { get; init; }

    public bool IsSpanning => Spanning is not null;

    public string LeftNumber => Left?.OldLineNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    public string RightNumber => Right?.NewLineNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    public string LeftText => Left?.Text ?? string.Empty;
    public string RightText => Right?.Text ?? string.Empty;
    public DiffLineKind LeftKind => Left?.Kind ?? DiffLineKind.Context;
    public DiffLineKind RightKind => Right?.Kind ?? DiffLineKind.Context;
    public string SpanningText => Spanning?.Text ?? string.Empty;
    public DiffLineKind SpanningKind => Spanning?.Kind ?? DiffLineKind.Meta;
}

public sealed class DiffDocument
{
    public static DiffDocument Empty { get; } = new();

    public string RawText { get; init; } = string.Empty;
    public IReadOnlyList<DiffLine> Lines { get; init; } = Array.Empty<DiffLine>();
    public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

    /// <summary>Per-file slices of <see cref="Lines"/>, in diff order.</summary>
    public IReadOnlyList<DiffFileSection> FileSections { get; init; } = Array.Empty<DiffFileSection>();

    public int Additions { get; init; }
    public int Deletions { get; init; }

    public bool HasContent => Lines.Count > 0;
}

/// <summary>Options that shape how a diff is generated. The raw text is never altered for staging.</summary>
public sealed record DiffOptions
{
    /// <summary>Unchanged context lines around each change in a normal review diff (<c>git -U3</c>).</summary>
    public const int DefaultContextLines = 3;

    /// <summary>Hard cap for <see cref="ContextLines"/>, so a stray value cannot ask git for unbounded output.</summary>
    public const int MaxContextLines = 9999;

    public static DiffOptions Default { get; } = new();

    /// <summary>Passes <c>-w</c> to git so whitespace-only edits are omitted from the review.</summary>
    public bool IgnoreWhitespace { get; init; }

    /// <summary>
    /// Unchanged context lines to ask git for (<c>-U&lt;n&gt;</c>). Values outside
    /// 0..<see cref="MaxContextLines"/> are clamped by the service (see <see cref="ClampContextLines"/>).
    /// A non-default value is a review-only expansion: hunk patch text built from such a diff must
    /// not be applied, which is why the view model disables hunk actions while expanded.
    /// </summary>
    public int ContextLines { get; init; } = DefaultContextLines;

    /// <summary>Clamps a requested context size into the supported 0..<see cref="MaxContextLines"/> range.</summary>
    public static int ClampContextLines(int contextLines) =>
        Math.Clamp(contextLines, 0, MaxContextLines);
}

/// <summary>
/// One side (before or after) of an image/binary diff preview. <see cref="Bytes"/> is empty when
/// the side did not exist or was too large to preview (<see cref="IsTooLarge"/>); <see cref="SizeBytes"/>
/// always reports the real size when it is known. The format is detected from magic bytes, never
/// from the file extension, and <see cref="Width"/>/<see cref="Height"/> stay 0 when undecodable.
/// </summary>
public sealed class DiffImageSide
{
    public byte[] Bytes { get; init; } = Array.Empty<byte>();

    /// <summary>Detected format name ("PNG", "JPEG", …), or "Unknown" when the magic bytes match nothing.</summary>
    public string Format { get; init; } = "Unknown";

    public int Width { get; init; }
    public int Height { get; init; }
    public long SizeBytes { get; init; }

    /// <summary>True when the payload passed the preview size cap and no bytes were kept.</summary>
    public bool IsTooLarge { get; init; }

    public bool HasDimensions => Width > 0 && Height > 0;

    public bool IsImage => !string.Equals(Format, "Unknown", StringComparison.Ordinal) && Bytes.Length > 0;

    public string DimensionsText => HasDimensions ? $"{Width} × {Height}" : string.Empty;

    public string SizeText => SizeBytes switch
    {
        < 1024 => $"{SizeBytes} B",
        < 1024 * 1024 => $"{SizeBytes / 1024.0:0.#} KB",
        _ => $"{SizeBytes / (1024.0 * 1024.0):0.#} MB"
    };

    /// <summary>Caption for the preview pane: "PNG · 800 × 600 · 412 KB" (parts dropped when unknown).</summary>
    public string Caption
    {
        get
        {
            var parts = new List<string>();
            if (!string.Equals(Format, "Unknown", StringComparison.Ordinal)) parts.Add(Format);
            if (HasDimensions) parts.Add(DimensionsText);
            parts.Add(SizeText);
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// The before/after payloads of one binary file change, for the image preview in the diff pane.
/// A null side means that version of the file did not exist (added/deleted file). <see cref="Message"/>
/// explains previews that could not be produced (for example a side beyond the size cap).
/// </summary>
public sealed class DiffImagePair
{
    public string Path { get; init; } = string.Empty;
    public DiffImageSide? Before { get; init; }
    public DiffImageSide? After { get; init; }
    public string? Message { get; init; }

    public bool HasImage => Before?.IsImage == true || After?.IsImage == true;

    /// <summary>One-line summary for binary files that are not previewable images.</summary>
    public string BinarySummary
    {
        get
        {
            static string Describe(DiffImageSide? side, string missing) => side is null
                ? missing
                : side.IsTooLarge
                    ? $"{side.Format} · {side.SizeText} (too large to preview)"
                    : $"{side.Format} · {side.SizeText}";

            return $"Binary file · Before: {Describe(Before, "did not exist")} · After: {Describe(After, "did not exist")}";
        }
    }
}

public sealed class RepositorySnapshot
{
    public static RepositorySnapshot Empty { get; } = new();

    public RepositoryInfo Info { get; init; } = new();
    public IReadOnlyList<BranchInfo> Branches { get; init; } = Array.Empty<BranchInfo>();
    public IReadOnlyList<StashEntry> Stashes { get; init; } = Array.Empty<StashEntry>();
    public IReadOnlyList<TagInfo> Tags { get; init; } = Array.Empty<TagInfo>();
    public IReadOnlyList<ChangeEntry> Changes { get; init; } = Array.Empty<ChangeEntry>();
    public IReadOnlyList<CommitInfo> Commits { get; init; } = Array.Empty<CommitInfo>();

    /// <summary>
    /// Files Git LFS tracks in the current tree (<c>git lfs ls-files</c>), loaded once per
    /// snapshot when LFS is present on the machine. Empty when LFS is unavailable, the
    /// repository uses no LFS files, or listing failed — LFS info never fails a snapshot.
    /// Matching <see cref="ChangeEntry"/> rows carry <see cref="ChangeEntry.IsLfs"/> too.
    /// </summary>
    public IReadOnlyList<LfsFileInfo> LfsFiles { get; init; } = Array.Empty<LfsFileInfo>();
}

/// <summary>How far a reset to a commit rewinds the index and working tree.</summary>
public enum ResetMode
{
    /// <summary>Move HEAD only; the index and working tree keep their current contents.</summary>
    Soft,

    /// <summary>Move HEAD and reset the index; the working tree keeps its changes.</summary>
    Mixed,

    /// <summary>Move HEAD, reset the index and discard all working-tree changes.</summary>
    Hard
}

/// <summary>The target commit and reset mode chosen from the History context menu.</summary>
public sealed record CommitResetRequest(CommitInfo Commit, ResetMode Mode);

/// <summary>How a conflicted file should be resolved.</summary>
public enum ConflictResolution
{
    /// <summary>Keep the current branch's version.</summary>
    Ours,

    /// <summary>Keep the incoming branch's version.</summary>
    Theirs,

    /// <summary>The user resolved the file by hand; just stage it.</summary>
    MarkResolved
}

/// <summary>The three versions of a conflicted file (git stages 1/2/3) plus its working-tree text.</summary>
public sealed class ConflictVersions
{
    public string Path { get; init; } = string.Empty;

    /// <summary>Common ancestor version (stage 1); null when the file did not exist there (add/add).</summary>
    public string? BaseText { get; init; }

    /// <summary>Current-branch version (stage 2); null when "ours" deleted the file.</summary>
    public string? OursText { get; init; }

    /// <summary>Incoming-branch version (stage 3); null when "theirs" deleted the file.</summary>
    public string? TheirsText { get; init; }

    /// <summary>
    /// Text currently in the working tree (usually carrying conflict markers), normalized to
    /// LF line endings. Empty when the file does not exist on disk.
    /// </summary>
    public string WorkingText { get; init; } = string.Empty;

    /// <summary>True when the file (or a version of it) starts with a UTF-8 BOM.</summary>
    public bool HasBom { get; init; }

    /// <summary>Dominant line ending of the working file ("\\r\\n" or "\\n"), for writing results back.</summary>
    public string LineEnding { get; init; } = "\n";

    /// <summary>
    /// True when any version is binary (or too large to edit as text), so the three-way editor
    /// must not be used and the caller should fall back to an external editor.
    /// </summary>
    public bool IsBinary { get; init; }

    public bool HasBase => BaseText is not null;

    public bool HasOurs => OursText is not null;

    public bool HasTheirs => TheirsText is not null;

    public string BaseDisplay => BaseText ?? "(This file did not exist in the base version.)";

    public string OursDisplay => OursText ?? "(Ours deleted this file.)";

    public string TheirsDisplay => TheirsText ?? "(Theirs deleted this file.)";
}

/// <summary>Which side(s) of one conflict chunk to keep in the merged result.</summary>
public enum ConflictSideChoice
{
    /// <summary>Keep only the "ours" lines.</summary>
    Ours,

    /// <summary>Keep only the "theirs" lines.</summary>
    Theirs,

    /// <summary>Keep ours followed by theirs.</summary>
    Both
}

public enum ConflictChunkKind
{
    /// <summary>Lines both sides agree on, outside any conflict markers.</summary>
    Common,

    /// <summary>One conflicted hunk, delimited by conflict markers in the working file.</summary>
    Conflict
}

/// <summary>
/// One piece of a conflicted file after parsing. Common chunks carry their text in
/// <see cref="Text"/>; conflict chunks carry the three sides separately and keep the exact
/// marker block in <see cref="RawText"/> so an unresolved file can be rebuilt verbatim.
/// </summary>
public sealed class ConflictChunk
{
    public int Index { get; init; }

    public ConflictChunkKind Kind { get; init; }

    public bool IsConflict => Kind == ConflictChunkKind.Conflict;

    /// <summary>Text of a common chunk; empty for conflict chunks.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>"Ours" lines of a conflict chunk (empty for common chunks).</summary>
    public string OursText { get; init; } = string.Empty;

    /// <summary>Base lines of a diff3 conflict chunk; empty for 2-way conflicts and common chunks.</summary>
    public string BaseText { get; init; } = string.Empty;

    /// <summary>True when the chunk used the diff3 shape and recorded a base version.</summary>
    public bool HasBase { get; init; }

    /// <summary>"Theirs" lines of a conflict chunk (empty for common chunks).</summary>
    public string TheirsText { get; init; } = string.Empty;

    /// <summary>Label after <c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c> (for example "HEAD"); empty otherwise.</summary>
    public string OursLabel { get; init; } = string.Empty;

    /// <summary>Label after <c>|||||||</c>, when present.</summary>
    public string BaseLabel { get; init; } = string.Empty;

    /// <summary>Label after <c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c> (for example the incoming branch name).</summary>
    public string TheirsLabel { get; init; } = string.Empty;

    /// <summary>Exact original text of this chunk, conflict markers included.</summary>
    public string RawText { get; init; } = string.Empty;
}

/// <summary>A conflicted file split into common and conflicted chunks by <c>ConflictParser</c>.</summary>
public sealed class ConflictDocument
{
    public static ConflictDocument Empty { get; } = new();

    /// <summary>The parsed text, normalized to LF line endings.</summary>
    public string Text { get; init; } = string.Empty;

    public IReadOnlyList<ConflictChunk> Chunks { get; init; } = Array.Empty<ConflictChunk>();

    public int ConflictCount { get; init; }

    public bool HasConflicts => ConflictCount > 0;

    /// <summary>False when the markers are malformed (unterminated or missing a separator).</summary>
    public bool IsWellFormed { get; init; } = true;

    /// <summary>Why the markers could not be parsed, when <see cref="IsWellFormed"/> is false.</summary>
    public string? ParseError { get; init; }

    public IEnumerable<ConflictChunk> Conflicts => Chunks.Where(chunk => chunk.IsConflict);
}

/// <summary>
/// What the conflict editor decided. A confirmed result carries exactly one outcome: the
/// merged <see cref="Content"/> (LF-normalized), <see cref="DeleteFile"/>, or a request to
/// <see cref="OpenInExternalEditor"/> instead. Cancelling the dialog returns null instead.
/// </summary>
public sealed class ConflictDialogResult
{
    public string? Content { get; init; }
    public bool DeleteFile { get; init; }
    public bool OpenInExternalEditor { get; init; }
}

/// <summary>
/// One commit that touched a file, from <c>git log --name-status</c> for that path. Carries the
/// path the file had <em>at that commit</em>, so following a rename still shows the diff for
/// commits made before the file took its current name.
/// </summary>
public sealed class FileHistoryEntry
{
    public CommitInfo Commit { get; init; } = new();

    /// <summary>How this commit changed the file (added, modified, renamed, deleted, …).</summary>
    public ChangeKind Kind { get; init; } = ChangeKind.Unknown;

    /// <summary>Path of the file in this commit (the new name for a rename).</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Previous path when this commit renamed (or copied) the file to <see cref="Path"/>.</summary>
    public string? OldPath { get; init; }

    public string Sha => Commit.Sha;

    public string ShortSha => string.IsNullOrWhiteSpace(Commit.ShortSha)
        ? (Sha.Length <= 7 ? Sha : Sha[..7])
        : Commit.ShortSha;

    public string Author => Commit.Author;

    public string AuthorEmail => Commit.AuthorEmail;

    public DateTimeOffset Date => Commit.Date;

    public string Subject => Commit.Subject;

    public string RelativeDate => Commit.RelativeDate;

    public string DateDisplay => Commit.DateDisplay;

    public string AuthorInitials => Commit.AuthorInitials;

    public bool HasOldPath => !string.IsNullOrWhiteSpace(OldPath);

    public bool IsRename => Kind == ChangeKind.Renamed;

    public string StatusLetter => Kind switch
    {
        ChangeKind.Modified => "M",
        ChangeKind.Added => "A",
        ChangeKind.Deleted => "D",
        ChangeKind.Renamed => "R",
        ChangeKind.Copied => "C",
        ChangeKind.Conflicted => "!",
        ChangeKind.TypeChanged => "T",
        _ => "M"
    };

    public string KindText => Kind switch
    {
        ChangeKind.Modified => "Modified",
        ChangeKind.Added => "Added",
        ChangeKind.Deleted => "Deleted",
        ChangeKind.Renamed => "Renamed",
        ChangeKind.Copied => "Copied",
        ChangeKind.TypeChanged => "Type changed",
        _ => "Changed"
    };

    /// <summary>"old.txt → new.txt" for a rename; just the path otherwise.</summary>
    public string PathDisplay => HasOldPath ? $"{OldPath} → {Path}" : Path;

    public string ToolTip => $"{Subject}\n{ShortSha} · {Author} · {KindText}: {PathDisplay}";
}

/// <summary>One line of a file together with the commit that last touched it (<c>git blame</c>).</summary>
public sealed class BlameLine
{
    /// <summary>1-based line number in the blamed file.</summary>
    public int LineNumber { get; init; }

    /// <summary>File content of this line, without its line ending.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Full id of the commit that introduced this line; all zeros for uncommitted lines.</summary>
    public string Sha { get; init; } = string.Empty;

    public string ShortSha { get; init; } = string.Empty;

    public string Author { get; init; } = string.Empty;

    public string AuthorEmail { get; init; } = string.Empty;

    /// <summary>Author date of the blamed commit.</summary>
    public DateTimeOffset Date { get; init; }

    /// <summary>Subject of the blamed commit.</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>
    /// True for the first line of each run of lines from the same commit, so the UI can show the
    /// gutter attribution once per group instead of repeating it on every line.
    /// </summary>
    public bool IsFirstInGroup { get; internal set; }

    /// <summary>True for lines only present in the working tree (git reports the zero SHA).</summary>
    public bool IsUncommitted =>
        Sha.Length > 0 && Sha.All(static c => c == '0');

    public string DisplaySha => string.IsNullOrWhiteSpace(ShortSha)
        ? (Sha.Length <= 7 ? Sha : Sha[..7])
        : ShortSha;

    public string DateDisplay => Date == default
        ? string.Empty
        : Date.ToLocalTime().ToString("MMM d, yyyy · HH:mm", CultureInfo.InvariantCulture);

    public string ShortDateDisplay => Date == default
        ? string.Empty
        : Date.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.InvariantCulture);

    public string ToolTip
    {
        get
        {
            var heading = IsUncommitted
                ? "Not committed yet (working tree)"
                : $"{DisplaySha} · {Author} · {DateDisplay}".Trim(' ', '·');
            return string.IsNullOrWhiteSpace(Summary) ? heading : $"{heading}\n{Summary}";
        }
    }
}

/// <summary>
/// The result of blaming one file. When blame is unavailable (binary file, too large, untracked
/// or missing) <see cref="Lines"/> is empty and <see cref="Message"/> explains why in plain
/// language; <see cref="IsTruncated"/> marks a successful blame capped for display.
/// </summary>
public sealed class BlameDocument
{
    public static BlameDocument Empty { get; } = new();

    public IReadOnlyList<BlameLine> Lines { get; init; } = Array.Empty<BlameLine>();

    /// <summary>Why blame could not be produced, when <see cref="Lines"/> is empty.</summary>
    public string? Message { get; init; }

    /// <summary>True when the file has more lines than were returned (the cap was hit).</summary>
    public bool IsTruncated { get; init; }

    public bool HasBlame => Lines.Count > 0;
}

public sealed class GitOperationResult
{
    public bool Success { get; init; }
    public string Output { get; init; } = string.Empty;
    public string Error { get; init; } = string.Empty;

    public string Message => Success
        ? Output
        : string.IsNullOrWhiteSpace(Error) ? "The git operation failed." : Error;

    public static GitOperationResult Ok(string output = "") => new()
    {
        Success = true,
        Output = output.Trim()
    };

    public static GitOperationResult Fail(string error) => new()
    {
        Success = false,
        Error = string.IsNullOrWhiteSpace(error) ? "The git operation failed." : error.Trim()
    };

    public static GitOperationResult From(bool success, string output, string error) =>
        success ? Ok(output) : Fail(string.IsNullOrWhiteSpace(error) ? output : error);
}

public sealed class NewBranchRequest
{
    public string Name { get; init; } = string.Empty;
    public string StartPoint { get; init; } = "HEAD";
    public bool Checkout { get; init; } = true;
}

/// <summary>How a branch is merged into the current branch.</summary>
public enum MergeMode
{
    /// <summary>Create a merge commit (or fast-forward): <c>git merge --no-edit</c>.</summary>
    Merge,

    /// <summary>
    /// Stage the branch's changes without committing (<c>git merge --squash --no-edit</c>),
    /// so they can be reviewed and committed as one commit from the Changes tab.
    /// </summary>
    Squash,

    /// <summary>
    /// Stage the merge result without committing (<c>git merge --no-commit --no-edit</c>),
    /// keeping the merge itself resumable from the operation banner.
    /// </summary>
    NoCommit
}

/// <summary>Options for <see cref="Services.IGitService.MergeBranchAsync(string,string,MergeOptions,CancellationToken)"/>.</summary>
public sealed class MergeOptions
{
    public MergeMode Mode { get; init; } = MergeMode.Merge;

    public static MergeOptions Default => new();

    public static MergeOptions Squash() => new() { Mode = MergeMode.Squash };
}

/// <summary>What the user chose to do with a branch from the merge dialog.</summary>
public enum MergeActionKind
{
    /// <summary>Merge the source branch into the target with a merge commit.</summary>
    Merge,

    /// <summary>Squash-merge the source branch into the target's index.</summary>
    Squash,

    /// <summary>Merge the source branch into the target without committing.</summary>
    NoCommit,

    /// <summary>
    /// Rebase the source branch onto the target instead. The source branch is checked out
    /// first and stays checked out afterwards (that is where a conflicted rebase is resolved).
    /// </summary>
    Rebase
}

/// <summary>The merge-dialog choice: the source branch, the branch it acts against, and the action.</summary>
public sealed record MergeRequest(string SourceName, string TargetName, MergeActionKind Action);

/// <summary>What an interactive rebase does with one commit.</summary>
public enum RebaseAction
{
    /// <summary>Replay the commit unchanged (<c>pick</c>).</summary>
    Pick,

    /// <summary>Replay the commit with a new message (<c>reword</c>).</summary>
    Reword,

    /// <summary>Fold the commit into the previous one, keeping both messages (<c>squash</c>).</summary>
    Squash,

    /// <summary>Fold the commit into the previous one, discarding its message (<c>fixup</c>).</summary>
    Fixup,

    /// <summary>Leave the commit out of the rewritten history (<c>drop</c>).</summary>
    Drop,

    /// <summary>
    /// Replay the commit, then stop so it can be amended by hand (<c>edit</c>); the rebase is
    /// finished from the operation banner with Continue/Abort.
    /// </summary>
    Edit
}

/// <summary>
/// One commit of an interactive-rebase plan, in todo order (oldest first — the order git
/// replays them). <see cref="Message"/> is the *prepared* message: required for
/// <see cref="RebaseAction.Reword"/>, an optional prepared combined message for
/// <see cref="RebaseAction.Squash"/>, and ignored otherwise (the service fetches the
/// original message when it needs one). <see cref="OriginalMessage"/> carries the commit's
/// current full message when the plan was loaded by the service, so the editor can prefill
/// a reword prompt without losing the body; it is never sent to git as a prepared message
/// for Pick/Edit rows.
/// </summary>
public sealed class RebaseTodoEntry
{
    /// <summary>Full id of the commit to replay.</summary>
    public string Sha { get; init; } = string.Empty;

    /// <summary>Abbreviated commit id as reported by git.</summary>
    public string ShortSha { get; init; } = string.Empty;

    /// <summary>Commit subject (first line of the message).</summary>
    public string Subject { get; init; } = string.Empty;

    /// <summary>What the rebase does with this commit.</summary>
    public RebaseAction Action { get; set; } = RebaseAction.Pick;

    /// <summary>Prepared message for Reword (required) or Squash (optional override); null otherwise.</summary>
    public string? Message { get; set; }

    /// <summary>The commit's current full message when known; empty when not fetched.</summary>
    public string OriginalMessage { get; init; } = string.Empty;

    /// <summary>Short id for display, falling back to the start of the full id.</summary>
    public string DisplaySha =>
        string.IsNullOrWhiteSpace(ShortSha)
            ? (Sha.Length <= 7 ? Sha : Sha[..7])
            : ShortSha;

    /// <summary>
    /// Validates a plan the way git's sequencer would, before anything runs. Returns a
    /// user-facing error, or null when the plan is runnable: at least one commit must be
    /// kept (Pick/Reword/Edit), and a Squash/Fixup needs an earlier kept commit to fold
    /// into (dropping every earlier commit does not count). Shared by the rebase dialog
    /// (live hints) and the git service (the authoritative check).
    /// </summary>
    public static string? ValidatePlan(IReadOnlyList<RebaseTodoEntry>? entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return "The rebase plan is empty.";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasKeptCommit = false;

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Sha))
            {
                return "One of the commits in the plan is missing its commit id.";
            }

            if (!seen.Add(entry.Sha.Trim()))
            {
                return $"Commit {entry.DisplaySha} appears twice in the plan. "
                    + "Each commit can be replayed only once.";
            }

            switch (entry.Action)
            {
                case RebaseAction.Pick:
                case RebaseAction.Edit:
                    hasKeptCommit = true;
                    break;
                case RebaseAction.Reword:
                    if (string.IsNullOrWhiteSpace(entry.Message))
                    {
                        return $"Commit {entry.DisplaySha} is marked Reword but has no new message. "
                            + "Choose a message for it, or mark it Pick.";
                    }

                    hasKeptCommit = true;
                    break;
                case RebaseAction.Squash:
                case RebaseAction.Fixup:
                    if (!hasKeptCommit)
                    {
                        return $"Commit {entry.DisplaySha} is marked "
                            + (entry.Action == RebaseAction.Squash ? "Squash" : "Fixup")
                            + ", but there is no earlier kept commit to combine it into. "
                            + "Mark an earlier commit Pick, Reword or Edit first.";
                    }

                    break;
                case RebaseAction.Drop:
                    break;
                default:
                    return "One of the commits in the plan has an unsupported action.";
            }
        }

        return hasKeptCommit
            ? null
            : "Every commit is marked Drop, so nothing would be left. "
              + "Keep at least one commit (Pick, Reword or Edit).";
    }
}

/// <summary>
/// Everything the interactive-rebase editor needs for one run: the base commit the range
/// replays after (<c>base..HEAD</c>, oldest first), the branch being rewritten, and the
/// public-history warning data (how many of those commits are already on the upstream).
/// <see cref="Error"/> is set when a rebase cannot start at all (detached HEAD, dirty
/// tracked tree, a merge commit or an operation already in progress, …), so the caller can
/// explain and stop instead of opening the editor.
/// </summary>
public sealed class RebasePlan
{
    /// <summary>Full id of the base commit; the rebase replays <c>BaseSha..HEAD</c>.</summary>
    public string BaseSha { get; init; } = string.Empty;

    /// <summary>Abbreviated base commit id.</summary>
    public string BaseShortSha { get; init; } = string.Empty;

    /// <summary>Base commit subject, for the dialog summary.</summary>
    public string BaseSubject { get; init; } = string.Empty;

    /// <summary>Branch checked out and rewritten by the rebase.</summary>
    public string BranchName { get; init; } = string.Empty;

    /// <summary>The commits after the base, oldest first, each with <see cref="RebaseAction.Pick"/>.</summary>
    public IReadOnlyList<RebaseTodoEntry> Entries { get; init; } = Array.Empty<RebaseTodoEntry>();

    /// <summary>Upstream of the branch (<c>origin/main</c>), or null when none is configured.</summary>
    public string? Upstream { get; init; }

    /// <summary>
    /// How many commits in the range are already on the upstream. Rewriting those needs a
    /// force push afterwards; the dialog warns but does not block.
    /// </summary>
    public int PublishedCommitCount { get; init; }

    /// <summary>Why no rebase can start, or null when the plan is runnable.</summary>
    public string? Error { get; init; }

    public bool CanRebase => Error is null && Entries.Count > 0;

    /// <summary>
    /// Warning shown in the editor when some rewritten commits are already published;
    /// empty when all of them are local-only (or there is no upstream).
    /// </summary>
    public string PublishedWarningText =>
        PublishedCommitCount <= 0 || Upstream is null
            ? string.Empty
            : $"{PublishedCommitCount} of these {(Entries.Count == 1 ? "commit is" : "commits are")} "
              + $"already on {Upstream}. Rewriting them will need a force push afterwards.";
}

/// <summary>
/// One linked worktree of a repository (<c>git worktree list --porcelain</c>): a folder on disk
/// sharing this repository's history, with its own HEAD and index. The first record git reports
/// is the main worktree (<see cref="IsMain"/>); a bare repository's entry carries no HEAD or
/// branch. A branch can be checked out in only one worktree at a time — git enforces that.
/// </summary>
public sealed class WorktreeInfo
{
    /// <summary>Folder of the worktree, exactly as git reports it (forward slashes on Windows).</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Commit the worktree's HEAD points at; null for a bare entry or an unborn branch.</summary>
    public string? HeadSha { get; init; }

    /// <summary>Short branch name checked out here (<c>refs/heads/…</c> stripped); null when detached or bare.</summary>
    public string? Branch { get; init; }

    /// <summary>True for the repository's main worktree (the first porcelain record).</summary>
    public bool IsMain { get; init; }

    /// <summary>True when the worktree is locked against removal (for example a mounted drive).</summary>
    public bool IsLocked { get; init; }

    /// <summary>Reason given to <c>git worktree lock --reason</c>, when recorded.</summary>
    public string? LockReason { get; init; }

    /// <summary>True when git considers the registration stale (the folder is gone); prune clears it.</summary>
    public bool IsPrunable { get; init; }

    /// <summary>Why git would prune this entry, when it reports one.</summary>
    public string? PruneReason { get; init; }

    /// <summary>True when HEAD is detached here (no branch checked out).</summary>
    public bool IsDetached { get; init; }

    /// <summary>True for the bare-repository entry, which has no working tree to open.</summary>
    public bool IsBare { get; init; }

    /// <summary>Last path segment of <see cref="Path"/>, for display as the row title.</summary>
    public string FolderName
    {
        get
        {
            var trimmed = Path.TrimEnd('/', '\\');
            var index = trimmed.LastIndexOfAny(new[] { '/', '\\' });
            return index >= 0 && index < trimmed.Length - 1 ? trimmed[(index + 1)..] : trimmed;
        }
    }

    public string? ShortSha => string.IsNullOrEmpty(HeadSha)
        ? null
        : HeadSha.Length <= 7 ? HeadSha : HeadSha[..7];

    /// <summary>Branch to show in the row: the branch name, or what is checked out instead.</summary>
    public string BranchDisplay => Branch
        ?? (IsBare ? "(bare)" : IsDetached ? "(detached HEAD)" : "(no branch)");

    public bool ShowLockedPill => IsLocked;

    public bool ShowPrunablePill => IsPrunable;

    /// <summary>True when the folder can be opened as a repository tab.</summary>
    public bool CanOpen => !IsBare && !IsPrunable && !string.IsNullOrEmpty(Path);

    /// <summary>True when git would let this entry be removed (not main, bare or already gone).</summary>
    public bool CanRemove => !IsMain && !IsBare && !IsPrunable;

    public string ToolTip
    {
        get
        {
            var lines = new List<string> { Path, $"Branch: {BranchDisplay}" };
            if (!string.IsNullOrEmpty(HeadSha)) lines.Add($"HEAD: {HeadSha}");
            if (IsMain) lines.Add("Main worktree");
            if (IsLocked)
            {
                lines.Add(string.IsNullOrWhiteSpace(LockReason) ? "Locked" : $"Locked: {LockReason}");
            }

            if (IsPrunable)
            {
                lines.Add(string.IsNullOrWhiteSpace(PruneReason)
                    ? "Prunable (the folder no longer exists)"
                    : $"Prunable: {PruneReason}");
            }

            return string.Join("\n", lines);
        }
    }
}

/// <summary>What the user chose to do with a worktree from the worktrees dialog.</summary>
public enum WorktreeActionKind
{
    /// <summary>Open the worktree folder as a repository tab.</summary>
    Open,

    /// <summary>Remove the selected linked worktree (confirmation happens in the view model).</summary>
    Remove,

    /// <summary>Clear stale worktree registrations whose folders are gone.</summary>
    Prune,

    /// <summary>Create a new worktree at <see cref="WorktreeActionRequest.Path"/>.</summary>
    Add
}

/// <summary>
/// The worktrees-dialog choice. <see cref="Worktree"/> carries the row for Open/Remove; the Add
/// fields carry the entered folder, the branch to check out there, whether that branch is new
/// (<c>git worktree add -b</c>) and, for a new branch, where to start it from.
/// </summary>
public sealed class WorktreeActionRequest
{
    public WorktreeActionKind Action { get; init; }

    /// <summary>The worktree the action applies to (Open/Remove only).</summary>
    public WorktreeInfo? Worktree { get; init; }

    /// <summary>Folder for the new worktree (Add only).</summary>
    public string? Path { get; init; }

    /// <summary>Branch to check out in the new worktree (Add only).</summary>
    public string? BranchName { get; init; }

    /// <summary>True to create <see cref="BranchName"/> (at <see cref="StartPoint"/>); false to check out the existing branch.</summary>
    public bool CreateBranch { get; init; }

    /// <summary>Branch, tag, remote or commit a new branch starts from (Add with <see cref="CreateBranch"/> only).</summary>
    public string? StartPoint { get; init; }
}

/// <summary>
/// How a submodule's checked-out commit compares to the commit the superproject recorded,
/// from the prefix of <c>git submodule status</c>: <c>-</c> not initialized, <c> </c> in sync,
/// <c>+</c> checked out at a different commit, <c>U</c> has unresolved conflicts.
/// </summary>
public enum SubmoduleState
{
    /// <summary>Not initialized/cloned yet (<c>-</c> prefix); Update clones it at the recorded commit.</summary>
    Uninitialized,

    /// <summary>Initialized and at the recorded commit (<c> </c> prefix).</summary>
    Initialized,

    /// <summary>Initialized but checked out at a different commit than recorded (<c>+</c> prefix).</summary>
    OutOfDate,

    /// <summary>The submodule has merge conflicts (<c>U</c> prefix).</summary>
    Conflicted
}

/// <summary>
/// One submodule of a repository (<c>git submodule status --recursive</c> joined with the
/// top-level <c>.gitmodules</c> for name/URL). <see cref="Path"/> is relative to the
/// superproject root (nested submodules keep their full path, e.g. <c>libs/mid/deps/inner</c>);
/// nested entries have no URL because only the top-level <c>.gitmodules</c> is read.
/// <see cref="HeadSha"/> is the commit git reports for the row: the checked-out commit when
/// initialized, the recorded commit when not yet initialized.
/// </summary>
public sealed class SubmoduleInfo
{
    /// <summary>Submodule name from <c>.gitmodules</c>; falls back to <see cref="Path"/> for nested submodules.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Folder of the submodule relative to the superproject root (forward slashes).</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Clone URL from <c>.gitmodules</c>, or null for nested submodules and missing entries.</summary>
    public string? Url { get; init; }

    /// <summary>Commit git reports on the status row; null when git reported none.</summary>
    public string? HeadSha { get; init; }

    public SubmoduleState State { get; init; } = SubmoduleState.Uninitialized;

    /// <summary>
    /// The parenthesised describe text git appends for initialized submodules (for example
    /// <c>heads/main</c> or <c>v1.2-3-gabc1234</c>), or null when git reported none.
    /// </summary>
    public string? Describe { get; init; }

    public bool IsInitialized => State == SubmoduleState.Initialized;

    /// <summary>True when running <c>submodule update</c> would change something on disk.</summary>
    public bool NeedsUpdate => State is SubmoduleState.Uninitialized or SubmoduleState.OutOfDate;

    /// <summary>True when the submodule folder exists on disk and can be opened as a tab.</summary>
    public bool CanOpen => State != SubmoduleState.Uninitialized && !string.IsNullOrEmpty(Path);

    public string? ShortSha => string.IsNullOrEmpty(HeadSha)
        ? null
        : HeadSha.Length <= 7 ? HeadSha : HeadSha[..7];

    /// <summary>Last path segment of <see cref="Path"/>, for display as the row title.</summary>
    public string FolderName
    {
        get
        {
            var trimmed = Path.TrimEnd('/', '\\');
            var index = trimmed.LastIndexOfAny(new[] { '/', '\\' });
            return index >= 0 && index < trimmed.Length - 1 ? trimmed[(index + 1)..] : trimmed;
        }
    }

    public string StateText => State switch
    {
        SubmoduleState.Uninitialized => "Not initialized",
        SubmoduleState.OutOfDate => "Out of date",
        SubmoduleState.Conflicted => "Conflicted",
        _ => "Initialized"
    };

    /// <summary>Hint under the path: the describe text when git gave one, else the short commit id.</summary>
    public string DetailText => !string.IsNullOrWhiteSpace(Describe)
        ? Describe!
        : ShortSha ?? string.Empty;

    public string ToolTip
    {
        get
        {
            var lines = new List<string> { Path, $"State: {StateText}" };
            if (!string.IsNullOrWhiteSpace(Url)) lines.Add(Url!);
            if (!string.IsNullOrEmpty(HeadSha)) lines.Add($"Commit: {HeadSha}");
            if (!string.IsNullOrWhiteSpace(Describe)) lines.Add(Describe!);
            if (!string.Equals(Name, Path, StringComparison.Ordinal))
            {
                lines.Add($"Name: {Name}");
            }

            return string.Join("\n", lines);
        }
    }
}

/// <summary>What the user chose to do with a submodule from the submodules dialog.</summary>
public enum SubmoduleActionKind
{
    /// <summary>Clone/update the selected submodule at the recorded commit.</summary>
    Update,

    /// <summary>Clone/update every submodule (recursively).</summary>
    UpdateAll,

    /// <summary>Open the selected submodule folder as a repository tab.</summary>
    Open
}

/// <summary>The submodules-dialog choice. <see cref="Submodule"/> carries the row for Update/Open.</summary>
public sealed class SubmoduleActionRequest
{
    public SubmoduleActionKind Action { get; init; }

    /// <summary>The submodule the action applies to (Update/Open only; null for UpdateAll).</summary>
    public SubmoduleInfo? Submodule { get; init; }
}

/// <summary>
/// One file Git LFS tracks in the current tree (<c>git lfs ls-files --json</c>): the real
/// content lives in LFS storage and the repository holds a small pointer file instead.
/// </summary>
public sealed class LfsFileInfo
{
    /// <summary>Path relative to the repository root (forward slashes).</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Content hash of the LFS object (<c>oid</c>; sha256 on current Git LFS).</summary>
    public string Oid { get; init; } = string.Empty;

    /// <summary>Size of the real file content in bytes (0 when git did not report one).</summary>
    public long SizeBytes { get; init; }

    /// <summary>True when the LFS object is already present in the local store.</summary>
    public bool IsDownloaded { get; init; }

    /// <summary>True when the working-tree file is checked out (real content or pointer, per smudge).</summary>
    public bool IsCheckedOut { get; init; }

    public string ShortOid => Oid.Length <= 12 ? Oid : Oid[..12];

    public string SizeText => LfsSize.Format(SizeBytes);

    public string ToolTip
    {
        get
        {
            var lines = new List<string> { Path, "Tracked by Git LFS" };
            if (SizeBytes > 0) lines.Add($"Object size: {SizeText}");
            if (!string.IsNullOrEmpty(Oid)) lines.Add($"sha256:{Oid}");
            lines.Add(IsDownloaded ? "Object is downloaded" : "Object is not downloaded yet");
            return string.Join("\n", lines);
        }
    }
}

/// <summary>
/// The salient fields of a Git LFS pointer file (<c>version …/oid sha256:…/size N</c>), parsed
/// from file content or from a diff of pointer files. Either field may be missing when the
/// source text was partial (for example a diff that only changed the size line).
/// </summary>
public sealed class LfsPointer
{
    /// <summary>Content hash from the <c>oid</c> line (without the <c>sha256:</c> prefix); empty when absent.</summary>
    public string Oid { get; init; } = string.Empty;

    /// <summary>Real content size from the <c>size</c> line, or null when no size line was seen.</summary>
    public long? SizeBytes { get; init; }

    public bool HasOid => !string.IsNullOrEmpty(Oid);

    public bool HasSize => SizeBytes is > 0;

    public string ShortOid => Oid.Length <= 12 ? Oid : Oid[..12];

    public string SizeText => SizeBytes is { } size ? LfsSize.Format(size) : string.Empty;
}

/// <summary>Shared human-readable byte sizes for LFS objects and pointers.</summary>
internal static class LfsSize
{
    public static string Format(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.#} GB"
    };
}
