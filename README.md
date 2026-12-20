# GitCraft

A modern, fast Windows Git client built with .NET 10 and WPF. GitCraft focuses on the everyday
Git workflow: open a repository, browse branches and history, review beautiful diffs, stage
changes, commit, push, pull and branch — without leaving the app.

![GitCraft](docs/screenshot.png)

## Features

- **Repository root folder & browser** — on first start GitCraft asks for the local folder that contains
  your repositories and remembers it (changeable in Settings). New clones are suggested inside it, and
  the **Browse repositories** button in the title bar (`Ctrl+Shift+R`, also on the welcome screen) opens
  a dialog that lists the root's subfolders with a green **Repository** badge on every folder that
  contains a `.git` entry; plain folders can be browsed into (double-click, `Enter`, or the chevron) to
  list their subfolders — repositories first, with a filter box — and repositories already open in a tab
  carry an **Open** badge. Double-click (or **Open repository**) opens the chosen repository in a tab.
- **Repository open** — open any folder inside a Git repository (the repo root is detected), clone a
  repository from a remote URL into a new folder under the root folder, recent repositories, open in
  Explorer, open a terminal in the repo folder, drag & drop a folder onto the window.
- **Multiple repositories** — every repository opens in its own tab in the strip under the title bar. Tabs
  keep their own selection, diff and draft commit message, and the open tabs (plus the active one) are
  restored on the next start. Closing the last tab returns to the welcome screen.
- **Branches** — local and remote branches as a tree (the LOCAL and REMOTE sections are expanded by
  default; click a header to collapse it): branches created from another branch are nested
  under it, with the default branch first, box-drawing guides, search, checkout, create a branch from
  any branch, merge, delete, copy name. **Merge into current…** opens a dialog to merge with a merge
  commit, squash into the index, merge without committing, or rebase the source branch onto the current
  one (which checks the source branch out and stays there, so a conflicted rebase is resolved in place);
  squash and no-commit leave the result staged in the Changes tab. Branches already merged into the
  current branch carry a muted **merged** pill, every local branch shows its ↑ahead/↓behind counts
  against its upstream, and the LOCAL header's **Delete merged** (trash icon) button sweeps merged branches away in
  one confirmed pass (the current branch, the default branch and branches checked out in a worktree are
  kept). Right-click a local branch to set its upstream (with a list of
  remote-tracking candidates) or remove it; branches whose upstream was deleted on the remote are marked
  **gone**. Parentage comes from the branch reflog and, when that is not available, from the commit graph.
- **Working changes** — staged / unstaged / untracked / conflicted files, stage and unstage single files
  or everything, stage/unstage/discard individual hunks from the diff, discard one file, all unstaged
  changes, or every uncommitted change (including untracked files), live file status. Right-click an
  untracked file → **Add to .gitignore** appends a root-anchored entry to the root `.gitignore` (creating
  it when missing), so the file leaves the Unstaged list; a tracked file is refused with a
  `git rm --cached` hint instead, since ignoring cannot untrack it. Merge conflicts
  can be settled from a file's context menu by keeping your side or the incoming side, or by marking a
  hand-edited file resolved. Right-click → **Edit conflict…** opens a three-way editor (base / ours /
  theirs plus the merged result): choose **Ours**, **Theirs** or **Both** per conflict chunk or edit the
  text yourself — saving stages the file as resolved and moves on to the next conflicted file.
  Delete/modify conflicts can be settled by keeping the modified version or deleting the file, and
  anything the editor cannot parse (for example a binary file) opens in your default editor instead.
- **Operations in progress** — when a merge, rebase, cherry-pick or revert stops on conflicts, a banner
  above the changes names the operation and how many files still conflict. Resolve the files in the
  **Changes** tab, then **Continue** becomes enabled and finishes the operation with its default commit
  message; **Abort** (after a confirmation) cancels it and restores the repository to its state from
  before the operation started.
- **Stashes** — a `STASHES` sidebar section (collapsed by default; click its header to expand) lists your stashes; stash all changes (including untracked
  files) with an optional message, apply/pop a stash (double-click applies), and drop stashes.
  Right-click a stash (or hover and choose **View**) to open its details: the message and branch it was
  saved on, one chip per saved file with the unified diff — including files that were untracked when
  the stash was made — all without applying anything. From there you can **Apply**, **Pop**, **Drop**,
  or **Create branch from stash…**, which creates a branch at the commit the stash was based on, checks
  it out and applies the stash there (a clean apply removes the stash entry; if the stash cannot be
  applied, the new branch stays checked out and the stash is kept, and the message says so).
