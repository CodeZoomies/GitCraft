# GitCraft feature roadmap

Implementation plan for the next round of features. Written to be picked up cold in a new session.

- **Created:** 2026-12-08
- **Baseline:** `main` after `c3b2b5a` (five themes, `ThemeManager`, `Tokens.xaml`)
- **Product focus:** everyday Git work without leaving the app; safety and review depth over breadth.

## How to use this plan

1. Read `CONTRACT.md` first, especially the MVVM/async rules and the theme contract in section 4.
2. Work one milestone at a time. Each milestone is intended to ship on its own.
3. For every milestone: update `IGitService` + `GitService`, add view-model commands, wire the UI,
   extend `tests/GitCraft.SmokeTests`, update `README.md`, then build and run the smoke tests.
4. Keep commits focused (`Add commit context actions`, `Add tag management`, …), not one giant commit.
5. When in doubt, mirror the existing patterns in `RepositoryViewModel` and the dialog classes in
   `src/GitCraft/Views/`.

## Current baseline (what already exists)

> **Status 2026-12-10:** Milestones 1–15 below have shipped (M11b's word wrap shipped early in
> M9 and was kept working through M11a's context expansion and M11c's image preview);
> `README.md` is the current feature list. The bullet snapshot that follows is the starting point
> the milestones were written against, kept for history. M13 shipped on the Phase-A spike's
> verdict: PowerShell editor scripts (sequence + message queue) driving `git rebase -i`, with
> the state kept in `<git-dir>/gitcraft-rebase/` so a conflicted or edited stop still applies the
> prepared reword/squash messages on Continue. M15 shipped as scoped: submodule listing/updating
> (nested paths update through their parent submodule) and Git LFS awareness (per-snapshot tracked-file
> list with silent degradation when LFS is absent, LFS pills, pointer-diff explanation and single-file
> pull). All milestones are done; the backlog below is next.

- Open/clone/recent repos, multi-repo tabs with session restore.
- Branches: tree, search, checkout, create, delete local/remote, merge, copy name.
- Changes: stage/unstage/discard file and hunk, conflicts (file-level ours/theirs/mark resolved),
  unified and split diffs.
- Stashes: list, stash all (incl. untracked), apply/pop/drop.
- Commit: amend, sign-off, stage-all toggle, multiline, `Ctrl+Enter`.
- History: 200 commits, swimlane graph, refs/tags badges, search by subject/author/SHA,
  per-file commit diffs, branch containment. History context menu currently only copies SHA/message.
- Remotes: fetch (`git fetch --all --prune`), pull (merge), push (auto set upstream).
- Settings: auto-refresh, remote-branch history, five themes (persisted).
- Native chrome follows the active theme's `IsDark`.

Useful architecture map:

| Concern | File(s) |
|---|---|
| Git operations | `src/GitCraft/Services/GitService.cs`, `IGitService.cs`, `GitCommandRunner.cs` |
| Models | `src/GitCraft/Models/GitModels.cs`, `AppSettings.cs` |
| Repo state/commands | `src/GitCraft/ViewModels/RepositoryViewModel.cs` |
| Shell state/settings/timer | `src/GitCraft/ViewModels/MainViewModel.cs` |
| Converters | `src/GitCraft/ViewModels/Converters.cs`, `Themes/Converters.xaml` |
| UI | `src/GitCraft/MainWindow.xaml`, `Views/*.xaml` |
| Diff parsing | `src/GitCraft/Services/DiffParser.cs` |
| Persistence | `src/GitCraft/Services/RecentRepositoriesStore.cs` |
| Styles/themes | `src/GitCraft/Themes/*` |
| Tests | `tests/GitCraft.SmokeTests/Program.cs`, `tools/create-demo-repo.ps1` |

Build and test commands:

```powershell
dotnet build GitCraft.sln -c Release
dotnet run --project tests\GitCraft.SmokeTests\GitCraft.SmokeTests.csproj -c Release
```

The smoke harness rebuilds the demo lab on every run. For destructive operations, prefer isolated
temporary repositories inside the test (create/commit/cleanup) rather than mutating the shared demo lab.

## Ground rules

- No NuGet packages. .NET 10 / WPF / C# latest / nullable enabled.
- All git I/O is async and cancellable; never block the UI thread.
- Expected git failures return `GitOperationResult.Fail(...)`; only a broken git installation throws.
- One mutating operation = validate inputs, run, refresh the snapshot, update the status bar,
  surface failures through `IDialogService.ShowMessageAsync`.
- Destructive actions (`reset --hard`, discard, delete remote, …) require `ConfirmAsync(..., destructive: true)`.
- Use `Theme.*` brushes only (`{DynamicResource Brush.*}`). If a new semantic colour is genuinely needed,
  add the key to all five `Theme.*.xaml` files and `CONTRACT.md`.
- New views must look correct in both a dark palette and Daylight. Check contrast on primary buttons.
- Keep user-facing strings in English, matching the existing tone ("Could not …", "… failed").
- Update `README.md` feature bullets for every user-visible feature.

---

## Milestone 1 — Commit context actions

**Why:** backporting, repairing mistakes and checking out old commits are currently terminal-only.
Highest value per line of code.

### Service

Add to `IGitService` / `GitService` (follow the existing validation style):

- `Task<GitOperationResult> CherryPickAsync(string root, string sha, CancellationToken ct = default)`
  - `git cherry-pick --no-edit <sha>`; validate `sha` is a full/short SHA (reject leading `-`).
  - On conflict, return failure whose message mentions resolving conflicts in Changes.
- `Task<GitOperationResult> RevertAsync(string root, string sha, CancellationToken ct = default)`
  - `git revert --no-edit <sha>`; for merge commits use `--mainline 1` in v1 (confirm in UI).
- `Task<GitOperationResult> ResetAsync(string root, string sha, ResetMode mode, CancellationToken ct = default)`
  - `git reset --soft|--mixed|--hard <sha>`.
