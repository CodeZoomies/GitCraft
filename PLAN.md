# GitCraft — Product & Implementation Plan

GitCraft is a modern Windows desktop Git client built with WPF on .NET 10.
It opens any folder inside a Git repository, shows branches / changes / diffs / history, and supports the
everyday commit → push workflow plus pull, fetch, branch creation and merging.

## 1. Goals

- **Open a repository fast** — folder picker anywhere inside a repo; recent repositories list.
- **Work across repositories** — each repo opens in its own tab; open tabs and the active tab are restored on
  the next start, and each tab keeps its own selection, diff and commit draft.
- **See everything at a glance** — current branch + ahead/behind, local & remote branches, working changes,
  commit history, and a rich colorized diff.
- **Do the daily work without leaving the app** — stage/unstage/discard files, commit, push, pull, fetch,
  checkout, create a branch from any branch, merge, delete branches.
- **Look modern** — dark, calm UI with an accent gradient, Segoe UI Variable + Cascadia Code, custom title bar,
  rounded surfaces, smooth hover states, clear empty states, custom app icon.

## 2. Scope

| Area | In scope (v1) |
|------|---------------|
| Repository | Open folder, recent repos, detect repo root, manual + automatic refresh, open in Explorer |
| Workspace | Repository tabs, duplicate-open focusing, session restore of open tabs |
| Settings | In-app Settings overlay with persisted auto-refresh toggle/interval and remote-branch history toggle |
| Branches | Local + remote lists, current/ahead/behind, checkout, create from any branch, delete, merge |
| Changes | Staged/unstaged/untracked/conflicted, stage/unstage single & all, discard single file / all unstaged / all uncommitted, file-level diff (unified or side-by-side) |
| History | Commit graph with colored swimlanes, forks/merges, refs badges, author, relative date, search filter, per-file commit diffs, branch containment |
| Commit | Multiline message, amend, sign-off, stage-all toggle, commit |
| Remotes | Fetch, pull (merge), push (auto set upstream) |
| UX | Custom title bar, status bar, busy indicator, toasts/status messages, keyboard shortcuts, drag & drop |

Out of scope for this iteration: interactive rebase, conflict resolution editor, submodules, LFS UI,
integrated terminal.

## 3. Architecture

```
GitCraft.sln
└─ src/GitCraft
   ├─ App.xaml / App.xaml.cs           theme merge, global exception handling
   ├─ MainWindow.xaml / .cs            shell, custom chrome, layout, code-behind wiring
   ├─ Models/                          pure data models (shared contract)
   ├─ Services/
   │   ├─ GitCommandRunner.cs          process runner for git CLI (UTF-8, timeouts, env)
   │   ├─ GitService.cs                all repository operations
   │   ├─ DiffParser.cs                unified diff → colored lines with line numbers
   │   ├─ IDialogService.cs / DialogService.cs
   │   └─ RecentRepositoriesStore.cs   JSON persistence in %AppData%\GitCraft
   ├─ ViewModels/                      MainViewModel (tab shell), RepositoryViewModel, commands, converters
   ├─ Views/                           NewBranchDialog, ConfirmDialog, MessageDialog
   ├─ Themes/                          theme palettes + tokens, Controls.xaml (all styles)
   └─ Assets/                          GitCraft.ico (exe icon), logo PNGs
```

**Why git CLI instead of LibGit2Sharp:** zero native dependencies, full fidelity with the user's git
config, credential manager, hooks and remote setup. Commands run asynchronously with timeouts and are
cancelled safely; stderr/stdout are surfaced as friendly errors.

**Target:** `net10.0-windows`, WPF, no third-party NuGet packages. This keeps restore/build offline-friendly.

## 4. UI layout