- **Tags** — a `TAGS` sidebar section (collapsed by default, so tab switching stays instant in repositories
  with many tags; click its header to expand) lists local tags (annotated ones with their message), double-click to
  check out the tag’s commit detached, and right-click to create a branch there, push the tag to the remote,
  copy its name or delete it. Create lightweight or annotated tags at `HEAD` or at any commit from the
  History context menu, with a suggested next semantic version.
- **Diffs** — fast, colorized unified diffs with old/new line numbers, hunk headers, addition/deletion
  counts, binary and large-file guards, and word-level highlights on changed lines; a **Split** toggle
  shows the old and new versions side by side, **Ignore ws** hides whitespace-only edits from the
  review (persisted between sessions; hunk actions stay off while it is active so raw patches are never
  staged by mistake), and **Wrap** wraps long lines instead of scrolling sideways (line numbers stay
  put; the choice is persisted too). **Expand all** in the diff header (or the chevron on a hunk
  header) widens the context to the whole file so neighbouring hunks merge into one — hunk
  stage/unstage/discard pause while expanded, for the same raw-patch safety reason. Changed images
  preview **Before / After** with format, dimensions and size (detected from the file's magic bytes,
  capped at 20 MB per side) and an **Open externally** button; other binary files show their format
  and sizes instead of raw bytes.
- **Commit** — commit directly: by default every change is staged automatically, so you can type a
  message and press Commit without staging first. Multiline message, amend, sign-off, Ctrl+Enter, and
  an optional stage-only mode when you uncheck “Stage all”.
- **History** — a colored swimlane graph across local branches (and remote-tracking branches by default,
  so feature work that lives only on a remote still shows its lanes): separate lanes per branch with fork
  and merge curves, lane-colored ref badges (`HEAD -> main`, `origin/main`, tags), author avatars,
  relative dates, and labels showing the local branches that contain each commit. Clicking a commit opens
  an inspector panel beside History with the commit details on top and its changed files below — one file
  per row (status letter, file name, its folder in smaller text, ±counts), or grouped as a folder tree when
  you switch the **List/Tree** toggle. Picking a file collapses Branches and History to a slim left rail so
  the file's diff gets their space; the rail button (or **Back**/**Esc**) brings them back. Git doesn’t record the branch a commit was
  created on, so GitCraft derives the graph from parent/child topology and shows containment. The list is not
  stuck at 200 commits: **Load more history** at the bottom fetches 200 older commits at a time (up to
  2000), and the **Author…**, **Path…** and **From/To** date filters above the list narrow the commits on
  the server, so they reach past whatever page is loaded — active filters show as removable chips.
  The text search still runs over the loaded commits (subject, author, SHA and message body), and the
  inspector's commit card shows the full message body under the subject, with **Copy message** for the
  whole thing.
- **Commit actions** — right-click any commit in History to create a branch at that commit, create a tag,
  check it out detached, cherry-pick it onto the current branch, revert it (merge commits use their first
  parent), reset the current branch to it (soft, mixed or hard), or copy its SHA/message. Conflicts open the
  Changes tab so the affected files can be resolved immediately.
- **Interactive rebase** — right-click a commit → **Interactive rebase after this commit…** opens an editor
  listing every later commit in replay order (oldest first). Change what happens to each commit — **Pick**,
  **Reword** (with a new multi-line message), **Squash** or **Fixup** into the one above, **Drop**, or
  **Edit** to stop there — and reorder with the arrow buttons or **Alt+↑/↓**. The editor warns when some
  commits are already on the upstream (rewriting them needs a force push) and refuses impossible plans
  outright (a leading Squash/Fixup, or dropping everything). Conflicts stop in the banner as usual, and
  Continue still applies the prepared reword/squash messages; a finished rebase can be undone from the
  status bar like any other HEAD move.