- `Task<GitOperationResult> CheckoutCommitAsync(string root, string sha, CancellationToken ct = default)`
  - `git checkout --detach <sha>`.
- Branch-from-commit reuses `CreateBranchAsync(root, name, startPoint: sha, checkout)`.
- Add `public enum ResetMode { Soft, Mixed, Hard }` to `GitModels.cs`.

### View model (`RepositoryViewModel`)

- Commands registered in the constructor, all gated by `!IsBusy && HasRepository && p is CommitInfo`:
  - `CherryPickCommitCommand`
  - `RevertCommitCommand`
  - `ResetCommitCommand` (parameter: `"soft" | "mixed" | "hard"` or a small `ResetRequest` record)
  - `CheckoutCommitCommand`
  - `CreateBranchFromCommitCommand` (reuse `ShowNewBranchDialogAsync` with the commit SHA as start point)
  - `CopyCommitShaCommand` (clipboard; mirrors existing copy commands)
- After success: `LoadSnapshotPreservingSelectionAsync()`, status message, clear/keep selection sensibly.
- After a conflicted cherry-pick/revert: switch to the Changes view and tell the user to resolve
  (the existing conflict actions are enough for v1; the conflict editor arrives in M6).
- Reset UI flow: show a submenu; `Hard` and `Mixed` require confirmation; `Soft` keeps the working tree.

### UI (`MainWindow.xaml`, History context menu around `CommitHistoryList`)

Add, separated by separators:

- Create branch from commit…
- Checkout this commit (detached)
- Cherry-pick commit
- Revert commit
- Reset to this commit → Soft / Mixed / Hard…
- Copy commit SHA (exists), Copy commit message (exists)

### Tests

In `tests/GitCraft.SmokeTests/Program.cs`, using isolated temp repos:

- Cherry-pick a commit to another branch; verify subject/HEAD and that the original stays intact.
- Revert a commit; verify a new commit exists and the file content is back.
- Reset: soft keeps index/worktree, mixed unstages, hard discards (check changed file contents).
- Detached checkout; verify `RepositoryInfo.IsDetached` and the SHA.
- Create branch at an old commit; verify branch points at that SHA.
- Conflict path: make two branches touch the same line, cherry-pick, assert failure and that a
  cherry-pick is in progress; abort in cleanup.
- Invalid/empty SHA returns a friendly failure.

### Acceptance

- All actions work on a clean tree and refuse to run while busy.
- Destructive resets show a warning that names the branch and target.
- UI refreshes immediately; failures show the git message, not a crash.

---

## Milestone 2 — Tag management

**Why:** tags already appear in History but cannot be created, inspected or removed. Small feature,
rounds out release workflows.

### Models

- `TagInfo` in `GitModels.cs`: `Name`, `TargetSha`, `TargetShortSha`, `IsAnnotated`, `Message`,
  `CreatedAt?`, `Creator?`.
- `TagRequest`: `Name`, `Message`, `Target`, `Annotated`.
- Add `IReadOnlyList<TagInfo> Tags` to `RepositorySnapshot`.

### Service

- `GetTagsAsync(root, ct)` parsing stable output, e.g.
  `git for-each-ref refs/tags --format=%(refname:short)%00%(objectname)%00%(*objectname)%00%(contents:subject)%00%(creatordate:iso-strict)`.
  Treat `*objectname` non-empty as annotated; peel to the commit SHA for display.
- `CreateTagAsync(root, TagRequest request, ct)`:
  - `git tag <name> <target>` for lightweight, `git tag -a <name> -m <message> <target>` for annotated.
  - Validate name with `git check-ref-format refs/tags/<name>`; reject leading `-`.
  - Duplicate name → friendly failure.
- `DeleteTagAsync(root, name, ct)` → `git tag -d <name>`.
- `PushTagAsync(root, name, remote, ct)` → `git push <remote> refs/tags/<name>`; optional
  `PushAllTagsAsync(root, remote)`.
- Include tags in `GetSnapshotAsync` (parallel with commits/branches/changes where practical).

### UI

- Sidebar section `TAGS` under `STASHES` (same visual language as branches/stashes):
  - Double-click: checkout detached at the tag.
  - Context menu: create branch here, push tag to origin, copy name, delete local tag.
- `New tag…` command in the History context menu (tag the selected commit) and a `+` on the TAGS header
  (tag current HEAD).
- New `Views/TagDialog.xaml` + `TagDialog.xaml.cs`, modeled on `MessageDialog`/`PromptDialog`:
  name, message (enabled only for annotated), target display, annotated checkbox.
- `IDialogService.ShowTagDialogAsync(string suggestedName, string targetDisplay, bool annotatedDefault)`.
- `RepositoryViewModel`: `CreateTagCommand`, `DeleteTagCommand`, `PushTagCommand`,
  `CheckoutTagCommand`, `CreateBranchFromTagCommand`.
- After mutations, refresh the snapshot so History decoration updates.

### Tests

- Create lightweight tag; `git cat-file -t` is `commit`, snapshot contains it.
- Create annotated tag; `git cat-file -t` is `tag`, message round-trips.
- Duplicate/invalid name fails; delete removes it.
- Push tag to the demo bare remote; clone/fetch sees it.
- Tag an old commit from History; verify target SHA.

### Acceptance

- Tags visible in the sidebar and History; create/delete/push work; Daylight contrast is fine.

---

## Milestone 3 — Remote and branch hygiene

**Why:** multi-remote and long-lived repos need upstream management and background fetching.
`FetchAsync` already runs `fetch --all --prune`; the remaining gaps are upstream editing and auto-fetch.

### Settings

Extend `AppSettings` (with defaults, normalization, persistence in `RecentRepositoriesStore`,
and smoke coverage):

- `AutoFetchEnabled` (default off)
- `AutoFetchIntervalSeconds` (default 300; separate option list from auto-refresh)

`MainViewModel` gets a second `DispatcherTimer` that calls `GitService.FetchAsync` for the active repo.
Rules:

