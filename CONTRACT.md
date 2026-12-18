# GitCraft — Shared Build Contract (read fully before coding)

This file is the single source of truth for the parallel build. Three subagents work in the same
`C:\Repos\GitCraft` tree at the same time, on **disjoint files**. Do not edit files you do not own.
Do **not** run `dotnet build`, `dotnet run`, or `dotnet test` against `GitCraft.sln` while other agents are
working (the lead integrates and builds afterwards). You may compile-check pure C# in a scratch project
under `%TEMP%` if you copy only your files plus `Models/` and the interfaces.

Target: **.NET 10 / WPF / C# latest / nullable enabled / no NuGet packages**. Windows only.
Root namespace: `GitCraft`. Use file-scoped namespaces. Keep code clean, commented where non-obvious, and
production quality (async/await, cancellation, no blocking UI thread).

---

## 1. File ownership

| Owner | Files |
|---|---|
| **core-git** | `src/GitCraft/Services/GitCommandRunner.cs`, `src/GitCraft/Services/GitService.cs`, `src/GitCraft/Services/DiffParser.cs` |
| **design** | `src/GitCraft/Themes/Tokens.xaml`, `src/GitCraft/Themes/Theme.*.xaml`, `src/GitCraft/Themes/Controls.xaml`, `src/GitCraft/Assets/GitCraft.ico`, `src/GitCraft/Assets/GitCraft-64.png`, `src/GitCraft/Assets/GitCraft-256.png`, `tools/make-icon.ps1` |
| **app-ui** | `src/GitCraft/MainWindow.xaml`, `src/GitCraft/MainWindow.xaml.cs`, `src/GitCraft/ViewModels/*`, `src/GitCraft/Services/DialogService.cs`, `src/GitCraft/Services/RecentRepositoriesStore.cs`, `src/GitCraft/Themes/Converters.xaml`, `src/GitCraft/Views/*` |
| **lead (already written)** | `GitCraft.sln`, `src/GitCraft/GitCraft.csproj`, `App.xaml(.cs)`, `app.manifest`, `Models/*`, `Services/IGitService.cs`, `Services/IDialogService.cs`, `PLAN.md`, `CONTRACT.md` |

If you believe a shared file needs a change, do **not** edit it — describe the need in your final message.

---

## 2. Data models (already implemented in `Models/GitModels.cs`)

Read the file; do not change it. Summary:

- `RepositoryInfo`: `RootPath`, `Name`, `CurrentBranch`, `HeadSha`, `Upstream?`, `Ahead`, `Behind`,
  `IsDetached`, `Remotes`.
- `ChangeKind`: `Modified, Added, Deleted, Renamed, Copied, Untracked, Conflicted, TypeChanged, Unknown`.
- `ChangeEntry`: `Path`, `OriginalPath?`, `IndexStatus`, `WorkTreeStatus`, `IsStaged`, `IsUnstaged`,
  `IsConflicted`, `IsUntracked`, `Kind`, computed `FileName`, `DirectoryPath`, `StatusText`,
  `StatusDescription`, `StatusLetter`.
- `BranchInfo`: `Name`, `FullName`, `ShortSha`, `IsRemote`, `IsCurrent`, `IsHead`, `Upstream?`, `RemoteName?`,
  `IsUpstreamGone`, `IsMergedIntoCurrent` (local branches only; the current branch reports true),
  `Ahead`/`Behind` against the branch's upstream (locals only, gone upstreams stay 0/0), plus the
  display helpers `HasAheadBehind`, `AheadBehindText` ("↑2 ↓1") and `ShowMergedPill`
  (merged, local and not current). `MergeMode { Merge, Squash, NoCommit }` + `MergeOptions { Mode }`
  for the merge overload, and `MergeRequest(SourceName, TargetName, MergeActionKind)` for the merge
  dialog (`MergeActionKind` adds `Rebase`).
- `CommitInfo`: `Sha`, `ShortSha`, `Author`, `AuthorEmail`, `Date`, `Subject`, `Body` (the full
  message as git's `%B` reports it — subject line first, then body and trailers verbatim apart from
  CRLF-to-LF normalization; empty when the commit was built without fetching one), `RefsRaw`, `Parents`,
  `Graph` (precomputed swimlane row: `Lane`, `LaneCount`, `ColorIndex`, `Incoming`/`Outgoing`/`PassThrough`
  `GraphLine`s), `ContainingBranches` (local branches whose history includes it), computed `IsMerge`, `Refs`,
  `BranchChips` (containing branches not already shown as a ref), `HasBranchChips`, `RelativeDate`,
  `DateDisplay`, `AuthorInitials`, plus `BodyOnly` (the body with the subject line removed, for display
  under the subject), `HasBody` and `FullMessage` (Body when present, else the subject).
- `HistoryQuery`: how a History list is fetched — `MaxCount` (clamped by `ClampMaxCount` into
  1..2000, non-positive meaning the default page of 200), `IncludeRemoteBranches`, the client-side
  `Text` (carried for callers; the service deliberately does not pass it to git), and the server-side
  `Author`/`Path`/`Since`/`Until` filters (`HasServerFilters`), plus the paging constants
  `DefaultMaxCount`/`PageSize`/`MaxMaxCount` and `NextMaxCount(current)` (+200, capped).