```
┌──────────────────────────────────────────────────────────────────────────────┐
│  ◆ GitCraft   repo-name           [Fetch] [Pull] [Push]        ↻   —  □  ×      │
├──────────────────────────────────────────────────────────────────────────────┤
│  ● repo-one main ×   ● repo-two master ×                                  +  │
├───────────────┬───────────────────────────────────────┬──────────────────────┤
│  Branches     │  [ Changes ③ ]  [ History ]           │  Diff                │
│  LOCAL (n)    │  ┌ staged ──────────────────────────┐ │  src/App.cs   +12 −3 │
│   ● main  ↑2  │  │ ✓ file.cs                  M     │ │  1  using ...        │
│     feature   │  └──────────────────────────────────┘ │  2 -old              │
│  REMOTE (n)   │  ┌ unstaged ────────────────────────┐ │  2 +new              │
│   origin/main │  │   README.md               M      │ │                      │
│               │  └──────────────────────────────────┘ │                      │
│  + New branch │  [ commit message … ] [Commit 2 files] │                      │
├───────────────┴───────────────────────────────────────┴──────────────────────┤
│  ● main  ↑2 ↓0   |  origin/main   |  Ready                         2 files   │
└──────────────────────────────────────────────────────────────────────────────┘
```

- **Changes / History** share the center column as two clean tabs; the right pane always shows the diff for
  the selected file or commit. A commit that touches several files shows a chip per file above the diff and
  opens on the first one. History rows also list the local branches that contain the commit, and open with a
  colored swimlane graph of all local branches plus remote-tracking branches by default (fork/merge
  curves, hollow merge dots, lane-colored ref labels).
- **Repository tabs** sit directly under the title bar: name + current branch + close button, with a trailing
  `+` to open another repo. They are hidden on the welcome screen.
- **Welcome screen** (no repo): logo, “Open repository”, recent repositories, one-line hint.
- **New branch dialog**: name, start point combo (all branches + current HEAD), checkout toggle.
- Empty states: no changes, no commits yet, no diff selected, detached HEAD warning, conflicts banner.

## 5. Visual design

- Palette: near-black `#0E1014`, panels `#151921`, raised `#1B202A`, border `#262C38`,
  text `#E8EAF0` / `#9BA3B4` / `#646C7E`, accent violet `#8B5CF6` → blue `#3B82F6` gradient,
  success `#34D399`, danger `#F87171`, warning `#FBBF24`.
- Diff colors: additions green-tinted, deletions red-tinted, hunk headers blue, file headers muted violet.
- Typography: `Segoe UI Variable Text` (fallback Segoe UI), monospace `Cascadia Code` (fallback Consolas).
- Rounded 8–12 px surfaces, 1 px subtle borders, hover lifts, no heavy shadows.
- Custom title bar with draggable caption, working minimize/maximize/close, double-click maximize.

## 6. Delegation map (parallel subagents)

| Stream | Owner | Files |
|--------|-------|-------|
| A — Git engine | subagent `core-git` | `Services/GitCommandRunner.cs`, `Services/GitService.cs`, `Services/DiffParser.cs` |
| B - Design system & icon | subagent `design` | `Themes/Tokens.xaml`, `Themes/Theme.*.xaml`, `Themes/Controls.xaml`, `Assets/*`, `tools/make-icon.ps1` |
| C — App shell, VM & dialogs | subagent `app-ui` | `MainWindow.*`, `ViewModels/*`, `Services/DialogService.cs`, `Services/RecentRepositoriesStore.cs`, `Views/*` |
| Integration | lead agent | scaffold, contracts, build fixes, run & verify, README, icon validation |

All streams share `Models/`, `Services/IGitService.cs`, `Services/IDialogService.cs` and the resource-key /
ViewModel contract in `CONTRACT.md`. Streams are file-disjoint so they can run in parallel.

## 7. Acceptance criteria

1. `dotnet build GitCraft.sln -c Release` succeeds with zero errors.
2. App launches, shows welcome screen, and opens a repository chosen via folder picker.
3. Opening `C:\Repos\GitCraft` (this repo) lists branches, changes, history and diffs correctly.
4. Staging/unstaging, commit, fetch, pull and push report success/errors in the status bar.
5. New branch from a chosen start point checks out and appears in the branch list.
6. Exe and window show the custom GitCraft icon.
7. UI is fully dark, readable, resizable down to 1000×640, with no unhandled exceptions on empty repos.

## 8. Risks / mitigations

- **Credential prompts in a GUI** → run git with `GIT_TERMINAL_PROMPT=0` and rely on Git Credential Manager;
  surface stderr with actionable hints instead of hanging.
- **Huge diffs** → cap rendered diff lines / file size, show a notice.
- **Concurrent git operations** → single-flight (`IsBusy`) guard in the ViewModel.
- **XAML/resource drift between streams** → strict key contract + integration pass by lead.
- **Windows-only** → acceptable; the app targets Windows desktop explicitly.