- Never show the busy overlay; show a quiet status line ("Fetched in background") on success.
- Do not run while another operation is busy.
- No credential prompts in the background: on failure, stay silent (or log one status message) and retry later.
- Auto-refresh and auto-fetch must not fight; fetch first, then refresh if the snapshot changed.

### Service / View model

- `SetUpstreamAsync(root, branchName, upstream, ct)` → `git branch --set-upstream-to=<upstream> <branch>`.
- `UnsetUpstreamAsync(root, branchName, ct)` → `git branch --unset-upstream <branch>`.
- UI: branch context menu `Set upstream…` (only local branches), dialog listing
  `remote/branch` candidates from `RepositoryInfo.Remotes` + remote branches; `Unset upstream`.
- Optional (if time): remote management (`git remote add/remove/set-url`) in Settings or a dialog.
- Surface "gone" upstreams in the branch list (branch exists locally, upstream deleted after prune).

### Tests

- Set upstream on a local branch, push, assert `RepositoryInfo.Upstream`.
- Unset upstream; assert null.
- Fetch with `--prune` after deleting the remote branch; assert the remote-tracking ref disappears.
- Auto-fetch settings round-trip; timer interval normalization.

### Acceptance

- Upstream changes reflect in the header ahead/behind counts; background fetch never blocks the UI.

---

## Milestone 4 — Diff review upgrades

**Why:** review quality is the daily loop. Whitespace noise and weak intra-line highlighting are the
two most common complaints about GUI diffs.

### 4a. Ignore whitespace

- Add `bool ignoreWhitespace` to `GetChangeDiffAsync` / `GetCommitDiffAsync` (or a `DiffOptions` record).
- Add `-w` to the `git diff`/`git show` argument lists.
- Persist `DiffIgnoreWhitespace` in `AppSettings`; expose a toggle next to the **Split** toggle.
- Refresh the current diff when toggled; staging hunks must keep using the existing raw diff path
  (never stage the whitespace-ignored text).
- Tests: a whitespace-only edit produces no lines with `-w` and does with the default.

### 4b. Intra-line word highlights

- Extend `DiffLine` with `IReadOnlyList<DiffSegment> Segments` (default `Array.Empty`), where
  `DiffSegment { string Text; bool Changed }`.
- In `DiffParser`, pair deletion/addition lines inside a hunk (same index order, equal counts, or
  nearest neighbour). Compute common prefix/suffix tokens and mark the middle as changed.
  - Tokenize on word boundaries and whitespace; fall back to whole-line highlighting when the
    similarity is too low or the line is huge.
  - Do not change `RawText`; hunk staging depends on it.