- **Reflog and undo** — **Reflog** in the History header lists every place `HEAD` has been, with the git
  action and date; right-click an entry to create a branch there, reset the current branch to it (soft,
  mixed or hard, with the same confirmations as History) or copy its SHA. The last operation GitCraft
  performed itself (commit, amend, merge, pull, cherry-pick, revert, reset, checkout or local branch
  delete) can be undone from the status bar. Undo is offered only while `HEAD` still points where the
  operation left it; once the repository moves on, the button disables and explains why.
- **File history and blame** — right-click a changed file, a file in a commit's diff, or use **History**
  in the diff header to see every commit that touched that file, newest first. Selecting a commit shows
  exactly what it changed in the file; **Follow renames** (on by default) continues into the file's previous
  names, so the full story survives renames. The **Blame** view shows, per line, the commit, author and date
  that last changed it — click a line to jump to that commit's diff for the file. Binary, oversized or
  untracked files get a plain-language explanation instead of a frozen or garbled view, and
  **Open at commit…** opens the file as it was at any point in its history in your default editor.
- **Remotes** — fetch, pull (merge), push with automatic upstream setup, set or unset a branch's upstream,
  background fetching on an interval, friendly error surfacing. Background fetches never block the UI or
  prompt for credentials. Background fetch pauses while another app is in front; the local refresh keeps running
  while the window is on screen (so branch switches made from a terminal or an agent show up on their own) and
  pauses only while GitCraft is minimized or the screen is locked. Both catch up the moment GitCraft is back. The header's **Remotes** button opens the remotes manager: see each remote's
  fetch (and, when different, push) URL, add a remote, edit a fetch or push URL, remove a remote,
  copy a URL, fetch just one remote, or push the current branch to a remote you choose — without
  changing which remote the branch tracks.
- **Worktrees** — the header's **Worktrees** button lists every linked worktree of the repository (folder,
  branch and HEAD, with **Main**, **Locked** and **Prunable** badges). **Open as tab** opens a worktree in
  its own tab next to the main one, **Add worktree…** creates a linked folder on a new branch (from any
  start point) or checks out an existing branch there — the folder picker suggests a sibling folder, and
  folders inside the repository are refused — and **Remove…** deletes a linked folder after confirming
  (a folder with uncommitted changes or a lock needs an explicit force-remove; the branch and its commits
  are always kept, and the main worktree cannot be removed). **Prune** clears registrations whose folders
  were deleted outside GitCraft. A branch checked out in one worktree cannot be checked out in another —
  git refuses, and GitCraft says why.
- **Submodules and Git LFS** — the header's **Submodules** button lists every submodule (nested ones
  included) with its URL and state — not initialized, initialized, out of date or conflicted — and can
  clone/update one at the commit the superproject recorded, update them all recursively, or open one
  in its own tab; a repository without submodules simply lists none, never an error. Files tracked by
  Git LFS carry an **LFS** pill in the Changes lists: when `git-lfs` is installed the tracked files are
  listed once per refresh (and silently skipped when it is not, so they never slow down or break a
  snapshot), and when the open diff is a pointer diff the diff header says the file is stored in Git
  LFS — with the stored object's size — instead of presenting pointer text as content, plus a **Pull
  LFS objects** button that downloads that file's objects.
- **Operation log** — the status bar's **Log** button opens a session log of every mutating operation
  GitCraft ran (commit, push, pull, stage, merge, …), newest first, with its redacted command line,
  exit code and duration. Filter by text or repository, copy the shown entries into a bug report,
  or clear them. Credentials in URLs are hidden, nothing is written to disk, and background
  refreshes are not recorded — only operations actually performed (including background fetches).
  It also works from the welcome screen, where the empty state explains why it is empty.
- **Git settings** — the Settings overlay's **Git** section can point GitCraft at a specific `git.exe`
  (blank keeps the usual PATH/install-location search; a missing path falls back and is reported once
  in the status bar), choose the repository root folder that contains your local repositories (asked
  once on first start; new clones start there and so does the repository browser), name a commit-message
  template file whose contents prefill every new empty commit draft (typed text is never overwritten,
  and a missing template is ignored), sign every commit with your existing key (`-S`, no key picker),
  and pick the external editor used by **Open at commit** and the conflict-editor fallback (an
  executable path only; blank keeps your default editor). Your own git config is never rewritten.