- `DiffLineKind`: `Meta, FileHeader, HunkHeader, Addition, Deletion, Context, NoNewline`.
- `DiffSegment`: `Text`, `Changed` (readonly record struct used for intra-line highlights).
- `DiffLine`: `Text` (content without the `+`/`-` marker), `Kind`, `OldLineNumber?`, `NewLineNumber?`,
  `RawText` (original patch line), `Segments` (word-level highlight runs, empty when none), `Hunk`,
  computed `Marker` (`+`, `-`, ` `, `\`), computed `HasOldLine`, `HasNewLine`.
- `DiffOptions`: `IgnoreWhitespace` — passed to `GetChangeDiffAsync` / `GetCommitDiffAsync` so review
  diffs can omit whitespace-only edits; hunk staging still uses the raw patch text. Plus
  `ContextLines` (default 3, clamped 0..9999 by `ClampContextLines`): the `git -U<n>` context for
  expanded review diffs; hunk actions are disabled while it is non-default.
- `DiffHunk`: `Index`, `Header`, `Lines`, `RawLines`, `FileHeaderLines`, computed `HasPatch`.
- `DiffFileSection`: `Path`, `OldPath` (the `---` side's path when a rename/copy used another name,
  else null), `Lines`, `Hunks`, `Additions`, `Deletions`, `Kind` (added/modified/deleted/renamed/
  copied/type-changed, read from the section's mode and rename/copy headers), computed `HasCounts`,
  `FileName`, `DirectoryPath`, `StatusLetter`, `StatusText`.
- `CommitFileTreeNode`: one folder-or-file node of a commit's changed-files tree — `Name`, `FullPath`,
  `IsFolder`, `File` (the leaf's `DiffFileSection`, null for folders), `Children`, subtree `FileCount`/
  `Additions`/`Deletions`, two-way-bound `IsExpanded`/`IsSelected` (INotifyPropertyChanged). Built by
  `CommitFileTreeBuilder.Build(sections, expandedFolderPaths, selectedPath)` (folders first, then
  alphabetical; ancestors of the selected file start expanded and its leaf selected).
- `DiffImageSide` / `DiffImagePair`: one binary side (`Bytes`, magic-detected `Format`, `Width`/
  `Height` when decodable, `SizeBytes`, `IsTooLarge`, computed `IsImage`/`Caption`) and the
  before/after pair (`Before`/`After` null when that version did not exist, `HasImage`,
  `BinarySummary`, `Message` for oversized sides). Pure data — bitmap decoding stays in the VM.
- `DiffDocument`: `RawText`, `Lines`, `Files`, `FileSections` (per-file slices), `Additions`, `Deletions`,
  `HasContent`, static `Empty`.
- `StashEntry`: `Index`, `RefName`, `Message`, `Branch`, `TipSha`, computed `DisplayMessage`, `BranchDisplay`.
- `ConflictResolution`: `Ours`, `Theirs`, `MarkResolved`.
- `RepositorySnapshot`: `Info`, `Branches`, `Stashes`, `Changes`, `Commits`, `LfsFiles` (files Git LFS
  tracks in the current tree, loaded per snapshot only when LFS answers; empty otherwise — and
  `ChangeEntry.IsLfs` is stamped on matching changes).
- `FileHistoryEntry`: `Commit`, `Kind` (`ChangeKind`), `Path` (the file's path at that commit),
  `OldPath?`; convenience `Sha`/`ShortSha`/`Author`/`Date`/`Subject`/`RelativeDate`/`DateDisplay`,
  `StatusLetter`, `PathDisplay` ("old → new" for renames).
- `BlameLine`: `LineNumber`, `Text`, `Sha`, `ShortSha`, `Author`, `AuthorEmail`, `Date`, `Summary`,
  `IsFirstInGroup`, `IsUncommitted`, `DateDisplay`/`ShortDateDisplay`. `BlameDocument`: `Lines`,
  `Message?` (why blame is unavailable), `IsTruncated`.
- `GitOperationResult`: `Success`, `Output`, `Error`, `Message`; statics `Ok()`, `Fail()`, `From()`.
- `WorktreeInfo`: `Path`, `HeadSha?`, `Branch?` (short name, null when detached/bare), `IsMain`,
  `IsLocked`, `LockReason?`, `IsPrunable`, `PruneReason?`, `IsDetached`, `IsBare`, plus display helpers
  (`FolderName`, `ShortSha`, `BranchDisplay`, `ShowLockedPill`/`ShowPrunablePill`, `CanOpen`/`CanRemove`,
  `ToolTip`). `WorktreeActionRequest` + `WorktreeActionKind { Open, Remove, Prune, Add }` carry the
  worktrees-dialog choice: the row for Open/Remove, and `Path`/`BranchName`/`CreateBranch`/`StartPoint`
  for Add.
- `SubmoduleInfo` + `SubmoduleState { Uninitialized, Initialized, OutOfDate, Conflicted }`: `Name`,
  `Path`, `Url?`, `HeadSha?`, `State`, `Describe?`, plus display helpers (`FolderName`, `ShortSha`,
  `StateText`, `DetailText`, `NeedsUpdate`, `CanOpen`, `ToolTip`). `SubmoduleActionRequest` +
  `SubmoduleActionKind { Update, UpdateAll, Open }` carry the submodules-dialog choice.
- `LfsFileInfo`: `Path`, `Oid`, `SizeBytes`, `IsDownloaded`, `IsCheckedOut`, plus `ShortOid`, `SizeText`,
  `ToolTip`. `LfsPointer`: `Oid`, `SizeBytes?`, `HasSize`, `ShortOid`, `SizeText` — the salient fields of
  one LFS pointer file, parsed from content or from a pointer diff by `LfsPointerParser`.
- `NewBranchRequest`: `Name`, `StartPoint`, `Checkout`.
- `RebaseAction { Pick, Reword, Squash, Fixup, Drop, Edit }` and `RebaseTodoEntry`:
  `Sha`, `ShortSha`, `Subject`, `Action` (settable), `Message` (the *prepared* message —
  required for Reword, an optional combined-message override for Squash, ignored for other
  actions), `OriginalMessage` (the commit's current full message when a plan loaded it, for
  reword prefill; never a prepared message), plus `DisplaySha` and the static
  `ValidatePlan(entries)` shared by the dialog and the service (at least one
  Pick/Reword/Edit must remain; Squash/Fixup need an earlier kept commit; duplicates and
  message-less rewords are refused). `RebasePlan`: `BaseSha`, `BaseShortSha`, `BaseSubject`,
  `BranchName`, `Entries` (oldest first), `Upstream?`, `PublishedCommitCount` (range commits
  already on the upstream), `Error?` (why no rebase can start), `CanRebase` and
  `PublishedWarningText`.

`IGitService` (in `Services/IGitService.cs`) — exact signatures are in the file; it exposes:
repository detection/info, changes, branches, stashes, commits (count-based and `HistoryQuery`
overloads, plus matching snapshot overloads; author/path/date filter server-side, `Text` stays
client-side), snapshot, change diff, commit diff,
stage/unstage (single + all, hunk stage/unstage/discard), discard (single file / all unstaged / all uncommitted),
commit, push, pull, fetch, remote management (list/add/remove/set-url/fetch/push-to), worktrees (list/add/remove/prune via `WorktreeParser`), stash save/apply/pop/drop, stash detail diff and branch-from-stash, checkout, create/delete local and remote branch, merge (plain/squash/no-commit, rebase-onto, delete-merged sweep),
conflict resolution, interactive rebase (plan loading for `base..HEAD` with the published-commit
warning data, and `StartInteractiveRebaseAsync` driving `git rebase -i` through prepared
PowerShell sequence/message editor scripts kept in `<git-dir>/gitcraft-rebase/` — see the service
bullet below), and file history (follow-renames log with `--name-status`), per-file commit diffs,
blame, file content at a commit, add-to-.gitignore (tracked files refused, duplicates skipped), submodules
(list with state/URL, update one/all) and Git LFS (session-cached availability probe, tracked-file listing
that silently degrades to empty, single-file pull).
`IGitService.Log` exposes the session `OperationLog`: `GitService` records one entry per mutating
operation (friendly name, captured command line(s), exit code, duration, message) with URL
credentials redacted on store; read-only calls are not logged. `IGitService.GitExecutablePath` carries
the Settings-configured `git.exe` (null = automatic resolution) to the runner, and `CommitAsync`'s
`sign` parameter adds `-S` using the user's configured signing key.

`IDialogService` (in `Services/IDialogService.cs`) — folder pick, new-branch dialog, confirm, message, prompt.

---

## 3. Git engine requirements (core-git)

### `GitCommandRunner.cs`
- Internal/public class that runs the `git` CLI with `ProcessStartInfo`, `UseShellExecute=false`,
  `CreateNoWindow=true`, UTF-8 stdout/stderr, `ArgumentList` (never string concatenation).
- Prefix every command with `-c core.quotepath=false -c color.ui=false -c core.pager=cat`.
- Env: `GIT_TERMINAL_PROMPT=0`, `GIT_PAGER=cat`, `GCM_INTERACTIVE=auto` (do not block on console prompts).
- Working directory supplied per call. Read stdout/stderr concurrently to avoid deadlocks.
- Per-call timeout (default 30 s, network 300 s). On timeout/cancel kill entire process tree and return a
  failed result with a clear message. Never throw for a non-zero git exit code.
- Resolve `git.exe` from PATH; if `Win32Exception`, try `%ProgramFiles%\Git\cmd\git.exe` and
  `%LocalAppData%\Programs\Git\cmd\git.exe`. A Settings-configured path (`ConfiguredExecutablePath`,
  set from `IGitService.GitExecutablePath` at startup and on every Settings change) is tried first
  when it exists and silently skipped when it does not. The ordering itself is the pure static
  `GitCommandRunner.OrderExecutableCandidates`/`ChooseExecutable` (existence injected), unit-tested
  in the smoke harness without touching PATH.
- Result type: `GitCommandResult { int ExitCode; string StdOut; string StdErr; bool TimedOut; string CommandLine; }`
  plus `bool Succeeded => ExitCode == 0`.
- Capture a combined display string (trimmed) for error surfacing.

### `DiffParser.cs`
- `public static DiffDocument Parse(string rawText)` — parse a unified diff (single or multi-file) into
  numbered `DiffLine`s; compute additions/deletions; collect file paths from `+++ ` / `diff --git` lines.
- Split the rendered lines at `diff --git` headers into `FileSections` with per-file additions/deletions;
  the section path is the new path, falling back to the old path for deletions.
- Header `@@ -a,b +c,d @@`: subsequent context increments both, addition increments new only,
  deletion increments old only, `\ No newline at end of file` is `NoNewline`.
- Classify `diff --git`, `index`, `new file mode`, `deleted file mode`, `rename from/to`,
  `similarity index`, `Binary files`, `GIT binary patch` as `Meta`/`FileHeader`.
- Strip the leading marker from `Text`; keep hunk/file header text verbatim.
- Keep each hunk's raw patch lines and the file-level header lines so one hunk can be applied with
  `git apply`; attach each `DiffLine` to its `DiffHunk`. Robust with CRLF, missing trailing newline, empty
  input. Hard cap 30 000 lines; when exceeded append a `... diff truncated ...` meta line.
- No WPF references (pure C#).

### `DiffSideBySideLayout.cs`
- `public static IReadOnlyList<DiffSideBySideRow> Build(IReadOnlyList<DiffLine> lines)` — align a parsed
  diff for the split view. Runs of deletions and additions are paired row by row (`Left`/`Right`);
  context lines fill both sides; headers and meta span the full row (`Spanning`). Flush pending changes
  before a non-hunk line so pairs never cross hunk or file boundaries.
- Pure C#, no WPF references; unit-tested from the smoke harness.

### `WorktreeParser.cs`
- `public static IReadOnlyList<WorktreeInfo> Parse(string? output)` — parse `git worktree list --porcelain`
  (see the worktree bullet under `GitService.cs`); pure C#, unit-tested from the smoke harness.

### `SubmoduleParser.cs`
- `ParseStatus(output, modulesByPath)` — parse `git submodule status --recursive` lines
  (`<prefix><sha> <path>[ (<describe>)]`; `-`/space/`+`/`U` → the four states; the path keeps its
  spaces, the describe group splits at the last " ("). `ParseGitModulesConfig(output)` — parse
  `git config --file .gitmodules --get-regexp -z` records (`key\nvalue\0`) into entries keyed by
  submodule path; plain `key value` lines are tolerated for hand-written fixtures. Pure C#,
  unit-tested from the smoke harness.

### `LfsPointerParser.cs`
- `TryParsePointer(content, out LfsPointer)`, `TryParseDiff(lines, out LfsPointer)` (the version line
  marks a pointer; oid/size prefer additions, then context, then deletions) and
  `ParseLsFilesJson(json)` (`git lfs ls-files --json`; `files: null`, malformed JSON and missing
  fields degrade to an empty list). Pure C#, unit-tested from the smoke harness.

### `GitService.cs` (implements `IGitService`)
- All operations async; pass `CancellationToken`; repo-relative paths use **forward slashes**.
- Validate input: missing folder / not a repo → `GitOperationResult.Fail` or empty collections as appropriate.
- `FindRepositoryRootAsync`: `git -C <path> rev-parse --show-toplevel`; if the user picks a file use its dir.
- `IsRepositoryAsync`: `rev-parse --is-inside-work-tree` == `true`.
- `GetChangesAsync`: `git status --porcelain=v1 -z --untracked-files=all`; parse NUL-separated records,
  including `R`/`C` original path that follows. Populate staged/unstaged/untracked/conflicted flags and
  `Kind`. Untracked shows as `IsUnstaged` + `IsUntracked`. A file can be both staged and unstaged.
  Conflicts: any `U`, or `AA`/`DD` combinations.
- `GetBranchesAsync`: `git for-each-ref refs/heads refs/remotes` with tab-separated format:
  `%(refname)%09%(refname:short)%09%(objectname:short)%09%(upstream:short)%09%(HEAD)%09%(symref)`.
  Skip symbolic remote HEAD entries. `IsCurrent` when `HEAD` column is `*`.
  Sort current first, then alphabetical. Populate `RemoteName` from the short name prefix for remotes.
  Then branch hygiene (`ApplyBranchHygieneAsync`, failures degrade to defaults): `IsMergedIntoCurrent`
  from one `git branch --merged HEAD` for locals, and per-local-branch ahead/behind from
  `git rev-list --left-right --count <upstream>...<full-ref>` run in parallel.
- `GetStashesAsync`: `git stash list --format=%gd%x09%gs%x09%H`; parse `stash@{n}`, the subject (drop the
  "WIP on <branch>: <sha> " prefix into `Branch` + `Message`), and the tip sha. Newest first.
- `StashAsync`: `git stash push --include-untracked [-m <message>]`; "No local changes to save" is a failure
  with a friendly message. `ApplyStashAsync`/`DropStashAsync`: `git stash apply|pop <ref>` / `git stash drop <ref>`;
  stash-apply conflicts are surfaced as a resolve-then-drop message. Stash refs are validated as the exact
  `stash@{n}` shape (`IsValidStashRef`); anything else never reaches the command line.
- `GetStashDiffAsync`: `git stash show --no-color -M -p --include-untracked <ref>` through `DiffParser`.
  The `--include-untracked` flag is load-bearing (fixture-verified): without it git omits files that were
  untracked when the stash was made, and shows nothing for an untracked-only stash. Loading the diff applies
  nothing; an invalid ref returns `DiffDocument.Empty`.
- `CreateBranchFromStashAsync`: validate the name with `check-ref-format --branch` and reject an existing
  branch up front, then `git stash branch <name> <ref>` (creates the branch at the stash base commit, checks
  it out, applies the stash). Fixture-verified semantics the messages must reflect: on a clean apply git
  drops the stash entry; when the apply fails the branch has already been created and checked out and the
  stash entry is kept — the failure message says both, detected by checking branch existence before/after.
- `GetCommitsAsync`: `git log -n <max> --date=iso-strict --pretty=format:%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%P%x1f%D%x1f%s%x1f%B%x1e`
  (`--no-color`, `--no-show-signature`, `--topo-order`, `--branches`, optional `--remotes`, `HEAD`).
  Logging every local branch (and, by default, every remote-tracking branch) guarantees that each
  lane's commits are present and that parents always follow their children. Remote branches matter
  because feature work often exists only there between pull requests; omitting them made merged
  histories collapse to a single straight line. `includeRemoteBranches=false` restores local-only
  logging. Parse records/fields; empty repo → empty list (don't fail). Default 200.
  The `HistoryQuery` overload adds `--author=<v>`, `--since=<ISO>`/`--until=<ISO>` (both bounds
  inclusive) and a trailing `-- <path>` (no `--follow`) before any commit is fetched, and clamps the
  count through `HistoryQuery.ClampMaxCount`; `Text` is not passed to git. Invalid values (author
  starting with `-` or containing line breaks/NUL, a path `NormalizeRepoFilePath` refuses, an
  inverted date range) return an empty list. `%B` rides in the same invocation — measured with and
  without it, the log cost the same (one process either way), so bodies stay eager instead of a lazy
  per-commit fetch. Record splitting is separator-robust: a `%x1e` only ends a record when followed
  by a full hex SHA and `%x1f` (or the end of output), and everything after the subject field is
  rejoined as the body, CRLF normalized to LF.
  Then run `CommitGraphLayout.Apply` to fill each commit's `Graph` (lane, colours, incoming/outgoing/
  pass-through segments, merge dot). Then, for each local branch
  (`for-each-ref --format=%(HEAD)%(refname:short) refs/heads`), run
  `git rev-list -n <max> <branch>` and fill `ContainingBranches` with the matching commits
  (current branch first, then alphabetical). Git has no “branch a commit was created on” field, so
  containment is the accurate thing the UI can show.
- `GetRepositoryInfoAsync`: root, folder name, current branch (`rev-parse --abbrev-ref HEAD`, `HEAD` means
  detached → current = short sha, `IsDetached=true`), upstream (`rev-parse --abbrev-ref --symbolic-full-name @{u}`),
  ahead/behind (`rev-list --left-right --count <upstream>...HEAD` → behind then ahead), remotes (`git remote`).
  Missing upstream is normal, not an error.
- `GetSnapshotAsync`: combine info + changes + branches + stashes + commits (parallel is fine; status last if
  needed to avoid index-lock races). Never throw; return a best-effort snapshot. The `HistoryQuery`
  overload takes its commits from the query, so snapshot refreshes keep the History page/filters the
  user widened to instead of snapping back to 200.
- `GetChangeDiffAsync`: `git diff --no-color -M -- <path>` for unstaged; `git diff --cached --no-color -M -- <path>`
  for staged. Untracked files: build a synthetic new-file diff (`--- /dev/null`, `+++ b/path`,
  `@@ -0,0 +1,N @@`, one `+` line per line). Read at most 2 MB / 5 000 lines; binary (NUL byte) →
  meta-only document that says it is binary. Feed through `DiffParser`.
  Review options ride along via `ApplyDiffOptions` (also used by the commit/file diff paths):
  `-w` when `IgnoreWhitespace`, and always an explicit `-U<n>` with the clamped `ContextLines`,
  so the default context never depends on the user's git config. The untracked synthetic diff
  already shows the whole file and ignores the option.
- `GetCommitDiffAsync`: `git show --no-color --format= --patch --find-renames <sha>`; for merge commits diff
  the first parent (`git diff --no-color -M <sha>^1 <sha>`). Empty/root commits handled.
- `GetImagePairAsync(root, path, beforeRev, afterRev, beforePath?, ct)`: before/after payloads of a
  binary change for the diff pane's image preview. `beforeRev` null = the file did not exist;
  `afterRev` null = the working-tree file; the exact `afterRev` `":"` = the staged index blob.
  Other revisions must be the literal `HEAD` or a 4–64 digit hex object id with an optional
  `^`/`^1`/`~1` suffix (`TryParseImageRevision`) — anything else, a path `NormalizeRepoFilePath`
  refuses, or no existing side at all returns null before git runs. Sides are read as raw bytes:
  revisions through `GitCommandRunner.RunBytesAsync` (`git show rev:path`, capped at 20 MB + 1),
  the working tree from disk (size checked before reading; oversized sides keep only a header
  sample for format/dimensions). Formats and dimensions come from `DiffImageParser` magic bytes
  (PNG/JPEG/GIF/BMP/WebP dimensions decoded; TIFF/ICO format-only), never the extension. An
  oversized side reports `IsTooLarge` with its real size (probed once via `git cat-file -s` for
  revision sides) and empty bytes; a missing side (added/deleted/root-parent) is null, not an error.
- `StageAsync`/`StageAllAsync`: `git add -A -- <paths>` / `git add -A`.
- `UnstageAsync`/`UnstageAllAsync`: if `HEAD` exists use `git restore --staged -- <paths>` / `git reset`;
  otherwise `git rm -r --cached -- <paths>` / `git rm -r --cached .`.
- `StageHunkAsync`/`UnstageHunkAsync`/`DiscardHunkAsync`: build a one-hunk patch from the `DiffHunk`
  (file header lines + hunk header + raw hunk lines) and pipe it to `git apply --whitespace=nowarn -`
  with `--cached` for stage/unstage and `--reverse` for unstage/discard. A rejected patch returns a
  friendly "refresh and try again" message.
- `DiscardAsync`: untracked → delete the file on disk (verify it is inside the repo root); otherwise
  `git restore --source=HEAD --staged --worktree -- <path>`; if that fails and the file is a staged new
  file, unstage then delete. Never discard outside the repo.
- `DiscardUnstagedAsync`: `git restore --worktree -- .` (fallback `git checkout -- .`; an unborn repo's
  "pathspec did not match" is not an error), then `git clean -f -d` to remove untracked files. Staged
  changes are kept.
- `DiscardAllAsync`: with `HEAD` `git reset --hard`, otherwise `git rm -r --cached --ignore-unmatch .`,
  then `git clean -f -d`. Leaves the working tree at the last commit.
- `CommitAsync`: message required. `git commit -m <message>` + `--amend` / `--signoff` / `-S` as requested.
  Translate common failures (missing `user.name`/`user.email`, nothing staged) into friendly messages.
- `PushAsync`: detect current branch and upstream. No upstream → `git push -u <first remote or origin> HEAD`.
  Upstream → `git push`. Timeout 5 min. On auth/network failure return a clean error plus a hint to sign in
  with Git Credential Manager.
- Remote management: `GetRemotesAsync` runs `git remote` and, per remote, `git remote get-url` plus
  `git remote get-url --push` (which falls back to the fetch URL when no separate push URL is configured)
  into `RemoteInfo { Name, Url, PushUrl }`; `RepositoryInfo.Remotes` keeps carrying just the names.
  `AddRemoteAsync` / `RemoveRemoteAsync` / `SetRemoteUrlAsync` map to `git remote add|remove|set-url`
  (`--push` when `pushOnly`). Names are validated up front (`NormalizeRemoteName`: no leading `-`, no
  whitespace) and duplicates/missing remotes fail with a friendly message before git runs; URLs reject a
  leading `-` (git parses it as an option) and line breaks, but keep inner spaces so local paths work.
  No remote-operation message ever echoes the URL — it may embed credentials — and git's own error text
  is passed through `RedactUrlCredentials` (`https://user:***@host/…`) first.
  `FetchRemoteAsync` is `git fetch --prune <name>` for one remote. `PushToRemoteAsync` is
  `git push <remote> HEAD`: fixture-verified to create/update the same-named branch on that remote
  without touching the configured upstream, and to refuse a detached HEAD like `PushAsync`.
- `AddToGitIgnoreAsync`: resolves the path with `ToRepoRelative` (an absolute path must canonicalize
  inside the root; `.`/`..` segments and `.git` internals are refused), refuses tracked files via
  `git ls-files --error-unmatch -- <path>` with a `git rm --cached` hint, then appends a root-anchored
  entry to the root `.gitignore` (created when missing): `# ! [ ] * ?` are backslash-escaped so literal
  names match, directories get a trailing `/`, a newline is guaranteed before the entry, and an existing
  UTF-8 BOM is preserved. An entry already listed under any normalized spelling (`foo.log`, `/foo.log`,
  `/build/`) succeeds without adding a duplicate.
- Operation log: every public mutating method is a thin wrapper delegating to its `XxxCoreAsync`
  body via `LogOperationAsync(name, root, run)` (hunk ops delegate to `ApplyHunkAsync`, Continue/
  Abort to `ContinueOrAbortOperationAsync`). An `AsyncLocal` scope collects every `RunAsync`
  result during the operation (probes included, thread-safe under parallel internal calls);
  nested service calls (discard → unstage) run inside the outer scope and produce no second
  entry. The entry keeps the last command's exit code, or null when no command ran or GitCraft
  stopped after successful probes; exceptions are logged as failures and rethrown. Storage
  (redaction, truncation, 500-entry eviction) lives in `OperationLog.Add`, and
  `RedactUrlCredentials` is now a delegate to `OperationLog.Redact` (its bare-token pass
  excludes `:` so a just-masked `user:***@` keeps the username). Nothing is persisted.
- `PullAsync`: `git pull --no-edit` (plus `--rebase` when requested), env `GIT_MERGE_AUTOEDIT=no`, 5 min.
- `FetchAsync`: `git fetch --all --prune`, 5 min.
- `CheckoutBranchAsync`: local branch → `git checkout <name>`. Remote branch → if a local branch with the
  short name exists, check that out; else `git checkout -b <short> --track <remote-name>`.
- `CreateBranchAsync`: validate with `git check-ref-format --branch <name>`; then
  `git checkout -b <name> <startPoint>` or `git branch <name> <startPoint>`.
- `DeleteBranchAsync`: `git branch -d|-D <name>`.
- `DeleteRemoteBranchAsync`: `git push <remote> --delete <short-name>` (remote from `BranchInfo.RemoteName`,
  otherwise the short-name prefix), 5 min timeout. The push also updates the remote-tracking ref.
- `MergeBranchAsync`: `git merge --no-edit <name>` (conflict → failure with a message telling the user to
  resolve conflicts; the UI will show the conflicts banner after refresh). The `MergeOptions` overload
  maps `Squash` → `git merge --squash --no-edit` (result staged; a squash conflict stops without
  `MERGE_HEAD`, so its failure message explains the manual commit/discard finish instead of the banner)
  and `NoCommit` → `git merge --no-commit --no-edit` (a fast-forwardable branch fast-forwards HEAD —
  detected by probing HEAD before/after and reported as such). The old signature delegates with `Merge`.
- `RebaseBranchOntoAsync(root, branchName, ontoBranch)`: checks out the local source branch, then
  `git rebase <onto>` with `GIT_EDITOR=true`; the source stays checked out (mid-rebase HEAD is detached,
  as usual) and success/conflict messages name it. Same-branch and leading-dash names fail friendly.
- Interactive rebase (M13, spike-proven on Git for Windows): `GetRebasePlanAsync` loads
  `base..HEAD` oldest-first (`%H/%h/%P/%s`, merge detected from parent count) with per-row
  original messages (capped at 200 rows) and the published count (`rev-list --count
  base..HEAD --not <upstream>`); structural refusals come back as `RebasePlan.Error`, and a
  tracked-dirty tree (untracked may stay) is one of them. `StartInteractiveRebaseAsync`
  re-validates everything against the live repo — plan shape (`ValidatePlan`), no operation
  in progress, on a branch, base an ancestor, clean tracked tree, no merges in range, and
  the plan matching `rev-list base..HEAD` exactly (rows canonicalized from abbreviated ids
  by unique prefix) — then writes `<git-dir>/gitcraft-rebase/` (`seq.ps1`, `msg.ps1`, `todo.txt`,
  `counter.txt`, `msgNNN.txt` queue). Message-queue order is todo order: Reword consumes its
  prepared message, Squash its prepared combined message or the default
  previous-message + blank line + this-message combination, Fixup/Pick/Edit consume none.
  `git rebase -i <base>` runs (5 min) with `GIT_SEQUENCE_EDITOR`/`GIT_EDITOR` set to
  `powershell.exe -NoProfile -ExecutionPolicy Bypass -File …` (forward-slash paths quoted for
  git's shell; `GITCRAFT_REBASE_DIR` carries the folder). A conflict stop *and* an `edit` stop
  (git exits 0) both leave the rebase in progress with the state folder kept; Continue reuses
  the message script so pending prepared messages survive conflicts, and the folder is
  deleted once git is no longer mid-rebase (finish, abort, or self-cleanup). The logged
  command line is just `git … rebase -i <base>` — editor paths and messages never reach the log.
- `DeleteMergedBranchesAsync`: candidates are locals with `IsMergedIntoCurrent`, excluding the current
  branch, the default branch (remote `HEAD` target → `init.defaultBranch` → main/master/trunk →
  current) and branches checked out in a worktree (`git worktree list --porcelain`); each deletion is
  `git branch -d` and per-branch failures ride along in the message without stopping the sweep. Success
  carries the deleted names (a sweep that deleted nothing after failures is a failure).
- Worktrees: `GetWorktreesAsync` runs `git worktree list --porcelain` through the pure
  `WorktreeParser.Parse` (blank-line records; the path is the rest of its line so spaces survive;
  `locked`/`prunable` carry optional reasons; the first record is the main worktree). `AddWorktreeAsync`
  validates before git runs — the folder must be a rooted path outside the repository tree and every
  existing worktree (either containment direction), not an existing file or a non-empty folder; a new
  branch must pass `check-ref-format --branch` and not already exist, an existing one must be a local
  branch not already checked out anywhere — then `git worktree add [-b <name>] <path> [<startPoint>|<branch>]`,
  with git's "already used by worktree" refusal mapped to a friendly one-worktree explanation.
  `RemoveWorktreeAsync` resolves the folder against the listed worktrees (main and bare entries are
  refused up front) and maps git's dirty refusal to a message naming the force option; a locked
  worktree is removed with the double `--force` git requires. `PruneWorktreesAsync` is
  `git worktree prune -v` with the cleared count in the message.
- Submodules (M15): `GetSubmodulesAsync` resolves the top level, runs `git submodule status --recursive`
  (an absent `.gitmodules` is an empty list, never an error) and joins the top-level `.gitmodules` via
  `git config --file <top>/.gitmodules --get-regexp -z submodule\..*` (nested rows keep `Url` null).
  `UpdateSubmoduleAsync` runs `git submodule update --init --recursive [-- <path>]` (5 min): a nested
  path runs inside its nearest enclosing submodule (initializing that parent first when needed), since
  git rejects superproject-relative nested pathspecs. The user's protocol config is respected — no
  `protocol.file.allow` is forced — and failures pass through `RedactUrlCredentials` plus ANSI stripping.
- Git LFS (M15): `IsLfsAvailableAsync` probes `git lfs version` once per service instance (re-probed
  when the configured git executable changes; cancelled/timed-out probes are not cached).
  `GetLfsFilesAsync` returns an empty list when LFS is unavailable or listing fails — it rides every
  snapshot refresh and must never fail one; `GetSnapshotAsync` stamps `ChangeEntry.IsLfs` from it.
  `PullLfsFileAsync` is `git lfs pull --include=<path>` (path validated like the other file commands),
  logged as one operation; a missing git-lfs fails friendly saying so.
- `ResolveConflictAsync`: ours/theirs → `git checkout --ours|--theirs -- <path>`, then always `git add -- <path>`
  so the file is marked resolved; mark-resolved only stages the file.
- Never leave `Process` objects undisposed. Trim and normalize all user-facing error text.

---

## 4. Theme contract (design ↔ app-ui)

`App.xaml` merges, in this order: `Themes/Tokens.xaml`, `Themes/Theme.Midnight.xaml`, `Themes/Controls.xaml`,
`Themes/Converters.xaml`. `Tokens.xaml` holds theme-independent fonts, radii and thicknesses.
`Theme.*.xaml` contains brushes, colors and the graph lane palette only. `Controls.xaml` contains
styles/templates only and references theme resources via `DynamicResource`. No event handlers, no
code-behind, no `x:Class`.

### Themes
`Themes/ThemeManager.cs` owns the catalog (Midnight, Aurora, Ember, Daylight, Glacier). Applying a
palette loads the matching `Theme.*.xaml` dictionary and publishes its values into
`Application.Resources`, so every `DynamicResource` reference refreshes. Value converters read mutable
brushes from the manager's cache (WPF freezes Freezables stored in a resource dictionary), which the
same switch recolours in place. The History graph is recoloured through `GraphPalette`. The chosen theme
id is persisted in `settings.json` (`theme`) and applied in `App.OnStartup` before the main window is
created.

### Required brush keys (`x:Key`, `SolidColorBrush` unless noted)
`Brush.Background`, `Brush.BackgroundDeep`, `Brush.Surface`, `Brush.SurfaceRaised`, `Brush.SurfaceHover`,
`Brush.SurfaceActive`, `Brush.Border`, `Brush.BorderStrong`, `Brush.TextPrimary`, `Brush.TextSecondary`,
`Brush.TextMuted`, `Brush.Accent`, `Brush.AccentHover`, `Brush.AccentPressed`, `Brush.AccentSoft`,
`Brush.OnAccent` (text/glyph colour drawn on the accent gradient), `Brush.AccentGradient`
(LinearGradientBrush), `Brush.Danger`, `Brush.DangerHover`, `Brush.DangerSoft`,
`Brush.Success`, `Brush.SuccessSoft`, `Brush.Warning`, `Brush.WarningSoft`, `Brush.Info`,
`Brush.DiffAddBackground`, `Brush.DiffAddHighlight`, `Brush.DiffAddText`, `Brush.DiffDeleteBackground`,
`Brush.DiffDeleteHighlight`, `Brush.DiffDeleteText`,
`Brush.DiffHunkBackground`, `Brush.DiffHunkText`, `Brush.DiffFileHeaderBackground`, `Brush.DiffMetaText`,
`Brush.SelectionBackground`, `Brush.ScrollThumb`, `Brush.ScrollThumbHover`, `Brush.TitleBarBackground`,
`Brush.StatusBarBackground`, `Brush.Overlay`, `Brush.Shadow` (Color? use `Color.Shadow`).

Every theme also defines `Graph.Lane.0` … `Graph.Lane.9` (`Color`) for the History swimlanes and ref
badges. `GraphPalette` reads them when a theme is applied and recolours its cached brushes in place.

Also: `Font.Ui` (FontFamily: "Segoe UI Variable Text, Segoe UI"), `Font.Mono`
(FontFamily: "Cascadia Code, Cascadia Mono, Consolas"), `Font.Icons` (FontFamily: "Segoe Fluent Icons, Segoe MDL2 Assets").
Corner radii: `Radius.Small` (4), `Radius.Medium` (8), `Radius.Large` (12), `Radius.Pill` (999);
thickness `Thickness.Card` (1).

### Required style keys
TextBlock: `Text.Display`, `Text.H1`, `Text.H2`, `Text.H3`, `Text.Body`, `Text.BodyStrong`, `Text.Caption`,
`Text.CaptionStrong`, `Text.Mono`, `Text.MonoSmall`, `Text.EmptyTitle`, `Text.EmptyBody`.

Buttons: `Button.Primary`, `Button.Secondary`, `Button.Ghost`, `Button.Icon`, `Button.Danger`, `Button.Link`,
`Button.Pill`, `Button.TitleBar`, `Button.TitleBarClose`, `Button.Toolbar`, `Button.Segment`.
`Button.Segment` must be usable as a `RadioButton` style (`TargetType="RadioButton"`) for the
Changes/History tabs with a checked accent state. `Button.Segment` also exists for `ToggleButton`?
→ provide **`Tab.Radio`** for `TargetType="RadioButton"` and use that name for the center tabs.
`Button.Toolbar` is a compact text+glyph toolbar button.

Containers: `Card`, `Pill`, `Badge` (Border styles); `Panel.Sidebar`, `Panel.Center`, `Panel.Diff`,
`Panel.StatusBar`, `Panel.TitleBar` (Border styles with the right backgrounds/borders).

Inputs: `TextBox.Modern`, `TextBox.Search`, `TextBox.Commit`, `CheckBox.Modern`, `ComboBox.Modern`,
`ComboBoxItem.Modern`, `DatePicker.Modern`, `Calendar.Modern`, `CalendarButton.Modern`, `ListBox.Modern`,
`ListBoxItem.Modern`, `ListView.Modern`, `ListViewItem.Modern`,
`ScrollViewer.Modern`, `ProgressBar.Modern`, `Separator.Modern`, `ToolTip.Modern`.
`DatePicker.Modern` replaces the stock template (which renders a light, unthemed text box and clips its
placeholder at small heights) with themed `PART_TextBox`/`PART_Button`/`PART_Popup` parts; `DayButton`
is an internal WPF type and stays on its default style, inheriting the Calendar's foreground.

Also implicit styles: `Window` (dark background, `Font.Ui`, text rendering), `ScrollBar` (thin modern,
functional both orientations), `ToolTip`, `ContextMenu`, `MenuItem`, `Separator`, `ProgressBar`.
Implicit styles must stay subtle and not break dialog controls.

Templates must be fully functional (focus, disabled, hover, pressed, selection, scrolling). Use
`SnapsToDevicePixels`, `UseLayoutRounding`, `TextOptions.TextFormattingMode="Ideal"` and
`TextOptions.TextRenderingMode="ClearType"` on the root window style. Buttons use `Cursor=Hand`.
Disabled opacity ≈ 0.45. Focus ring = 1 px accent border.

### Icon (design)
- Produce a premium app icon: rounded-square tile, deep violet→blue diagonal gradient (matches `#8B5CF6`
  → `#3B82F6`), a crisp white git-branch glyph (a trunk with two commits and a forking lane ending in a
  third node), subtle inner highlight, transparent outside the rounded square. Must read at 16 px.
- `Assets/GitCraft.ico` with 16, 24, 32, 48, 64, 128, 256 px entries (PNG-compressed entries are fine).
  Verify the ICONDIR header (`00 00 01 00`) and entry count in your summary.
- `Assets/GitCraft-64.png`, `Assets/GitCraft-256.png` (transparent background).
- `tools/make-icon.ps1`: reproducible Windows PowerShell 5.1 script using `System.Drawing` that regenerates
  all three files. Run it yourself and confirm the files exist.

---

## 5. App shell / ViewModel contract (app-ui)

### Shell and repository view models (bindings must match exactly)

The shell owns the tab strip and forwards chrome/status from the active tab. Everything else lives on
`RepositoryViewModel`, one instance per open repository.

```csharp
public sealed class MainViewModel : INotifyPropertyChanged
{
    public MainViewModel(IGitService git, IDialogService dialogs);

    Task InitializeAsync();                          // restore saved tabs, else fall back to most recent repo
    Task OpenRepositoryAsync(string path);           // resolves root; focuses the existing tab for a duplicate

    ObservableCollection<RepositoryViewModel> Repositories { get; }
    RepositoryViewModel? ActiveRepository { get; set; }

    bool HasRepository { get; }                      // ActiveRepository is not null
    bool IsBusy { get; }                             // shell busy OR active repository busy
    string BusyMessage { get; }
    string StatusMessage { get; }                    // active repository status, shell message on welcome
    bool StatusIsError { get; }
    string WindowTitle { get; }                      // "GitCraft — <repo>" / "GitCraft"

    string RepoName { get; }                         // forwarded from ActiveRepository
    string RepoPath { get; }
    string CurrentBranch { get; }
    int AheadCount { get; }
    int BehindCount { get; }
    string StagedCountText { get; }

    ObservableCollection<string> RecentRepositories { get; }
    bool HasRecentRepositories { get; }

    bool IsSettingsOpen { get; set; }                // drives the Settings overlay
    bool AutoRefreshEnabled { get; set; }            // persisted preference
    int AutoRefreshIntervalSeconds { get; set; }     // persisted, clamped to 2..3600
    bool ShowRemoteBranches { get; set; }            // persisted; adds remote branches to History
    string GitExecutablePath { get; set; }           // persisted; blank = automatic git resolution, applied to IGitService at once
    string DefaultCloneDirectory { get; set; }       // persisted; blank = built-in clone suggestion
    string CommitTemplatePath { get; set; }          // persisted; blank = no commit template, propagated to every tab
    bool SignCommits { get; set; }                   // persisted; propagated to every tab
    string ExternalEditorCommand { get; set; }       // persisted; blank = OS association, propagated to every tab
    bool DiffWordWrap { get; set; }                  // persisted; global, every tab follows (header Wrap toggle writes back)
    bool DiffIgnoreWhitespace { get; set; }          // persisted; global, every tab follows (header Ignore ws toggle writes back)
    bool CommitFilesTreeView { get; set; }           // persisted; global, every tab follows (inspector List/Tree toggle writes back)
    IReadOnlyList<int> AutoRefreshIntervalOptions { get; }
    string AutoRefreshStatusText { get; }

    ICommand OpenRepositoryCommand { get; }
    ICommand CloneRepositoryCommand { get; }
    ICommand OpenRecentCommand { get; }              // parameter: string path
    ICommand CloseRepositoryCommand { get; }         // parameter: RepositoryViewModel (defaults to active)
    ICommand NextRepositoryCommand { get; }
    ICommand PreviousRepositoryCommand { get; }
    ICommand ActivateTabCommand { get; }             // parameter: int index (0-based)
    ICommand OpenSettingsCommand { get; }
    ICommand CloseSettingsCommand { get; }
    ICommand ShowOperationLogCommand { get; }    // status-bar Log button; enabled even with no repo open

    ICommand? RefreshCommand { get; }                // forwarded, follows the active tab
    ICommand? CommitCommand { get; }
    ICommand? OpenInExplorerCommand { get; }
    ICommand? OpenInTerminalCommand { get; }
    ICommand? UndoCommand { get; }                   // forwarded (status-bar Undo button)
    bool HasUndo { get; }
    string UndoButtonText { get; }
    string UndoStatusText { get; }
}

public sealed class RepositoryViewModel : INotifyPropertyChanged
{
    Task OpenRepositoryAsync(string path);           // resolves root, loads snapshot
    Task AutoRefreshAsync();                         // silent snapshot reload for the timer
    void ReportStatus(string message, bool isError);
    void PrepareClose();                             // cancels in-flight diff work

    bool IsActive { get; set; }
    bool HasRepository { get; }
    bool IsBusy { get; }
    string BusyMessage { get; }
    string StatusMessage { get; }
    bool StatusIsError { get; }

    string RepoName { get; }
    string RepoPath { get; }
    string CurrentBranch { get; }
    string? UpstreamDisplay { get; }                 // e.g. "origin/main"
    bool HasUpstream { get; }
    int AheadCount { get; }
    int BehindCount { get; }
    bool IsDetachedHead { get; }
    bool HasConflicts { get; }

    ObservableCollection<BranchNode> LocalBranches { get; }
    ObservableCollection<BranchNode> RemoteBranches { get; }
    ObservableCollection<StashEntry> Stashes { get; }
    ObservableCollection<ChangeEntry> StagedChanges { get; }
    ObservableCollection<ChangeEntry> UnstagedChanges { get; }
    ObservableCollection<CommitInfo> Commits { get; }
    ICollectionView CommitsView { get; }             // filtered/sorted view of Commits

    string LocalBranchCountText { get; }
    string RemoteBranchCountText { get; }
    bool HasDeletableMergedBranches { get; }         // merged locals minus current/default; drives the header button
    IReadOnlyList<string> DeletableMergedBranches { get; }
    string StashCountText { get; }
    string StagedCountText { get; }
    string UnstagedCountText { get; }
    string CommitCountText { get; }
    bool HasUncommittedChanges { get; }              // staged or unstaged changes exist

    BranchInfo? SelectedBranch { get; set; }
    ChangeEntry? SelectedChange { get; set; }        // setter loads file diff
    CommitInfo? SelectedCommit { get; set; }         // setter loads commit diff

    DiffDocument? Diff { get; }
    ObservableCollection<DiffFileSection> DiffFiles { get; }
    ObservableCollection<CommitFileTreeNode> CommitFileTreeRoots { get; } // tree form of DiffFiles (commit diffs)
    bool IsCommitFileTreeView { get; set; }          // persisted; global (inspector List/Tree toggles)
    bool ShowCommitInspector { get; }                // History view && a commit is selected
    bool IsCommitDiffFocused { get; }                // a commit file is picked: diff pane widened, branches+History on a rail
    bool IsCommitDiffAwaitingFileSelection { get; }  // commit loaded, no file picked yet
    bool HasNoCommitFiles { get; }                   // loaded commit changed nothing (empty/merge)
    bool HasCommitFiles { get; }                     // commit diff with at least one file
    bool HasVisibleDiff { get; }                     // a diff body is on screen (gates the header actions)
    int DiffFileCount { get; }                       // DiffFiles.Count, for the Changed files pill
    string CommitDiffSummaryText { get; }            // "3 files changed · +12 −4"
    int DiffHeaderAdditions { get; }                 // picked file's counts (commit totals until picked)
    int DiffHeaderDeletions { get; }
    string DiffPlaceholderTitle { get; }             // empty-state heading ("No file selected" while awaiting)
    string DiffPlaceholderBody { get; }
    IReadOnlyList<DiffLine> DiffLines { get; }       // picked file (empty while a commit awaits a pick), or the whole change diff
    IReadOnlyList<DiffSideBySideRow> DiffSideBySideRows { get; } // aligned split-view rows
    bool IsSideBySideDiff { get; set; }              // render old/new side by side
    bool DiffIgnoreWhitespace { get; set; }          // persisted; reloads the diff with git -w
    bool DiffWordWrap { get; set; }                  // persisted; visual only (wraps lines, disables sideways scroll)
    bool IsDiffContextExpanded { get; set; }         // session-only; reloads the diff at -U9999, pauses hunk actions
    int DiffContextLines { get; }                    // MaxContextLines when expanded, else the default 3
    DiffImagePair? DiffImage { get; }                // binary preview payloads of the current diff, else null
    ImageSource? DiffImageBeforeSource { get; }      // decoded + frozen before bitmap
    ImageSource? DiffImageAfterSource { get; }       // decoded + frozen after bitmap
    bool HasImagePreview { get; }                    // either side is an image: pane replaces the text diffs
    bool HasDiffBinaryInfo { get; }                  // binary but not an image: size/type strip over the text diff
    string DiffBinaryInfoText { get; }
    string BeforeImageCaption { get; }               // "PNG · 800 × 600 · 412 KB" or empty
    string AfterImageCaption { get; }
    string BeforeImagePlaceholder { get; }           // "Did not exist" / "Too large to preview" / …
    string AfterImagePlaceholder { get; }
    bool HasDiffLfsInfo { get; }                     // the open diff's file is tracked by Git LFS
    bool HasDiffLfsPointer { get; }                  // …and the diff itself is a pointer diff
    string DiffLfsInfoText { get; }                  // "Stored in Git LFS — this diff shows its pointer…"
    bool ShowPullDiffLfsButton { get; }              // working-tree/index LFS diffs only (not commit diffs)
    bool CanPullDiffLfs { get; }
    bool SignCommits { get; set; }                   // global, set by the shell; adds -S to commits
    string? CommitTemplatePath { get; set; }         // global, set by the shell; prefills only new empty drafts
    string? ExternalEditorCommand { get; set; }      // global, set by the shell; null = OS association
    bool HasDiffSelection { get; }                   // a file or commit is selected, even if its diff is empty
    bool ShowUnifiedDiff { get; }                    // HasDiff && !IsSideBySideDiff
    bool ShowSideBySideDiff { get; }                 // HasDiff && IsSideBySideDiff
    bool HasDiffFiles { get; }                       // true when the diff spans more than one file
    DiffFileSection? SelectedDiffFile { get; set; }  // commit: picking focuses its diff, clearing unselects; change: switches DiffLines
    string DiffTitle { get; }
    string DiffSubtitle { get; }
    bool HasDiff { get; }
    bool IsDiffLoading { get; }

    bool IsChangesView { get; set; }                 // exclusive with IsHistoryView
    bool IsHistoryView { get; set; }
    string CommitFilter { get; set; }                // filters CommitsView (subject/author/SHA/body)

    int HistoryLimit { get; }                        // commits the History list asks git for (200/page, cap 2000)
    bool CanLoadMoreHistory { get; }                 // fetched count fills the limit and cap not reached
    bool IsHistoryAtCap { get; }                     // at the 2000 cap (footer shows the note, not the button)
    string HistoryAuthorFilter { get; set; }         // server-side --author, empty = off
    string HistoryPathFilter { get; set; }           // server-side pathspec, empty = off
    DateTime? HistorySinceDate { get; set; }         // server-side from-date (start of day), bound to a picker
    DateTime? HistoryUntilDate { get; set; }         // server-side to-date (end of day), bound to a picker
    bool HasHistoryAuthorFilter { get; }             // …and the other per-filter Has* flags + chip texts
    bool HasActiveServerHistoryFilters { get; }      // author/path/date any set
    bool HasActiveHistoryFilters { get; }            // server filters or the text search
    string HistorySearchNoteText { get; }            // explains what the text search covers
    string HistoryEmptyTitle { get; }                // "No commits match" under filters, else "No commits yet"
    string HistoryEmptyBodyText { get; }

    string CommitMessage { get; set; }
    bool AmendCommit { get; set; }
    bool SignOff { get; set; }
    bool StageAllBeforeCommit { get; set; }
    bool CanCommit { get; }
    string CommitButtonText { get; }                 // "Commit" / "Commit 3 files"

    ICommand RefreshCommand { get; }
    ICommand StageChangeCommand { get; }             // parameter: ChangeEntry
    ICommand UnstageChangeCommand { get; }           // parameter: ChangeEntry
    ICommand StageAllCommand { get; }
    ICommand UnstageAllCommand { get; }
    ICommand StageHunkCommand { get; }               // parameter: DiffLine inside an unstaged hunk
    ICommand UnstageHunkCommand { get; }             // parameter: DiffLine inside a staged hunk
    ICommand DiscardHunkCommand { get; }             // parameter: DiffLine (confirm first)
    ICommand DiscardChangeCommand { get; }           // parameter: ChangeEntry (confirm first)
    ICommand DiscardUnstagedCommand { get; }         // discard every unstaged change (confirm first)
    ICommand DiscardAllCommand { get; }              // discard staged + unstaged + untracked (confirm first)
    ICommand AddToGitIgnoreCommand { get; }          // parameter: untracked ChangeEntry; adds it to the root .gitignore
    ICommand CommitCommand { get; }
    ICommand PushCommand { get; }
    ICommand PullCommand { get; }
    ICommand FetchCommand { get; }
    ICommand ShowRemotesCommand { get; }             // opens the remotes manager; chosen action runs after
    ICommand ShowWorktreesCommand { get; }           // opens the worktrees manager; chosen action runs after
    ICommand ShowSubmodulesCommand { get; }          // opens the submodules manager; chosen action runs after
    ICommand CheckoutBranchCommand { get; }          // parameter: BranchInfo
    ICommand CreateBranchCommand { get; }            // optional parameter: BranchInfo start point
    ICommand DeleteBranchCommand { get; }            // parameter: BranchInfo (local or remote)
    ICommand MergeBranchCommand { get; }             // parameter: BranchInfo; opens the merge dialog
    ICommand DeleteMergedBranchesCommand { get; }    // LOCAL header sweep of merged branches (confirm lists names)
    ICommand ResolveConflictOursCommand { get; }     // parameter: conflicted ChangeEntry (confirm first)
    ICommand ResolveConflictTheirsCommand { get; }   // parameter: conflicted ChangeEntry (confirm first)
    ICommand MarkConflictResolvedCommand { get; }    // parameter: conflicted ChangeEntry
    ICommand StashChangesCommand { get; }            // stash all changes, incl. untracked
    ICommand ApplyStashCommand { get; }              // parameter: StashEntry
    ICommand PopStashCommand { get; }                // parameter: StashEntry
    ICommand DropStashCommand { get; }               // parameter: StashEntry (confirm first)
    ICommand ViewStashCommand { get; }               // parameter: StashEntry; opens the detail viewer, chosen action runs after
    ICommand CreateBranchFromStashCommand { get; }   // parameter: StashEntry (prompts for the branch name)
    ICommand OpenInExplorerCommand { get; }
    ICommand OpenInTerminalCommand { get; }
    ICommand CopyPathCommand { get; }                // parameter: string
    ICommand ShowFileHistoryCommand { get; }         // parameter: ChangeEntry / DiffFileSection / path string
    ICommand ShowBlameCommand { get; }               // same, opens the viewer in blame mode
    ICommand CopyCommitMessageCommand { get; }       // parameter: CommitInfo; copies the full message
    ICommand ExitCommitDiffFocusCommand { get; }     // back from a focused commit file: unpick it, restore branches+History
    ICommand InteractiveRebaseCommand { get; }       // parameter: base CommitInfo (replays base..HEAD)
    ICommand LoadMoreHistoryCommand { get; }         // +200 commits (cap 2000), keeps selection by SHA
    ICommand SetHistoryAuthorFilterCommand { get; }  // prompts, then refetches History
    ICommand SetHistoryPathFilterCommand { get; }    // prompts, then refetches History
    ICommand ClearHistoryAuthorFilterCommand { get; }
    ICommand ClearHistoryPathFilterCommand { get; }
    ICommand ClearHistorySinceFilterCommand { get; }
    ICommand ClearHistoryUntilFilterCommand { get; }
    ICommand ClearHistoryFiltersCommand { get; }     // every filter incl. text, one refetch
    ICommand FilterHistoryByFileCommand { get; }     // parameter: ChangeEntry / DiffFileSection / path string
    ICommand ExpandDiffContextCommand { get; }       // hunk-header glyph; expands the current diff (no-op when expanded)
    ICommand OpenDiffImageExternalCommand { get; }   // opens the preview's after image externally
    ICommand PullSelectedLfsCommand { get; }         // downloads the open change file's LFS objects
}
```
Behavior expectations:
- Single-flight: ignore re-entrant operations while `IsBusy` (except refresh coalescing); always reset in
  `finally`; report errors in `StatusMessage` with `StatusIsError=true` and keep the app usable.
- `OpenRepositoryCommand` uses `IDialogService.PickFolder`, resolves the repo root, loads the snapshot,
  persists the recent path and adds a tab. Invalid folder → friendly message. Opening a path that is already
  open focuses the existing tab instead of creating a duplicate.
- Closing a tab disposes its diff work; closing the active tab activates its neighbour, and closing the last
  tab returns to the welcome screen. A tab that is busy refuses to close with a status message.
- `InitializeAsync` restores the saved tabs (and active tab). Paths that no longer exist or are not
  repositories are skipped silently. With no saved workspace (first run) it falls back to the most recent
  repository; a workspace saved deliberately empty starts on the welcome screen.
- Refresh reloads snapshot without losing selection when possible; stage/unstage/discard/commit/checkout/
  create/merge/delete auto-refresh.
- `SelectedChange` diff respects whether the entry is staged (use the entry’s `IsStaged`); pass the correct
  `staged` flag to `GetChangeDiffAsync`.
- Selecting a commit clears the file selection and any diff focus (and vice-versa). Empty selection → `Diff=null`.
- Commit diffs open with **no file picked**: the inspector panel right of History (`ShowCommitInspector`)
  shows the commit details on top and one row per changed file below (`DiffFiles`, flat list by default —
  status letter, file name, smaller directory path, ±counts — or the `CommitFileTreeRoots` folder tree when
  `IsCommitFileTreeView`). Picking a file sets `IsCommitDiffFocused`: branches and History collapse to a
  left rail and the diff pane takes their space, inspector staying put so another file can be picked.
  `ExitCommitDiffFocusCommand` (rail button, diff-header Back, or Esc) restores the panes and clears
  `SelectedDiffFile`. The diff header titles the pane with the picked file's path (the commit subject
  while nothing is picked). Split view follows `DiffWordWrap`: wrapping shares the viewport between the
  halves; unwrapped, both halves take the shared widest-line widths (`SplitLeftColumnWidth` /
  `SplitRightColumnWidth`, monospace-measured in `SetDiffLines`) and scroll sideways together, each half
  clipped at the divider. Reloads of the same commit (whitespace/context toggles, snapshot refresh)
  preserve the focused file; a freshly selected commit never inherits one. Working-tree change diffs are
  unaffected: they auto-select their section in the ordinary right-hand diff pane.
- Commit: require message; if nothing is staged and `StageAllBeforeCommit` is false → friendly error.
  `CanCommit` recomputed on message/changes/busy changes.
- Push/pull/fetch failures show the git error in a styled message dialog as well as the status bar.
- New branch: dialog start points = all local branch names + remote names + "HEAD"; suggested name based on
  selected branch (or current); after creation refresh and select the new branch.
- Merge: **Merge into current…** opens `MergeDialog` (source → target summary; merge commit / squash /
  merge without committing / rebase source onto current, the rebase choice explaining in plain words
  that the source branch is checked out and stays checked out; disabled for remote sources). Squash and
  no-commit successes put the service's staged-result message in the status bar and record no undo
  (HEAD does not move); plain merges and rebases record undo as before, and a still-in-progress
  operation (e.g. a conflicted rebase) records none. Delete/discard require confirmation via
  `IDialogService`; destructive styling for discard/delete. **Delete merged branches…** (LOCAL header,
  hidden while `HasDeletableMergedBranches` is false) confirms with the names/count, then sweeps via
  the service and reports its deleted-names message.
  Deleting a remote branch removes it from the remote (`git push <remote> --delete`) after confirmation.
- Interactive rebase: the History context menu's **Interactive rebase after this commit…**
  (`InteractiveRebaseCommand`) loads a `RebasePlan` for `<commit>..HEAD` and opens
  `RebaseDialog`; a plan with `Error` set (detached HEAD, tracked changes, merge in range,
  empty range, operation in progress) is explained in a message dialog instead. The dialog
  only edits the plan (action per row, reorder, reword prompt); the view model then runs
  `StartInteractiveRebaseAsync`, refreshes, and on failure either lands on the Changes tab
  (conflicts) with the banner hint, or — when the rebase stops at an `edit` row (a
  successful service result with an operation still in progress) — switches to the Changes
  view so Continue/Abort is visible. A finished rebase records an undo via `RunBusyAsync`;
  the recorded-undo guard already suppresses it while an operation is in progress.
- Stash: the sidebar's `STASHES` section lists `git stash list` (newest first), a button stashes all changes
  including untracked files after an optional message prompt, and a stash row's context menu (or double-click)
  applies it; pop and drop are context-menu actions, with drop confirmed. Applying/poping/dropping refreshes.
  **View stash…** (context menu or the hover **View** button) opens `StashDetailDialog` without applying
  anything; its Apply/Pop/Create-branch/Drop choice returns to the view model, which runs the existing
  command paths (including the drop confirmation and the branch-name prompt) after the dialog closes.
- Remotes: the header **Remotes** button (`ShowRemotesCommand`) loads `GetRemotesAsync` and opens
  `RemotesDialog` — even with no remotes, so the first one can be added. The dialog only picks an action;
  Add/Edit carry the entered name/URL (Edit also knows whether the push URL is being changed), and the
  view model executes it after the dialog closes: add/edit/remove refresh the snapshot, remove is
  confirmed destructively there, Fetch fetches just that remote, and Push pushes the current branch to
  the chosen remote (which never changes the configured upstream, unlike the header Push's first push).
  Copy URL is the one action handled inside the dialog.
- Worktrees: the header **Worktrees** button (`ShowWorktreesCommand`) loads `GetWorktreesAsync` and opens
  `WorktreesDialog` (main/locked/prunable badges, double-click opens). The dialog only picks an action;
  the view model executes it after the dialog closes: **Open as tab** raises `OpenRepositoryRequested`,
  which the shell answers with its normal `OpenRepositoryAsync` (a worktree tab is just a repository tab,
  duplicates focus instead); **Remove…** is confirmed there — the confirmation says when a dirty or
  locked worktree needs force (dirty is detected via `GetChangesAsync` on that folder) and removing the
  worktree open in the current tab is refused — and a successful removal raises `WorktreeRemoved`, which
  the shell answers by closing any other tab that was showing the deleted folder; **Prune** runs the
  service prune and reports its count; **Add worktree…** runs the service add and refreshes the snapshot
  (a created branch joins the sidebar). Copy path is handled inside the dialog.
- Submodules + LFS (M15): the header **Submodules** button (`ShowSubmodulesCommand`) loads
  `GetSubmodulesAsync` and opens `SubmodulesDialog` (state pill per submodule, double-click opens an
  initialized one or updates a missing/out-of-date one). The view model executes the choice after the
  dialog closes: **Update**/**Update all** run the service update and refresh the snapshot; **Open as
  tab** raises `OpenRepositoryRequested` with the submodule folder under the repo root; Copy URL stays
  in the dialog. The latest snapshot's `LfsFiles` drive the **LFS** pill on Changes rows
  (`ChangeEntry.IsLfs`, also in the row signature so auto-refresh updates it) and the diff header's
  LFS strip (`HasDiffLfsInfo`/`DiffLfsInfoText`, re-resolved on every diff load, chip switch and
  snapshot apply): a pointer diff reads as a pointer (stored size when the pointer carried one), and
  **Pull LFS objects** (`PullSelectedLfsCommand`) is offered for working-tree/index diffs only.
- Operation log: the status bar's **Log** button (`MainViewModel.ShowOperationLogCommand`, always
  enabled so it works on the welcome screen) opens `OperationLogDialog` over `IGitService.Log`:
  newest first, text + repository filters, a detail pane (command line, message, exit code,
  duration), **Copy log** for the currently shown (filtered) entries, and **Clear**, which empties
  the session log. The status-bar **Undo** button binds through the `MainViewModel` forwarding
  properties above (the status bar's data context is the shell, not the active repository).
- Add to .gitignore: the Unstaged row's **Add to .gitignore** menu item is visible only for untracked
  entries (the command's `CanExecute` re-checks `IsUntracked`). On success the snapshot refreshes so the
  file leaves the Unstaged list and the service's message (added / already listed) goes to the status
  bar; on failure the message (tracked file, path outside the repo, …) shows in a dialog and the status bar.
- Hunk actions: right-clicking any diff line offers stage/unstage/discard for the whole hunk. They are enabled
  only for working-tree diffs (`!_diffIsCommit`) whose selected change matches the direction (unstaged for
  stage/discard, staged for unstage), never for untracked or conflicted files, and never while
  whitespace is ignored or the context is expanded (`!IsDiffContextExpanded`, M11a). Discard asks for confirmation.
- Conflict resolution: a conflicted change's context menu offers keep-ours / keep-theirs (both confirmed, then
  `git checkout --ours|--theirs -- <path>` + `git add`) and mark-resolved (just `git add`).
- Merge/checkout with a dirty tree: surface git’s error rather than pre-blocking (except detached HEAD).
- Persist recent repositories (max 8) in `%AppData%\GitCraft\settings.json` via `RecentRepositoriesStore`.
  Persist the open tab paths (max 16) and the active path in the same file; a `null` open list means "never
  saved", an empty list means "closed everything". Silent failure is fine.
- Preferences live in the same settings file: auto-refresh is on by default every 5 seconds and can be
  disabled or set to 5/10/15/30/60 seconds. A `DispatcherTimer` polls only the active repository and calls
  `AutoRefreshAsync`, which skips when a user operation is running, does not raise the busy overlay, and does
  not reload the open diff (so reading and scrolling are not interrupted). Preference changes persist at once.
  Auto-refresh and background fetch do no work while another application is active (or GitCraft is
  minimized); when GitCraft is activated again it refreshes once immediately and runs a fetch that fell due
  meanwhile. A fetch due while a refresh runs waits for it instead of being skipped. Snapshots reuse
  branches, tags, stashes and history while the refs, HEAD and stash list are unchanged.
  `ShowRemoteBranches` (default on) is also persisted: when enabled the History log includes
  `--remotes`, so remote-tracking branches keep their lanes and merge points; toggling it refreshes every
  open repository immediately.
- History scaling: the view model owns a session `HistoryLimit` (starts 200; **Load more history**
  adds 200 up to a 2000 cap with a status note) and the server-side filters above. All snapshot
  loads go through `BuildHistoryQuery()` (limit + remote-branch setting + filters), so a widened or
  filtered list survives refreshes. **Load more** and filter changes refetch only the commit list via
  `GetCommitsAsync(root, query)` — never the whole snapshot — preserving the selected commit by SHA
  (its loaded diff stays; the service re-lays-out the graph over the full list) and selecting the
  first visible commit when a filter removes the selection. Reset rule: the limit returns to 200
  when the remote-branch setting toggles, when any server-side filter is applied or cleared, and
  when the repository (re)opens; the text filter and ordinary refreshes never reset it. Date
  pickers bind `HistorySinceDate` (start of day) / `HistoryUntilDate` (end of day); an inverted
  range is refused with a dialog before anything fetches. Author/path prompts validate up front
  (leading `-`, escaping or `.git` paths) with the same friendly failures. The client text filter
  also matches `Body`. **Filter history by this file** (change/commit-chip context menus and the
  file-history viewer's button) sets the path filter, refetches, and switches to History.
- Diff polish (M11): **Expand all** (header toggle) and the per-hunk glyph in unified/spanning
  hunk-header rows set `IsDiffContextExpanded`, which reloads the current diff (and the
  file-history viewer's diffs, through the same `BuildDiffOptions`) at `-U9999`; the flag is
  session-only per tab and survives selection changes like `DiffIgnoreWhitespace`, but hunk
  stage/unstage/discard stay disabled while it is on (same safety rule as ignore-whitespace).
  When a loaded diff is a binary placeholder, the loaders fetch the matching `GetImagePairAsync`
  pair before showing it — changes: `HEAD` → index (`:`) for staged, `HEAD` → working tree for
  unstaged, nothing → working tree for untracked; commits: `<sha>^1` (at the section's `OldPath`
  for renames) → `<sha>` — and `SetDiffImagePair` decodes frozen `OnLoad` bitmaps. An image pair
  replaces both text diffs with the Before/After pane (captions, placeholders for missing/too-large
  sides, **Open externally**: the working file itself for unstaged changes, otherwise the blob
  written under `%TEMP%\GitCraft\images`); a non-image pair keeps the text diff and shows
  `DiffBinaryInfoText` above it. Switching file chips reloads the preview for the new section
  through a separate cancellable request, so stale image loads never overwrite the pane.
- More persisted preferences (M9, all in the same settings file; blank paths normalize to null):
  `GitExecutablePath` (applied to `IGitService` at startup and on change; a missing path falls back and
  is reported once per distinct path in the status bar), `DefaultCloneDirectory` (passed to the Clone
  dialog as its suggested root), `CommitTemplatePath` (a new empty draft — on tab open and after a
  successful commit — is prefilled via `CommitTemplateResolver`; typed text is never overwritten and a
  missing file is ignored), `SignCommits` (passed as `sign:` to `CommitAsync`), `ExternalEditorCommand`
  (used by open-at-commit and every external-open fallback via `ExternalEditorLauncher`, an executable
  path only — never shell-parsed — with the OS association as fallback), and `DiffWordWrap` (visual only:
  diff lines wrap and sideways scrolling disables; the header **Wrap** toggle and the Settings Diff
  section write back through the repository event, like `DiffIgnoreWhitespace`).
- All UI updates on the dispatcher thread (commands run on the UI context).

### Dialogs (`Views/`)
- `NewBranchDialog`, `ConfirmDialog`, `MessageDialog` — dark themed, borderless with draggable header,
  centered on owner, Esc cancels, Enter confirms where sensible, no white flashes.
- `FileHistoryDialog` — per-file history/blame viewer: commit list (follow-renames toggle), the selected
  commit's diff for that file, blame gutter (click a line to diff its commit) and open-at-commit. It loads
  only through `IDialogService.ShowFileHistoryDialogAsync` callbacks supplied by the view model. Its
  optional **Filter history by this file** button (shown when the optional `filterByFileAsync`
  callback is supplied) closes the dialog with `FilterByFileRequested`; `DialogService` then runs the
  callback so History refetches without a modal in the way.
- `StashDetailDialog` — one stash's saved changes: header with message/branch/ref, per-file chips for
  multi-file stashes, the unified diff (tracked plus untracked files), and Apply / Pop /
  Create branch from stash… / Drop buttons that return a `StashDetailRequest` for the view model to
  execute. It loads only through `IDialogService.ShowStashDetailDialogAsync`.
- `RemotesDialog` — the configured remotes (name, fetch URL, and push URL when it differs): Add… and
  Edit URL… collect input in an inline form (edit offers a "push URL only" choice), while Remove,
  Fetch and Push current branch… return a `RemoteRequest` for the view model to execute. Copy URL
  copies the fetch URL without closing. It loads only through `IDialogService.ShowRemotesDialogAsync`.
- `WorktreesDialog` — every linked worktree (folder, branch, HEAD short SHA; Main/Detached/Locked/
  Prunable badges): Open as tab (double-click too), Remove…, Prune and Copy path, plus an inline
  add-worktree form (folder with Browse…, a sibling-folder suggestion until the path is typed,
  create-new-branch toggle with name + start point, or an existing-branch picker). Remove/Prune/Open/Add
  return a `WorktreeActionRequest` for the view model to execute. It loads only through
  `IDialogService.ShowWorktreesDialogAsync`.
- `MergeDialog` — source → target summary plus radio choices (merge commit / squash / merge without
  committing / rebase source onto current) with one-line explanations; the confirm button follows the
  chosen action. It loads only through `IDialogService.ShowMergeDialogAsync` and returns a
  `MergeRequest`; the view model runs the operation afterwards (rebase included).
- `RebaseDialog` — the interactive-rebase editor over a `RebasePlan` (range summary, the
  already-published force-push warning when non-empty): one row per commit in todo order
  with an action picker (Pick / Reword / Squash / Fixup / Drop / Edit), move up/down buttons
  plus Alt+↑/↓, a per-row hint line, and live validation through
  `RebaseTodoEntry.ValidatePlan` (the footer hint turns into the error and Start disables).
  Choosing Reword opens `MessagePromptDialog` prefilled with the prepared/original message;
  cancelling puts the row back to Pick. Returns the edited `RebaseTodoEntry` list.
- `MessagePromptDialog` — `PromptDialog`'s multiline sibling (subject, body and trailers in
  one place; Ctrl+Enter confirms, Enter is a newline, Esc cancels).
- `OperationLogDialog` — the session operation log over an `OperationLog`: filter row (text +
  repository), newest-first entries with time/operation/result/duration/repository, a detail pane
  for the selected entry, and Copy log / Clear / Close. Copy and Clear act inside the dialog;
  entries are already redacted by the log. It loads only through
  `IDialogService.ShowOperationLogDialogAsync`.
- `DialogService` implements `IDialogService`; uses `Application.Current.MainWindow` as owner.
- Folder picker: `Microsoft.Win32.OpenFolderDialog` (available in .NET 8+ WPF) with title `Open Git repository`.

### Main window (required elements)
- Custom borderless chrome (`WindowChrome`, `CaptionHeight=0`, `ResizeBorderThickness=6`), drag by header,
  double-click maximize, working minimize/maximize/close buttons, dark DWM title bar via
  `DwmSetWindowAttribute` (attribute 20) and rounded corners (attribute 33) in try/catch.
- Header: logo image, “GitCraft”, repo name/path, Fetch/Pull/Push/Remotes/Worktrees toolbar buttons, refresh icon button,
  settings gear (always visible), window buttons. A small pill showing current branch + ahead/behind.
- Tab strip directly under the title bar: one tab per open repository showing name, current branch and a
  close button, plus a trailing `+` that opens another repository. Hidden when no repository is open.
  Main content and the header repo areas bind through `DataContext="{Binding ActiveRepository}"`.
- Left sidebar (~248 px): repository card, `LOCAL (n)` / `REMOTE (n)` branch sections with search box,
  branch rows (current highlighted, a muted **merged** pill for locals already merged into HEAD, and
  ↑ahead/↓behind against each local branch's upstream), LOCAL header with a **Delete merged…** button
  (hidden until something is deletable), context menu (Checkout, Create branch from
  here, Merge into current… (the merge dialog), Delete, Copy name; remote rows expose Delete remote branch), `+ New branch`
  button bottom, and a `STASHES (n)` section with a stash-all button and one row per stash (apply/pop/drop
  context menu; double-click applies). Recent repos list when no repo.
- Center (~400 px): segmented `Changes (n)` / `History` tabs using `Tab.Radio`; Changes shows staged and
  unstaged sections with count headers, include-all buttons (unstaged header: discard-all-unstaged trash +
  stage-all `+`), a `Discard all` button in the tab header (only while changes exist), rows with status
  letter chip, filename,
  directory, hover actions (stage `+`, unstage `−`, discard trash), and the commit composer (multiline
  message, amend/sign-off checkboxes, stage-all toggle, primary Commit button). Row context menus offer
  stage/unstage/discard for the file, Add to .gitignore for untracked files, and, for conflicted files,
  keep-ours / keep-theirs / mark-resolved.
  History shows a filter box, server-side filter controls (**Author…**/**Path…** prompts, From/To
  date pickers, **Clear filters**) with removable active-filter chips and a note on what the text
  search covers, commit rows bound to `CommitsView`, and a footer with the loaded count
  (`CommitCountText`, "N commits") plus **Load more history** (visible only while more may exist)
  or the 2000-cap note. Each row starts with a `CommitGraph` control: coloured swimlanes
  for every local branch (and, by default, remote-tracking branches), fork/merge bezier curves, a filled
  commit dot (hollow for merges) and branch tips carrying ref badges coloured to match their lane. Rows keep
  a shared lane width so columns stay aligned while the list virtualizes; the lane order is the engine's
  topological order, not date-sorted. After the graph: subject, ref badges, branch-containment chips,
  author initials, relative date.
  The wheel scrolls the whole Changes pane from anywhere over the list (nested per-section lists must not
  swallow it); the branch sidebar behaves the same. Text editors and the pane's scrollbar keep native
  wheel handling.
- Right (star): diff header (path, `+n −n`, Split, Ignore ws and Wrap toggles, copy path), commit info card when a
  commit is selected (subject, then the message body in a selectable wrapping text box when the commit
  has one, with copy-SHA and **Copy message** for the full message), per-file chips for multi-file diffs (path + per-file counts, first file selected by
  default), colorized diff lines (old/new line numbers, monospace, green/red backgrounds, hunk headers,
  word-level highlight runs inside changed lines) in unified or side-by-side form, with empty state when
  nothing is selected. Right-clicking a unified diff line offers
  stage/unstage/discard for the whole hunk. Virtualize/limit large diffs; keep
  horizontal + vertical scrolling.
- Welcome screen when `!HasRepository`: large logo, tagline, `Open repository` primary button, recent repo
  cards, shortcut hint (Ctrl+O). Support drag & drop of a folder onto the window.
- Settings overlay from the gear: card with a `Repository` section containing the auto-refresh toggle,
  interval picker and a live summary, plus `History` (remote branches), `Diff` (word wrap, ignore
  whitespace) and `Git` sections — git executable path, default clone folder, commit template path and
  external editor, each a text box (blank = default) with a Browse button, plus the sign-commits check;
  `Done` or the close button dismisses it. It is available on the
  welcome screen too.
- Updates (published single-file builds only, `UpdateService.IsSupported`): `UpdateService` asks
  `api.github.com/repos/CodeZoomies/GitCraft/releases/latest` 10 s after startup and then at most once a day
  (every-minute ticks only re-offer a release that waited); `UpdateReleaseParser` (pure, smoke-tested) ignores
  drafts, pre-releases and tags that aren't `vX.Y.Z`, compares with the assembly version and picks
  `GitCraft-vX.Y.Z-<win-x64|win-arm64>.zip` by process architecture, downloads only from `https://github.com`.
  `UpdateDialog` offers Update now / Later / Skip this version (`AppSettings.SkippedUpdateVersion`) and is
  shown only while GitCraft is active, no dialog is open and no tab is busy (else it waits, and appears when
  GitCraft is activated again). Update now: folder-writable probe, confirm if a tab has an unfinished commit
  message, stream the zip into a hidden `.update` folder next to the exe, refuse it without a matching
  SHA-256 `digest`, extract, rename each replaced file to `*.old`, move the new files in (rollback on any
  failure), save the session, start the new exe with `--updated-from <pid>` and shut down. On startup
  `App` calls `UpdateService.CleanUpAfterUpdate`, which waits for that pid and deletes `GitCraft*.old`,
  `Unblock-GitCraft*.old` and `.update` (nothing else). Downloaded in-process, the files carry no Mark of the
  Web, so neither SmartScreen nor the unblock scripts are involved. Settings → Windows has the
  `CheckForUpdates` toggle (default on), Check now (ignores the skip) and the running version.
- Busy overlay (semi-transparent, indeterminate progress + `BusyMessage`) and status bar (status dot/message,
  Undo button when available, always-visible **Log** button, branch, ahead/behind, staged count, repo name).
- Keyboard: Ctrl+O open, Ctrl+Shift+O clone, Ctrl+Tab / Ctrl+Shift+Tab next/previous tab, Ctrl+1..9 jump to
  tab (Ctrl+9 = last), Ctrl+W close tab, Alt+O open in Explorer, Alt+T open terminal, F5 refresh,
  Ctrl+Enter commit, Escape closes dialogs. Tooltips everywhere.
- Min size 1024×680, initial 1360×860, centered, `UseLayoutRounding`. No unhandled exceptions when there is
  no repo / no commits / no diff.

Use only the theme keys above (no invented `StaticResource` keys). Prefer `DynamicResource` for brushes that
may be themed later; either is acceptable. Keep all colors/fonts out of the UI files — they belong in the theme.

---

## 6. Integration checklist (lead)
- Build Release, fix compile/XAML/resource-key errors, run against a scratch repo and this repo.
- Verify branch creation, stage/commit, log/diff, push/pull (local bare remote test).
- Verify icon in exe/window, README with screenshots/usage, `.gitignore`.