- Render segments in the unified and side-by-side templates: each segment as a `Run` inside a
  `TextBlock`; changed runs use a slightly stronger background derived from the diff colour
  (add new brushes only if a theme-safe `Opacity`/overlay won't work).
- Tests: parser unit tests for identical lines, one-word changes, line-prefix changes, empty lines.

### Stretch (only if the above lands comfortably)

- Expand/collapse unchanged context: parser `contextLines` (default 3) plus an "Expand" affordance.
- Image diff preview and syntax highlighting are explicitly **not** in this milestone; add them to the backlog.

### Acceptance

- Toggling whitespace refreshes both unified and split views.
- Word highlights are readable in Midnight, Ember and Daylight (no hard-coded colours).
- Diff hunk stage/unstage/discard still works unchanged.

---

## Milestone 5 — Reflog and undo

**Why:** a GUI should make destructive operations recoverable. This is the safety net that lets users
trust the app.

### Service

- `GetReflogAsync(root, max, ct)` parses
  `git reflog --date=iso-strict --format=%h%x00%gd%x00%gs%x00%cd` into `ReflogEntry`
  (`Sha`, `Selector`, `Action`, `Date`, `IsHead`). Cap at a few hundred entries.
- Reuse `ResetAsync` for "reset to this reflog entry" and
  `CreateBranchAsync(root, name, startPoint: sha, checkout: false)` for "branch here".
- Optional: `git reflog expire` is **not** exposed in v1.

### Undo design (keep it explicit and safe)

- Track the last mutating operation in `RepositoryViewModel`: a small `UndoOperation` record with
  description, `HeadBefore`, `HeadAfter`, branch before/after, and (for branch deletes) branch + SHA.
- Only offer **Undo** for operations GitCraft initiated and can reverse exactly:
  - commit / amend / merge / cherry-pick / revert / reset / checkout that moved HEAD,
  - local branch delete.
- Undo commit: `git reset --soft <HeadBefore>` (keeps changes staged).
- Undo branch delete: recreate the branch at the recorded SHA.
- If `HEAD` no longer matches `HeadAfter`, disable undo and explain why (the user changed the repo).
- Show undo in the status bar/toast for a short window and/or a small button next to History actions.
  Do not bind it to `Ctrl+Z` globally in v1 (typing must keep working); a scoped button is enough.

### UI

- Reflog viewer: a modal window or a History header toggle ("Reflog") listing entries with
  `Create branch here`, `Reset to here…` (soft/mixed/hard), `Copy SHA`.
- All reset actions use the same confirmation rules as M1.

### Tests

- Make 2 commits, reset hard, restore the old HEAD through a reflog entry.
- Delete a branch, undo recreates it at the same SHA.
- Reject undo after an external `git commit` changes HEAD.
- Reflog parse handles detached HEAD, merge entries and dates.

### Acceptance

- Restoring a reset never loses commits that are still in the reflog.
- Undo is only enabled when it is provably safe.

---

## Milestone 6 — Conflict editor

**Why:** file-level ours/theirs is not enough for real merges. This is the largest feature in the plan;
phase it.

### Phase 6a — operation state

- Add `RepositoryOperation` to `RepositoryInfo` (`None`, `Merge`, `Rebase`, `CherryPick`, `Revert`)
  and `ConflictedFileCount`.
- Detect state via `.git/MERGE_HEAD`, `rebase-merge/`, `rebase-apply/`, `CHERRY_PICK_HEAD`,
  `REVERT_HEAD` (read-only checks; expose a service helper rather than parsing paths in the VM).
- UI banner above Changes: "Merge in progress — Continue / Abort", same for rebase/cherry-pick/revert.
- Service: `ContinueOperationAsync(root)`, `AbortOperationAsync(root)` mapping to
  `git merge --continue|--abort`, `git rebase --continue|--abort`, etc., with
  `GIT_EDITOR=true` to avoid opening an editor.

### Phase 6b — three-way conflict editor

- Service:
  - `GetConflictVersionsAsync(root, path)` → base (`:1:`), ours (`:2:`), theirs (`:3:`) via
    `git show`; treat missing stages as empty (add/add, delete/modify).
  - `WriteResolvedFileAsync(root, path, content)` writes UTF-8 (preserve BOM if the file had one)
    and stages with `git add -- <path>`.
- Parser: `ConflictParser` for conflict markers (`<<<<<<<`, `|||||||`, `=======`, `>>>>>>>`) with
  both the 2-way and diff3 shapes; expose chunks with ours/base/theirs text.
- UI: `Views/ConflictDialog.xaml` (or a dedicated tab):
  - Base / Ours / Theirs panes plus a merged preview; chunk toolbar: **Ours**, **Theirs**, **Both**,
    and direct editing for hand resolution.
  - Save + mark resolved; next conflicted file navigation; `Continue` becomes enabled when none remain.
- Keep the existing quick file-level actions (ours/theirs/mark resolved) in the context menu.
- Fall back to opening the file in the external editor when marker parsing fails.

### Tests

- Create a real conflict in a temp repo; assert conflicted state and counts.
- Parse ours/base/theirs chunks; resolve with ours, theirs and both; verify file content and `git add`.
- Continue and abort for merge, cherry-pick; add rebase if the harness can drive it non-interactively.
- Delete/modify and add/add conflict shapes.

### Acceptance

- A user can complete a merge entirely in the app, with no terminal fallback for common conflicts.
- Aborting restores the pre-merge state.

---

## Milestone 7 — File history and blame

**Why:** debugging and code review need "who changed this" and "what changed in this file over time".

### Service

- `GetFileHistoryAsync(root, path, max, followRenames, ct)`:
  `git log --follow --format=%H%x00%h%x00%an%x00%ae%x00%aI%x00%s --name-status -- <path>`.
  Return `FileHistoryEntry` (commit info + change kind + old/new path).
- `GetFileDiffAsync(root, sha, path, ct)`:
  `git show --no-color --format= --patch <sha> -- <path>` (reuse `DiffParser`).
- `GetBlameAsync(root, path, ct)`:
  `git blame --line-porcelain -- <path>` → `BlameLine { LineNumber, Text, Sha, ShortSha, Author, Date }`.
  Cap file size/line count; surface a friendly message for binary/large files.
- Validate paths stay inside the repository (reuse the existing path guards).

### UI

- File context menu (Changes and commit file chips): `File history`.
- A right-side panel or dialog showing the file's commits; selecting one shows the file diff.
- `Blame` toggle in the file history view (or a dedicated dialog) with a gutter:
  SHA, author and date per line; click a line to diff that commit.
- Reuse graph/commit row styling so it does not look like a separate app.
- Open at commit: optional `git show <sha>:<path>` exported to a temp file + external editor.

### Tests

- File history includes only commits touching the path, newest first.
- Rename following finds pre-rename commits (`--follow`).
- Blame line count matches the file; first line attributes the expected commit/author.
- Binary file returns a friendly empty/guarded result.

### Acceptance

- Works on files in subdirectories and paths with spaces/unicode.
- Large files are guarded (no UI freeze).

---

## Milestone 8 — Quick completions: stash detail, remote management, `.gitignore`, operation log

**Why:** these finish sections that already exist (stashes, remotes in the header) and close two
daily annoyances (ignoring a stray file, diagnosing a failed push/pull). Each item ships on its own;
grouped here only because all four are small.

### 8a. Stash detail view

- Service: `GetStashDiffAsync(root, stash, ct) → DiffDocument` via `git stash show -p <ref>`
  (verify `--include-untracked` behaviour against a fixture that stashed untracked files before
  finalizing the argument list), and `CreateBranchFromStashAsync(root, name, stash, ct)` via
  `git stash branch <name> <ref>`. Validate the stash ref (`stash@{n}` shape, reject leading `-`).
  Confirm in a fixture what `git stash branch` does to the stash entry on clean apply and reflect
  that in the confirmation/status text.
- UI: single-clicking a stash row stays selection-friendly, so open the detail from a context-menu
  item **View stash…** and a hover button. New `Views/StashDetailDialog.xaml` modeled on
  `FileHistoryDialog` (loads through `IDialogService` callbacks): header with message/branch,
  per-file chips, unified diff (split view is a stretch), buttons **Apply**, **Pop**,
  **Create branch from stash…**, **Drop**. Applying a single file out of a stash
  (`git restore --source=<ref> -- <path>`) is a stretch goal, not v1.

### 8b. Remote management

- Model: `RemoteInfo { Name, Url, PushUrl }`. Add `GetRemotesAsync(root, ct)`
  (`git remote` + `git remote get-url [--push] <name>` per remote). Keep
  `RepositoryInfo.Remotes` (names only) working for existing callers/tests.
- Service: `AddRemoteAsync(root, name, url)`, `RemoveRemoteAsync(root, name)`,
  `SetRemoteUrlAsync(root, name, url, pushOnly)` mapping to `git remote add|remove|set-url`.
  Validate names (no leading `-`, no whitespace) and reject duplicates with a friendly failure.
  Never put credentials from a URL into the operation log (see 8d redaction).
- UI: a **Remotes…** dialog (from Settings, M9, or a header context button) listing
  name/URL/push-URL with Add, Edit URL, Remove (confirmed), Copy URL, **Fetch** and
  **Push current branch to this remote**. The header Push button keeps today's auto behaviour;
  the dialog is where a non-`origin` remote is chosen. “Open remote in browser” (converting an
  SSH URL to HTTPS) is a stretch item.
- Tests: in an isolated temp repo with a local bare remote — add, set-url (fetch and `--push`
  separately), duplicate/invalid name failures, remove, then push to the non-default remote and
  assert the bare repo received the branch.

### 8c. Add to `.gitignore`

- Service: `AddToGitIgnoreAsync(root, path, ct)`. Refuses tracked files (check
  `git ls-files --error-unmatch -- <path>`; message suggests `git rm --cached` instead) and any
  path that escapes the repository root after canonicalization. Creates the root `.gitignore`
  when missing, guarantees a trailing newline before appending, and skips duplicates (compare
  normalized). Entry is root-anchored (`/src/foo.log`, `/build/` for a directory); `#`, `!`,
  `[` in names are escaped per gitignore rules. Nested per-directory `.gitignore` files are out
  of v1 scope.
- UI: context-menu item **Add to .gitignore** on untracked files only; success refreshes the
  snapshot (the file leaves the Unstaged list).
- Tests: new file, existing file without trailing newline, duplicate entry, filename with spaces
  and `#`, directory path, tracked-file refusal, path outside the repo.

### 8d. Operation log panel

- New `Services/OperationLog.cs`: thread-safe, in-memory, bounded (500 entries), session-only
  (nothing persisted — avoids leaking URLs with tokens into `settings.json`).
  `OperationLogEntry { Timestamp, RepoRoot?, Operation, CommandLine, Success, ExitCode?, Duration, Message }`.
  `GitService` records one entry per high-level operation (it knows the friendly operation name);
  exit code/duration/`CommandLine` come from `GitCommandRunner`'s existing result/display string.
- **Redaction is mandatory:** strip userinfo from URLs (`https://user:***@host/…`), never log
  environment values, credential-helper output, or commit signing material. The redactor is a
  pure function with its own tests.
- UI: a **Log** button in the status bar opens `Views/OperationLogDialog.xaml` — newest first,
  text filter, repo filter, **Copy log** (for bug reports), **Clear**. Works from the welcome
  screen too (empty state explains why).
- Tests: success and failure entries recorded, URL redaction, 500-entry cap eviction, clear.

### Acceptance (M8)

- Stash diff opens without applying anything; create-branch-from-stash round-trips.
- Remote add/edit/remove and non-origin push work; header Push behaviour unchanged.
- Ignoring an untracked file never touches a tracked one and survives a missing `.gitignore`.
- Log panel shows real commands from the current session with secrets redacted.

---

## Milestone 9 — More Settings

**Why:** deployment polish that also unblocks M11 (word wrap) and M8b (Remotes dialog home).

Extend `AppSettings` (defaults + normalization + `RecentRepositoriesStore` round-trip + smoke
coverage, like the existing fields). GitCraft-only preferences pass flags to git; v1 never rewrites
the user's own git config.

| Setting | Behaviour |
|---|---|
| `GitExecutablePath` | Explicit `git.exe`. Blank = current PATH resolution plus Program Files/LocalAppData fallbacks. `GitCommandRunner` receives the configured path from `GitService` (set at startup and on Settings change); a configured-but-missing path falls back and says so in the status bar once. |
| `DefaultCloneDirectory` | Initial folder suggested by the Clone dialog instead of the current default. |
| `CommitTemplatePath` | When it points at an existing file, a *new empty* commit draft is prefilled with its contents (per tab, never overwriting typed text). Missing file = silently ignored. |
| `SignCommits` | Adds `-S` to commit. Uses the user's existing signing key/config; no key picker in v1. GPG failures surface through the normal git error path. |
| `ExternalEditorCommand` | Override used by “Open at commit”, the conflict-editor fallback, and any open-file action. Treated as an executable path only (no shell parsing) so arguments cannot be injected. Blank = OS file association (today's behaviour). |
| `DiffWordWrap` | Persisted diff word-wrap toggle (consumed by M11); also surfaced as a header toggle that writes back to the setting. |

Stretch, only with a real entry point in the same milestone: external diff/merge tool launchers
(diff-header button, temp old/new files). Do not add three tool-path fields with no button that
uses them.

UI: new **Git** section in the Settings overlay (git path with browse, clone folder with browse,
template path, sign-commits check) and the word-wrap toggle with the other Diff controls.
Tests: settings round-trip and normalization (blank/whitespace paths → null), commit template
prefill rules in the view model, `-S` argument present when signing is on (assert via
`GitCommandRunner` command-line capture in the harness), git-path fallback choice is a pure
function so it can be unit-tested without touching PATH.

---

## Milestone 10 — History scaling: load more, smart filters, full commit message

**Why:** History is hard-capped at 200 commits (`GetCommitsAsync(maxCount = 200)`), the text
filter only sees those 200, and only the subject line is captured at all. All three hurt in any
long-lived repository.

### 10a. Load more history

- Keep the existing `GetCommitsAsync(root, maxCount, includeRemoteBranches, ct)` signature; the
  view model owns a session `HistoryLimit` (starts 200, “Load more” adds 200, hard cap 2000 with
  a status note). Loading more calls the service directly and replaces `Commits` — it must not
  reload the whole snapshot (branches/changes) — preserving the selected commit by SHA and
  re-running `CommitGraphLayout.Apply` over the full list so lanes stay aligned.
- UI: footer button in the History list, **Load more history**, visible only when the fetched
  count equals the limit, plus a count label (“200 commits”). Auto-load near scroll-end is a
  stretch. Toggling remote branches or applying a server-side filter (10b) resets the limit
  logic consistently — document the chosen rule in the VM and test it.

### 10b. Smart filters

- Model: `HistoryQuery { MaxCount, IncludeRemoteBranches, Text?, Author?, Path?, Since?, Until? }`
  in `GitModels.cs`; new service overload `GetCommitsAsync(root, HistoryQuery, ct)` (old
  signature delegates with defaults). Server-side args: `--author=<author>`, `--since/--until`
  (ISO dates), and `-- <path>` for path filtering (no `--follow` for the commit list). Validate
  the path stays inside the repo; reject a leading `-` in author/text values.
- Preserve today's text-filter semantics (subject/author/SHA, client-side over fetched rows) so
  `Ctrl+F` behaves identically; path/author/date narrow the *fetched* set server-side. Note in
  the UI that text search covers loaded commits when no server filter is active.
- UI: filter chips row above the history list — existing search box plus Author…, Path…,
  From/To date pickers, and **Clear filters**. Active chips are removable individually.
  “Filter by this file” from the File history entries is a natural shortcut into the Path chip.
- Tests: isolated temp repo with loop-generated commits — path filter returns only touching
  commits, author and date-range boundaries, load-more past 200 includes older commits with
  correct graph parents, filters + load-more combined, invalid path/author rejected,
  `includeRemoteBranches = false` still honoured under a query.

### 10c. Full commit message

- Model: add `Body` to `CommitInfo` (full message minus nothing — subject stays the first line).
  Extend the `GetCommitsAsync` format with `%B` as the last field before the `%x1e` record
  separator; update the parser field count and keep NUL/unit-separator robustness. Body text may
  contain newlines and trailers (`Co-authored-by:`) — preserve verbatim, normalize CRLF.
- UI: commit detail card shows the body under the subject in a selectable, wrapping text block,
  with **Copy full message**. The existing client text filter also matches `Body`.
- Tests: multiline body, no-body commit, trailer lines, body containing separator-like text,
  empty-repo case. Watch performance at the 2000-commit cap; if body fetch measurably slows the
  snapshot, fall back to a lazy `GetCommitMessageAsync(root, sha)` — decide with a measurement,
  not a guess.

---

## Milestone 11 — Diff polish: context expand, word wrap, image preview

**Why:** M4 shipped ignore-whitespace and word highlights; these are the remaining review-quality
items from that milestone's stretch list, plus GitCraft's persisted word-wrap setting (M9).

### 11a. Expand unchanged context

- Model: extend `DiffOptions` with `ContextLines` (default 3). `GitService` passes `-U<n>`
  (clamped, e.g. ≤ 9999) for change and commit diffs. The parser needs no change — line numbers
  come from the hunk headers git emits — but add a parser test with `-U10` output.
- UI: an expand glyph on each hunk header (“Show more context”) and an **Expand all** toggle in
  the diff header. Expansion re-fetches the current file/commit diff with larger context and
  swaps it in, preserving per-file chip selection. Adjacent hunks merging into one larger hunk
  under big context is acceptable v1 behaviour.
- Safety: hunk stage/unstage/discard stay **disabled unless `ContextLines == 3`** (same guard
  pattern as Ignore ws) until a test proves `git apply` round-trips expanded hunks.

### 11b. Word wrap

- Wire `DiffWordWrap` (M9) into the unified and split renderers (`Controls/DiffTextBlock.cs` /
  line templates): wrapped mode disables horizontal scrolling for diff text, keeps the
  old/new number columns fixed, and keeps split-view pairing unchanged.
- Tests: layout-level assertions are thin in the smoke harness, so cover the toggle plumbing
  (setting → VM → reload-free visual switch) and manually smoke both themes, per the checklist.

### 11c. Image / binary preview

- Service: `GetImagePairAsync(root, path, beforeRev, afterRev, ct) → DiffImagePair?` returning
  PNG/JPEG-sized byte payloads (cap ~20 MB each) plus width/height when decodable. `afterRev`
  null = working tree; `beforeRev` null = file did not exist. Validate `path` inside the repo
  and revs with the existing safe-ref check; never build `rev:path` from unvalidated input.
  Detect images by magic bytes, not extension alone. Reuse the size/binary guards already in
  `GetChangeDiffAsync`.
- UI: when the selected file is an image, the diff pane shows **Before / After** images side by
  side (or stacked in narrow panes) with dimensions and file sizes, and an **Open externally**
  button. A wipe/slider compare is a stretch. Non-image binaries keep today's metadata message,
  now with size/type lines. Frozen `BitmapImage`s (`CacheOption.OnLoad`) so the UI thread can
  drop the source bytes.
- Tests: magic-byte detection, oversized/invalid payloads return null with the standard guard
  message, path-traversal and bad-rev rejection, `beforeRev` null (new image) and deleted-image
  cases. Manual visual smoke in Midnight + Daylight.

---

## Milestone 12 — Merge options + branch hygiene

**Why:** `MergeBranchAsync` is a single fixed `git merge --no-edit`, and the branch list hides
which branches are already merged or stale — the two things users need before cleaning up.

### Service

- Model: `MergeMode { Merge, Squash, NoCommit }` + `MergeOptions { Mode }` in `GitModels.cs`;
  overload `MergeBranchAsync(root, branchName, MergeOptions, ct)` (existing signature delegates
  with `Merge`). Squash → `git merge --squash --no-edit <branch>` and leave the result staged
  for the Changes composer (status message says so). NoCommit → `git merge --no-commit --no-edit`.
  Conflicts still surface through the operation banner.
- `RebaseBranchOntoAsync(root, branchName, ontoBranch, ct)`: checks out `branchName`, runs
  `git rebase <ontoBranch>`, and **leaves the source branch checked out** (that is where a
  conflicted rebase must be resolved anyway); the status message names the branch now checked
  out. Confirm dialog must say this plainly.
- Branch hygiene data: extend `BranchInfo` with `IsMergedIntoCurrent` (from
  `git branch --merged <current>`) and per-local-branch `Ahead`/`Behind` versus its upstream
  (`git rev-list --left-right --count <upstream>...<branch>`, local branches only, so the cost
  stays bounded). Gone-upstream handling from M3 is unchanged.
- `DeleteMergedBranchesAsync(root, ct) → GitOperationResult` (with the deleted names in the
  output/message): deletes local branches merged into current, **excluding** the current
  branch, the default branch, and any branch checked out in a worktree (M14). One pass, each
  deletion `git branch -d`; failures (e.g. a branch became unmerged mid-loop) are reported per
  branch, not fatal to the sweep.

### UI

- `Views/MergeDialog.xaml` (modeled on `NewBranchDialog`): source → target summary, radio choices
  Merge commit / Squash / Merge without committing / Rebase source onto current, with one-line
  explanations. Replaces the direct merge context-menu action.
- Branch rows: muted **merged** pill, ↑n/↓n against upstream for local branches; Local header
  gains **Delete merged branches…** (confirmed, lists names/count; button hidden/disabled when
  nothing is merged).
- Undo: merges/rebases that moved HEAD record an `UndoOperation` as today; squash/no-commit do
  not move HEAD, so they get no Undo entry (reflog still covers recovery).

### Tests

Isolated repos: squash leaves changes staged and creates no commit; no-commit likewise; conflict
path reuses the banner assertions; rebase-onto moves the source branch and leaves it checked
out; merged flags correct after a merged and an unmerged branch; cleanup deletes only merged,
non-default, non-current branches; per-branch ahead/behind after diverging an upstream.

---

## Milestone 13 — Interactive rebase editor

**Why:** the last terminal-only everyday operation. The risky infrastructure already exists —
operation detection, conflict editor, continue/abort — so this milestone is mostly a plan editor
plus a reliable way to feed the plan to git.

### Phasing (spike first)

- **Phase A — plan + execution spike.** Before building UI polish, prove the execution mechanism
  on Git for Windows: generate the todo plan in a temp file and drive
  `git rebase -i <base>` with `GIT_SEQUENCE_EDITOR` pointing at a small script GitCraft writes
  (invoked through the bundled `sh` or PowerShell — pick by spike result, document the choice).
  Prepared messages for reword/squash live in the same temp folder; the editor script copies
  them in when git opens the message editor. If reword proves fragile, ship Phase A with
  pick/drop/reorder/squash/fixup and defer reword.
- **Phase B — editor UI.** `Views/RebaseDialog.xaml`: commits `base..HEAD` in chronological
  (todo) order, action dropdown per row (Pick, Reword, Squash, Fixup, Drop, Edit), up/down
  move buttons plus keyboard shortcuts, reword message prompt (reuse `PromptDialog` pattern).
  Validation mirrors git's rules: first row cannot be squash/fixup, at least one pick/reword/
  edit must remain, dropping everything is refused.

### Service

- Model: `RebaseAction { Pick, Reword, Squash, Fixup, Drop, Edit }`,
  `RebaseTodoEntry { Sha, ShortSha, Subject, Action, Message? }`.
- `StartInteractiveRebaseAsync(root, baseSha, entries, ct)`:
  - Guards: clean tracked tree (staged/unstaged changes refuse; untracked may stay),
    not detached, `baseSha` is an ancestor (`git merge-base --is-ancestor`), range non-empty,
    plan validation as above. Invalid plan → friendly failure, repo untouched.
  - **Public-history warning data:** the dialog shows how many commits in the range are already
    on the upstream (`git rev-list <base>..HEAD --not @{upstream}` count when an upstream
    exists) and warns that rewriting them needs a force-push. Soft warning, not a block.
  - Runs the spike-proven sequence-editor mechanism with a per-call timeout; conflicts stop the
    rebase and land in the existing operation banner (Continue/Abort + conflict editor work
    unchanged). Success records an `UndoOperation` (HEAD before/after) like other HEAD moves.
- Out of scope: `--autosquash`, `--exec`, `--onto` arbitrary bases beyond `<baseSha>`, editing
  `HEAD` during an `edit` stop beyond Continue/Abort.

### Tests

Isolated repo with 4 independent commits: reorder swaps subjects; drop removes a commit;
squash combines into one commit (message = prepared combined text); fixup keeps only the pick's
message; conflict mid-rebase stops with operation state detected and abort restores the original
HEAD; invalid plans (leading squash, all dropped) fail without touching the repo; dirty-tree and
detached-HEAD refusals. Manual smoke: a reword (Phase B) and an `edit` stop → Continue.

---

## Milestone 14 — Worktrees

**Why:** linked worktrees are how multi-branch work happens without stashing; today GitCraft users
must leave the app to create one, and a worktree opened cold looks like any other folder.

### Service

- Model: `WorktreeInfo { Path, HeadSha?, Branch?, IsMain, IsLocked, LockReason?, IsPrunable }`.
- `GetWorktreesAsync(root, ct)` parses `git worktree list --porcelain` (handle CRLF and paths
  with spaces — path is the rest of the line; `branch`, `detached`, `locked`, `prunable`
  records). `AddWorktreeAsync(root, path, branchName, createBranch, startPoint?, ct)`:
  `git worktree add [-b <name>] <path> [<startPoint>]` with the path validated outside the repo
  tree (git refuses nested worktrees anyway — surface its message). `RemoveWorktreeAsync(root,
  path, force, ct)` refuses dirty worktrees unless forced (git enforces this; the confirm
  dialog says so). Optional `PruneWorktreesAsync` (`git worktree prune`).
- Note: git itself refuses to check out the same branch twice; that error already surfaces
  friendly through `GitOperationResult`.

### UI / VM

- **Worktrees…** dialog (header button or Settings-adjacent entry): list with branch/HEAD,
  main-worktree marker, locked/prunable badges; actions **Open as tab** (existing
  `MainViewModel.OpenRepositoryAsync` — each worktree is just another repo tab with its own VM),
  **Remove…** (confirmed), **Add worktree…** opening a small dialog (folder picker, branch name
  or pick existing branch, “create new branch” toggle + start point).
- The sidebar branch list needs no change: a branch checked out in another worktree shows
  git's checkout refusal when double-clicked, which is the correct signal.

### Tests

Isolated lab: add a worktree on a new branch, commit there, assert the main tree is untouched
and the worktree lists with the right branch; remove clean worktree; dirty-remove refusal and
`--force` path; locked/prunable porcelain fixtures parsed purely; duplicate-branch add fails
friendly.

---

## Milestone 15 — Submodules + Git LFS awareness

**Why:** repos with submodules or LFS currently show confusing diffs (pointer text, “dirty”
submodule paths) and GitCraft offers no way to init/update them without a terminal. Scope is
*awareness + the two common operations*, not a full submodule/LFS manager.

### Submodules

- Model: `SubmoduleInfo { Name, Path, Url?, HeadSha?, State }` where `State` is
  `Uninitialized | Initialized | OutOfDate | Conflicted` from the `git submodule status
  --recursive` prefix (`-`, space, `+`, `U`).
- Service: `GetSubmodulesAsync(root, ct)` (status + `.gitmodules` URLs via
  `git config --file .gitmodules --get-regexp` when present) and
  `UpdateSubmoduleAsync(root, path?, ct)` mapping to
  `git submodule update --init [-- <path>]`. Absent `.gitmodules` → empty list, never an error.
  Local-path submodule URLs need `protocol.file.allow=always` in test fixtures only; production
  respects the user's config.
- UI: **Submodules…** dialog (same entry area as Worktrees…) listing path/state/URL with
  **Update** (single), **Update all**, and **Open as tab**. Changes rows inside a submodule get
  no special casing in v1 beyond the dialog; a “dirty submodule” hint in the row tooltip is a
  stretch.

### Git LFS

- Detection: `git lfs version` succeeds (pure availability check, cached per session) and
  `git lfs ls-files` (JSON via `System.Text.Json` — no NuGet) for `LfsFileInfo { Path, Sha }`.
  Load once per snapshot refresh and only when LFS is present; any failure degrades to “no LFS
  info”, never an error dialog — mirroring the background-fetch silence rule.
- UI: an **LFS** pill on matching Changes rows and in the diff header; when a pointer file is
  selected, the diff header explains it is an LFS pointer (size from the pointer content when
  parseable) instead of showing raw pointer text as if it were the file. Stretch: **Pull LFS
  objects for this file** (`git lfs pull --include=<path>`) button in that header.
- Tests: pure parsers against captured `submodule status` and `lfs ls-files` fixtures (all
  prefix states, paths with spaces); integration with a real temp submodule (file-protocol
  allowed in the fixture); LFS integration runs only when `git lfs` exists on the test machine
  and asserts empty-info behaviour otherwise.

---

## Backlog (after the milestones above)

Carried over from the previous backlog and not superseded by M8–M15:

| Feature | Notes | Effort |
|---|---|---|
| Command palette (`Ctrl+K`) | Actions + jump to branch/commit/file across tabs. | Medium |
| Syntax highlighting | Needs a tokenizer without NuGet; language-agnostic fallback acceptable. M11c covers images, not code colouring. | Medium |
| Accessibility pass | Keyboard navigation, AutomationProperties, high-contrast sanity. | Medium |
| Localization | Extract strings; English-only resource file first. | Large |

## Testing and verification checklist

Run for every milestone:

- `dotnet build GitCraft.sln -c Release` — zero warnings.
- `dotnet run --project tests\GitCraft.SmokeTests\GitCraft.SmokeTests.csproj -c Release` — all pass.
- Manual smoke in both **Midnight** and **Daylight**:
  - new menus/dialogs readable and keyboard-navigable,
  - destructive operations show confirmations,
  - cancel/escape paths leave the repo untouched,
  - errors show the git message without crashing,
  - refresh after the operation updates tabs/sidebar/graph.
- Update `README.md` features and, if a new shortcut is added, the shortcut table.
- If the smoke harness needs new fixtures, extend `tools/create-demo-repo.ps1` **or** build them inside
  the test; do not rely on the shared lab being in a particular state.
- Run `git diff --check` before committing.

## Risks and decisions to make while implementing

- **Merge reverts** need a mainline parent. V1 uses `-m 1` with a clear confirmation; a parent picker
  can come later.
- **Hard reset** is unrecoverable through the UI unless reflog lands first. Consider shipping M5
  before exposing `--hard` broadly, or keep the confirmation explicit.
- **Undo** must never guess. If the recorded `HeadAfter` does not match, refuse and point at Reflog.
- **Auto-fetch** must not trigger credential dialogs or steal focus; silent failure is intentional.
- **Conflict editor** is the riskiest milestone. Ship 6a (state + continue/abort) first, then 6b.
- **`--follow` and blame** can be slow on huge histories/files; cap results and keep cancellation wired.
- **Parsing** must be locale-independent: use `--format` with NUL separators, not human-readable output.
- **Theme changes**: if a new colour key is unavoidable, add it to all five palettes, update
  `CONTRACT.md` section 4, and verify `ThemeManager` applies it (see the required-key test script
  used for the theme work).

## Suggested order

1. M1 commit actions
2. M2 tags
3. M3 remote hygiene
4. M4 diff upgrades
5. M5 reflog/undo
6. M6 conflict editor (6a then 6b)
7. M7 file history/blame

M1–M3 form a natural first release. M4 is a strong second release. M5–M7 are the "power user" arc.

### Next-round order (M8–M15)

1. M8 quick completions (each of 8a–8d ships independently; order inside the milestone is free)
2. M9 more settings (word-wrap field unblocks M11b)
3. M10 history scaling (removes the user-visible 200-commit wall)
4. M11 diff polish
5. M12 merge options + branch hygiene
6. M14 worktrees, then M15 submodules/LFS (independent of M13; do whenever there is a gap)
7. M13 interactive rebase editor last — the spike in Phase A decides its real cost