- **Design** — ten color themes (five dark, five light: Midnight, Daylight, Aurora, Porcelain, Ember,
  Sandstone, Glacier, Sage, Rosewood, Blossom); the first launch asks you to pick one (and for your
  repository root folder), and Settings can change it later,
  Segoe UI Variable + Cascadia Code, custom title bar, rounded surfaces, busy overlay, status bar and
  keyboard shortcuts. Custom app icon embedded in the executable.

## Download

Grab the latest self-contained build from the
[Releases page](https://github.com/CodeZoomies/GitCraft/releases): download
`GitCraft-vX.Y.Z-win-x64.zip` (or `win-arm64` for ARM machines), extract it, and run `GitCraft.exe`.
No .NET installation is required.

Release builds are unsigned, so Windows SmartScreen may warn about an unknown publisher on first launch. Either
choose **Run anyway**, or (when that option is missing) double-click `Unblock-GitCraft.cmd` in the extracted folder.
It removes the downloaded-from-the-internet mark from the files; no admin rights are needed. A company policy
(AppLocker/WDAC) that blocks unsigned executables can only be lifted by your IT department.

Tip: to skip the unblock step, unblock the zip itself before extracting (right-click it, **Properties**, tick
**Unblock**); the extracted files then carry no mark.

### Updates

From 1.8.0 on, GitCraft updates itself. It asks GitHub for the latest release a few seconds after startup and
then once a day, and offers a newer version in a popup with its release notes: **Update now**, **Later** or
**Skip this version**. Update now downloads the zip for your machine (x64 or ARM64), checks it against the SHA-256
digest GitHub publishes for it, replaces `GitCraft.exe` and the unblock scripts in place and restarts GitCraft
with your tabs reopened. Because GitCraft downloads and extracts the files itself, they carry no
downloaded-from-the-internet mark: there is no SmartScreen warning and no unblock script to run.

- The popup waits until GitCraft is in front, no dialog is open and no Git operation is running. Before
  restarting, GitCraft asks if a tab has a commit message you haven't committed (drafts are not kept).
- The folder holding `GitCraft.exe` must be writable; a copy under `Program Files` cannot update itself (the
  popup then offers the release page instead).
- Settings → Windows → **Check for updates automatically** turns the checks off; **Check now** checks right away
  (and also offers a version you skipped). Development builds (`dotnet run`, `bin\`) never update themselves.

## Releasing

`main` is protected: changes land only through pull requests, and only the maintainer can merge them. Every pull
request bumps `<Version>` in `src/GitCraft/GitCraft.csproj` (the `Version bump` check enforces it). Merging into
`main` runs the Release workflow (`.github/workflows/release.yml`), which builds, runs the smoke tests, publishes
win-x64 and win-arm64, bundles the unblock scripts and creates release `v<Version>`.

If the workflow fails, re-run it from the Actions tab. As a last resort, `pwsh tools/release.ps1` builds and
publishes the same release locally from an up-to-date `main`.

## Requirements

- Windows 10/11 (x64 or arm64)
- [.NET 10 SDK](https://dotnet.microsoft.com/) to build, or the .NET 10 Desktop Runtime to run a published build
- Git for Windows 2.23+ on `PATH` (2.51+ recommended)
- Git Credential Manager (bundled with Git for Windows) for HTTPS push/pull authentication

## Build & run

```powershell
git clone <this repo> GitCraft
cd GitCraft
dotnet build GitCraft.sln -c Release
dotnet run --project src/GitCraft/GitCraft.csproj -c Release
```

The executable is produced at `src/GitCraft/bin/Release/net10.0-windows/GitCraft.exe`.

Publish a self-contained folder (no .NET install required):

```powershell
dotnet publish src/GitCraft/GitCraft.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -o publish
```

This produces a single `publish/GitCraft.exe` (~125 MB) with the app icon embedded; it runs without a
.NET installation.

## Using GitCraft

1. Click **Open repository** (or press `Ctrl+O`) and pick any folder inside a Git repository. Repeat to
   open more repositories; each one gets its own tab. Opening a repository that is already open just
   focuses its tab. Or click **Browse repositories** in the title bar (`Ctrl+Shift+R`) to walk the
   subfolders of your repository root folder: repositories are badged and listed first, plain folders
   open on double-click to reveal their subfolders, and double-clicking a repository opens it.
2. Or click **Clone repository** (`Ctrl+Shift+O`) and paste an HTTPS/SSH URL; GitCraft suggests a new
   folder inside your repository root folder, then clones and opens the new repository in a new tab.
3. Browse **Local** and **Remote** branches in the left sidebar — nested under the branch they were
   created from. Double-click a branch to check it out.
4. In **Changes**, review staged and unstaged files. Click a file to see its diff on the right; changed
   words are highlighted inside each line. Use the **Split** toggle to compare the old and new versions
   side by side, and **Ignore ws** to hide whitespace-only edits. **Expand all** (or a hunk
   header's chevron) shows the whole file around the changes; changed images open as a
   Before/After preview instead of a text diff. Hover a file to **Stage**,
   **Unstage** or discard it. The trash icon in the **Unstaged** header discards all unstaged changes
   (and untracked files) while keeping what you staged; **Discard all** in the Changes header throws
   away everything that is not committed and returns to the last commit. Right-click an untracked file
   and choose **Add to .gitignore** to add it to the root `.gitignore` and stop it showing up. If a merge, cherry-pick, revert
  or rebase is stopped on conflicts, the banner above the changes names the operation: resolve every
  conflicted file (right-click → **Edit conflict…** resolves it chunk by chunk and advances to the next
   one), then **Continue** finishes it, or **Abort** cancels it and restores the previous state.
5. Write a commit message and press **Commit** (or `Ctrl+Enter`). **Stage all** is checked by default,
   so every change is committed; uncheck it to commit only what you staged. Use the **…** toggles for
   amend/sign-off.
6. Use **Fetch**, **Pull** and **Push** in the header. The branch pill and status bar show ahead/behind.
   **Remotes** in the header manages the remotes themselves — add one, fix a URL (fetch and push URLs can
   be edited separately), remove one, fetch a single remote, or push the current branch to a remote other
   than the tracked one.
7. Open **History** and select a commit to review it. **Load more history** (bottom of the list) fetches older
   commits 200 at a time up to 2000; the **Author…** / **Path…** buttons and **From/To** date pickers narrow
   the list on the server, and right-clicking a file → **Filter history by this file** jumps straight to
   that file's commits. When the commit changes several files, its files appear
   as chips above the diff — click one to see just that file's changes. Right-click a file (in **Changes**,
   a commit's file chips, or the **History** button above the diff) to open its **File history**: pick a
   commit to see the diff it made to the file, turn on **Blame** to see who last changed each line, and click
   a blame line to jump to its commit. Rows also list the local branches
   containing that commit (Git doesn’t store the branch a commit was made on, so this is the closest view).
   Right-click a commit to create a branch or a tag there, check it out detached, cherry-pick it, revert it,
   reset the current branch to it, or **Interactive rebase after this commit…** to reorder, reword, squash,
   drop or stop at the commits that come after it; hard resets and reverts ask for confirmation first.
8. Create a branch from the branch selected in the sidebar with **New branch**, or right-click any branch →
   **Create branch from here**. Right-click a local branch to **Set upstream…** (pick a remote-tracking
   branch) or **Unset upstream**; a branch whose remote branch was deleted and pruned shows **gone** next
   to its name. To work on two branches at once, use **Worktrees** in the header: add a linked worktree
   on a new or existing branch, open it as its own tab, and remove it again when you are done (the main
   worktree tab keeps working throughout). The **Submodules** button next to it lists the repository's
   submodules with their state, updates them at their recorded commits, and opens one as a tab; files
   Git LFS tracks are marked with an **LFS** pill in Changes, and a pointer diff in the diff header
   explains the stored object and offers **Pull LFS objects**.
9. Switch repositories with the tab strip (or `Ctrl+Tab` / `Ctrl+1..9`) and close a tab with its **×** or
   `Ctrl+W`. The tabs you have open are restored the next time GitCraft starts.
10. Open **Settings** (gear in the header) to pick a color theme, control auto-refresh and enable background
    fetching, set the Diff options (word wrap, ignore whitespace), or adjust the **Git** section: a specific
    `git.exe`, the repository root folder, a commit-message template, an external editor, and signing commits.
    Ten palettes are included (five dark and five light: Midnight, Daylight, Aurora, Porcelain, Ember,
    Sandstone, Glacier, Sage, Rosewood, Blossom) and the choice is remembered. On the very first
    launch GitCraft asks you to choose a theme (with a live preview) and then for your repository root
    folder before opening; skipping either keeps the default (Midnight / no root yet). The focused repository refreshes every 5 seconds by default; turn it off or choose
    5/10/15/30/60 seconds. Background refreshes never show the busy overlay or reload the diff you are
    reading. **Fetch remotes in the background** is off by default; when enabled it fetches every 5 minutes
    (1, 2, 5, 10 or 15 minutes) and quietly updates ahead/behind counts and remote branches. The same panel
    has a **History** section: turn "Show remote branches" off if you only want local branches in the graph.

### Keyboard shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl+O` | Open repository |
| `Ctrl+Shift+O` | Clone repository |
| `Ctrl+Shift+R` | Browse repositories in the root folder |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / previous repository tab |
| `Ctrl+1` … `Ctrl+9` | Jump to repository tab (`Ctrl+9` = last tab) |
| `Ctrl+W` | Close the active repository tab |
| `Alt+O` | Open repository folder in Explorer |
| `Alt+T` | Open terminal in repository folder |
| `F5` | Refresh |
| `Ctrl+Enter` | Commit staged changes |
| `Ctrl+F` | Focus commit search |
| `Esc` | Close dialog |

### Authentication

GitCraft runs the real `git` CLI with `GIT_TERMINAL_PROMPT=0`. HTTPS remotes use your configured credential
helper (Git Credential Manager), so sign in once in the GCM window and subsequent pushes just work.
SSH remotes use your ssh-agent keys. If a push fails, the error from git is shown in a dialog and the
status bar.

## Development

```
GitCraft.sln
src/GitCraft
  App.xaml                 theme dictionaries + startup
  Models/                  data models shared by the layers
  Services/                git CLI engine, diff parser, dialogs, settings
  ViewModels/              MainViewModel (workspace shell), RepositoryViewModel, commands, converters
  Views/                   new branch / confirm / message dialogs
  Themes/                  theme palettes, tokens, control styles, converters
  Assets/                  app icon + logo
tests/GitCraft.SmokeTests/     engine harness (links the app's git sources)
tools/
  create-demo-repo.ps1     disposable repo + bare remote for manual testing
  capture-app.ps1          captures the window into docs/screenshot.png
  make-icon.ps1            regenerates the app icon
```

- The Git engine shells out to `git` asynchronously (no native dependencies) so it inherits the user's
  config, hooks, credential manager and remote setup.
- All commands are single-flight from the UI, show progress and surface git’s stderr as friendly errors.
- `PLAN.md` contains the product plan and `CONTRACT.md` the architecture/design contract.

### Test repository

```powershell
powershell -ExecutionPolicy Bypass -File tools/create-demo-repo.ps1
```

This creates `%TEMP%\opencode\gitcraft-demo-lab` with a working repo (staged + unstaged + untracked files,
feature branch, local bare remote and a peer clone one commit ahead) — ideal for exercising every feature.

### Smoke tests

The harness runs the same `GitService` the app uses against a freshly rebuilt demo repo, so runs are
repeatable:

```powershell
dotnet run --project tests/GitCraft.SmokeTests -c Release
```

Each run recreates `%TEMP%\opencode\gitcraft-demo-lab` from `tools/create-demo-repo.ps1` before testing, since
the tests intentionally mutate the repository. It covers repository discovery, snapshots, diffs (staged,
unstaged, untracked, commit), staging, branch creation/deletion and parent inference, pull, commit + push,
merge, discard (single file, all unstaged, all uncommitted), rename detection, remote checkout, cloning
from a remote address, remote-only branch history, lightweight and annotated tags (create, push, delete,
invalid names), setting/removing upstreams, pruning deleted remote branches, settings persistence,
empty-repository edge cases, in-progress merge/cherry-pick/revert/rebase detection with continue
and abort, and the conflict editor engine (three-way versions, two-way/diff3 marker parsing, and
ours/theirs/both resolution for content, add/add and delete/modify conflicts, including BOM and
CRLF preservation). File history and blame are covered too: per-path commit lists (newest first,
rename following), per-file commit diffs, per-line attribution with uncommitted/untracked/deleted
handling, and binary/oversized guards, including subdirectory, space and unicode paths.
Stash details are covered too: stash diffs including untracked files (tracked edits, untracked-only
stashes and invalid references), and create-branch-from-stash (round-trip at the stash base with the
entry dropped on a clean apply, invalid and duplicate names, and the conflicting-dirty-tree path
where the branch is created but the stash survives).
Remote management is covered too: adding a remote and listing its fetch/push URLs, editing the fetch
and push URLs separately, duplicate/invalid/missing-remote failures (with no credentials echoed into
messages), fetching one remote, pushing the current branch to a non-default bare remote without
setting an upstream, the detached-HEAD refusal, and removal leaving the remote repository untouched.
`.gitignore` handling is covered too: creating a missing root `.gitignore`, appending to one without a
trailing newline, duplicate entries under equivalent spellings, escaping literal `#`/`[` names and names
with spaces, directory entries, and refusing tracked files and paths outside the repository.
Operation-log handling is covered too: successful and validation-failed operations recorded with
command, exit code and duration, git-level failures keeping their exit code, nested calls producing
one entry, read-only calls recording nothing, URL credential redaction in commands and messages
(password and token-only userinfo), and the 500-entry cap with thread-safe adds and clear.
The M9 settings are covered too: the new preferences round-trip with blank paths normalized to unset,
the git-executable choice prefers an existing configured path and falls back cleanly (including a real
fallback run), commit-template prefill only fills an empty draft, signed commits carry `-S` in the
recorded command line, and the external-editor choice uses a configured editor only when it exists.
The repository root folder is covered too: it round-trips through settings (blank stays unset), a
legacy default clone folder migrates into the root and counts as chosen, a pre-root settings file
still needs the first-run picker, and skipping that picker is remembered; the folder browser lists
subfolders with repositories (`.git` directory or file) marked and sorted first, plain folders
report their subfolders for drilling into, and `.git` itself is never listed.
Diff rendering is covered too: per-file sections, `DiffParser` numbering and side-by-side row alignment.
History scaling is covered too: loading past the first 200 commits with the graph intact, server-side
path/author/date-range filtering (inclusive bounds, combined with paging), the remote-branches flag under
a query, invalid filter rejection, the snapshot query overload, and full commit messages (multiline
bodies, trailers, separator-like text and CRLF normalization).
Diff polish is covered too: context expansion (`-U10`, clamping at the cap) for working, commit and
per-file diffs with parser line numbering intact, image magic-byte detection and dimensions
(PNG/JPEG/GIF), and before/after image pairs for new, changed, deleted, staged and working-tree
images (renames included), plus non-image binaries, oversized payloads and invalid path/revision
rejection.
Worktrees are covered too: porcelain parsing (paths with spaces, locked/prunable reasons, detached and
bare entries), adding a worktree on a new branch and committing in it without touching the main tree,
clean removal, dirty/locked removal refusals with the force path (double force for locks), and friendly
failures for folders inside the repository, relative paths, duplicate or already-checked-out branches,
the main worktree, and stale registrations pruned back to a clean list.
Submodules and Git LFS are covered too: status parsing for every prefix state (paths with spaces,
describe suffixes) and `.gitmodules` config joining, deinit/update round-trips, out-of-date restore,
nested paths updating through their parent and update-all, invalid-path refusals and the
absent-`.gitmodules` empty case (file-protocol allowance is fixture-only, via repo config at the top
level and environment config below it); LFS `ls-files --json` parsing, pointer-file and pointer-diff
parsing, availability probing with empty-info behaviour asserted when `git lfs` is missing, snapshot
LFS pill flags, and single-file pulls.
Interactive rebase is covered too: plan loading (chronological todo order, original messages for reword
prefill, the already-published commit count and warning, and the empty-range, non-ancestor, detached,
dirty-tree and merge-in-range refusals), reordering, dropping, squash with a prepared combined message
and with the default combined message, fixup keeping the pick's message, reword, an edit stop finished
with Continue, a conflicted reword that keeps its prepared message through Continue, abort restoring
the original HEAD, and invalid plans (leading squash, all dropped, reword without a message, duplicates,
a plan that no longer matches the range) plus the dirty-tree (untracked files may stay) and detached-HEAD
refusals — all leaving the repository untouched when refused.

## License

MIT
