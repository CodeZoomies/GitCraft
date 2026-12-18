using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GitCraft.Models;
using GitCraft.Services;

namespace GitCraft.Smoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static IGitService _git = null!;

    private static async Task<int> Main()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "opencode", "gitcraft-demo-lab");
        var root = Path.Combine(baseDir, "gitcraft-demo");
        var bare = Path.Combine(baseDir, "gitcraft-demo-remote.git");

        // The tests mutate the lab (commits, merges, pushes), so rebuild it from the same script
        // humans use. Otherwise a second run fails purely because of what the first run left behind.
        var setupScript = FindSetupScript();
        if (setupScript is not null)
        {
            try
            {
                await RunDemoSetupAsync(setupScript, baseDir);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Could not rebuild the demo lab: {exception.Message}");
                if (!Directory.Exists(Path.Combine(root, ".git"))) return 2;
                Console.Error.WriteLine("Continuing with the existing demo lab; results may be stale.");
            }
        }
        else if (!Directory.Exists(Path.Combine(root, ".git")))
        {
            Console.Error.WriteLine($"Demo repo missing at {root}. Run tools/create-demo-repo.ps1 first.");
            return 2;
        }

        _git = new GitService();

        await Test("IsRepository(root)", async () => Assert(await _git.IsRepositoryAsync(root)));
        await Test("IsRepository(nested src)", async () => Assert(await _git.IsRepositoryAsync(Path.Combine(root, "src"))));
        await Test("FindRepositoryRoot(nested)", async () =>
        {
            var found = await _git.FindRepositoryRootAsync(Path.Combine(root, "src"));
            Assert(found is not null);
            AssertSame(Path.GetFullPath(root).TrimEnd('\\'), Path.GetFullPath(found!).TrimEnd('\\'));
        });

        RepositorySnapshot snap = RepositorySnapshot.Empty;
        await Test("GetSnapshot", async () =>
        {
            snap = await _git.GetSnapshotAsync(root);
            AssertSame("main", snap.Info.CurrentBranch);
            Assert(!snap.Info.IsDetached);
            AssertSame("origin/main", snap.Info.Upstream);
            Assert(snap.Info.Behind == 1, $"behind={snap.Info.Behind}");
            Assert(snap.Info.Ahead == 0, $"ahead={snap.Info.Ahead}");
            Assert(snap.Info.Remotes.Contains("origin"));
            Assert(snap.Info.HasCommits);
            Assert(snap.Commits.Count >= 2, $"commits={snap.Commits.Count}");
            Assert(snap.Branches.Any(b => b.Name == "main" && b.IsCurrent));
            Assert(snap.Branches.Any(b => b.Name == "feature/login" && !b.IsRemote));
            Assert(snap.Branches.Any(b => b.Name == "origin/feature/login" && b.IsRemote));
            Assert(!snap.Branches.Any(b => b.Name.EndsWith("/HEAD")));
            AssertNoNullSubjects(snap.Commits);

            var mainBranch = snap.Branches.First(b => b.Name == "main" && !b.IsRemote);
            var loginBranch = snap.Branches.First(b => b.Name == "feature/login" && !b.IsRemote);
            var remoteLogin = snap.Branches.First(b => b.Name == "origin/feature/login");
            Assert(mainBranch.ParentFullName is null, "main should be a root");
            AssertSame("refs/heads/main", loginBranch.ParentFullName);
            AssertSame("refs/remotes/origin/main", remoteLogin.ParentFullName);
        });

        await Test("Commits: branch containment", () =>
        {
            // The shared root commit is reachable from both the current branch and feature/login.
            var initial = snap.Commits.First(c => c.Subject.StartsWith("Initial commit", StringComparison.Ordinal));
            Assert(initial.ContainingBranches.Contains("main"),
                $"branches={string.Join(",", initial.ContainingBranches)}");
            Assert(initial.ContainingBranches.Contains("feature/login"),
                $"branches={string.Join(",", initial.ContainingBranches)}");
            AssertSame("main", initial.ContainingBranches[0]);
            Assert(initial.HasBranchChips, $"chips={string.Join(",", initial.BranchChips)}");

            // The tip already carries a `HEAD -> main` ref badge, so the extra chips stay hidden.
            var tip = snap.Commits.First(c => c.Sha == snap.Info.HeadSha);
            Assert(tip.ContainingBranches.Contains("main"));
            Assert(!tip.BranchChips.Contains("main"),
                $"chips={string.Join(",", tip.BranchChips)}");
            return Task.CompletedTask;
        });

        await Test("Graph: lanes, fork and merge", () =>
        {
            static CommitInfo Commit(string sha, params string[] parents) => new()
            {
                Sha = sha,
                ShortSha = sha,
                Subject = sha,
                Parents = parents
            };

            // Merge tip M has parents A and B; both descend from root C.
            var commits = new[]
            {
                Commit("m", "a", "b"),
                Commit("a", "c"),
                Commit("b", "c"),
                Commit("c")
            };

            CommitGraphLayout.Apply(commits);

            Assert(commits[0].Graph.IsMerge, "merge flag missing");
            Assert(commits[0].Graph.Outgoing.Count == 2, $"outgoing={commits[0].Graph.Outgoing.Count}");
            Assert(commits[0].Graph.Lane == 0, $"lane={commits[0].Graph.Lane}");
            Assert(commits[1].Graph.Lane == 0, $"lane={commits[1].Graph.Lane}");
            Assert(commits[2].Graph.Lane == 1, $"lane={commits[2].Graph.Lane}");
            Assert(commits[3].Graph.Incoming.Count == 2, $"incoming={commits[3].Graph.Incoming.Count}");
            Assert(commits[1].Graph.LaneCount == commits[0].Graph.LaneCount, "lane widths differ");

            // Linear history stays on a single lane.
            var linear = new[] { Commit("2", "1"), Commit("1") };
            CommitGraphLayout.Apply(linear);
            Assert(linear[0].Graph.Lane == 0 && linear[1].Graph.Lane == 0, "linear lanes");
            Assert(linear[0].Graph.Incoming.Count == 0, "tip should have no incoming");
            Assert(linear[0].Graph.Outgoing.Count == 1, "tip should point at its parent");
            return Task.CompletedTask;
        });

        await Test("Settings: persistence", () =>
        {
            var settingsPath = Path.Combine(
                Path.GetTempPath(),
                "opencode",
                $"gitcraft-settings-{Guid.NewGuid():N}.json");

            try
            {
                var store = new RecentRepositoriesStore(settingsPath);

                var defaults = store.LoadAppSettings();
                Assert(defaults.AutoRefreshEnabled, "auto-refresh should default to on");
                Assert(defaults.AutoRefreshIntervalSeconds == AppSettings.DefaultAutoRefreshSeconds,
                    $"interval={defaults.AutoRefreshIntervalSeconds}");
                Assert(defaults.AutoFetchEnabled, "auto-fetch should default to on");
                Assert(defaults.AutoFetchIntervalSeconds == AppSettings.DefaultAutoFetchSeconds,
                    $"fetch interval={defaults.AutoFetchIntervalSeconds}");
                Assert(defaults.ShowRemoteBranches, "remote branches should show by default");
                Assert(!defaults.DiffIgnoreWhitespace, "whitespace should not be ignored by default");
                AssertSame(AppSettings.DefaultThemeId, defaults.ThemeId);
                Assert(!defaults.HasChosenTheme, "a brand-new install should not have a chosen theme yet");
                Assert(defaults.GitExecutablePath is null, "git path should default to automatic resolution");
                Assert(defaults.RepositoryRootPath is null, "no repository root should be set by default");
                Assert(!defaults.HasChosenRepositoryRoot, "a brand-new install should still need asking for a root");
                Assert(defaults.NeedsRepositoryRootSelection, "a brand-new install should need the root picker");
                Assert(defaults.EffectiveRepositoryRootPath is null, "no effective root by default");
                Assert(defaults.DefaultCloneDirectory is null, "clone folder should default to the built-in suggestion");
                Assert(defaults.CommitTemplatePath is null, "no commit template by default");
                Assert(!defaults.SignCommits, "commits should be unsigned by default");
                Assert(defaults.ExternalEditorCommand is null, "external editor should default to the OS association");
                Assert(!defaults.DiffWordWrap, "diff word wrap should be off by default");
                Assert(!defaults.CommitFilesTreeView, "commit files should default to the flat list");
                Assert(defaults.CheckForUpdates, "update checks should default to on");
                Assert(defaults.SkippedUpdateVersion is null, "no skipped update by default");

                store.SaveAppSettings(new AppSettings
                {
                    AutoRefreshEnabled = false,
                    AutoRefreshIntervalSeconds = 15,
                    AutoFetchEnabled = true,
                    AutoFetchIntervalSeconds = 120,
                    ShowRemoteBranches = false,
                    DiffIgnoreWhitespace = true,
                    ThemeId = "aurora",
                    HasChosenTheme = true,
                    RepositoryRootPath = @"D:\repositories",
                    HasChosenRepositoryRoot = true,
                    GitExecutablePath = @"C:\tools\git\bin\git.exe",
                    DefaultCloneDirectory = @"D:\repositories",
                    CommitTemplatePath = @"C:\templates\commit.txt",
                    SignCommits = true,
                    ExternalEditorCommand = @"C:\Editors\editor.exe",
                    DiffWordWrap = true,
                    CommitFilesTreeView = true,
                    CheckForUpdates = false,
                    SkippedUpdateVersion = " 1.8.0 "
                });

                var loaded = store.LoadAppSettings();
                Assert(!loaded.AutoRefreshEnabled, "auto-refresh should stay off");
                Assert(loaded.AutoRefreshIntervalSeconds == 15, $"interval={loaded.AutoRefreshIntervalSeconds}");
                Assert(loaded.AutoFetchEnabled, "auto-fetch should stay on");
                Assert(loaded.AutoFetchIntervalSeconds == 120, $"fetch interval={loaded.AutoFetchIntervalSeconds}");
                Assert(!loaded.ShowRemoteBranches, "remote branches should stay hidden");
                Assert(loaded.DiffIgnoreWhitespace, "the whitespace preference should stay on");
                AssertSame("aurora", loaded.ThemeId);
                Assert(loaded.HasChosenTheme, "the chosen-theme flag should stay on");
                AssertSame(@"C:\tools\git\bin\git.exe", loaded.GitExecutablePath);
                AssertSame(@"D:\repositories", loaded.RepositoryRootPath);
                Assert(loaded.HasChosenRepositoryRoot, "the chosen-root flag should stay on");
                AssertSame(@"D:\repositories", loaded.EffectiveRepositoryRootPath);
                Assert(!loaded.NeedsRepositoryRootSelection, "a chosen root should not be asked again");
                AssertSame(@"D:\repositories", loaded.DefaultCloneDirectory);
                AssertSame(@"C:\templates\commit.txt", loaded.CommitTemplatePath);
                Assert(loaded.SignCommits, "sign-commits should stay on");
                AssertSame(@"C:\Editors\editor.exe", loaded.ExternalEditorCommand);
                Assert(loaded.DiffWordWrap, "word wrap preference should stay on");
                Assert(loaded.CommitFilesTreeView, "commit-files tree preference should stay on");
                Assert(!loaded.CheckForUpdates, "update checks should stay off");
                AssertSame("1.8.0", loaded.SkippedUpdateVersion);

                // Optional paths: blank/whitespace becomes null, and surrounding whitespace and
                // quotes (as pasted from Explorer) are stripped instead of persisted verbatim.
                Assert(AppSettings.NormalizeOptionalPath(null) is null, "null path should stay null");
                Assert(AppSettings.NormalizeOptionalPath("   ") is null, "blank path should become null");
                AssertSame(@"C:\tools\git.exe", AppSettings.NormalizeOptionalPath("  \"C:\\tools\\git.exe\"  "));
                AssertSame(@"C:\tools\git.exe", AppSettings.NormalizeOptionalPath(@"C:\tools\git.exe"));

                store.SaveAppSettings(new AppSettings
                {
                    GitExecutablePath = "   ",
                    DefaultCloneDirectory = " \"D:\\clones\" ",
                    CommitTemplatePath = "",
                    ExternalEditorCommand = " \t "
                });

                var normalized = store.LoadAppSettings();
                Assert(normalized.GitExecutablePath is null, "a blank git path should round-trip as null");
                AssertSame(@"D:\clones", normalized.DefaultCloneDirectory);
                Assert(normalized.CommitTemplatePath is null, "an empty template path should round-trip as null");
                Assert(normalized.ExternalEditorCommand is null, "a blank editor should round-trip as null");
                Assert(!normalized.SignCommits && !normalized.DiffWordWrap && !normalized.CommitFilesTreeView,
                    "the boolean preferences should default back to off");


                // Values outside the supported range are clamped instead of persisted verbatim.
                store.SaveAppSettings(new AppSettings
                {
                    AutoRefreshEnabled = true,
                    AutoRefreshIntervalSeconds = 1,
                    AutoFetchIntervalSeconds = 5
                });

                var clamped = store.LoadAppSettings();
                Assert(clamped.AutoRefreshEnabled, "auto-refresh should be on again");
                Assert(clamped.AutoRefreshIntervalSeconds == AppSettings.MinAutoRefreshSeconds,
                    $"interval={clamped.AutoRefreshIntervalSeconds}");
                Assert(clamped.AutoFetchIntervalSeconds == AppSettings.MinAutoFetchSeconds,
                    $"fetch interval={clamped.AutoFetchIntervalSeconds}");

                // First-run migration: a settings file written before the first-run theme picker
                // existed has no hasChosenTheme field, but its mere existence means the user has
                // already been using the app, so the picker must not be shown again. An explicitly
                // persisted false (picker not yet completed) must still round-trip as false.
                var legacyPath = Path.Combine(
                    Path.GetTempPath(),
                    "opencode",
                    $"gitcraft-legacy-{Guid.NewGuid():N}.json");

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
                    File.WriteAllText(legacyPath, "{\"theme\":\"sage\"}");
                    var legacy = new RecentRepositoriesStore(legacyPath).LoadAppSettings();
                    Assert(legacy.HasChosenTheme, "a pre-picker settings file should count as already chosen");
                    AssertSame("sage", legacy.ThemeId);

                    var pendingStore = new RecentRepositoriesStore(legacyPath);
                    pendingStore.SaveAppSettings(new AppSettings { HasChosenTheme = false });
                    Assert(!pendingStore.LoadAppSettings().HasChosenTheme,
                        "an explicit false should round-trip as not chosen");

                    // Repository root migration: a legacy settings file with only a default
                    // clone folder counts that folder as the root (and as already chosen),
                    // while a file with neither still needs the first-run root picker. Skipping
                    // the picker persists HasChosenRepositoryRoot with no folder stored.
                    File.WriteAllText(legacyPath, "{\"defaultCloneDirectory\":\"E:\\\\legacy-repos\"}");
                    var migrated = new RecentRepositoriesStore(legacyPath).LoadAppSettings();
                    AssertSame(@"E:\legacy-repos", migrated.EffectiveRepositoryRootPath);
                    AssertSame(@"E:\legacy-repos", migrated.RepositoryRootPath);
                    Assert(!migrated.NeedsRepositoryRootSelection,
                        "a migrated clone folder should count as the chosen root");

                    File.WriteAllText(legacyPath, "{\"theme\":\"sage\"}");
                    var unasked = new RecentRepositoriesStore(legacyPath).LoadAppSettings();
                    Assert(unasked.NeedsRepositoryRootSelection,
                        "a pre-root settings file without any folder should still be asked once");

                    Assert(!unasked.HasAnsweredStartMenuShortcut,
                        "an older settings file should still get the Start menu prompt once");
                    new RecentRepositoriesStore(legacyPath).SaveAppSettings(
                        unasked with { HasAnsweredStartMenuShortcut = true });
                    Assert(new RecentRepositoriesStore(legacyPath).LoadAppSettings().HasAnsweredStartMenuShortcut,
                        "answering the Start menu prompt should be remembered");
                    File.WriteAllText(legacyPath, "{\"theme\":\"sage\"}");

                    var skippedStore = new RecentRepositoriesStore(legacyPath);
                    skippedStore.SaveAppSettings(new AppSettings { HasChosenRepositoryRoot = true });
                    var skipped = skippedStore.LoadAppSettings();
                    Assert(skipped.HasChosenRepositoryRoot, "skipping the root picker should be remembered");
                    Assert(skipped.RepositoryRootPath is null, "skipping should store no root folder");
                    Assert(!skipped.NeedsRepositoryRootSelection,
                        "after skipping, the picker must not be shown again");

                    // A blank root normalizes to unset, like the other optional paths.
                    skippedStore.SaveAppSettings(new AppSettings
                    {
                        RepositoryRootPath = "   ",
                        HasChosenRepositoryRoot = true
                    });
                    Assert(skippedStore.LoadAppSettings().RepositoryRootPath is null,
                        "a blank repository root should round-trip as null");
                }
                finally
                {
                    try
                    {
                        File.Delete(legacyPath);
                    }
                    catch
                    {
                        // Temp file cleanup is best effort.
                    }
                }
            }
            finally
            {
                try
                {
                    File.Delete(settingsPath);
                }
                catch
                {
                    // Temp file cleanup is best effort.
                }
            }

            return Task.CompletedTask;
        });

        await Test("Repository browser: subfolders, repository marking and nested levels", () =>
        {
            var browserRoot = Path.Combine(
                Path.GetTempPath(),
                "opencode",
                $"gitcraft-browser-{Guid.NewGuid():N}");

            try
            {
                // root/
                //   repo-one/.git/          (normal clone: .git directory)
                //   repo-two/.git           (linked worktree: .git file)
                //   group/nested-repo/.git/ (repository nested under a plain folder)
                //   plain-empty/            (no .git, no subfolders)
                var repoOne = Path.Combine(browserRoot, "repo-one");
                var repoTwo = Path.Combine(browserRoot, "repo-two");
                var group = Path.Combine(browserRoot, "group");
                var nestedRepo = Path.Combine(group, "nested-repo");
                var plainEmpty = Path.Combine(browserRoot, "plain-empty");

                Directory.CreateDirectory(Path.Combine(repoOne, ".git"));
                Directory.CreateDirectory(Path.Combine(repoOne, "src"));
                Directory.CreateDirectory(repoTwo);
                File.WriteAllText(Path.Combine(repoTwo, ".git"), "gitdir: elsewhere\n");
                Directory.CreateDirectory(Path.Combine(nestedRepo, ".git"));
                Directory.CreateDirectory(plainEmpty);

                Assert(!RepositoryFolderBrowser.IsRepositoryFolder(browserRoot),
                    "the browser root itself is not a repository");
                Assert(RepositoryFolderBrowser.IsRepositoryFolder(repoOne),
                    "a .git directory should mark a repository");
                Assert(RepositoryFolderBrowser.IsRepositoryFolder(repoTwo),
                    "a .git file (worktree) should mark a repository");
                Assert(!RepositoryFolderBrowser.IsRepositoryFolder(group),
                    "a plain grouping folder is not a repository");
                Assert(!RepositoryFolderBrowser.IsRepositoryFolder(null),
                    "a null path is not a repository");

                var top = RepositoryFolderBrowser.ListSubfolders(browserRoot);
                Assert(top.Count == 4, $"expected 4 subfolders, got {top.Count}: {string.Join(",", top.Select(e => e.Name))}");

                var byName = top.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
                Assert(byName["repo-one"].IsRepository, "repo-one should be marked as a repository");
                Assert(byName["repo-one"].HasSubfolders, "repo-one has src/, so it can be browsed into");
                Assert(byName["repo-two"].IsRepository, "repo-two (.git file) should be marked as a repository");
                Assert(!byName["group"].IsRepository, "group should not be marked as a repository");
                Assert(byName["group"].HasSubfolders, "group has a subfolder, so it can be browsed into");
                Assert(!byName["plain-empty"].IsRepository, "plain-empty is not a repository");
                Assert(!byName["plain-empty"].HasSubfolders, "plain-empty has no subfolders");
                AssertSame(Path.GetFullPath(repoOne).TrimEnd('\\'), byName["repo-one"].Path.TrimEnd('\\'));

                // Repositories sort first so they are found without scanning the whole level.
                Assert(top[0].IsRepository && top[1].IsRepository,
                    $"repositories should sort first: {string.Join(",", top.Select(e => e.Name))}");

                // Drilling into a plain folder re-checks its subfolders the same way.
                var insideGroup = RepositoryFolderBrowser.ListSubfolders(group);
                Assert(insideGroup.Count == 1, $"group should list one subfolder, got {insideGroup.Count}");
                AssertSame("nested-repo", insideGroup[0].Name);
                Assert(insideGroup[0].IsRepository, "the nested folder should be marked as a repository");

                // The .git folder itself is never listed as a subfolder.
                var insideRepo = RepositoryFolderBrowser.ListSubfolders(repoOne);
                Assert(insideRepo.Count == 1 && insideRepo[0].Name == "src",
                    $".git must not be listed, got: {string.Join(",", insideRepo.Select(e => e.Name))}");

                // A missing folder fails loudly so the dialog can explain it.
                var threw = false;
                try
                {
                    RepositoryFolderBrowser.ListSubfolders(Path.Combine(browserRoot, "does-not-exist"));
                }
                catch (DirectoryNotFoundException)
                {
                    threw = true;
                }

                Assert(threw, "listing a missing folder should throw DirectoryNotFoundException");
                Assert(!string.IsNullOrWhiteSpace(RepositoryFolderBrowser.SuggestRootFolder()),
                    "a suggested root folder should always be available");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(browserRoot)) Directory.Delete(browserRoot, recursive: true);
                }
                catch
                {
                    // Temp cleanup is best effort.
                }
            }

            return Task.CompletedTask;
        });

        await Test("Git executable choice prefers the configured path and falls back cleanly", async () =>
        {
            // Pure choice with a fake file system: configured wins when it exists, a missing
            // configured path is skipped for the first existing fallback, and a bare "git"
            // remains the last resort when nothing exists.
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\tools\git.exe",
                @"C:\Program Files\Git\cmd\git.exe"
            };
            Func<string, bool> fakeExists = candidate => existing.Contains(candidate);
            var fallbacks = new[] { @"C:\Program Files\Git\cmd\git.exe", @"C:\missing\git.exe", "git" };

            AssertSame(@"C:\tools\git.exe",
                GitCommandRunner.ChooseExecutable(@"C:\tools\git.exe", fallbacks, fakeExists));
            AssertSame(@"C:\Program Files\Git\cmd\git.exe",
                GitCommandRunner.ChooseExecutable(@"C:\missing\git.exe", fallbacks, fakeExists));
            AssertSame(@"C:\Program Files\Git\cmd\git.exe",
                GitCommandRunner.ChooseExecutable(null, fallbacks, fakeExists));
            AssertSame(@"C:\Program Files\Git\cmd\git.exe",
                GitCommandRunner.ChooseExecutable("   ", fallbacks, fakeExists));
            AssertSame("git",
                GitCommandRunner.ChooseExecutable(@"C:\missing\git.exe", new[] { @"C:\nope\git.exe", "git" }, fakeExists));
            Assert(GitCommandRunner.ChooseExecutable(@"C:\missing\git.exe", new[] { @"C:\nope\git.exe" }, fakeExists) is null,
                "no existing candidate and no bare git should choose nothing");

            var ordered = GitCommandRunner.OrderExecutableCandidates(
                @"C:\missing\git.exe", fallbacks, fakeExists);
            Assert(ordered.Count == 2
                   && ordered[0] == @"C:\Program Files\Git\cmd\git.exe"
                   && ordered[1] == "git",
                $"missing configured path must be skipped, got: {string.Join(", ", ordered)}");

            // The service forwards the setting (normalized) and still runs real git through the
            // fallback when the configured path does not exist.
            var svc = new GitService();
            svc.GitExecutablePath = @"  C:\definitely\missing\git.exe  ";
            AssertSame(@"C:\definitely\missing\git.exe", svc.GitExecutablePath);
            Assert(await svc.IsRepositoryAsync(root),
                "a missing configured git.exe should fall back to the system git");
            svc.GitExecutablePath = "   ";
            Assert(svc.GitExecutablePath is null, "a blank configured path should clear to automatic resolution");
        });

        await Test("Commit template prefill never overwrites typed text", () =>
        {
            var templatePath = Path.Combine(
                baseDir, $"gitcraft-m9-template-{Guid.NewGuid():N}.txt");
            var whitespacePath = Path.Combine(
                baseDir, $"gitcraft-m9-template-ws-{Guid.NewGuid():N}.txt");

            try
            {
                const string template = "feat: describe the change\n\n";
                File.WriteAllText(templatePath, template);
                File.WriteAllText(whitespacePath, "  \n\t\n");

                AssertSame(template, CommitTemplateResolver.LoadTemplate(templatePath));
                Assert(CommitTemplateResolver.LoadTemplate(whitespacePath) is null,
                    "a whitespace-only template has nothing to prefill");
                Assert(CommitTemplateResolver.LoadTemplate(Path.Combine(baseDir, "gitcraft-m9-no-such-template.txt")) is null,
                    "a missing template file is silently ignored");
                Assert(CommitTemplateResolver.LoadTemplate(null) is null
                       && CommitTemplateResolver.LoadTemplate("   ") is null,
                    "no template path means no template");

                // Only a new, still-empty draft is prefilled.
                AssertSame(template, CommitTemplateResolver.ResolvePrefill(string.Empty, template));
                AssertSame(template, CommitTemplateResolver.ResolvePrefill("   ", template));
                Assert(CommitTemplateResolver.ResolvePrefill("typed subject", template) is null,
                    "typed text must never be overwritten");
                Assert(CommitTemplateResolver.ResolvePrefill(string.Empty, null) is null
                       && CommitTemplateResolver.ResolvePrefill(string.Empty, "  ") is null,
                    "no template content means no prefill");
            }
            finally
            {
                try { File.Delete(templatePath); } catch { /* best effort */ }
                try { File.Delete(whitespacePath); } catch { /* best effort */ }
            }

            return Task.CompletedTask;
        });

        await Test("Signed commits pass -S (asserted via the operation log)", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m9-sign-smoke");
            var log = new OperationLog();
            IGitService svc = new GitService(log);
            await CommitFileAsync(repoPath, "file.txt", "one\n", "base");

            // Unsigned first: the recorded command must not carry -S. (The messages here avoid
            // the substring entirely so the token check is unambiguous.)
            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "two\n");
            var staged = await svc.StageAsync(repoPath, new[] { "file.txt" });
            Assert(staged.Success, staged.Message);
            var unsigned = await svc.CommitAsync(repoPath, "plain change");
            Assert(unsigned.Success, unsigned.Message);
            var unsignedEntry = log.Snapshot()[0];
            AssertSame("Commit", unsignedEntry.Operation);
            Assert(!unsignedEntry.CommandLine.Contains("-S", StringComparison.Ordinal),
                unsignedEntry.CommandLine);

            // Signed: signing may succeed (a key is configured) or fail (none is), but the
            // recorded command line must carry -S either way.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "three\n");
            staged = await svc.StageAsync(repoPath, new[] { "file.txt" });
            Assert(staged.Success, staged.Message);
            await svc.CommitAsync(repoPath, "signed change", amend: false, signOff: false, sign: true);
            var signedEntry = log.Snapshot()[0];
            AssertSame("Commit", signedEntry.Operation);
            Assert(signedEntry.CommandLine.Contains("commit", StringComparison.Ordinal), signedEntry.CommandLine);
            Assert(signedEntry.CommandLine.Contains("-S", StringComparison.Ordinal),
                $"expected -S in the signed command line, got: {signedEntry.CommandLine}");
        });

        await Test("External editor launcher uses a configured editor only when it exists", () =>
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Editors\editor.exe" };
            Func<string, bool> fakeExists = candidate => existing.Contains(candidate);
            const string filePath = @"C:\repo\file.txt";

            var configured = ExternalEditorLauncher.CreateStartInfo(
                @"C:\Editors\editor.exe", filePath, fakeExists, out var usedConfigured);
            Assert(usedConfigured, "an existing configured editor should be used");
            AssertSame(@"C:\Editors\editor.exe", configured.FileName);
            Assert(!configured.UseShellExecute, "the configured editor must run without a shell");
            Assert(configured.ArgumentList.Count == 1 && configured.ArgumentList[0] == filePath,
                "the file must travel as a single argument-list entry");

            var quoted = ExternalEditorLauncher.CreateStartInfo(
                "  \"C:\\Editors\\editor.exe\"  ", filePath, fakeExists, out var usedQuoted);
            Assert(usedQuoted && quoted.FileName == @"C:\Editors\editor.exe",
                "a quoted editor path should normalize and be used");

            var missing = ExternalEditorLauncher.CreateStartInfo(
                @"C:\missing\editor.exe", filePath, fakeExists, out var usedMissing);
            Assert(!usedMissing && missing.UseShellExecute && missing.FileName == filePath,
                "a missing configured editor should fall back to the OS association");

            var blank = ExternalEditorLauncher.CreateStartInfo(
                "   ", filePath, fakeExists, out var usedBlank);
            Assert(!usedBlank && blank.UseShellExecute && blank.FileName == filePath,
                "no configured editor should use the OS association");

            Assert(ExternalEditorLauncher.NormalizeEditorCommand("  ") is null,
                "a blank editor command should normalize to null");
            AssertSame(@"C:\Editors\editor.exe", ExternalEditorLauncher.NormalizeEditorCommand(@"C:\Editors\editor.exe"));

            return Task.CompletedTask;
        });

        await Test("Changes parsed (staged/unstaged/untracked)", () =>
        {
            var byPath = snap.Changes.ToDictionary(c => c.Path);
            Assert(byPath.TryGetValue("README.md", out var readme), "README missing");
            Assert(readme!.IsStaged && !readme.IsUnstaged);
            Assert(readme.Kind == ChangeKind.Modified);
            Assert(byPath.TryGetValue("src/styles.css", out var styles), "styles missing");
            Assert(!styles!.IsStaged && styles.IsUnstaged);
            Assert(styles.Kind == ChangeKind.Modified);
            Assert(byPath.TryGetValue("src/theme.js", out var theme), "theme missing");
            Assert(theme!.IsStaged && theme.Kind == ChangeKind.Added);
            Assert(byPath.TryGetValue("scratch/ideas.md", out var ideas), "ideas missing");
            Assert(ideas!.IsUntracked && ideas.IsUnstaged && ideas.Kind == ChangeKind.Untracked);
            return Task.CompletedTask;
        });

        await Test("Diff: staged file", async () =>
        {
            var entry = snap.Changes.First(c => c.Path == "README.md");
            var diff = await _git.GetChangeDiffAsync(root, entry, staged: true);
            Assert(diff.HasContent && diff.Additions > 0, "staged README diff empty");
            Assert(diff.Files.Any(f => f.Contains("README.md")));
        });

        await Test("Diff: per-file sections", () =>
        {
            const string raw =
                "diff --git a/one.txt b/one.txt\n" +
                "index 1111111..2222222 100644\n" +
                "--- a/one.txt\n" +
                "+++ b/one.txt\n" +
                "@@ -1,2 +1,2 @@\n" +
                " keep\n" +
                "-old one\n" +
                "+new one\n" +
                "diff --git a/two.txt b/two.txt\n" +
                "new file mode 100644\n" +
                "--- /dev/null\n" +
                "+++ b/two.txt\n" +
                "@@ -0,0 +1,2 @@\n" +
                "+alpha\n" +
                "+beta\n";

            var document = DiffParser.Parse(raw);
            Assert(document.FileSections.Count == 2, $"sections={document.FileSections.Count}");
            AssertSame("one.txt", document.FileSections[0].Path);
            Assert(document.FileSections[0].Additions == 1, $"additions={document.FileSections[0].Additions}");
            Assert(document.FileSections[0].Deletions == 1, $"deletions={document.FileSections[0].Deletions}");
            AssertSame("two.txt", document.FileSections[1].Path);
            Assert(document.FileSections[1].Additions == 2, $"additions={document.FileSections[1].Additions}");
            Assert(document.FileSections[1].Deletions == 0);
            Assert(document.FileSections[1].Lines.Any(l => l.Text == "alpha"));
            return Task.CompletedTask;
        });

        await Test("Diff: file section kind and path parts", () =>
        {
            const string raw =
                "diff --git a/src/added.txt b/src/added.txt\n" +
                "new file mode 100644\n" +
                "--- /dev/null\n" +
                "+++ b/src/added.txt\n" +
                "@@ -0,0 +1,1 @@\n" +
                "+new\n" +
                "diff --git a/src/deleted.txt b/src/deleted.txt\n" +
                "deleted file mode 100644\n" +
                "--- a/src/deleted.txt\n" +
                "+++ /dev/null\n" +
                "@@ -1,1 +0,0 @@\n" +
                "-gone\n" +
                "diff --git a/old-name.txt b/src/renamed.txt\n" +
                "similarity index 80%\n" +
                "rename from old-name.txt\n" +
                "rename to src/renamed.txt\n" +
                "--- a/old-name.txt\n" +
                "+++ b/src/renamed.txt\n" +
                "@@ -1,1 +1,1 @@\n" +
                "-same\n" +
                "+renamed\n" +
                "diff --git a/root.txt b/root.txt\n" +
                "index 1111111..2222222 100644\n" +
                "--- a/root.txt\n" +
                "+++ b/root.txt\n" +
                "@@ -1,1 +1,1 @@\n" +
                "-before\n" +
                "+after\n";

            var document = DiffParser.Parse(raw);
            Assert(document.FileSections.Count == 4, $"sections={document.FileSections.Count}");

            var added = document.FileSections[0];
            Assert(added.Kind == ChangeKind.Added, $"added kind={added.Kind}");
            AssertSame("added.txt", added.FileName);
            AssertSame("src", added.DirectoryPath);
            AssertSame("A", added.StatusLetter);

            var deleted = document.FileSections[1];
            Assert(deleted.Kind == ChangeKind.Deleted, $"deleted kind={deleted.Kind}");
            AssertSame("D", deleted.StatusLetter);

            var renamed = document.FileSections[2];
            Assert(renamed.Kind == ChangeKind.Renamed, $"renamed kind={renamed.Kind}");
            AssertSame("renamed.txt", renamed.FileName);
            AssertSame("src", renamed.DirectoryPath);
            AssertSame("old-name.txt", renamed.OldPath);
            AssertSame("R", renamed.StatusLetter);

            var modified = document.FileSections[3];
            Assert(modified.Kind == ChangeKind.Modified, $"modified kind={modified.Kind}");
            AssertSame("root.txt", modified.FileName);
            AssertSame(string.Empty, modified.DirectoryPath);
            AssertSame("M", modified.StatusLetter);
            return Task.CompletedTask;
        });

        await Test("Commit tree: folders, aggregates and selection", () =>
        {
            static DiffFileSection Section(string path, int additions, int deletions, ChangeKind kind = ChangeKind.Modified) => new()
            {
                Path = path,
                Additions = additions,
                Deletions = deletions,
                Kind = kind
            };

            var sections = new[]
            {
                Section("src/ui/MainWindow.xaml", 10, 2),
                Section("src/ui/Dialog.xaml", 1, 0, ChangeKind.Added),
                Section("src/ui/Deep/Tree.cs", 5, 5),
                Section("src/App.xaml.cs", 3, 3),
                Section("src/old.css", 0, 7, ChangeKind.Deleted),
                Section("README.md", 2, 0)
            };

            var roots = CommitFileTreeBuilder.Build(sections);
            Assert(roots.Count == 2, $"roots={roots.Count}");
            Assert(roots[0].IsFolder && roots[0].Name == "src", "folders should sort before files");
            Assert(!roots[1].IsFolder && roots[1].Name == "README.md", "root files follow folders");

            var src = roots[0];
            Assert(src.FileCount == 5, $"src files={src.FileCount}");
            Assert(src.Additions == 19 && src.Deletions == 17, $"src totals=+{src.Additions} -{src.Deletions}");
            Assert(!src.IsExpanded, "folders start collapsed without a selection");
            Assert(src.Children[0].IsFolder && src.Children[0].Name == "ui", "sub-folders sort before files");
            Assert(src.Children[1].Name == "App.xaml.cs" && src.Children[2].Name == "old.css",
                "files sort by name inside a folder");

            var ui = src.Children[0];
            Assert(ui.FileCount == 3, $"ui files={ui.FileCount}");
            Assert(ui.Additions == 16 && ui.Deletions == 7, $"ui totals=+{ui.Additions} -{ui.Deletions}");
            Assert(ui.Children[0].IsFolder && ui.Children[0].Name == "Deep", "nested folders come first");

            var selected = CommitFileTreeBuilder.Build(
                sections,
                expandedFolderPaths: new HashSet<string> { "src" },
                selectedPath: "src/ui/Deep/Tree.cs");
            var selectedSrc = selected[0];
            var selectedUi = selectedSrc.Children[0];
            var deep = selectedUi.Children[0];
            Assert(selectedSrc.IsExpanded, "an explicitly expanded folder starts expanded");
            Assert(selectedUi.IsExpanded && deep.IsExpanded, "ancestors of the selected file start expanded");
            var leaf = deep.Children.Single();
            Assert(leaf.IsSelected && ReferenceEquals(leaf.File, sections[2]), "the selected file's leaf is marked");
            Assert(!selectedUi.Children.OfType<CommitFileTreeNode>().Any(n => !n.IsFolder && n.IsSelected),
                "only the picked file is selected");
            return Task.CompletedTask;
        });

        await Test("Diff: side-by-side alignment", () =>
        {
            const string raw =
                "diff --git a/one.txt b/one.txt\n" +
                "index 1111111..2222222 100644\n" +
                "--- a/one.txt\n" +
                "+++ b/one.txt\n" +
                "@@ -1,4 +1,3 @@\n" +
                " one\n" +
                "-two\n" +
                "+TWO\n" +
                " three\n" +
                "-four\n";

            var document = DiffParser.Parse(raw);
            var rows = DiffSideBySideLayout.Build(document.Lines);

            // 4 file headers + hunk header + context + change pair + context + deletion-only row.
            Assert(rows.Count == 9, $"rows={rows.Count}");
            Assert(rows.Take(5).All(r => r.IsSpanning), "file/hunk headers should span the row");
            AssertSame("1", rows[5].LeftNumber);
            AssertSame("1", rows[5].RightNumber);

            var pair = rows[6];
            AssertSame("2", pair.LeftNumber);
            AssertSame("2", pair.RightNumber);
            AssertSame("two", pair.LeftText);
            AssertSame("TWO", pair.RightText);

            AssertSame("3", rows[7].LeftNumber);
            AssertSame("3", rows[7].RightNumber);

            var removed = rows[8];
            AssertSame("four", removed.LeftText);
            Assert(removed.Right is null, "a pure deletion should leave the new side empty");
            return Task.CompletedTask;
        });

        await Test("Diff: intra-line segments", () =>
        {
            const string raw =
                "diff --git a/word.txt b/word.txt\n" +
                "index 1111111..2222222 100644\n" +
                "--- a/word.txt\n" +
                "+++ b/word.txt\n" +
                "@@ -1,1 +1,1 @@\n" +
                "-alpha beta gamma\n" +
                "+alpha delta gamma\n";

            var document = DiffParser.Parse(raw);
            var deletion = document.Lines.Single(l => l.Kind == DiffLineKind.Deletion);
            var addition = document.Lines.Single(l => l.Kind == DiffLineKind.Addition);

            static string Changed(DiffLine line) =>
                string.Concat(line.Segments.Where(s => s.Changed).Select(s => s.Text));

            static void AssertFaithful(DiffLine line)
            {
                if (line.Segments.Count == 0) return;

                // Highlight runs must never lose or invent characters.
                AssertSame(line.Text, string.Concat(line.Segments.Select(s => s.Text)));
            }

            AssertSame("-alpha beta gamma", deletion.RawText);
            AssertSame("+alpha delta gamma", addition.RawText);
            AssertSame("beta", Changed(deletion));
            AssertSame("delta", Changed(addition));
            AssertFaithful(deletion);
            AssertFaithful(addition);
            Assert(deletion.Segments.Count == 3, $"segments={deletion.Segments.Count}");
            Assert(!deletion.Segments[0].Changed && deletion.Segments[0].Text == "alpha ",
                "the common prefix should stay unchanged");
            Assert(deletion.Segments[1].Changed, "the changed word should be highlighted");
            Assert(!deletion.Segments[2].Changed && deletion.Segments[2].Text == " gamma",
                "the common suffix should stay unchanged");

            // A changed line prefix highlights only the differing token.
            const string prefixRaw =
                "diff --git a/line.txt b/line.txt\n" +
                "--- a/line.txt\n" +
                "+++ b/line.txt\n" +
                "@@ -1,1 +1,1 @@\n" +
                "-return oldValue;\n" +
                "+return newValue;\n";
            var prefixDoc = DiffParser.Parse(prefixRaw);
            var oldLine = prefixDoc.Lines.Single(l => l.Kind == DiffLineKind.Deletion);
            var newLine = prefixDoc.Lines.Single(l => l.Kind == DiffLineKind.Addition);
            AssertSame("oldValue", Changed(oldLine));
            AssertSame("newValue", Changed(newLine));
            AssertFaithful(oldLine);
            AssertFaithful(newLine);

            // Identical paired lines carry no emphasis.
            const string sameRaw =
                "diff --git a/same.txt b/same.txt\n" +
                "--- a/same.txt\n" +
                "+++ b/same.txt\n" +
                "@@ -1,1 +1,1 @@\n" +
                "-same line\n" +
                "+same line\n";
            var sameDoc = DiffParser.Parse(sameRaw);
            Assert(sameDoc.Lines.Single(l => l.Kind == DiffLineKind.Deletion).Segments.Count == 0);
            Assert(sameDoc.Lines.Single(l => l.Kind == DiffLineKind.Addition).Segments.Count == 0);

            // Dissimilar text falls back to one whole-line highlight run.
            const string rewriteRaw =
                "diff --git a/rewrite.txt b/rewrite.txt\n" +
                "--- a/rewrite.txt\n" +
                "+++ b/rewrite.txt\n" +
                "@@ -1,1 +1,1 @@\n" +
                "-abc\n" +
                "+xyz\n";
            var rewriteDoc = DiffParser.Parse(rewriteRaw);
            var rewritten = rewriteDoc.Lines.Single(l => l.Kind == DiffLineKind.Addition);
            Assert(rewritten.Segments.Count == 1, $"segments={rewritten.Segments.Count}");
            Assert(rewritten.Segments[0].Changed && rewritten.Segments[0].Text == "xyz",
                "a rewrite should highlight the whole line");

            // Empty lines and uneven blocks must not throw or invent text.
            const string emptyRaw =
                "diff --git a/empty.txt b/empty.txt\n" +
                "--- a/empty.txt\n" +
                "+++ b/empty.txt\n" +
                "@@ -1,2 +1,2 @@\n" +
                "-\n" +
                "+\n" +
                " tail\n";
            var emptyDoc = DiffParser.Parse(emptyRaw);
            var emptyDeletion = emptyDoc.Lines.Single(l => l.Kind == DiffLineKind.Deletion);
            var emptyAddition = emptyDoc.Lines.Single(l => l.Kind == DiffLineKind.Addition);
            AssertSame(string.Empty, emptyDeletion.Text);
            AssertSame("-", emptyDeletion.RawText);
            AssertSame(string.Empty, emptyAddition.Text);
            AssertSame("+", emptyAddition.RawText);
            Assert(emptyDeletion.Segments.Count == 0 && emptyAddition.Segments.Count == 0,
                "empty lines should carry no highlight runs");
            AssertFaithful(emptyDeletion);
            AssertFaithful(emptyAddition);

            // Uneven change blocks pair the most similar neighbour instead of throwing.
            const string unevenRaw =
                "diff --git a/uneven.txt b/uneven.txt\n" +
                "--- a/uneven.txt\n" +
                "+++ b/uneven.txt\n" +
                "@@ -1,2 +1,3 @@\n" +
                "-first line\n" +
                "-second line\n" +
                "+first lane\n" +
                "+second lane\n" +
                "+extra line\n";
            var unevenDoc = DiffParser.Parse(unevenRaw);
            var unevenDeletions = unevenDoc.Lines.Where(l => l.Kind == DiffLineKind.Deletion).ToList();
            var unevenAdditions = unevenDoc.Lines.Where(l => l.Kind == DiffLineKind.Addition).ToList();
            Assert(unevenDeletions.Count == 2 && unevenAdditions.Count == 3,
                $"deletions={unevenDeletions.Count}, additions={unevenAdditions.Count}");
            Assert(Changed(unevenDeletions[0]) == "line" && Changed(unevenDeletions[1]) == "line",
                "both deletions should pair with their nearest addition");
            Assert(Changed(unevenAdditions[0]) == "lane" && Changed(unevenAdditions[1]) == "lane",
                "paired additions should highlight the differing word");
            return Task.CompletedTask;
        });

        await Test("Diff: unstaged file", async () =>
        {
            var entry = snap.Changes.First(c => c.Path == "src/styles.css");
            var diff = await _git.GetChangeDiffAsync(root, entry, staged: false);
            Assert(diff.HasContent && diff.Additions > 0, "styles diff empty");
        });

        await Test("Diff: untracked file", async () =>
        {
            var entry = snap.Changes.First(c => c.Path == "scratch/ideas.md");
            var diff = await _git.GetChangeDiffAsync(root, entry, staged: false);
            Assert(diff.HasContent, "untracked diff empty");
            Assert(diff.Additions >= 4, $"additions={diff.Additions}");
            Assert(diff.Lines.Any(l => l.Kind == DiffLineKind.HunkHeader));
        });

        await Test("Diff: commit", async () =>
        {
            var head = snap.Commits[0];
            var diff = await _git.GetCommitDiffAsync(root, head.Sha);
            Assert(diff.HasContent, "commit diff empty");
            Assert(diff.Additions + diff.Deletions > 0);
        });

        await Test("Diff: ignore whitespace", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-whitespace-smoke");
            await CommitFileAsync(repoPath, "file.txt", "alpha beta\n", "base");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "alpha    beta\n");

            var change = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "file.txt");
            var normal = await _git.GetChangeDiffAsync(repoPath, change, staged: false);
            Assert(normal.HasContent, "a whitespace-only edit should show in the normal diff");
            Assert(normal.Additions > 0 && normal.Deletions > 0,
                $"additions={normal.Additions}, deletions={normal.Deletions}");

            var options = new DiffOptions { IgnoreWhitespace = true };
            var ignored = await _git.GetChangeDiffAsync(repoPath, change, staged: false, options: options);
            Assert(!ignored.HasContent, $"ignored change diff should be empty, lines={ignored.Lines.Count}");
            Assert(ignored.Additions == 0 && ignored.Deletions == 0,
                $"ignored counts additions={ignored.Additions}, deletions={ignored.Deletions}");
            Assert(ignored.FileSections.All(section => section.Hunks.Count == 0),
                "a whitespace-ignored diff must not offer hunks to stage");

            var commitSha = await CommitFileAsync(repoPath, "file.txt", "alpha    beta\n", "whitespace only");
            var commitNormal = await _git.GetCommitDiffAsync(repoPath, commitSha);
            Assert(commitNormal.HasContent, "the commit diff should show the whitespace change by default");
            var commitIgnored = await _git.GetCommitDiffAsync(repoPath, commitSha, options);
            Assert(!commitIgnored.HasContent,
                $"ignored commit diff should be empty, lines={commitIgnored.Lines.Count}");

            // Staging always applies the raw diff, regardless of the review option.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "gamma\n");
            change = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "file.txt");
            var rawDiff = await _git.GetChangeDiffAsync(repoPath, change, staged: false);
            var hunk = rawDiff.FileSections.SelectMany(section => section.Hunks).First();
            var stage = await _git.StageHunkAsync(repoPath, hunk);
            Assert(stage.Success, stage.Message);
            var staged = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "file.txt");
            Assert(staged.IsStaged, "the raw hunk should still stage");
        });

        await Test("Stage/Unstage untracked", async () =>
        {
            var entry = (await _git.GetChangesAsync(root)).First(c => c.Path == "scratch/ideas.md");
            var ok = await _git.StageAsync(root, new[] { entry.Path });
            Assert(ok.Success, ok.Message);
            var staged = (await _git.GetChangesAsync(root)).First(c => c.Path == "scratch/ideas.md");
            Assert(staged.IsStaged, "ideas not staged");

            ok = await _git.UnstageAsync(root, new[] { entry.Path });
            Assert(ok.Success, ok.Message);
            var unstaged = (await _git.GetChangesAsync(root)).First(c => c.Path == "scratch/ideas.md");
            Assert(unstaged.IsUnstaged && unstaged.IsUntracked, "ideas not restored to untracked");
        });

        await Test("Stage all / Unstage all", async () =>
        {
            Assert((await _git.StageAllAsync(root)).Success);
            var changes = await _git.GetChangesAsync(root);
            Assert(changes.All(c => c.IsStaged), "not everything staged");
            Assert((await _git.UnstageAllAsync(root)).Success);
            changes = await _git.GetChangesAsync(root);
            Assert(changes.All(c => !c.IsStaged), "not everything unstaged");
        });

        await Test("Create branch from feature/login", async () =>
        {
            var ok = await _git.CreateBranchAsync(root, "smoke/test-branch", "feature/login", checkout: true);
            Assert(ok.Success, ok.Message);
            var info = await _git.GetRepositoryInfoAsync(root);
            AssertSame("smoke/test-branch", info.CurrentBranch);

            // The new branch has the same tip as feature/login, so only the reflog can say
            // which branch it was created from.
            var branches = await _git.GetBranchesAsync(root);
            var created = branches.First(b => b.Name == "smoke/test-branch" && !b.IsRemote);
            AssertSame("refs/heads/feature/login", created.ParentFullName);
        });

        await Test("Delete branch", async () =>
        {
            var main = (await _git.GetBranchesAsync(root)).First(b => b.Name == "main" && !b.IsRemote);
            Assert((await _git.CheckoutBranchAsync(root, main)).Success);
            var ok = await _git.DeleteBranchAsync(root, "smoke/test-branch", force: true);
            Assert(ok.Success, ok.Message);
            Assert(!(await _git.GetBranchesAsync(root)).Any(b => b.Name == "smoke/test-branch"));
        });

        await Test("Pull brings peer commit", async () =>
        {
            var ok = await _git.PullAsync(root);
            Assert(ok.Success, ok.Message);
            var info = await _git.GetRepositoryInfoAsync(root);
            Assert(info.Behind == 0, $"behind={info.Behind}");
            Assert(Directory.Exists(root));
        });

        await Test("Commit and push", async () =>
        {
            Assert((await _git.StageAllAsync(root)).Success);
            var commit = await _git.CommitAsync(root, "Smoke test: verify engine end to end");
            Assert(commit.Success, commit.Message);
            var info = await _git.GetRepositoryInfoAsync(root);
            Assert(info.Ahead == 1, $"ahead={info.Ahead}");
            var push = await _git.PushAsync(root);
            Assert(push.Success, push.Message);
            var remoteLog = RunGit(baseDir, "--git-dir", bare, "log", "--oneline", "-3");
            Assert(remoteLog.Contains("verify engine end to end"), remoteLog);
        });

        await Test("Merge feature/login into main", async () =>
        {
            var merge = await _git.MergeBranchAsync(root, "feature/login");
            Assert(merge.Success, merge.Message);
            var commits = await _git.GetCommitsAsync(root, 3);
            Assert(commits[0].IsMerge, $"expected merge HEAD, got {commits[0].Subject}");
            var diff = await _git.GetCommitDiffAsync(root, commits[0].Sha);
            Assert(diff.HasContent, "merge commit diff empty");
        });

        await Test("Discard untracked file", async () =>
        {
            var path = Path.Combine(root, "scratch", "discard-me.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "delete me");
            var entry = (await _git.GetChangesAsync(root)).First(c => c.Path == "scratch/discard-me.txt");
            var ok = await _git.DiscardAsync(root, entry);
            Assert(ok.Success, ok.Message);
            Assert(!File.Exists(path), "file still exists");
        });

        await Test("Rename detection", async () =>
        {
            RunGit(root, "mv", "README.md", "README-renamed.md");
            var changes = await _git.GetChangesAsync(root);
            var renamed = changes.FirstOrDefault(c => c.Path == "README-renamed.md");
            Assert(renamed is not null, "renamed file missing");
            Assert(renamed!.Kind == ChangeKind.Renamed, $"kind={renamed.Kind}");
            AssertSame("README.md", renamed.OriginalPath);
            RunGit(root, "mv", "README-renamed.md", "README.md");
        });

        await Test("Discard unstaged keeps staged changes", async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(root, "README.md"), "# GitCraft\n\nstaged edit\n");
            Assert((await _git.StageAsync(root, new[] { "README.md" })).Success);

            await File.WriteAllTextAsync(Path.Combine(root, "src", "styles.css"), "/* unstaged edit */\n");
            var scratch = Path.Combine(root, "scratch", "discard-unstaged.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
            await File.WriteAllTextAsync(scratch, "delete me");

            var result = await _git.DiscardUnstagedAsync(root);
            Assert(result.Success, result.Message);

            var changes = await _git.GetChangesAsync(root);
            var readme = changes.FirstOrDefault(c => c.Path == "README.md");
            Assert(readme is not null && readme.IsStaged && !readme.IsUnstaged, "staged README was lost");
            Assert(!changes.Any(c => c.Path == "src/styles.css"), "unstaged edit not reverted");
            Assert(!changes.Any(c => c.Path == "scratch/discard-unstaged.txt"), "untracked file still listed");
            Assert(!File.Exists(scratch), "untracked file still on disk");
        });

        await Test("Discard all uncommitted changes", async () =>
        {
            var before = await _git.GetRepositoryInfoAsync(root);
            await File.WriteAllTextAsync(Path.Combine(root, "src", "styles.css"), "/* another unstaged edit */\n");
            var scratch = Path.Combine(root, "scratch", "discard-all.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
            await File.WriteAllTextAsync(scratch, "delete me too");

            var result = await _git.DiscardAllAsync(root);
            Assert(result.Success, result.Message);

            var changes = await _git.GetChangesAsync(root);
            Assert(changes.Count == 0,
                "working tree is not clean: " + string.Join(",", changes.Select(c => c.Path)));
            Assert(!File.Exists(scratch), "untracked file still on disk");

            var after = await _git.GetRepositoryInfoAsync(root);
            AssertSame(before.HeadSha, after.HeadSha);
        });

        await Test("Discard all in an empty repository", async () =>
        {
            var emptyDir = Path.Combine(baseDir, "gitcraft-empty-discard-smoke");
            if (Directory.Exists(emptyDir)) Directory.Delete(emptyDir, true);
            Directory.CreateDirectory(emptyDir);
            RunGit(emptyDir, "init", "-b", "main");

            await File.WriteAllTextAsync(Path.Combine(emptyDir, "tracked.txt"), "staged\n");
            Assert((await _git.StageAsync(emptyDir, new[] { "tracked.txt" })).Success);
            var untracked = Path.Combine(emptyDir, "untracked.txt");
            await File.WriteAllTextAsync(untracked, "loose\n");

            var result = await _git.DiscardAllAsync(emptyDir);
            Assert(result.Success, result.Message);

            var changes = await _git.GetChangesAsync(emptyDir);
            Assert(changes.Count == 0,
                "empty repo not clean: " + string.Join(",", changes.Select(c => c.Path)));
            Assert(!File.Exists(untracked), "untracked file still on disk");
        });

        await Test("Checkout remote branch creates tracking branch", async () =>
        {
            var remote = (await _git.GetBranchesAsync(root)).First(b => b.Name == "origin/feature/login");
            var ok = await _git.CheckoutBranchAsync(root, remote);
            Assert(ok.Success, ok.Message);
            var info = await _git.GetRepositoryInfoAsync(root);
            AssertSame("feature/login", info.CurrentBranch);
            var main = (await _git.GetBranchesAsync(root)).First(b => b.Name == "main" && !b.IsRemote);
            Assert((await _git.CheckoutBranchAsync(root, main)).Success);
        });

        await Test("Empty repository edge cases", async () =>
        {
            var empty = Path.Combine(baseDir, "gitcraft-empty-smoke");
            if (Directory.Exists(empty)) Directory.Delete(empty, true);
            Directory.CreateDirectory(empty);
            RunGit(empty, "init", "-b", "main");
            RunGit(empty, "config", "user.name", "Smoke Test");
            RunGit(empty, "config", "user.email", "smoke@example.com");
            Assert(await _git.IsRepositoryAsync(empty));
            var snapEmpty = await _git.GetSnapshotAsync(empty);
            Assert(!snapEmpty.Info.HasCommits);
            Assert(snapEmpty.Commits.Count == 0);
            await File.WriteAllTextAsync(Path.Combine(empty, "hello.txt"), "hello\nworld\n");
            var changes = await _git.GetChangesAsync(empty);
            Assert(changes.Count == 1 && changes[0].IsUntracked);
            var diff = await _git.GetChangeDiffAsync(empty, changes[0], staged: false);
            Assert(diff.HasContent && diff.Additions == 2, $"additions={diff.Additions}");
            Assert((await _git.StageAllAsync(empty)).Success);
            var commit = await _git.CommitAsync(empty, "Initial commit");
            Assert(commit.Success, commit.Message);
            Assert((await _git.GetCommitsAsync(empty)).Count == 1);
        });

        await Test("Clone from a remote address", async () =>
        {
            var clonePath = Path.Combine(baseDir, "gitcraft-clone-smoke");
            if (Directory.Exists(clonePath)) Directory.Delete(clonePath, true);

            var result = await _git.CloneAsync(bare, clonePath);
            Assert(result.Success, result.Message);
            Assert(Directory.Exists(Path.Combine(clonePath, ".git")), ".git missing after clone");
            Assert(await _git.IsRepositoryAsync(clonePath));

            var cloneSnapshot = await _git.GetSnapshotAsync(clonePath);
            AssertSame("main", cloneSnapshot.Info.CurrentBranch);
            Assert(cloneSnapshot.Info.Remotes.Contains("origin"));
            Assert(cloneSnapshot.Branches.Any(b => b.Name == "origin/main" && b.IsRemote));
            Assert(cloneSnapshot.Branches.Any(b => b.Name == "origin/feature/login" && b.IsRemote));

            var nonEmpty = await _git.CloneAsync(bare, clonePath);
            Assert(!nonEmpty.Success, "cloning into a non-empty folder should fail");
        });

        await Test("Commits: remote-only branches", async () =>
        {
            var repoPath = Path.Combine(baseDir, "gitcraft-remote-only-smoke");
            var remotePath = Path.Combine(baseDir, "gitcraft-remote-only-smoke.git");
            if (Directory.Exists(repoPath)) Directory.Delete(repoPath, true);
            if (Directory.Exists(remotePath)) Directory.Delete(remotePath, true);
            Directory.CreateDirectory(repoPath);
            Directory.CreateDirectory(remotePath);

            RunGit(remotePath, "init", "--bare", "-b", "main");
            RunGit(repoPath, "init", "-b", "main");
            RunGit(repoPath, "config", "user.email", "smoke@example.com");
            RunGit(repoPath, "config", "user.name", "Smoke");
            RunGit(repoPath, "remote", "add", "origin", remotePath);
            await File.WriteAllTextAsync(Path.Combine(repoPath, "readme.md"), "hello");
            RunGit(repoPath, "add", "readme.md");
            RunGit(repoPath, "commit", "-m", "base");
            RunGit(repoPath, "push", "-u", "origin", "main");

            // Push a feature branch, then delete the local copy so only the remote ref remains.
            RunGit(repoPath, "checkout", "-b", "feature/remote-only");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "remote.txt"), "remote only");
            RunGit(repoPath, "add", "remote.txt");
            RunGit(repoPath, "commit", "-m", "remote-only commit");
            RunGit(repoPath, "push", "-u", "origin", "feature/remote-only");
            RunGit(repoPath, "checkout", "main");
            RunGit(repoPath, "branch", "-D", "feature/remote-only");

            var localOnly = await _git.GetCommitsAsync(repoPath, 200, includeRemoteBranches: false);
            Assert(localOnly.All(c => c.Subject != "remote-only commit"),
                "remote-only commit should be hidden when remotes are off");

            var withRemotes = await _git.GetCommitsAsync(repoPath, 200, includeRemoteBranches: true);
            var remoteCommit = withRemotes.FirstOrDefault(c => c.Subject == "remote-only commit");
            Assert(remoteCommit is not null, "remote-only commit should appear when remotes are on");
            Assert(remoteCommit!.RefsRaw.Contains("origin/feature/remote-only"), remoteCommit.RefsRaw);
            Assert(remoteCommit.Graph.Lane >= 0, "remote branch tip needs a lane");

            // Deleting a remote branch pushes the deletion and also drops its tracking ref.
            var remoteBranch = (await _git.GetBranchesAsync(repoPath))
                .First(b => b.Name == "origin/feature/remote-only" && b.IsRemote);
            var deleted = await _git.DeleteRemoteBranchAsync(repoPath, remoteBranch);
            Assert(deleted.Success, deleted.Message);
            Assert(!(await _git.GetBranchesAsync(repoPath)).Any(b => b.Name == "origin/feature/remote-only"),
                "remote-tracking ref still present after deletion");

            var remoteList = RunGit(baseDir, "--git-dir", remotePath, "branch", "--list", "feature/remote-only");
            Assert(remoteList.Trim().Length == 0, $"remote still has the branch: {remoteList}");
        });

        await Test("Stash, apply, pop and drop", async () =>
        {
            var repoPath = Path.Combine(baseDir, "gitcraft-stash-smoke");
            if (Directory.Exists(repoPath)) Directory.Delete(repoPath, true);
            Directory.CreateDirectory(repoPath);
            RunGit(repoPath, "init", "-b", "main");
            RunGit(repoPath, "config", "user.email", "smoke@example.com");
            RunGit(repoPath, "config", "user.name", "Smoke");

            var tracked = Path.Combine(repoPath, "file.txt");
            await File.WriteAllTextAsync(tracked, "one\ntwo\n");
            RunGit(repoPath, "add", "file.txt");
            RunGit(repoPath, "commit", "-m", "base");

            await File.WriteAllTextAsync(tracked, "one\nchanged\n");
            var untracked = Path.Combine(repoPath, "new.txt");
            await File.WriteAllTextAsync(untracked, "untracked\n");

            var stash = await _git.StashAsync(repoPath, "smoke stash", includeUntracked: true);
            Assert(stash.Success, stash.Message);
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0, "tree is not clean after stash");
            Assert(!File.Exists(untracked), "untracked file was not stashed");

            var stashes = await _git.GetStashesAsync(repoPath);
            Assert(stashes.Count == 1, $"stashes={stashes.Count}");
            AssertSame("smoke stash", stashes[0].Message);
            AssertSame("main", stashes[0].Branch);

            var applied = await _git.ApplyStashAsync(repoPath, stashes[0]);
            Assert(applied.Success, applied.Message);
            Assert(File.Exists(untracked), "untracked file was not restored");
            Assert((await _git.GetChangesAsync(repoPath)).Any(c => c.Path == "file.txt"),
                "tracked change was not restored");
            Assert((await _git.GetStashesAsync(repoPath)).Count == 1, "apply should keep the stash");

            var dropped = await _git.DropStashAsync(repoPath, (await _git.GetStashesAsync(repoPath))[0]);
            Assert(dropped.Success, dropped.Message);
            Assert((await _git.GetStashesAsync(repoPath)).Count == 0, "stash was not dropped");

            await File.WriteAllTextAsync(tracked, "one\npopped\n");
            var second = await _git.StashAsync(repoPath, "pop me", includeUntracked: true);
            Assert(second.Success, second.Message);
            var secondList = await _git.GetStashesAsync(repoPath);
            Assert(secondList.Count == 1, $"stashes after second save={secondList.Count}");

            var popped = await _git.ApplyStashAsync(repoPath, secondList[0], pop: true);
            Assert(popped.Success, popped.Message);
            Assert((await _git.GetStashesAsync(repoPath)).Count == 0, "pop should remove the stash");
            AssertSame("one\npopped\n", (await File.ReadAllTextAsync(tracked)).Replace("\r\n", "\n", StringComparison.Ordinal));
        });

        await Test("Stash detail diff includes untracked files", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-stash-detail-smoke");
            await CommitFileAsync(repoPath, "file.txt", "one\ntwo\nthree\n", "base");

            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "one\nchanged\nthree\n");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "new.txt"), "untracked content\n");

            var stashed = await _git.StashAsync(repoPath, "detail probe", includeUntracked: true);
            Assert(stashed.Success, stashed.Message);
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0, "tree is not clean after stash");

            var stash = (await _git.GetStashesAsync(repoPath)).Single();

            // The detail diff shows the tracked edit and the untracked file, without applying anything.
            var diff = await _git.GetStashDiffAsync(repoPath, stash);
            Assert(diff.HasContent, "stash diff is empty");
            var sections = string.Join(", ", diff.FileSections.Select(f => f.Path));
            Assert(diff.FileSections.Any(f => f.Path == "file.txt" && f.Additions == 1 && f.Deletions == 1),
                $"file.txt section missing or wrong counts: {sections}");
            Assert(diff.FileSections.Any(f => f.Path == "new.txt" && f.Additions == 1 && f.Deletions == 0),
                $"untracked file missing from stash diff: {sections}");
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0,
                "showing the stash diff must not apply anything");
            Assert((await _git.GetStashesAsync(repoPath)).Count == 1,
                "showing the stash diff must keep the stash");
            Assert(!File.Exists(Path.Combine(repoPath, "new.txt")),
                "untracked file reappeared after showing the diff");

            // A stash holding only untracked files still has a diff (guards --include-untracked).
            await File.WriteAllTextAsync(Path.Combine(repoPath, "only.txt"), "only untracked\n");
            var onlyStash = await _git.StashAsync(repoPath, "untracked only", includeUntracked: true);
            Assert(onlyStash.Success, onlyStash.Message);
            var onlyEntry = (await _git.GetStashesAsync(repoPath)).First();
            var onlyDiff = await _git.GetStashDiffAsync(repoPath, onlyEntry);
            Assert(onlyDiff.FileSections.Count == 1 && onlyDiff.FileSections[0].Path == "only.txt",
                $"untracked-only sections: {string.Join(", ", onlyDiff.FileSections.Select(f => f.Path))}");
            Assert(onlyDiff.FileSections[0].Additions == 1 && onlyDiff.FileSections[0].Deletions == 0,
                "untracked-only section counts are wrong");

            // Invalid stash references never reach git and produce an empty diff.
            foreach (var badRef in new[] { "", "-p", "main", "stash@{x}", "stash@{0} --help" })
            {
                var badDiff = await _git.GetStashDiffAsync(repoPath, new StashEntry { RefName = badRef });
                Assert(!badDiff.HasContent, $"diff for invalid ref '{badRef}' should be empty");
            }
        });

        await Test("Create branch from stash", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-stash-branch-smoke");
            var baseSha = await CommitFileAsync(repoPath, "file.txt", "one\ntwo\nthree\n", "base");

            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "one\nstashed\nthree\n");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "new.txt"), "from stash\n");
            var stashed = await _git.StashAsync(repoPath, "branch probe", includeUntracked: true);
            Assert(stashed.Success, stashed.Message);

            // Main moves on after the stash, so the stash base differs from HEAD.
            await CommitFileAsync(repoPath, "main.txt", "main work\n", "main moves on");
            var stashEntry = (await _git.GetStashesAsync(repoPath)).Single();

            // Invalid inputs fail friendly and leave the repository untouched.
            Assert(!(await _git.CreateBranchFromStashAsync(repoPath, "", stashEntry)).Success,
                "empty branch name should fail");
            Assert(!(await _git.CreateBranchFromStashAsync(repoPath, "-bad", stashEntry)).Success,
                "leading-dash branch name should fail");
            Assert(!(await _git.CreateBranchFromStashAsync(repoPath, "bad name", stashEntry)).Success,
                "invalid branch name should fail");
            Assert(!(await _git.CreateBranchFromStashAsync(repoPath, "main", stashEntry)).Success,
                "duplicate branch name should fail");
            Assert(!(await _git.CreateBranchFromStashAsync(
                    repoPath, "whatever", new StashEntry { RefName = "-branch" })).Success,
                "invalid stash ref should fail");
            Assert((await _git.GetStashesAsync(repoPath)).Count == 1, "failed attempts must keep the stash");
            AssertSame("main", (await _git.GetRepositoryInfoAsync(repoPath)).CurrentBranch);

            // Round-trip: branch at the stash base, checked out, stash applied and dropped.
            var created = await _git.CreateBranchFromStashAsync(repoPath, "stash-recovery", stashEntry);
            Assert(created.Success, created.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("stash-recovery", info.CurrentBranch);
            AssertSame(baseSha, RunGit(repoPath, "rev-parse", "stash-recovery").Trim());
            AssertSame(
                "one\nstashed\nthree\n",
                (await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))).Replace("\r\n", "\n", StringComparison.Ordinal));
            Assert(File.Exists(Path.Combine(repoPath, "new.txt")), "untracked stash file was not restored");
            Assert(!File.Exists(Path.Combine(repoPath, "main.txt")),
                "branch should be based on the stash commit, before main moved on");
            Assert((await _git.GetStashesAsync(repoPath)).Count == 0,
                "a clean stash branch should drop the stash entry");

            // Dirty conflicting change: git creates and checks out the branch, then refuses
            // to apply; the stash must survive and the message must say both things.
            RunGit(repoPath, "restore", "--staged", "--worktree", ".");
            File.Delete(Path.Combine(repoPath, "new.txt"));
            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "one\nsecond-stash\nthree\n");
            var secondStash = await _git.StashAsync(repoPath, "conflict probe", includeUntracked: true);
            Assert(secondStash.Success, secondStash.Message);
            var secondEntry = (await _git.GetStashesAsync(repoPath)).Single();

            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "one\ndirty-line\nthree\n");
            var conflicted = await _git.CreateBranchFromStashAsync(repoPath, "conflict-branch", secondEntry);
            Assert(!conflicted.Success, "conflicting dirty change should make creating the branch fail");
            Assert(conflicted.Message.Contains("was created and checked out", StringComparison.Ordinal),
                $"failure message should say the branch was created: {conflicted.Message}");
            Assert(conflicted.Message.Contains("still saved", StringComparison.Ordinal),
                $"failure message should say the stash survived: {conflicted.Message}");
            AssertSame("conflict-branch", (await _git.GetRepositoryInfoAsync(repoPath)).CurrentBranch);
            AssertSame(
                "one\ndirty-line\nthree\n",
                (await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))).Replace("\r\n", "\n", StringComparison.Ordinal));
            Assert((await _git.GetStashesAsync(repoPath)).Count == 1,
                "the stash must survive a failed apply");
        });

        await Test("Tags: create, list, push and delete", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-tag-smoke");
            var remotePath = Path.Combine(baseDir, "gitcraft-tag-smoke.git");
            if (Directory.Exists(remotePath)) Directory.Delete(remotePath, true);
            Directory.CreateDirectory(remotePath);
            RunGit(remotePath, "init", "--bare", "-b", "main");
            RunGit(repoPath, "remote", "add", "origin", remotePath);

            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\n", "first");
            var headSha = await CommitFileAsync(repoPath, "file.txt", "one\ntwo\n", "second");

            var lightweight = await _git.CreateTagAsync(
                repoPath,
                new TagRequest { Name = "v0.1.0", Target = headSha, Annotated = false });
            Assert(lightweight.Success, lightweight.Message);
            AssertSame("commit", RunGit(repoPath, "cat-file", "-t", "v0.1.0").Trim());

            var annotated = await _git.CreateTagAsync(
                repoPath,
                new TagRequest
                {
                    Name = "v0.2.0",
                    Target = headSha,
                    Annotated = true,
                    Message = "Release 0.2.0\n\nFirst annotated release."
                });
            Assert(annotated.Success, annotated.Message);
            AssertSame("tag", RunGit(repoPath, "cat-file", "-t", "v0.2.0").Trim());

            // The History context menu tags an older commit by passing its SHA.
            var atOld = await _git.CreateTagAsync(
                repoPath,
                new TagRequest { Name = "old", Target = firstSha });
            Assert(atOld.Success, atOld.Message);

            var tags = await _git.GetTagsAsync(repoPath);
            Assert(tags.Count == 3, $"tags={tags.Count}");

            var light = tags.Single(t => t.Name == "v0.1.0");
            Assert(!light.IsAnnotated, "v0.1.0 should be lightweight");
            AssertSame(headSha, light.TargetSha);
            AssertSame(string.Empty, light.Message);
            AssertSame(string.Empty, light.Creator ?? string.Empty);

            var ann = tags.Single(t => t.Name == "v0.2.0");
            Assert(ann.IsAnnotated, "v0.2.0 should be annotated");
            AssertSame(headSha, ann.TargetSha);
            AssertSame("Release 0.2.0", ann.Message);
            AssertSame("Smoke", ann.Creator ?? string.Empty);
            Assert(ann.CreatedAt is not null, "annotated tag needs a date");

            AssertSame(firstSha, tags.Single(t => t.Name == "old").TargetSha);

            var snapshot = await _git.GetSnapshotAsync(repoPath);
            Assert(snapshot.Tags.Count == 3, $"snapshot tags={snapshot.Tags.Count}");

            // Duplicate, invalid and option-like names fail without creating anything.
            var duplicate = await _git.CreateTagAsync(
                repoPath, new TagRequest { Name = "v0.1.0", Target = headSha });
            Assert(!duplicate.Success, "duplicate tag should fail");

            var invalid = await _git.CreateTagAsync(
                repoPath, new TagRequest { Name = "bad..name", Target = headSha });
            Assert(!invalid.Success, "invalid tag name should fail");

            var dashed = await _git.CreateTagAsync(
                repoPath, new TagRequest { Name = "--force", Target = headSha });
            Assert(!dashed.Success, "option-like tag name should fail");

            var unknownTarget = await _git.CreateTagAsync(
                repoPath, new TagRequest { Name = "v9.9.9", Target = "not-a-sha" });
            Assert(!unknownTarget.Success, "unknown target should fail");

            Assert((await _git.GetTagsAsync(repoPath)).Count == 3, "failed creates should not add tags");

            // Pushing one tag puts it on the remote; the others stay local.
            var pushed = await _git.PushTagAsync(repoPath, "v0.2.0", "origin");
            Assert(pushed.Success, pushed.Message);

            var clonePath = Path.Combine(baseDir, "gitcraft-tag-clone-smoke");
            if (Directory.Exists(clonePath)) Directory.Delete(clonePath, true);
            var clone = await _git.CloneAsync(remotePath, clonePath);
            Assert(clone.Success, clone.Message);

            var cloneTags = await _git.GetTagsAsync(clonePath);
            Assert(cloneTags.Any(t => t.Name == "v0.2.0"), "pushed tag missing from the clone");
            Assert(cloneTags.Single(t => t.Name == "v0.2.0").IsAnnotated, "annotated tag lost on push");
            Assert(!cloneTags.Any(t => t.Name == "v0.1.0"), "an unpushed tag should not be on the remote");

            // Deleting is local-only and leaves the commits untouched.
            var deleted = await _git.DeleteTagAsync(repoPath, "v0.2.0");
            Assert(deleted.Success, deleted.Message);
            Assert(!(await _git.GetTagsAsync(repoPath)).Any(t => t.Name == "v0.2.0"), "tag was not deleted");
            AssertSame(headSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);

            var deleteMissing = await _git.DeleteTagAsync(repoPath, "v0.2.0");
            Assert(!deleteMissing.Success, "deleting a missing tag should fail");
        });

        await Test("Upstreams: set, unset and prune", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-upstream-smoke");
            var remotePath = Path.Combine(baseDir, "gitcraft-upstream-smoke.git");
            if (Directory.Exists(remotePath)) Directory.Delete(remotePath, true);
            Directory.CreateDirectory(remotePath);
            RunGit(remotePath, "init", "--bare", "-b", "main");
            RunGit(repoPath, "remote", "add", "origin", remotePath);

            await CommitFileAsync(repoPath, "file.txt", "one\n", "first");
            RunGit(repoPath, "push", "-u", "origin", "main");
            RunGit(repoPath, "checkout", "-b", "feature");

            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Upstream is null,
                "a new branch should start without an upstream");

            // Pushing a branch without tracking sets origin/feature as its upstream.
            var pushed = await _git.PushAsync(repoPath);
            Assert(pushed.Success, pushed.Message);
            AssertSame("origin/feature", (await _git.GetRepositoryInfoAsync(repoPath)).Upstream);

            var unset = await _git.UnsetUpstreamAsync(repoPath, "feature");
            Assert(unset.Success, unset.Message);
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Upstream is null,
                "unset should remove the upstream");

            var set = await _git.SetUpstreamAsync(repoPath, "feature", "origin/feature");
            Assert(set.Success, set.Message);
            AssertSame("origin/feature", (await _git.GetRepositoryInfoAsync(repoPath)).Upstream);

            // Pushing a branch that already tracks a remote branch keeps that upstream.
            var pushedAgain = await _git.PushAsync(repoPath);
            Assert(pushedAgain.Success, pushedAgain.Message);
            AssertSame("origin/feature", (await _git.GetRepositoryInfoAsync(repoPath)).Upstream);

            // Unknown targets and option-like values fail without breaking tracking.
            var missing = await _git.SetUpstreamAsync(repoPath, "feature", "origin/does-not-exist");
            Assert(!missing.Success, "an unknown upstream should fail");
            AssertSame("origin/feature", (await _git.GetRepositoryInfoAsync(repoPath)).Upstream);

            var dashed = await _git.SetUpstreamAsync(repoPath, "feature", "--force");
            Assert(!dashed.Success, "an option-like upstream should fail");

            // Deleting the remote branch and fetching with prune drops the remote-tracking ref,
            // while the local branch keeps its configured upstream and reports it as gone.
            RunGit(repoPath, "push", "origin", "--delete", "feature");
            var fetched = await _git.FetchAsync(repoPath);
            Assert(fetched.Success, fetched.Message);

            var branches = await _git.GetBranchesAsync(repoPath);
            Assert(!branches.Any(b => b.IsRemote && b.Name == "origin/feature"),
                "fetch --prune should remove the deleted remote branch");

            var local = branches.Single(b => !b.IsRemote && b.Name == "feature");
            AssertSame("origin/feature", local.Upstream);
            Assert(local.IsUpstreamGone, "the local branch should flag its upstream as gone");
        });

        await Test("Remote management: add, list, edit, fetch, push and remove", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m8b-remotes-smoke");

            string NewBare(string name)
            {
                var path = Path.Combine(baseDir, name);
                if (Directory.Exists(path)) Directory.Delete(path, true);
                Directory.CreateDirectory(path);
                RunGit(path, "init", "--bare", "-b", "main");
                return path;
            }

            var originPath = NewBare("gitcraft-m8b-origin.git");
            var fetchPath = NewBare("gitcraft-m8b-upstream-fetch.git");
            var pushPath = NewBare("gitcraft-m8b-upstream-push.git");

            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\n", "first");

            // A repository without remotes lists none, through both views of the config.
            Assert((await _git.GetRemotesAsync(repoPath)).Count == 0, "a fresh repo should have no remotes");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Remotes.Count == 0,
                "RepositoryInfo.Remotes should start empty");

            // Add through the service; the listing reports fetch and effective push URLs.
            var added = await _git.AddRemoteAsync(repoPath, "origin", originPath);
            Assert(added.Success, added.Message);
            Assert(!added.Message.Contains(originPath, StringComparison.Ordinal),
                "the success message must not echo the remote URL");

            var remotes = await _git.GetRemotesAsync(repoPath);
            Assert(remotes.Count == 1, $"remotes={remotes.Count}");
            var origin = remotes[0];
            AssertSame("origin", origin.Name);
            AssertSame(originPath, origin.Url);
            AssertSame(originPath, origin.PushUrl);
            Assert(!origin.HasSeparatePushUrl, "push should fall back to the fetch URL");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Remotes.Contains("origin"),
                "RepositoryInfo.Remotes should keep carrying the names");

            // Duplicates and invalid names/URLs fail friendly, echo no credentials, change nothing.
            const string credentialUrl = "https://user:s3cr3t@example.com/repo.git";

            var duplicate = await _git.AddRemoteAsync(repoPath, "origin", credentialUrl);
            Assert(!duplicate.Success, "a duplicate remote name should fail");
            Assert(!duplicate.Message.Contains("s3cr3t", StringComparison.Ordinal),
                $"the duplicate message must not echo credentials: {duplicate.Message}");

            foreach (var badName in new[] { "", "  ", "-bad", "bad name", "bad\tname" })
            {
                var rejected = await _git.AddRemoteAsync(repoPath, badName, originPath);
                Assert(!rejected.Success, $"remote name '{badName}' should fail");
            }

            foreach (var badUrl in new[] { "", "  ", "-f", "https://example.com/repo.git\ninjected" })
            {
                var rejected = await _git.AddRemoteAsync(repoPath, "extra", badUrl);
                Assert(!rejected.Success, $"remote URL '{badUrl}' should fail");
            }

            remotes = await _git.GetRemotesAsync(repoPath);
            Assert(remotes.Count == 1, "rejected adds must not change the remotes");
            AssertSame(originPath, remotes[0].Url);

            // Operations on a missing remote (or with an invalid name) fail without side effects.
            Assert(!(await _git.RemoveRemoteAsync(repoPath, "nope")).Success, "removing a missing remote should fail");
            var missingEdit = await _git.SetRemoteUrlAsync(repoPath, "nope", credentialUrl);
            Assert(!missingEdit.Success, "editing a missing remote should fail");
            Assert(!missingEdit.Message.Contains("s3cr3t", StringComparison.Ordinal),
                $"the missing-remote message must not echo credentials: {missingEdit.Message}");
            Assert(!(await _git.FetchRemoteAsync(repoPath, "nope")).Success, "fetching a missing remote should fail");
            Assert(!(await _git.PushToRemoteAsync(repoPath, "nope")).Success, "pushing to a missing remote should fail");
            Assert(!(await _git.PushToRemoteAsync(repoPath, "-bad")).Success, "an option-like remote name should fail");
            Assert(!(await _git.FetchRemoteAsync(repoPath, "bad name")).Success, "a spaced remote name should fail");

            // A second remote whose fetch and push URLs are edited independently.
            var addedUpstream = await _git.AddRemoteAsync(repoPath, "upstream", pushPath);
            Assert(addedUpstream.Success, addedUpstream.Message);

            var editFetch = await _git.SetRemoteUrlAsync(repoPath, "upstream", fetchPath);
            Assert(editFetch.Success, editFetch.Message);
            var upstream = (await _git.GetRemotesAsync(repoPath)).Single(r => r.Name == "upstream");
            AssertSame(fetchPath, upstream.Url);
            AssertSame(fetchPath, upstream.PushUrl);
            Assert(!upstream.HasSeparatePushUrl, "with no push URL set, pushes follow the fetch URL");

            var editPush = await _git.SetRemoteUrlAsync(repoPath, "upstream", pushPath, pushOnly: true);
            Assert(editPush.Success, editPush.Message);
            Assert(!editPush.Message.Contains(pushPath, StringComparison.Ordinal),
                "the edit message must not echo the remote URL");
            upstream = (await _git.GetRemotesAsync(repoPath)).Single(r => r.Name == "upstream");
            AssertSame(fetchPath, upstream.Url);
            AssertSame(pushPath, upstream.PushUrl);
            Assert(upstream.HasSeparatePushUrl, "the push URL should now differ from the fetch URL");

            // Pushing the current branch to the non-default remote lands on its push URL and
            // leaves the (unset) upstream alone.
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Upstream is null,
                "main should have no upstream yet");
            var pushed = await _git.PushToRemoteAsync(repoPath, "upstream");
            Assert(pushed.Success, pushed.Message);
            AssertSame(firstSha, RunGit(baseDir, "--git-dir", pushPath, "rev-parse", "main").Trim());
            AssertSame(string.Empty, RunGit(baseDir, "--git-dir", fetchPath, "branch", "--list", "main").Trim());
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Upstream is null,
                "pushing to a chosen remote must not set an upstream");

            // Fetching that one remote updates its tracking ref from the fetch URL, which we
            // seed at the first commit while local main moves on to a second.
            RunGit(repoPath, "push", fetchPath, firstSha + ":refs/heads/main");
            var secondSha = await CommitFileAsync(repoPath, "file.txt", "one\ntwo\n", "second");

            var fetched = await _git.FetchRemoteAsync(repoPath, "upstream");
            Assert(fetched.Success, fetched.Message);

            var tracking = (await _git.GetBranchesAsync(repoPath))
                .Single(b => b.IsRemote && b.Name == "upstream/main");
            AssertSame(firstSha, tracking.TipSha);
            AssertSame(secondSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);

            // A detached HEAD has no branch to push.
            RunGit(repoPath, "checkout", "--detach", secondSha);
            var detachedPush = await _git.PushToRemoteAsync(repoPath, "upstream");
            Assert(!detachedPush.Success, "pushing from a detached HEAD should fail");
            Assert(detachedPush.Message.Contains("detached", StringComparison.OrdinalIgnoreCase),
                $"the detached failure should explain itself: {detachedPush.Message}");
            RunGit(repoPath, "checkout", "main");

            // Removal drops the config and the tracking refs here, never the remote itself.
            var removed = await _git.RemoveRemoteAsync(repoPath, "upstream");
            Assert(removed.Success, removed.Message);

            remotes = await _git.GetRemotesAsync(repoPath);
            Assert(remotes.Count == 1 && remotes[0].Name == "origin",
                $"remotes after removal={string.Join(",", remotes.Select(r => r.Name))}");
            Assert(!(await _git.GetBranchesAsync(repoPath)).Any(b => b.Name.StartsWith("upstream/", StringComparison.Ordinal)),
                "removing a remote should drop its remote-tracking branches");
            Assert(!(await _git.RemoveRemoteAsync(repoPath, "upstream")).Success,
                "removing the same remote twice should fail");
            AssertSame(firstSha, RunGit(baseDir, "--git-dir", pushPath, "rev-parse", "main").Trim());

            // A missing folder fails friendly instead of throwing.
            var missingFolder = Path.Combine(baseDir, "gitcraft-m8b-does-not-exist");
            Assert(!(await _git.AddRemoteAsync(missingFolder, "x", originPath)).Success,
                "adding a remote in a missing folder should fail");
            Assert((await _git.GetRemotesAsync(missingFolder)).Count == 0,
                "a missing folder should list no remotes");
        });

        await Test("Add to .gitignore: create, append, dedupe, escape, refuse tracked/outside", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m8c-gitignore-smoke");
            var gitignorePath = Path.Combine(repoPath, ".gitignore");

            async Task<string> ReadGitIgnoreAsync() =>
                NormalizeNewlines(await File.ReadAllTextAsync(gitignorePath));

            await CommitFileAsync(repoPath, "file.txt", "tracked\n", "base");

            // Tracked files are refused with the git rm --cached hint, and nothing is written.
            var trackedAdd = await _git.AddToGitIgnoreAsync(repoPath, "file.txt");
            Assert(!trackedAdd.Success, "adding a tracked file to .gitignore should fail");
            Assert(trackedAdd.Message.Contains("git rm --cached", StringComparison.Ordinal),
                $"the tracked refusal should suggest git rm --cached: {trackedAdd.Message}");
            Assert(!File.Exists(gitignorePath), "a refused add must not create .gitignore");

            // Paths outside the repository (absolute and ../ relative) and a missing folder fail.
            var outsidePath = Path.Combine(baseDir, "gitcraft-m8c-outside.txt");
            await File.WriteAllTextAsync(outsidePath, "outside\n");
            Assert(!(await _git.AddToGitIgnoreAsync(repoPath, outsidePath)).Success,
                "an absolute path outside the repo should fail");
            Assert(!(await _git.AddToGitIgnoreAsync(repoPath, "../gitcraft-m8c-outside.txt")).Success,
                "a ../ path escaping the repo should fail");
            Assert(!(await _git.AddToGitIgnoreAsync(repoPath, "")).Success,
                "an empty path should fail");
            Assert(!(await _git.AddToGitIgnoreAsync(repoPath, ".git/config")).Success,
                "a path inside .git should fail");
            Assert(!(await _git.AddToGitIgnoreAsync(
                    Path.Combine(baseDir, "gitcraft-m8c-does-not-exist"), "x.log")).Success,
                "a missing repository folder should fail");
            Assert(!File.Exists(gitignorePath), "refused adds must not create .gitignore");

            // A new file creates .gitignore with a root-anchored entry and leaves the file alone.
            Directory.CreateDirectory(Path.Combine(repoPath, "src"));
            await File.WriteAllTextAsync(Path.Combine(repoPath, "src", "debug.log"), "log\n");
            var added = await _git.AddToGitIgnoreAsync(repoPath, "src/debug.log");
            Assert(added.Success, added.Message);
            AssertSame("/src/debug.log\n", await ReadGitIgnoreAsync());
            AssertSame("src/debug.log",
                RunGit(repoPath, "check-ignore", "--", "src/debug.log").Trim().Replace('\\', '/'));
            Assert(File.Exists(Path.Combine(repoPath, "src", "debug.log")),
                "ignoring a file must not delete it");
            Assert(!(await _git.GetChangesAsync(repoPath)).Any(c => c.Path == "src/debug.log"),
                "an ignored file should leave the changes list");

            // Re-adding is idempotent: success, no duplicate line.
            var duplicate = await _git.AddToGitIgnoreAsync(repoPath, "src/debug.log");
            Assert(duplicate.Success, duplicate.Message);
            AssertSame("/src/debug.log\n", await ReadGitIgnoreAsync());

            // An equivalent hand-written spelling (no leading slash) also counts as a duplicate.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "plain.log"), "log\n");
            await File.AppendAllTextAsync(gitignorePath, "plain.log\n");
            var plainDuplicate = await _git.AddToGitIgnoreAsync(repoPath, "plain.log");
            Assert(plainDuplicate.Success, plainDuplicate.Message);
            AssertSame("/src/debug.log\nplain.log\n", await ReadGitIgnoreAsync());

            // An existing .gitignore without a trailing newline gets one before the new entry,
            // and its existing lines are preserved verbatim.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "notes.txt"), "notes\n");
            await File.WriteAllTextAsync(gitignorePath, "# seeded\n*.tmp");
            var appended = await _git.AddToGitIgnoreAsync(repoPath, "notes.txt");
            Assert(appended.Success, appended.Message);
            AssertSame("# seeded\n*.tmp\n/notes.txt\n", await ReadGitIgnoreAsync());
            AssertSame("notes.txt", RunGit(repoPath, "check-ignore", "--", "notes.txt").Trim());

            // Spaces stay readable; # and [ are escaped so the literal name still matches.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "weird #name.log"), "log\n");
            var sharpAdded = await _git.AddToGitIgnoreAsync(repoPath, "weird #name.log");
            Assert(sharpAdded.Success, sharpAdded.Message);
            AssertSame("weird #name.log",
                RunGit(repoPath, "check-ignore", "--", "weird #name.log").Trim());

            await File.WriteAllTextAsync(Path.Combine(repoPath, "draft [v1].log"), "log\n");
            var bracketAdded = await _git.AddToGitIgnoreAsync(repoPath, "draft [v1].log");
            Assert(bracketAdded.Success, bracketAdded.Message);
            AssertSame("draft [v1].log",
                RunGit(repoPath, "check-ignore", "--", "draft [v1].log").Trim());

            // Directories get a trailing slash and ignore everything below them.
            Directory.CreateDirectory(Path.Combine(repoPath, "build"));
            await File.WriteAllTextAsync(Path.Combine(repoPath, "build", "out.log"), "log\n");
            var dirAdded = await _git.AddToGitIgnoreAsync(repoPath, "build");
            Assert(dirAdded.Success, dirAdded.Message);
            AssertSame("build/out.log",
                RunGit(repoPath, "check-ignore", "--", "build/out.log").Trim().Replace('\\', '/'));
            var dirDuplicate = await _git.AddToGitIgnoreAsync(repoPath, "build");
            Assert(dirDuplicate.Success, dirDuplicate.Message);

            // An absolute path inside the repository works too.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "abs.log"), "log\n");
            var absAdded = await _git.AddToGitIgnoreAsync(repoPath, Path.Combine(repoPath, "abs.log"));
            Assert(absAdded.Success, absAdded.Message);

            AssertSame(
                "# seeded\n*.tmp\n/notes.txt\n/weird \\#name.log\n/draft \\[v1\\].log\n/build/\n/abs.log\n",
                await ReadGitIgnoreAsync());
        });

        await Test("Operation log records successful and failed operations", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m8d-log-smoke");
            var log = new OperationLog();
            IGitService svc = new GitService(log);
            Assert(ReferenceEquals(log, svc.Log), "the injected log should be the service's log");

            await CommitFileAsync(repoPath, "file.txt", "one\n", "base");

            // Reads are polling noise, not operations: snapshots/diffs record nothing.
            await svc.GetSnapshotAsync(repoPath);
            await svc.GetChangesAsync(repoPath);
            Assert(log.Count == 0, $"read-only calls must not be logged, count={log.Count}");

            // A successful mutation records one entry: name, command, exit code, root, time.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "file.txt"), "two\n");
            var staged = await svc.StageAsync(repoPath, new[] { "file.txt" });
            Assert(staged.Success, staged.Message);
            var entries = log.Snapshot();
            Assert(entries.Count == 1, $"entries={entries.Count}");
            var stage = entries[0];
            AssertSame("Stage files", stage.Operation);
            Assert(stage.Success, "stage should be recorded as successful");
            Assert(stage.ExitCode == 0, $"exit={stage.ExitCode}");
            Assert(stage.CommandLine.Contains("add", StringComparison.Ordinal), stage.CommandLine);
            AssertSame(repoPath, stage.RepoRoot);
            Assert(stage.Duration >= TimeSpan.Zero, "duration should be recorded");
            Assert(DateTimeOffset.Now - stage.Timestamp < TimeSpan.FromMinutes(1),
                "the entry timestamp should be from this operation");

            var committed = await svc.CommitAsync(repoPath, "second");
            Assert(committed.Success, committed.Message);
            entries = log.Snapshot();
            Assert(entries.Count == 2, $"entries={entries.Count}");
            AssertSame("Commit", entries[0].Operation);
            Assert(entries[0].Success, "commit should be recorded as successful");
            Assert(entries[0].Message.Contains("second", StringComparison.Ordinal), entries[0].Message);

            // A validation failure after successful probes (push with no remote) is
            // Failed with no exit code: no git command failed to blame.
            var pushed = await svc.PushAsync(repoPath);
            Assert(!pushed.Success, "push without remotes should fail");
            var push = log.Snapshot()[0];
            AssertSame("Push", push.Operation);
            Assert(!push.Success, "the refused push should be recorded as failed");
            Assert(push.ExitCode is null, $"exit={push.ExitCode}");

            // A git-level failure records the deciding command's exit code.
            var checkout = await svc.CheckoutBranchAsync(
                repoPath, new BranchInfo { Name = "does-not-exist" });
            Assert(!checkout.Success, "checking out a missing branch should fail");
            var failedCheckout = log.Snapshot()[0];
            AssertSame("Checkout branch", failedCheckout.Operation);
            Assert(!failedCheckout.Success, "the failed checkout should be recorded as failed");
            Assert(failedCheckout.ExitCode is not null && failedCheckout.ExitCode.Value != 0,
                $"exit={failedCheckout.ExitCode}");

            // Discarding a staged new file unwinds into an internal unstage; that is
            // still one high-level operation and must produce exactly one entry.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "new.txt"), "new\n");
            var stageNew = await svc.StageAsync(repoPath, new[] { "new.txt" });
            Assert(stageNew.Success, stageNew.Message);
            var before = log.Count;
            var stray = (await svc.GetChangesAsync(repoPath)).Single(c => c.Path == "new.txt");
            var discarded = await svc.DiscardAsync(repoPath, stray);
            Assert(discarded.Success, discarded.Message);
            Assert(log.Count == before + 1,
                $"discard should record exactly one entry, count={log.Count}, before={before}");
            AssertSame("Discard file", log.Snapshot()[0].Operation);

            // Stage, commit, push, checkout, stage, discard — reads added nothing.
            Assert(log.Count == 6, $"entries={log.Count}");
        });

        await Test("Operation log redacts credentials and caps/clears entries", async () =>
        {
            // The pure redactor (the same function remote messages flow through).
            AssertSame("https://user:***@example.com/repo.git",
                OperationLog.Redact("https://user:s3cr3t@example.com/repo.git"));
            AssertSame("https://***@example.com/repo.git",
                OperationLog.Redact("https://tok3n@example.com/repo.git"));
            AssertSame("see https://user:***@h/r.git end",
                OperationLog.Redact("see https://user:p@h/r.git end"));
            AssertSame("https://example.com/repo.git",
                OperationLog.Redact("https://example.com/repo.git"));
            AssertSame("git@github.com:user/repo.git",
                OperationLog.Redact("git@github.com:user/repo.git"));
            AssertSame("", OperationLog.Redact(null));
            AssertSame("", OperationLog.Redact(""));

            var repoPath = NewTempRepo(baseDir, "gitcraft-m8d-redact-smoke");
            var log = new OperationLog();
            IGitService svc = new GitService(log);
            await CommitFileAsync(repoPath, "file.txt", "one\n", "base");

            // Credentials in a remote URL must reach neither the command line...
            const string credentialUrl = "https://user:s3cr3t@127.0.0.1:1/repo.git";
            var added = await svc.AddRemoteAsync(repoPath, "origin", credentialUrl);
            Assert(added.Success, added.Message);
            var addEntry = log.Snapshot()[0];
            Assert(!addEntry.CommandLine.Contains("s3cr3t", StringComparison.Ordinal), addEntry.CommandLine);
            Assert(addEntry.CommandLine.Contains("https://user:***@127.0.0.1:1/repo.git", StringComparison.Ordinal),
                addEntry.CommandLine);

            // ...nor the stored message when git echoes the URL back in its error.
            var pushed = await svc.PushToRemoteAsync(repoPath, "origin");
            Assert(!pushed.Success, "pushing to a closed local port should fail");
            var pushEntry = log.Snapshot()[0];
            AssertSame("Push to remote", pushEntry.Operation);
            Assert(!pushEntry.Success, "the refused push should be recorded as failed");
            Assert(pushEntry.ExitCode is not null && pushEntry.ExitCode.Value != 0,
                $"exit={pushEntry.ExitCode}");
            Assert(!pushEntry.Message.Contains("s3cr3t", StringComparison.Ordinal), pushEntry.Message);
            Assert(!pushEntry.CommandLine.Contains("s3cr3t", StringComparison.Ordinal), pushEntry.CommandLine);

            // Token-only userinfo is masked whole, not just the password part.
            var tokenAdded = await svc.AddRemoteAsync(repoPath, "token", "https://tok3nvalue@example.com/r.git");
            Assert(tokenAdded.Success, tokenAdded.Message);
            var tokenEntry = log.Snapshot()[0];
            Assert(!tokenEntry.CommandLine.Contains("tok3nvalue", StringComparison.Ordinal), tokenEntry.CommandLine);
            Assert(tokenEntry.CommandLine.Contains("https://***@example.com/r.git", StringComparison.Ordinal),
                tokenEntry.CommandLine);

            // Bounded at 500 with oldest-first eviction, newest first in snapshots,
            // and safe under parallel adds.
            var capped = new OperationLog();
            OperationLogEntry Make(int i) => new()
            {
                Timestamp = DateTimeOffset.Now,
                RepoRoot = repoPath,
                Operation = $"op{i}",
                CommandLine = "git example",
                Success = true,
                Duration = TimeSpan.Zero,
                Message = string.Empty
            };

            for (var i = 0; i <= OperationLog.MaxEntries; i++)
            {
                capped.Add(Make(i));
            }

            Assert(capped.Count == OperationLog.MaxEntries, $"count={capped.Count}");
            Assert(capped.Snapshot().All(e => e.Operation != "op0"), "the oldest entry should be evicted");
            AssertSame($"op{OperationLog.MaxEntries}", capped.Snapshot()[0].Operation);

            await Task.WhenAll(
                Enumerable.Range(0, 1000).Select(i => Task.Run(() => capped.Add(Make(1000 + i)))));
            Assert(capped.Count == OperationLog.MaxEntries,
                $"count after parallel adds={capped.Count}");

            capped.Clear();
            Assert(capped.Count == 0 && capped.Snapshot().Count == 0, "clear should empty the log");
        });

        await Test("Stage, unstage and discard hunks", async () =>
        {
            var repoPath = Path.Combine(baseDir, "gitcraft-hunk-smoke");
            if (Directory.Exists(repoPath)) Directory.Delete(repoPath, true);
            Directory.CreateDirectory(repoPath);
            RunGit(repoPath, "init", "-b", "main");
            RunGit(repoPath, "config", "user.email", "smoke@example.com");
            RunGit(repoPath, "config", "user.name", "Smoke");

            var file = Path.Combine(repoPath, "lines.txt");
            var original = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"line{i}")) + "\n";
            await File.WriteAllTextAsync(file, original);
            RunGit(repoPath, "add", "lines.txt");
            RunGit(repoPath, "commit", "-m", "base");

            var edited = original
                .Replace("line2\n", "line2 changed\n", StringComparison.Ordinal)
                .Replace("line18\n", "line18 changed\n", StringComparison.Ordinal);
            await File.WriteAllTextAsync(file, edited);

            var change = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "lines.txt");
            var unstaged = await _git.GetChangeDiffAsync(repoPath, change, staged: false);
            var hunks = unstaged.FileSections[0].Hunks;
            Assert(hunks.Count >= 2, $"hunks={hunks.Count}");

            var stage = await _git.StageHunkAsync(repoPath, hunks[0]);
            Assert(stage.Success, stage.Message);

            change = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "lines.txt");
            Assert(change.IsStaged && change.IsUnstaged, "file should have staged and unstaged hunks");
            var staged = await _git.GetChangeDiffAsync(repoPath, change, staged: true);
            Assert(staged.FileSections[0].Hunks.Count == 1, "wrong number of staged hunks");

            var unstage = await _git.UnstageHunkAsync(repoPath, staged.FileSections[0].Hunks[0]);
            Assert(unstage.Success, unstage.Message);
            change = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "lines.txt");
            Assert(!change.IsStaged, "index should be clean after unstaging the hunk");

            var unstagedAgain = await _git.GetChangeDiffAsync(repoPath, change, staged: false);
            var lastHunk = unstagedAgain.FileSections[0].Hunks[^1];
            var discard = await _git.DiscardHunkAsync(repoPath, lastHunk);
            Assert(discard.Success, discard.Message);

            var content = (await File.ReadAllTextAsync(file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert(content.Contains("line2 changed", StringComparison.Ordinal), "first hunk was lost");
            Assert(!content.Contains("line18 changed", StringComparison.Ordinal), "last hunk was not discarded");
            Assert(content.Contains("line18\n", StringComparison.Ordinal), "last hunk was not restored");
        });

        await Test("Resolve merge conflicts with ours and theirs", async () =>
        {
            var repoPath = Path.Combine(baseDir, "gitcraft-conflict-smoke");
            if (Directory.Exists(repoPath)) Directory.Delete(repoPath, true);
            Directory.CreateDirectory(repoPath);
            RunGit(repoPath, "init", "-b", "main");
            RunGit(repoPath, "config", "user.email", "smoke@example.com");
            RunGit(repoPath, "config", "user.name", "Smoke");

            var file = Path.Combine(repoPath, "shared.txt");
            await File.WriteAllTextAsync(file, "shared\n");
            RunGit(repoPath, "add", "shared.txt");
            RunGit(repoPath, "commit", "-m", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            await File.WriteAllTextAsync(file, "theirs\n");
            RunGit(repoPath, "commit", "-am", "feature change");
            RunGit(repoPath, "checkout", "main");
            await File.WriteAllTextAsync(file, "ours\n");
            RunGit(repoPath, "commit", "-am", "main change");

            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "merge should conflict");
            var conflicted = (await _git.GetChangesAsync(repoPath)).First(c => c.IsConflicted);
            Assert(conflicted.IsConflicted, "conflict flag missing");

            var ours = await _git.ResolveConflictAsync(repoPath, conflicted, ConflictResolution.Ours);
            Assert(ours.Success, ours.Message);
            AssertSame("ours", (await File.ReadAllTextAsync(file)).Trim());
            Assert(!(await _git.GetChangesAsync(repoPath)).Any(c => c.IsConflicted),
                "conflict was not resolved");

            RunGit(repoPath, "merge", "--abort");
            merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "second merge should conflict");
            conflicted = (await _git.GetChangesAsync(repoPath)).First(c => c.IsConflicted);

            var theirs = await _git.ResolveConflictAsync(repoPath, conflicted, ConflictResolution.Theirs);
            Assert(theirs.Success, theirs.Message);
            AssertSame("theirs", (await File.ReadAllTextAsync(file)).Trim());
            Assert(!(await _git.GetChangesAsync(repoPath)).Any(c => c.IsConflicted),
                "incoming side was not staged");
        });

        await Test("Commit actions: cherry-pick", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-cherry-pick");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            var featureSha = await CommitFileAsync(repoPath, "file.txt", "feature\n", "feature change");
            RunGit(repoPath, "checkout", "main");

            var result = await _git.CherryPickAsync(repoPath, featureSha);
            Assert(result.Success, result.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("main", info.CurrentBranch);

            // Replaying a commit onto its direct parent can be byte-identical (same tree, parent and
            // timestamps), so git may legitimately reuse the SHA. Verify the resulting history instead.
            var commits = await _git.GetCommitsAsync(repoPath, 5);
            var headCommit = commits.FirstOrDefault(c => c.Sha == info.HeadSha);
            Assert(headCommit is not null, "cherry-picked HEAD missing from the log");
            AssertSame("feature change", headCommit!.Subject);
            AssertSame(
                "feature\n",
                NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))));

            // The source branch must stay untouched.
            AssertSame(featureSha, RunGit(repoPath, "rev-parse", "feature").Trim());
            AssertSame("feature\n", NormalizeNewlines(RunGit(repoPath, "show", "feature:file.txt")));
        });

        await Test("Commit actions: revert", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-revert");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
            var changedSha = await CommitFileAsync(repoPath, "file.txt", "changed\n", "change file");

            var result = await _git.RevertAsync(repoPath, changedSha);
            Assert(result.Success, result.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.HeadSha != changedSha, "revert should create a new commit");

            var commits = await _git.GetCommitsAsync(repoPath, 5);
            Assert(commits[0].Subject.Contains("Revert", StringComparison.OrdinalIgnoreCase),
                $"subject={commits[0].Subject}");
            AssertSame(
                "base\n",
                NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))));
        });

        await Test("Commit actions: revert a merge through the first parent", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-merge-revert");
            await CommitFileAsync(repoPath, "base.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            await CommitFileAsync(repoPath, "feature.txt", "feature\n", "feature work");

            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "main.txt", "main\n", "main work");
            RunGit(repoPath, "merge", "--no-edit", "feature");

            var mergeSha = RunGit(repoPath, "rev-parse", "HEAD").Trim();
            Assert(File.Exists(Path.Combine(repoPath, "feature.txt")), "merge did not bring the feature file");

            var result = await _git.RevertAsync(repoPath, mergeSha);
            Assert(result.Success, result.Message);
            Assert(!File.Exists(Path.Combine(repoPath, "feature.txt")),
                "reverting the merge did not undo the merged changes");
        });

        await Test("Commit actions: reset soft, mixed and hard", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-reset");
            var file = Path.Combine(repoPath, "file.txt");

            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
            var secondSha = await CommitFileAsync(repoPath, "file.txt", "two\n", "second");
            await CommitFileAsync(repoPath, "file.txt", "three\n", "third");

            var soft = await _git.ResetAsync(repoPath, secondSha, ResetMode.Soft);
            Assert(soft.Success, soft.Message);
            AssertSame(secondSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);
            AssertSame("three\n", NormalizeNewlines(await File.ReadAllTextAsync(file)));

            var changes = await _git.GetChangesAsync(repoPath);
            var entry = changes.Single(c => c.Path == "file.txt");
            Assert(entry.IsStaged && !entry.IsUnstaged, "soft reset should keep the change staged");

            var mixed = await _git.ResetAsync(repoPath, secondSha, ResetMode.Mixed);
            Assert(mixed.Success, mixed.Message);
            AssertSame(secondSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);
            AssertSame("three\n", NormalizeNewlines(await File.ReadAllTextAsync(file)));

            changes = await _git.GetChangesAsync(repoPath);
            entry = changes.Single(c => c.Path == "file.txt");
            Assert(entry.IsUnstaged && !entry.IsStaged, "mixed reset should unstage the change");

            var hard = await _git.ResetAsync(repoPath, secondSha, ResetMode.Hard);
            Assert(hard.Success, hard.Message);
            AssertSame(secondSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);
            AssertSame("two\n", NormalizeNewlines(await File.ReadAllTextAsync(file)));
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0,
                "hard reset should leave a clean working tree");
        });

        await Test("Commit actions: detached checkout", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-detached");
            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\n", "first");
            await CommitFileAsync(repoPath, "file.txt", "two\n", "second");

            var result = await _git.CheckoutCommitAsync(repoPath, firstSha);
            Assert(result.Success, result.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.IsDetached, "IsDetached should be true after checkout --detach");
            AssertSame(firstSha, info.HeadSha);
        });

        await Test("Commit actions: create branch at an old commit", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-branch-from-commit");
            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\n", "first");
            await CommitFileAsync(repoPath, "file.txt", "two\n", "second");

            var result = await _git.CreateBranchAsync(repoPath, "from-old", firstSha, checkout: false);
            Assert(result.Success, result.Message);

            var branch = (await _git.GetBranchesAsync(repoPath))
                .First(b => b.Name == "from-old" && !b.IsRemote);
            AssertSame(firstSha, branch.TipSha);
        });

        await Test("Commit actions: cherry-pick conflict is surfaced", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-cherry-pick-conflict");
            await CommitFileAsync(repoPath, "shared.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            var featureSha = await CommitFileAsync(repoPath, "shared.txt", "feature\n", "feature change");

            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "shared.txt", "main\n", "main change");

            var result = await _git.CherryPickAsync(repoPath, featureSha);
            try
            {
                Assert(!result.Success, "cherry-pick should conflict");
                Assert(result.Message.Contains("Changes", StringComparison.OrdinalIgnoreCase), result.Message);

                var gitDir = RunGit(repoPath, "rev-parse", "--absolute-git-dir").Trim();
                Assert(File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")),
                    "cherry-pick should be in progress");
            }
            finally
            {
                RunGit(repoPath, "cherry-pick", "--abort");
            }
        });

        await Test("Commit actions: invalid commit ids fail cleanly", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m1-invalid-sha");
            var headSha = await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            var empty = await _git.CherryPickAsync(repoPath, string.Empty);
            Assert(!empty.Success, "an empty SHA should fail");

            // A leading dash must never be treated as a git option.
            var dashed = await _git.CherryPickAsync(repoPath, "--hard");
            Assert(!dashed.Success, "an option-like SHA should fail");

            var invalid = await _git.ResetAsync(repoPath, "not-a-sha", ResetMode.Soft);
            Assert(!invalid.Success, "a non-hex SHA should fail");

            var checkout = await _git.CheckoutCommitAsync(repoPath, "zzzz");
            Assert(!checkout.Success, "a non-hex SHA should fail for checkout");

            AssertSame(headSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);
        });

        await Test("Operation state: clean repo has none, continue/abort fail cleanly", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6-clean");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert(!info.HasOperationInProgress, "clean repo should report no operation");
            Assert(info.ConflictedFileCount == 0, $"conflicts={info.ConflictedFileCount}");

            var cont = await _git.ContinueOperationAsync(repoPath);
            Assert(!cont.Success, "continue with nothing in progress should fail");
            Assert(cont.Message.Contains("in progress", StringComparison.OrdinalIgnoreCase), cont.Message);

            var abort = await _git.AbortOperationAsync(repoPath);
            Assert(!abort.Success, "abort with nothing in progress should fail");
        });

        await Test("Operation state: merge conflict, resolving then continue finishes it", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6-merge-continue");
            await CommitFileAsync(repoPath, "shared.txt", "base\n", "base");
            await CommitFileAsync(repoPath, "other.txt", "base\n", "base other");

            RunGit(repoPath, "checkout", "-b", "feature");
            await CommitFileAsync(repoPath, "shared.txt", "feature\n", "feature change");
            await CommitFileAsync(repoPath, "other.txt", "feature other\n", "feature other change");
            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "shared.txt", "main\n", "main change");
            await CommitFileAsync(repoPath, "other.txt", "main other\n", "main other change");
            var mainSha = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "merge should conflict");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Merge, $"operation={info.Operation}");
            Assert(info.HasOperationInProgress, "merge should report an operation");
            Assert(info.ConflictedFileCount == 2, $"conflicts={info.ConflictedFileCount}");

            var snap = await _git.GetSnapshotAsync(repoPath);
            Assert(snap.Info.Operation == RepositoryOperation.Merge, "snapshot should carry the operation");
            Assert(snap.Info.ConflictedFileCount == 2, $"snapshot conflicts={snap.Info.ConflictedFileCount}");

            // Continuing while conflicts remain must fail and leave the merge in progress.
            var early = await _git.ContinueOperationAsync(repoPath);
            Assert(!early.Success, "continue with open conflicts should fail");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Operation == RepositoryOperation.Merge,
                "merge should still be in progress after a failed continue");

            var shared = (await _git.GetChangesAsync(repoPath))
                .First(c => c.IsConflicted && c.Path == "shared.txt");
            var ours = await _git.ResolveConflictAsync(repoPath, shared, ConflictResolution.Ours);
            Assert(ours.Success, ours.Message);

            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Merge, "merge continues until the final commit");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            var other = (await _git.GetChangesAsync(repoPath))
                .First(c => c.IsConflicted && c.Path == "other.txt");
            var theirs = await _git.ResolveConflictAsync(repoPath, other, ConflictResolution.Theirs);
            Assert(theirs.Success, theirs.Message);
            AssertSame("main\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
            AssertSame("feature other\n",
                NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "other.txt"))));

            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.ConflictedFileCount == 0, $"conflicts={info.ConflictedFileCount}");
            Assert(info.Operation == RepositoryOperation.Merge, "merge state remains until continue");

            var continued = await _git.ContinueOperationAsync(repoPath);
            Assert(continued.Success, continued.Message);

            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 0, $"conflicts={info.ConflictedFileCount}");
            Assert(info.HeadSha != mainSha, "continue should create the merge commit");

            var commits = await _git.GetCommitsAsync(repoPath, 3);
            Assert(commits[0].IsMerge, "HEAD should be the merge commit");
            AssertSame("main\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
        });

        await Test("Operation state: merge abort restores the pre-merge state", async () =>
        {
            var (repoPath, _, mainSha) = await NewConflictRepoAsync(baseDir, "gitcraft-m6-merge-abort");

            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "merge should conflict");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Operation == RepositoryOperation.Merge);

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 0, $"conflicts={info.ConflictedFileCount}");
            AssertSame(mainSha, info.HeadSha);
            AssertSame("main\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0, "abort should leave a clean tree");
        });

        await Test("Operation state: cherry-pick conflict, resolve and continue", async () =>
        {
            var (repoPath, featureSha, _) = await NewConflictRepoAsync(baseDir, "gitcraft-m6-cherry-pick-continue");

            var pick = await _git.CherryPickAsync(repoPath, featureSha);
            Assert(!pick.Success, "cherry-pick should conflict");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.CherryPick, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            var conflicted = (await _git.GetChangesAsync(repoPath)).First(c => c.IsConflicted);
            var theirs = await _git.ResolveConflictAsync(repoPath, conflicted, ConflictResolution.Theirs);
            Assert(theirs.Success, theirs.Message);

            var continued = await _git.ContinueOperationAsync(repoPath);
            Assert(continued.Success, continued.Message);

            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            var commits = await _git.GetCommitsAsync(repoPath, 3);
            AssertSame("feature change", commits[0].Subject);
            AssertSame("feature\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
        });

        await Test("Operation state: cherry-pick abort restores HEAD", async () =>
        {
            var (repoPath, featureSha, mainSha) = await NewConflictRepoAsync(baseDir, "gitcraft-m6-cherry-pick-abort");

            var pick = await _git.CherryPickAsync(repoPath, featureSha);
            Assert(!pick.Success, "cherry-pick should conflict");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Operation == RepositoryOperation.CherryPick);

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            AssertSame(mainSha, info.HeadSha);
            AssertSame("main\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0, "abort should leave a clean tree");
        });

        await Test("Operation state: revert conflict, resolve and continue", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6-revert-continue");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
            var aSha = await CommitFileAsync(repoPath, "file.txt", "a\n", "change to a");
            await CommitFileAsync(repoPath, "file.txt", "b\n", "change to b");

            var revert = await _git.RevertAsync(repoPath, aSha);
            Assert(!revert.Success, "revert should conflict");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Revert, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            // Theirs is the pre-A version (the revert target); taking it makes the
            // continuation a real, non-empty revert commit.
            var conflicted = (await _git.GetChangesAsync(repoPath)).First(c => c.IsConflicted);
            var theirs = await _git.ResolveConflictAsync(repoPath, conflicted, ConflictResolution.Theirs);
            Assert(theirs.Success, theirs.Message);

            var continued = await _git.ContinueOperationAsync(repoPath);
            Assert(continued.Success, continued.Message);

            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            var commits = await _git.GetCommitsAsync(repoPath, 2);
            Assert(commits[0].Subject.Contains("Revert", StringComparison.OrdinalIgnoreCase),
                $"subject={commits[0].Subject}");
            AssertSame("base\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))));
        });

        await Test("Operation state: revert abort restores HEAD", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6-revert-abort");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
            var aSha = await CommitFileAsync(repoPath, "file.txt", "a\n", "change to a");
            var bSha = await CommitFileAsync(repoPath, "file.txt", "b\n", "change to b");

            var revert = await _git.RevertAsync(repoPath, aSha);
            Assert(!revert.Success, "revert should conflict");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Operation == RepositoryOperation.Revert);

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            AssertSame(bSha, info.HeadSha);
            AssertSame("b\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))));
        });

        await Test("Operation state: rebase conflict, resolve and continue", async () =>
        {
            var (repoPath, featureSha, mainSha) = await NewConflictRepoAsync(baseDir, "gitcraft-m6-rebase-continue");
            RunGit(repoPath, "checkout", "feature");

            var rebaseStopped = false;
            try
            {
                RunGit(repoPath, "rebase", "main");
            }
            catch (InvalidOperationException)
            {
                rebaseStopped = true;
            }

            Assert(rebaseStopped, "rebase should stop on a conflict");
            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Rebase, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            // During a rebase, "theirs" is the commit being replayed (the feature change).
            var conflicted = (await _git.GetChangesAsync(repoPath)).First(c => c.IsConflicted);
            var theirs = await _git.ResolveConflictAsync(repoPath, conflicted, ConflictResolution.Theirs);
            Assert(theirs.Success, theirs.Message);

            var continued = await _git.ContinueOperationAsync(repoPath);
            Assert(continued.Success, continued.Message);

            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            AssertSame("feature", info.CurrentBranch);
            Assert(info.HeadSha != featureSha, "rebase should rewrite the feature commit");
            var commits = await _git.GetCommitsAsync(repoPath, 3);
            AssertSame("feature change", commits[0].Subject);
            Assert(commits[0].Parents.Contains(mainSha), "rebased commit should sit on main");
            AssertSame("feature\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
        });

        await Test("Operation state: rebase abort restores the branch", async () =>
        {
            var (repoPath, featureSha, _) = await NewConflictRepoAsync(baseDir, "gitcraft-m6-rebase-abort");
            RunGit(repoPath, "checkout", "feature");

            var rebaseStopped = false;
            try
            {
                RunGit(repoPath, "rebase", "main");
            }
            catch (InvalidOperationException)
            {
                rebaseStopped = true;
            }

            Assert(rebaseStopped, "rebase should stop on a conflict");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).Operation == RepositoryOperation.Rebase);

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            AssertSame("feature", info.CurrentBranch);
            AssertSame(featureSha, info.HeadSha);
            AssertSame("feature\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "shared.txt"))));
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0, "abort should leave a clean tree");
        });

        await Test("Conflict parser: two-way chunks, labels and resolutions", () =>
        {
            var text =
                "line1\n" +
                "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> feature\n" +
                "line3\n" +
                "<<<<<<< HEAD\nours2\n=======\ntheirs2\n>>>>>>> feature\n" +
                "line4\n";
            var doc = ConflictParser.Parse(text);

            Assert(doc.IsWellFormed, "two-way conflict should parse cleanly");
            Assert(doc.HasConflicts && doc.ConflictCount == 2, $"conflicts={doc.ConflictCount}");
            Assert(doc.Chunks.Count == 5, $"chunks={doc.Chunks.Count}");
            AssertSame(text, doc.Text);

            var first = doc.Conflicts.First();
            AssertSame("ours\n", first.OursText);
            AssertSame("theirs\n", first.TheirsText);
            AssertSame(string.Empty, first.BaseText);
            Assert(!first.HasBase, "two-way conflicts record no base");
            AssertSame("HEAD", first.OursLabel);
            AssertSame("feature", first.TheirsLabel);
            AssertSame(
                "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> feature\n",
                first.RawText);

            AssertSame(
                "line1\nours\nline3\nours2\nline4\n",
                ConflictParser.BuildResolvedText(doc, AllChunksChoice(doc, ConflictSideChoice.Ours)));
            AssertSame(
                "line1\ntheirs\nline3\ntheirs2\nline4\n",
                ConflictParser.BuildResolvedText(doc, AllChunksChoice(doc, ConflictSideChoice.Theirs)));
            AssertSame(
                "line1\nours\ntheirs\nline3\nours2\ntheirs2\nline4\n",
                ConflictParser.BuildResolvedText(doc, AllChunksChoice(doc, ConflictSideChoice.Both)));

            // A conflict at end of file without a trailing newline keeps that shape.
            var tail = ConflictParser.Parse("a\n<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> f");
            Assert(tail.IsWellFormed && tail.ConflictCount == 1, "unterminated last line should still parse");
            AssertSame("theirs\n", tail.Conflicts.First().TheirsText);
            AssertSame(
                "a\ntheirs\n",
                ConflictParser.BuildResolvedText(tail, AllChunksChoice(tail, ConflictSideChoice.Theirs)));
            return Task.CompletedTask;
        });

        await Test("Conflict parser: diff3 base, malformed markers and plain text", () =>
        {
            var diff3 =
                "before\n" +
                "<<<<<<< HEAD\nours\n||||||| merged common ancestor\nbase\n=======\ntheirs\n>>>>>>> feature\n" +
                "after\n";
            var doc = ConflictParser.Parse(diff3);
            Assert(doc.IsWellFormed && doc.ConflictCount == 1, "diff3 conflict should parse");
            var conflict = doc.Conflicts.First();
            Assert(conflict.HasBase, "diff3 conflict should record a base");
            AssertSame("base\n", conflict.BaseText);
            AssertSame("merged common ancestor", conflict.BaseLabel);
            AssertSame("ours\n", conflict.OursText);
            AssertSame("theirs\n", conflict.TheirsText);

            // Unterminated blocks and a missing separator are malformed, not silently common text.
            var unterminated = ConflictParser.Parse("a\n<<<<<<< HEAD\nours\n");
            Assert(!unterminated.IsWellFormed && unterminated.HasConflicts, "unterminated conflict");
            Assert(!string.IsNullOrWhiteSpace(unterminated.ParseError), "parse error should explain itself");

            var noSeparator = ConflictParser.Parse("<<<<<<< HEAD\nours\n>>>>>>> feature\n");
            Assert(!noSeparator.IsWellFormed && noSeparator.HasConflicts, "missing separator");

            // Marker-looking lines outside a conflict are ordinary content.
            var plain = ConflictParser.Parse("hello\n=======\nworld\n");
            Assert(plain.IsWellFormed && !plain.HasConflicts, "plain separator line is content");
            Assert(plain.Chunks.Count == 1, $"chunks={plain.Chunks.Count}");
            AssertSame("hello\n=======\nworld\n", plain.Chunks[0].Text);

            var empty = ConflictParser.Parse(null);
            Assert(empty.IsWellFormed && !empty.HasConflicts && empty.Chunks.Count == 0, "empty input");

            // CRLF input is normalized so chunks always use LF.
            var crlf = ConflictParser.Parse("a\r\n<<<<<<< HEAD\r\nours\r\n=======\r\ntheirs\r\n>>>>>>> f\r\n");
            Assert(crlf.IsWellFormed && crlf.ConflictCount == 1, "CRLF conflict should parse");
            AssertSame("ours\n", crlf.Conflicts.First().OursText);
            return Task.CompletedTask;
        });

        await Test("Conflict editor service: three-way versions, both resolution, continue", async () =>
        {
            var repoPath = await NewMergedConflictRepoAsync(baseDir, "gitcraft-m6b-both", "docs/shared.txt");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Merge, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            var versions = await _git.GetConflictVersionsAsync(repoPath, "docs/shared.txt");
            Assert(versions is not null, "conflict versions should load");
            Assert(versions!.HasBase && versions.HasOurs && versions.HasTheirs, "all three stages present");
            Assert(!versions.IsBinary, "text file should not read as binary");
            AssertSame("line1\nbase\nline3\n", NormalizeNewlines(versions.BaseText));
            AssertSame("line1\nours\nline3\n", NormalizeNewlines(versions.OursText));
            AssertSame("line1\ntheirs\nline3\n", NormalizeNewlines(versions.TheirsText));
            Assert(versions.WorkingText.Contains("<<<<<<< HEAD", StringComparison.Ordinal), "working text has markers");
            Assert(versions.WorkingText.Contains(">>>>>>> feature", StringComparison.Ordinal), "working text has markers");

            var doc = ConflictParser.Parse(versions.WorkingText);
            Assert(doc.IsWellFormed && doc.ConflictCount == 1, $"parsed conflicts={doc.ConflictCount}");
            var conflict = doc.Conflicts.First();
            AssertSame("HEAD", conflict.OursLabel);
            AssertSame("feature", conflict.TheirsLabel);
            AssertSame("ours\n", conflict.OursText);
            AssertSame("theirs\n", conflict.TheirsText);

            var resolved = ConflictParser.BuildResolvedText(
                doc,
                new Dictionary<int, ConflictSideChoice> { [conflict.Index] = ConflictSideChoice.Both });
            AssertSame("line1\nours\ntheirs\nline3\n", resolved);

            var write = await _git.WriteResolvedFileAsync(repoPath, "docs/shared.txt", resolved);
            Assert(write.Success, write.Message);

            var filePath = Path.Combine(repoPath, "docs", "shared.txt");
            AssertSame(resolved, NormalizeNewlines(await File.ReadAllTextAsync(filePath)));

            var changes = await _git.GetChangesAsync(repoPath);
            Assert(!changes.Any(c => c.IsConflicted), "conflict should clear after writing");
            Assert(changes.Any(c => c.Path == "docs/shared.txt" && c.IsStaged),
                "resolved file should be staged");
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).ConflictedFileCount == 0,
                "conflict count should drop to zero");

            var continued = await _git.ContinueOperationAsync(repoPath);
            Assert(continued.Success, continued.Message);
            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            var commits = await _git.GetCommitsAsync(repoPath, 3);
            Assert(commits[0].Subject.StartsWith("Merge branch 'feature'", StringComparison.Ordinal),
                $"subject={commits[0].Subject}");
        });

        await Test("Conflict editor service: ours then theirs resolutions", async () =>
        {
            var repoPath = await NewMergedConflictRepoAsync(baseDir, "gitcraft-m6b-ours-theirs");
            var file = Path.Combine(repoPath, "shared.txt");

            async Task<string> ResolveWithAsync(ConflictSideChoice choice)
            {
                var versions = await _git.GetConflictVersionsAsync(repoPath, "shared.txt");
                Assert(versions is not null, "versions should load");
                var doc = ConflictParser.Parse(versions!.WorkingText);
                var conflict = doc.Conflicts.Single();
                var resolved = ConflictParser.BuildResolvedText(
                    doc,
                    new Dictionary<int, ConflictSideChoice> { [conflict.Index] = choice });
                var write = await _git.WriteResolvedFileAsync(repoPath, "shared.txt", resolved);
                Assert(write.Success, write.Message);
                return NormalizeNewlines(await File.ReadAllTextAsync(file));
            }

            AssertSame("line1\nours\nline3\n", await ResolveWithAsync(ConflictSideChoice.Ours));
            Assert(!(await _git.GetChangesAsync(repoPath)).Any(c => c.IsConflicted), "ours resolution staged");

            RunGit(repoPath, "merge", "--abort");
            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "second merge should conflict again");

            AssertSame("line1\ntheirs\nline3\n", await ResolveWithAsync(ConflictSideChoice.Theirs));
            Assert(!(await _git.GetChangesAsync(repoPath)).Any(c => c.IsConflicted), "theirs resolution staged");
        });

        await Test("Conflict editor service: add/add conflict has no base", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6b-add-add");
            await CommitFileAsync(repoPath, "base.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            await CommitFileAsync(repoPath, "aa.txt", "theirs-aa\n", "feature adds aa");
            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "aa.txt", "ours-aa\n", "main adds aa");

            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "add/add merge should conflict");

            var versions = await _git.GetConflictVersionsAsync(repoPath, "aa.txt");
            Assert(versions is not null, "versions should load");
            Assert(!versions!.HasBase && versions.BaseText is null, "add/add has no base stage");
            AssertSame("ours-aa\n", NormalizeNewlines(versions.OursText));
            AssertSame("theirs-aa\n", NormalizeNewlines(versions.TheirsText));

            var doc = ConflictParser.Parse(versions.WorkingText);
            Assert(doc.IsWellFormed && doc.ConflictCount == 1, $"conflicts={doc.ConflictCount}");

            var conflict = doc.Conflicts.First();
            var resolved = ConflictParser.BuildResolvedText(
                doc,
                new Dictionary<int, ConflictSideChoice> { [conflict.Index] = ConflictSideChoice.Theirs });
            var write = await _git.WriteResolvedFileAsync(repoPath, "aa.txt", resolved);
            Assert(write.Success, write.Message);
            AssertSame("theirs-aa\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "aa.txt"))));
            var changes = await _git.GetChangesAsync(repoPath);
            Assert(!changes.Any(c => c.IsConflicted), "add/add conflict resolved");
            Assert(changes.Any(c => c.Path == "aa.txt" && c.IsStaged), "resolved file staged");
        });

        await Test("Conflict editor service: delete/modify keeps and deletes", async () =>
        {
            // We modified, they deleted (UD): no theirs stage, working file holds ours.
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6b-delete-modify");
            await CommitFileAsync(repoPath, "del.txt", "base-del\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            RunGit(repoPath, "rm", "-q", "del.txt");
            RunGit(repoPath, "commit", "-m", "feature deletes");
            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "del.txt", "ours-modified\n", "main modifies");

            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "delete/modify merge should conflict");

            var versions = await _git.GetConflictVersionsAsync(repoPath, "del.txt");
            Assert(versions is not null, "versions should load");
            Assert(versions!.HasBase && versions.HasOurs && !versions.HasTheirs,
                $"stages base={versions.HasBase} ours={versions.HasOurs} theirs={versions.HasTheirs}");
            AssertSame("base-del\n", NormalizeNewlines(versions.BaseText));
            AssertSame("ours-modified\n", NormalizeNewlines(versions.OursText));
            AssertSame("ours-modified\n", versions.WorkingText);

            var doc = ConflictParser.Parse(versions.WorkingText);
            Assert(doc.IsWellFormed && !doc.HasConflicts, "delete/modify carries no markers");

            // Keep the modified side.
            var keep = await _git.WriteResolvedFileAsync(repoPath, "del.txt", versions.OursText);
            Assert(keep.Success, keep.Message);
            AssertSame("ours-modified\n", NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "del.txt"))));
            Assert(!(await _git.GetChangesAsync(repoPath)).Any(c => c.IsConflicted), "keep-side resolves");

            // Redo the merge and take the deletion instead.
            RunGit(repoPath, "merge", "--abort");
            merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "second merge should conflict again");

            var delete = await _git.WriteResolvedFileAsync(repoPath, "del.txt", content: null);
            Assert(delete.Success, delete.Message);
            Assert(!File.Exists(Path.Combine(repoPath, "del.txt")), "file should be deleted");
            var changes = await _git.GetChangesAsync(repoPath);
            Assert(!changes.Any(c => c.IsConflicted), "deletion resolves the conflict");
            Assert(changes.Any(c => c.Path == "del.txt" && c.IsStaged && c.Kind == ChangeKind.Deleted),
                "deletion should be staged");

            // Mirror image (DU): they modified, we deleted — working file holds theirs.
            var mirrored = NewTempRepo(baseDir, "gitcraft-m6b-modify-delete");
            await CommitFileAsync(mirrored, "del.txt", "base-del\n", "base");
            RunGit(mirrored, "checkout", "-b", "feature");
            await CommitFileAsync(mirrored, "del.txt", "theirs-modified\n", "feature modifies");
            RunGit(mirrored, "checkout", "main");
            RunGit(mirrored, "rm", "-q", "del.txt");
            RunGit(mirrored, "commit", "-m", "main deletes");

            merge = await _git.MergeBranchAsync(mirrored, "feature");
            Assert(!merge.Success, "mirrored delete/modify should conflict");

            var mirrorVersions = await _git.GetConflictVersionsAsync(mirrored, "del.txt");
            Assert(mirrorVersions is not null, "mirrored versions should load");
            Assert(mirrorVersions!.HasBase && !mirrorVersions.HasOurs && mirrorVersions.HasTheirs,
                $"stages base={mirrorVersions.HasBase} ours={mirrorVersions.HasOurs} theirs={mirrorVersions.HasTheirs}");
            AssertSame("theirs-modified\n", mirrorVersions.WorkingText);

            var keepTheirs = await _git.WriteResolvedFileAsync(mirrored, "del.txt", mirrorVersions.TheirsText);
            Assert(keepTheirs.Success, keepTheirs.Message);
            AssertSame(
                "theirs-modified\n",
                NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(mirrored, "del.txt"))));
            Assert(!(await _git.GetChangesAsync(mirrored)).Any(c => c.IsConflicted), "mirrored conflict resolved");
        });

        await Test("Conflict editor service: BOM preserved, markers and bad paths refused", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m6b-bom");
            await CommitFileWithBomAsync(repoPath, "shared.txt", "line1\nbase\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            await CommitFileWithBomAsync(repoPath, "shared.txt", "line1\ntheirs\n", "feature change");
            RunGit(repoPath, "checkout", "main");
            await CommitFileWithBomAsync(repoPath, "shared.txt", "line1\nours\n", "main change");

            var merge = await _git.MergeBranchAsync(repoPath, "feature");
            Assert(!merge.Success, "BOM merge should conflict");

            var versions = await _git.GetConflictVersionsAsync(repoPath, "shared.txt");
            Assert(versions is not null && versions.HasBom, "BOM should be detected");
            Assert(!(versions!.OursText ?? string.Empty).StartsWith('\uFEFF'),
                "stage text should not carry the BOM character");

            // Writing the marker-laden working text back must be refused and leave the conflict.
            var refused = await _git.WriteResolvedFileAsync(repoPath, "shared.txt", versions.WorkingText);
            Assert(!refused.Success, "unresolved markers should be refused");
            Assert(refused.Message.Contains("conflict markers", StringComparison.OrdinalIgnoreCase),
                $"message={refused.Message}");
            Assert((await _git.GetChangesAsync(repoPath)).Any(c => c.IsConflicted),
                "file should still be conflicted");

            var write = await _git.WriteResolvedFileAsync(repoPath, "shared.txt", versions.OursText);
            Assert(write.Success, write.Message);
            var bytes = await File.ReadAllBytesAsync(Path.Combine(repoPath, "shared.txt"));
            Assert(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "BOM should survive the rewrite");
            AssertSame("line1\nours\n", NormalizeNewlines(Encoding.UTF8.GetString(bytes[3..])));

            // A resolved (no longer conflicted) file has no versions to load.
            Assert(await _git.GetConflictVersionsAsync(repoPath, "shared.txt") is null,
                "resolved file should report no conflict versions");

            // Paths escaping the repository and missing repositories are refused.
            Assert((await _git.GetConflictVersionsAsync(repoPath, "../outside.txt")) is null,
                "escaping path should load nothing");
            var escape = await _git.WriteResolvedFileAsync(repoPath, "../outside.txt", "evil\n");
            Assert(!escape.Success, "escaping write should fail");
            var missingRoot = Path.Combine(baseDir, "gitcraft-m6b-no-such-repo");
            Assert((await _git.GetConflictVersionsAsync(missingRoot, "x.txt")) is null,
                "missing repo should load nothing");
            var missingWrite = await _git.WriteResolvedFileAsync(missingRoot, "x.txt", "x\n");
            Assert(!missingWrite.Success, "missing repo write should fail");

            // CRLF content passes through byte-for-byte.
            var crlfRepo = await NewMergedConflictRepoAsync(baseDir, "gitcraft-m6b-crlf");
            var crlfWrite = await _git.WriteResolvedFileAsync(
                crlfRepo, "shared.txt", "line1\r\nresolved\r\nline3\r\n");
            Assert(crlfWrite.Success, crlfWrite.Message);
            var crlfBytes = await File.ReadAllBytesAsync(Path.Combine(crlfRepo, "shared.txt"));
            var hasCrLf = false;
            for (var i = 0; i + 1 < crlfBytes.Length; i++)
            {
                if (crlfBytes[i] == (byte)'\r' && crlfBytes[i + 1] == (byte)'\n') hasCrLf = true;
            }

            Assert(hasCrLf, "CRLF line endings should be preserved");
            Assert(!(await _git.GetChangesAsync(crlfRepo)).Any(c => c.IsConflicted), "CRLF write resolves");
        });

        await Test("Reflog: restore a commit after a hard reset", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m5-reflog-restore");
            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\n", "first");
            var secondSha = await CommitFileAsync(repoPath, "file.txt", "two\n", "second");

            var reset = await _git.ResetAsync(repoPath, firstSha, ResetMode.Hard);
            Assert(reset.Success, reset.Message);
            AssertSame(firstSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);

            var reflog = await _git.GetReflogAsync(repoPath, 100);
            Assert(reflog.Count > 0, "reflog should not be empty");
            Assert(reflog[0].IsHead, "the default reflog selector should start with HEAD");
            Assert(reflog[0].Selector.StartsWith("HEAD@{", StringComparison.Ordinal),
                $"selector={reflog[0].Selector}");
            Assert(reflog.All(e => e.Sha.Length >= 40), "reflog should expose full SHAs");
            Assert(reflog.All(e => e.ShortSha.Length > 0), "reflog should expose short SHAs");
            Assert(reflog.All(e => e.Date is not null), "reflog dates should parse");

            var entry = reflog.FirstOrDefault(e => string.Equals(e.Sha, secondSha, StringComparison.Ordinal));
            Assert(entry is not null, "the reset-away commit should still be in the reflog");
            Assert(entry!.Action.Contains("commit", StringComparison.OrdinalIgnoreCase),
                $"action={entry.Action}");

            var restore = await _git.ResetAsync(repoPath, entry.Sha, ResetMode.Hard);
            Assert(restore.Success, restore.Message);
            AssertSame(secondSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);
            AssertSame(
                "two\n",
                NormalizeNewlines(await File.ReadAllTextAsync(Path.Combine(repoPath, "file.txt"))));
        });

        await Test("Reflog: detached HEAD, merge and checkout entries", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m5-reflog-entries");
            var baseSha = await CommitFileAsync(repoPath, "base.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            await CommitFileAsync(repoPath, "feature.txt", "feature\n", "feature work");

            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "main.txt", "main\n", "main work");
            RunGit(repoPath, "merge", "--no-edit", "feature");

            RunGit(repoPath, "checkout", "--detach", baseSha);

            var reflog = await _git.GetReflogAsync(repoPath, 100);
            Assert(reflog.Count >= 4, $"entries={reflog.Count}");
            Assert(reflog.All(e => e.IsHead), "the HEAD reflog should be read");
            Assert(reflog.Any(e => e.Action.Contains("merge", StringComparison.OrdinalIgnoreCase)),
                "merge entries should be parsed");
            Assert(reflog.Any(e => e.Action.Contains("checkout: moving from", StringComparison.OrdinalIgnoreCase)),
                "checkout entries should be parsed");
            Assert(reflog.Any(e => e.Action.Contains(baseSha, StringComparison.OrdinalIgnoreCase)
                                   || e.Action.Contains(baseSha[..7], StringComparison.OrdinalIgnoreCase)),
                "the detached checkout entry should name the target commit");
            Assert(reflog[0].Date is not null, "the newest entry should have a date");
        });

        await Test("Undo: restoring a deleted branch", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m5-undo-branch");
            var baseSha = await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "topic");
            var topicSha = await CommitFileAsync(repoPath, "topic.txt", "topic\n", "topic work");
            RunGit(repoPath, "checkout", "main");

            var deleted = await _git.DeleteBranchAsync(repoPath, "topic", force: true);
            Assert(deleted.Success, deleted.Message);

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            var operation = new UndoOperation
            {
                Kind = UndoActionKind.RestoreBranch,
                Description = "deleting branch topic",
                HeadBefore = info.HeadSha,
                HeadAfter = info.HeadSha,
                BranchBefore = info.CurrentBranch,
                BranchAfter = info.CurrentBranch,
                BranchName = "topic",
                BranchSha = topicSha
            };

            Assert(operation.IsApplicable(info.HeadSha, info.CurrentBranch, branchExists: false),
                "the deleted branch should be restorable");

            var restored = await _git.CreateBranchAsync(repoPath, "topic", topicSha, checkout: false);
            Assert(restored.Success, restored.Message);

            var branch = (await _git.GetBranchesAsync(repoPath))
                .First(b => b.Name == "topic" && !b.IsRemote);
            AssertSame(topicSha, branch.TipSha);
            AssertSame(baseSha, (await _git.GetRepositoryInfoAsync(repoPath)).HeadSha);
            Assert(!operation.IsApplicable(info.HeadSha, info.CurrentBranch, branchExists: true),
                "restoring the branch twice should be refused");
        });

        await Test("Undo: refused after HEAD moved externally", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m5-undo-stale");
            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\n", "first");
            var secondSha = await CommitFileAsync(repoPath, "file.txt", "two\n", "second");

            var operation = new UndoOperation
            {
                Kind = UndoActionKind.ResetHead,
                Description = "committing changes",
                HeadBefore = firstSha,
                HeadAfter = secondSha,
                BranchBefore = "main",
                BranchAfter = "main"
            };

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(operation.IsApplicable(info.HeadSha, info.CurrentBranch, branchExists: false),
                "undo should be offered right after the operation");

            await CommitFileAsync(repoPath, "file.txt", "three\n", "third");
            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(!operation.IsApplicable(info.HeadSha, info.CurrentBranch, branchExists: false),
                "undo must be refused once HEAD moved");
            Assert(operation.ExplainInapplicable(branchExists: false).Contains("changed", StringComparison.OrdinalIgnoreCase));
        });

        await Test("File history: only commits touching the path, newest first", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m7-history");
            var firstASha = await CommitFileAsync(repoPath, "a.txt", "a1\n", "a first");
            await CommitFileAsync(repoPath, "b.txt", "b1\n", "b first");
            var secondASha = await CommitFileAsync(repoPath, "a.txt", "a2\n", "a second");

            var history = await _git.GetFileHistoryAsync(repoPath, "a.txt");
            Assert(history.Count == 2, $"entries={history.Count}");
            AssertSame("a second", history[0].Subject);
            AssertSame(secondASha, history[0].Sha);
            AssertSame(firstASha, history[1].Sha);
            Assert(history[0].Kind == ChangeKind.Modified, $"kind={history[0].Kind}");
            Assert(history[1].Kind == ChangeKind.Added, $"kind={history[1].Kind}");
            Assert(history.All(e => e.Path == "a.txt"), "every entry should name a.txt");
            AssertSame("Smoke", history[0].Author);
            Assert(history[0].Date != default, "history dates should parse");
            Assert(history[0].ShortSha.Length > 0 && history[0].ShortSha.Length < 40,
                $"short sha={history[0].ShortSha}");

            var bHistory = await _git.GetFileHistoryAsync(repoPath, "b.txt");
            Assert(bHistory.Count == 1 && bHistory[0].Subject == "b first",
                $"b entries={bHistory.Count}");

            // Paths git has never seen, escapes, and missing repositories are an empty history.
            Assert((await _git.GetFileHistoryAsync(repoPath, "nope.txt")).Count == 0,
                "an unknown path should have no history");
            Assert((await _git.GetFileHistoryAsync(repoPath, "../outside.txt")).Count == 0,
                "an escaping path should have no history");
            Assert((await _git.GetFileHistoryAsync(repoPath, ".git/config")).Count == 0,
                "a .git path should have no history");
            var missingRepo = Path.Combine(baseDir, "gitcraft-m7-no-such-repo");
            Assert((await _git.GetFileHistoryAsync(missingRepo, "a.txt")).Count == 0,
                "a missing repository should have no history");

            // The per-file diff shows only that file's change in the commit.
            var diff = await _git.GetFileDiffAsync(repoPath, secondASha, "a.txt");
            Assert(diff.HasContent, "file diff should not be empty");
            Assert(diff.Files.Count == 1 && diff.Files[0] == "a.txt",
                $"files={string.Join(",", diff.Files)}");
            Assert(diff.Additions == 1 && diff.Deletions == 1,
                $"additions={diff.Additions}, deletions={diff.Deletions}");
            Assert(diff.Lines.Any(l => l.Kind == DiffLineKind.Addition && l.Text == "a2"),
                "the new line should be in the diff");

            var otherFile = await _git.GetFileDiffAsync(repoPath, secondASha, "b.txt");
            Assert(!otherFile.HasContent, "a commit that did not touch b.txt should have no b diff");

            // Invalid and option-like SHAs fail as an empty diff, never as a git option.
            Assert(!(await _git.GetFileDiffAsync(repoPath, "zzzz", "a.txt")).HasContent,
                "a non-hex SHA should produce no diff");
            Assert(!(await _git.GetFileDiffAsync(repoPath, "--hard", "a.txt")).HasContent,
                "an option-like SHA should produce no diff");
            Assert(!(await _git.GetFileDiffAsync(repoPath, string.Empty, "a.txt")).HasContent,
                "an empty SHA should produce no diff");

            // File content at a commit round-trips through "git show <sha>:<path>".
            AssertSame("a2\n", NormalizeNewlines(
                await _git.GetFileContentAtCommitAsync(repoPath, secondASha, "a.txt")));
            AssertSame("a1\n", NormalizeNewlines(
                await _git.GetFileContentAtCommitAsync(repoPath, firstASha, "a.txt")));
            Assert(await _git.GetFileContentAtCommitAsync(repoPath, "not-a-sha", "a.txt") is null,
                "an invalid SHA should have no content");
            Assert(await _git.GetFileContentAtCommitAsync(repoPath, secondASha, "nope.txt") is null,
                "a file absent at the commit should have no content");
        });

        await Test("File history: rename following and blame grouping", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m7-rename");
            var initialSha = await CommitFileAsync(repoPath, "old name.txt", "one\ntwo\n", "initial old");

            RunGit(repoPath, "mv", "old name.txt", "new name.txt");
            RunGit(repoPath, "commit", "-m", "rename file");
            var renameSha = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            var changeSha = await CommitFileAsync(
                repoPath, "new name.txt", "one\nTWO\nthree\n", "change new");

            // Following renames finds the commits made under the previous name.
            var followed = await _git.GetFileHistoryAsync(repoPath, "new name.txt", 200, followRenames: true);
            Assert(followed.Count == 3, $"entries={followed.Count}");
            AssertSame("change new", followed[0].Subject);
            AssertSame("rename file", followed[1].Subject);
            AssertSame("initial old", followed[2].Subject);
            Assert(followed[1].Kind == ChangeKind.Renamed, $"kind={followed[1].Kind}");
            AssertSame("old name.txt", followed[1].OldPath);
            AssertSame("new name.txt", followed[1].Path);
            Assert(followed[1].HasOldPath && followed[1].PathDisplay.Contains("→", StringComparison.Ordinal),
                $"path display={followed[1].PathDisplay}");
            AssertSame("old name.txt", followed[2].Path);
            Assert(followed[2].Kind == ChangeKind.Added, $"kind={followed[2].Kind}");

            // Without following, only commits under the current name appear.
            var plain = await _git.GetFileHistoryAsync(repoPath, "new name.txt", 200, followRenames: false);
            Assert(plain.Count == 2, $"entries={plain.Count}");
            Assert(plain.All(e => e.Subject != "initial old"),
                "an unfollowed history must not contain the pre-rename commit");

            // The rename commit's diff shows the rename when both names are passed...
            var renameEntry = followed[1];
            var renameDiff = await _git.GetFileDiffAsync(
                repoPath, renameEntry.Sha, renameEntry.Path, renameEntry.OldPath);
            Assert(renameDiff.HasContent, "rename diff should not be empty");
            Assert(renameDiff.Lines.Any(l => l.Text.Contains("rename from old name.txt", StringComparison.Ordinal)),
                "the diff should describe the rename");

            // ...and a pre-rename commit diffs under the name the file had then.
            var initialDiff = await _git.GetFileDiffAsync(
                repoPath, followed[2].Sha, followed[2].Path, followed[2].OldPath);
            Assert(initialDiff.HasContent, "pre-rename diff should not be empty");
            Assert(initialDiff.Files.Count == 1 && initialDiff.Files[0] == "old name.txt",
                $"files={string.Join(",", initialDiff.Files)}");

            // Blame follows the file across the rename and groups lines by commit.
            var blame = await _git.GetBlameAsync(repoPath, "new name.txt");
            Assert(blame.HasBlame && blame.Message is null, $"message={blame.Message}");
            Assert(blame.Lines.Count == 3, $"lines={blame.Lines.Count}");
            AssertSame(initialSha, blame.Lines[0].Sha);
            AssertSame("one", blame.Lines[0].Text);
            Assert(blame.Lines[0].IsFirstInGroup, "the first line starts a group");
            AssertSame(changeSha, blame.Lines[1].Sha);
            AssertSame("TWO", blame.Lines[1].Text);
            Assert(blame.Lines[1].IsFirstInGroup, "a new commit starts a group");
            AssertSame(changeSha, blame.Lines[2].Sha);
            Assert(!blame.Lines[2].IsFirstInGroup, "the same commit continues the group");
            AssertSame("Smoke", blame.Lines[0].Author);
            AssertSame(initialSha[..7], blame.Lines[0].DisplaySha);
            Assert(blame.Lines[0].Date != default, "blame dates should parse");
            AssertSame("initial old", blame.Lines[0].Summary);
            Assert(blame.Lines.All(l => l.Sha != renameSha),
                "a pure rename introduces no lines, so no line should blame to it");
        });

        await Test("Blame: attribution, uncommitted lines, untracked and deleted files", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m7-blame");
            var firstSha = await CommitFileAsync(repoPath, "file.txt", "one\ntwo\n", "first");
            var secondSha = await CommitFileAsync(repoPath, "file.txt", "one\nTWO\nthree\n", "second");

            var blame = await _git.GetBlameAsync(repoPath, "file.txt");
            Assert(blame.HasBlame, $"message={blame.Message}");
            Assert(blame.Lines.Count == 3, $"lines={blame.Lines.Count}");
            AssertSame(firstSha, blame.Lines[0].Sha);
            AssertSame("Smoke", blame.Lines[0].Author);
            AssertSame("smoke@example.com", blame.Lines[0].AuthorEmail);
            AssertSame("first", blame.Lines[0].Summary);
            AssertSame(secondSha, blame.Lines[1].Sha);
            AssertSame("second", blame.Lines[1].Summary);
            Assert(blame.Lines[0].LineNumber == 1 && blame.Lines[2].LineNumber == 3,
                "line numbers should follow the file");
            Assert(!blame.IsTruncated, "a short file should not be truncated");

            // An uncommitted appended line blames to the zero SHA and diffs to nothing.
            await File.WriteAllTextAsync(
                Path.Combine(repoPath, "file.txt"), "one\nTWO\nthree\nfour\n");
            var dirty = await _git.GetBlameAsync(repoPath, "file.txt");
            Assert(dirty.Lines.Count == 4, $"lines={dirty.Lines.Count}");
            Assert(dirty.Lines[3].IsUncommitted && dirty.Lines[3].Text == "four",
                "the uncommitted line should be flagged");
            Assert(!(await _git.GetFileDiffAsync(repoPath, dirty.Lines[3].Sha, "file.txt")).HasContent,
                "an uncommitted line has no commit diff");

            // Untracked files cannot be blamed: a friendly message and no lines.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "loose.txt"), "loose\n");
            var untracked = await _git.GetBlameAsync(repoPath, "loose.txt");
            Assert(untracked.Lines.Count == 0 && !untracked.HasBlame, "untracked blame should be empty");
            Assert(!string.IsNullOrWhiteSpace(untracked.Message)
                   && untracked.Message.Contains("untracked", StringComparison.OrdinalIgnoreCase),
                $"message={untracked.Message}");

            // Invalid paths are refused the same way.
            var escaping = await _git.GetBlameAsync(repoPath, "../outside.txt");
            Assert(escaping.Lines.Count == 0 && !string.IsNullOrWhiteSpace(escaping.Message),
                "an escaping path should produce a guarded result");

            // A file deleted in the working tree still blames at HEAD (without the loose line).
            RunGit(repoPath, "rm", "-f", "-q", "file.txt");
            var deleted = await _git.GetBlameAsync(repoPath, "file.txt");
            Assert(deleted.HasBlame, $"message={deleted.Message}");
            Assert(deleted.Lines.Count == 3, $"lines={deleted.Lines.Count}");
            AssertSame(secondSha, deleted.Lines[1].Sha);
        });

        await Test("File history and blame: binary and large file guards", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m7-guards");

            var binaryPath = Path.Combine(repoPath, "data.bin");
            await File.WriteAllBytesAsync(binaryPath, new byte[] { 0, 1, 2, 10, 3, 0, 4 });
            RunGit(repoPath, "add", "--", "data.bin");
            RunGit(repoPath, "commit", "-m", "add binary");
            var binarySha = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            // git would blame a binary file into garbage; the service refuses up front instead.
            var binaryBlame = await _git.GetBlameAsync(repoPath, "data.bin");
            Assert(binaryBlame.Lines.Count == 0 && !binaryBlame.HasBlame,
                "binary blame should be empty");
            Assert(!string.IsNullOrWhiteSpace(binaryBlame.Message)
                   && binaryBlame.Message.Contains("binary", StringComparison.OrdinalIgnoreCase),
                $"message={binaryBlame.Message}");

            // History still works for the binary file; only its content stays closed.
            var binaryHistory = await _git.GetFileHistoryAsync(repoPath, "data.bin");
            Assert(binaryHistory.Count == 1 && binaryHistory[0].Kind == ChangeKind.Added,
                $"entries={binaryHistory.Count}");
            Assert(await _git.GetFileContentAtCommitAsync(repoPath, binarySha, "data.bin") is null,
                "binary content at a commit should not be returned as text");

            // Long files are capped for display and flagged as truncated.
            var manyLines = string.Join('\n', Enumerable.Range(1, 5100).Select(i => $"line{i}")) + "\n";
            await CommitFileAsync(repoPath, "big.txt", manyLines, "add big file");

            var bigBlame = await _git.GetBlameAsync(repoPath, "big.txt");
            Assert(bigBlame.HasBlame && bigBlame.IsTruncated,
                $"lines={bigBlame.Lines.Count}, truncated={bigBlame.IsTruncated}");
            Assert(bigBlame.Lines.Count == 5000, $"lines={bigBlame.Lines.Count}");
            AssertSame("line1", bigBlame.Lines[0].Text);
            AssertSame("line5000", bigBlame.Lines[^1].Text);
            AssertSame("Smoke", bigBlame.Lines[0].Author);

            // A single enormous line trips the size guard before blame runs.
            var hugePath = Path.Combine(repoPath, "huge.txt");
            await File.WriteAllTextAsync(hugePath, new string('x', 2 * 1024 * 1024 + 16) + "\n");
            RunGit(repoPath, "add", "--", "huge.txt");
            RunGit(repoPath, "commit", "-m", "add huge file");

            var hugeBlame = await _git.GetBlameAsync(repoPath, "huge.txt");
            Assert(hugeBlame.Lines.Count == 0, "an oversized file should not be blamed");
            Assert(!string.IsNullOrWhiteSpace(hugeBlame.Message)
                   && hugeBlame.Message.Contains("too large", StringComparison.OrdinalIgnoreCase),
                $"message={hugeBlame.Message}");
        });

        await Test("File history: subdirectories, spaces and unicode paths", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m7-paths");
            const string relative = "sub dir/café file.txt";

            await CommitFileAsync(repoPath, relative, "alpha\nbeta\n", "paths first");
            await CommitFileAsync(repoPath, "other.txt", "other\n", "other file");
            var secondSha = await CommitFileAsync(repoPath, relative, "alpha\nBETA\n", "paths second");

            var history = await _git.GetFileHistoryAsync(repoPath, relative);
            Assert(history.Count == 2, $"entries={history.Count}");
            AssertSame("paths second", history[0].Subject);
            AssertSame("paths first", history[1].Subject);
            Assert(history.All(e => e.Path == relative),
                $"paths={string.Join(",", history.Select(e => e.Path))}");

            var diff = await _git.GetFileDiffAsync(repoPath, secondSha, relative);
            Assert(diff.HasContent, "the spaced/unicode path diff should load");
            Assert(diff.Files.Count == 1 && diff.Files[0] == relative,
                $"files={string.Join(",", diff.Files)}");

            var blame = await _git.GetBlameAsync(repoPath, relative);
            Assert(blame.HasBlame && blame.Lines.Count == 2,
                $"message={blame.Message}, lines={blame.Lines.Count}");
            AssertSame("alpha", blame.Lines[0].Text);
            AssertSame("BETA", blame.Lines[1].Text);
            AssertSame(secondSha, blame.Lines[1].Sha);

            AssertSame("alpha\nBETA\n", NormalizeNewlines(
                await _git.GetFileContentAtCommitAsync(repoPath, secondSha, relative)));
        });

        // ── Milestone 10: History scaling (load more, smart filters, full commit message) ──
        var m10Repo = string.Empty;
        var m10Earliest = string.Empty;
        var m10Middle = string.Empty;

        await Test("History scaling: load more past 200", async () =>
        {
            m10Repo = NewTempRepo(baseDir, "gitcraft-m10-history");
            m10Earliest = await CommitWithMetadataAsync(
                m10Repo, "a.txt", "a1\n", "special alice early",
                "Alice A <alice@example.com>", "2024-01-10T12:00:00+00:00");
            m10Middle = await CommitWithMetadataAsync(
                m10Repo, "b.txt", "b1\n", "special bob middle",
                "Bob B <bob@example.com>", "2024-01-20T12:00:00+00:00");
            await CommitWithMetadataAsync(
                m10Repo, "a.txt", "a2\n", "special alice late",
                "Alice A <alice@example.com>", "2024-01-30T12:00:00+00:00");

            // 205 bulk commits push the total past the old hard cap of 200.
            var bulkStart = new DateTimeOffset(2024, 2, 1, 12, 0, 0, TimeSpan.Zero);
            for (var i = 1; i <= 205; i++)
            {
                var date = bulkStart.AddDays(i).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
                await CommitWithMetadataAsync(
                    m10Repo, "a.txt", $"bulk {i}\n", $"bulk {i:D3}",
                    "Bulk Builder <bulk@example.com>", date);
            }

            var firstPage = await _git.GetCommitsAsync(m10Repo, 200);
            Assert(firstPage.Count == 200, $"first page={firstPage.Count}");
            AssertSame("bulk 205", firstPage[0].Subject);
            Assert(!firstPage.Any(c => c.Sha == m10Earliest),
                "the oldest commit must be beyond the first 200");

            var wider = await _git.GetCommitsAsync(m10Repo, new HistoryQuery { MaxCount = 400 });
            Assert(wider.Count == 208, $"wider={wider.Count}");
            AssertSame(m10Earliest, wider[^1].Sha);

            // The graph still lines up over the full widened list: one lane, parent after child.
            Assert(wider.All(c => c.Graph.Lane == 0), "a linear history stays on one lane");
            for (var i = 0; i < wider.Count - 1; i++)
            {
                Assert(wider[i].Parents.Count == 1 && wider[i].Parents[0] == wider[i + 1].Sha,
                    $"parent chain breaks at {wider[i].Subject}");
            }

            Assert(wider[^1].Parents.Count == 0, "the root commit has no parents");

            // Eager %B bodies: report the cost of a widened fetch instead of guessing at it.
            var watch = Stopwatch.StartNew();
            await _git.GetCommitsAsync(m10Repo, new HistoryQuery { MaxCount = 400 });
            watch.Stop();
            Console.WriteLine($"INFO GetCommits(400, bodies included): {watch.ElapsedMilliseconds} ms");
        });

        await Test("History query: path, author and date filters", async () =>
        {
            var byPath = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 300, Path = "a.txt" });
            Assert(byPath.Count == 207, $"path a.txt commits={byPath.Count}");
            Assert(byPath.All(c => c.Subject != "special bob middle"),
                "the b.txt-only commit must not match the a.txt path filter");
            Assert(byPath.Any(c => c.Sha == m10Earliest), "the oldest a.txt commit should be there");

            var byAuthor = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 50, Author = "Alice" });
            Assert(byAuthor.Count == 2, $"alice commits={byAuthor.Count}");
            AssertSame("special alice late", byAuthor[0].Subject);
            AssertSame("special alice early", byAuthor[1].Subject);

            var byDate = await _git.GetCommitsAsync(m10Repo, new HistoryQuery
            {
                MaxCount = 50,
                Since = new DateTimeOffset(2024, 1, 15, 12, 0, 0, TimeSpan.Zero),
                Until = new DateTimeOffset(2024, 1, 25, 12, 0, 0, TimeSpan.Zero)
            });
            Assert(byDate.Count == 1, $"date window commits={byDate.Count}");
            AssertSame("special bob middle", byDate[0].Subject);

            // Both bounds are inclusive: the exact commit instant matches.
            var exact = await _git.GetCommitsAsync(m10Repo, new HistoryQuery
            {
                MaxCount = 50,
                Since = new DateTimeOffset(2024, 1, 20, 12, 0, 0, TimeSpan.Zero),
                Until = new DateTimeOffset(2024, 1, 20, 12, 0, 0, TimeSpan.Zero)
            });
            Assert(exact.Count == 1, $"boundary commits={exact.Count}");
            AssertSame(m10Middle, exact[0].Sha);

            // Filters and paging compose: widening past 200 inside a filtered set works.
            var bulkWide = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 250, Author = "Bulk" });
            Assert(bulkWide.Count == 205, $"bulk commits={bulkWide.Count}");
            Assert(bulkWide.All(c => c.Author.Contains("Bulk", StringComparison.Ordinal)),
                "every widened row should match the author filter");

            var pathWide = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 205, Path = "a.txt" });
            Assert(pathWide.Count == 205, $"path-wide commits={pathWide.Count}");

            // Text stays a client-side concern: the service must not turn it into a server filter.
            var textQuery = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 5, Text = "special bob middle" });
            Assert(textQuery.Count == 5, $"text query={textQuery.Count}");
            Assert(textQuery.All(c => c.Subject != "special bob middle"),
                "text must not narrow the fetched set server-side");
        });

        await Test("History query: remote branches flag under a query", async () =>
        {
            var remotePath = Path.Combine(baseDir, "gitcraft-m10-history.git");
            if (Directory.Exists(remotePath)) Directory.Delete(remotePath, true);
            Directory.CreateDirectory(remotePath);
            RunGit(remotePath, "init", "--bare", "-b", "main");
            RunGit(m10Repo, "remote", "add", "origin", remotePath);

            RunGit(m10Repo, "checkout", "-b", "feature/m10", m10Middle);
            await CommitFileAsync(m10Repo, "feat.txt", "feat\n", "feature work");
            RunGit(m10Repo, "push", "-u", "origin", "feature/m10");
            RunGit(m10Repo, "checkout", "main");
            RunGit(m10Repo, "branch", "-D", "feature/m10");

            var withRemotes = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 300, IncludeRemoteBranches = true });
            Assert(withRemotes.Any(c => c.Subject == "feature work"),
                "the remote-only commit should appear when remotes are included");

            var localOnly = await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { MaxCount = 300, IncludeRemoteBranches = false });
            Assert(localOnly.All(c => c.Subject != "feature work"),
                "the remote-only commit should stay hidden when remotes are excluded");
        });

        await Test("History query: invalid inputs, empty repo, snapshot overload", async () =>
        {
            Assert((await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { Author = "-bad" })).Count == 0, "a leading-dash author must be rejected");
            Assert((await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { Path = "../outside.txt" })).Count == 0, "an escaping path must be rejected");
            Assert((await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { Path = ".git/config" })).Count == 0, "a .git path must be rejected");
            Assert((await _git.GetCommitsAsync(m10Repo,
                new HistoryQuery { Path = "-evil.txt" })).Count == 0, "a leading-dash path must be rejected");
            Assert((await _git.GetCommitsAsync(m10Repo, new HistoryQuery
            {
                Since = new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero),
                Until = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)
            })).Count == 0, "an inverted date range must be rejected");

            var empty = NewTempRepo(baseDir, "gitcraft-m10-empty");
            Assert((await _git.GetCommitsAsync(empty, new HistoryQuery())).Count == 0,
                "an empty repository has no commits");

            var snap = await _git.GetSnapshotAsync(m10Repo, new HistoryQuery { MaxCount = 5 });
            Assert(snap.Commits.Count == 5, $"snapshot commits={snap.Commits.Count}");
            AssertSame("main", snap.Info.CurrentBranch);
            Assert(snap.Branches.Count > 0, "snapshot should still carry branches");
        });

        await Test("History paging: limit math", () =>
        {
            Assert(HistoryQuery.ClampMaxCount(0) == 200, "zero falls back to the default page");
            Assert(HistoryQuery.ClampMaxCount(-3) == 200, "negative falls back to the default page");
            Assert(HistoryQuery.ClampMaxCount(50) == 50, "small limits pass through");
            Assert(HistoryQuery.ClampMaxCount(5000) == HistoryQuery.MaxMaxCount, "the cap wins");
            Assert(HistoryQuery.NextMaxCount(200) == 400, "one page more");
            Assert(HistoryQuery.NextMaxCount(1800) == 2000, "the last step lands on the cap");
            Assert(HistoryQuery.NextMaxCount(2000) == 2000, "the cap does not grow");
            Assert(HistoryQuery.NextMaxCount(0) == 400, "an unset limit pages from the default");

            Assert(!new HistoryQuery().HasServerFilters, "a bare query has no server filters");
            Assert(new HistoryQuery { Author = "x" }.HasServerFilters, "author is a server filter");
            Assert(new HistoryQuery { Text = "x" }.HasServerFilters == false,
                "text alone is not a server filter");
            return Task.CompletedTask;
        });

        await Test("Commit body: multiline, trailers, separators and CRLF", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m10-body");

            await CommitWithMessageFileAsync(
                repoPath, "one.txt", "v1\n", "Subject only commit");

            var message =
                "Subject with body\r\n" +
                "\r\n" +
                "Body line one.\r\n" +
                "Separator-like text: %x1e %x1f ---- ====.\r\n" +
                "Actual" + (char)0x1e + "and" + (char)0x1f + "separators inside.\r\n" +
                "\r\n" +
                "Co-authored-by: Carol <carol@example.com>\r\n" +
                "Reviewed-by: Dan <dan@example.com>\r\n";
            await CommitWithMessageFileAsync(repoPath, "one.txt", "v2\n", message);
            await CommitFileAsync(repoPath, "two.txt", "two\n", "Third commit");

            var commits = await _git.GetCommitsAsync(repoPath, 10);
            Assert(commits.Count == 3, $"commits={commits.Count} (separator text must not spawn rows)");

            var subjectOnly = commits.First(c => c.Subject == "Subject only commit");
            AssertSame("Subject only commit", subjectOnly.Body);
            AssertSame(string.Empty, subjectOnly.BodyOnly);
            Assert(!subjectOnly.HasBody, "a subject-only commit has no body");
            AssertSame("Subject only commit", subjectOnly.FullMessage);

            var rich = commits.First(c => c.Subject == "Subject with body");
            Assert(rich.HasBody, "the rich commit should report a body");
            Assert(rich.Body.StartsWith("Subject with body\n", StringComparison.Ordinal),
                $"body should start with the subject line: {rich.Body}");
            Assert(!rich.Body.Contains('\r'), "CRLF must be normalized to LF");
            Assert(rich.Body.Contains("Separator-like text: %x1e %x1f ---- ====", StringComparison.Ordinal),
                "separator-like literal text must survive verbatim");
            Assert(rich.Body.Contains("Actual" + (char)0x1e + "and" + (char)0x1f + "separators", StringComparison.Ordinal),
                "actual separator characters in a body must not split the record");
            Assert(rich.Body.Contains("Co-authored-by: Carol <carol@example.com>", StringComparison.Ordinal),
                "trailers must survive verbatim");
            Assert(rich.Body.Contains("Reviewed-by: Dan <dan@example.com>", StringComparison.Ordinal),
                "trailers must survive verbatim");
            Assert(!rich.BodyOnly.StartsWith("Subject with body", StringComparison.Ordinal),
                "BodyOnly excludes the subject line");
            Assert(rich.BodyOnly.Contains("Body line one.", StringComparison.Ordinal),
                $"BodyOnly should carry the body text: {rich.BodyOnly}");
            AssertSame(rich.Body, rich.FullMessage);

            // An empty repository parses to nothing (covered above too, but through the old signature).
            Assert((await _git.GetCommitsAsync(repoPath, 0)).Count == 3,
                "a non-positive count still means the default page");
        });

        // ── Milestone 11: Diff polish (context expand, word wrap plumbing, image preview) ──
        await Test("Diff context: -U expansion, clamping and parser numbering", async () =>
        {
            Assert(DiffOptions.DefaultContextLines == 3, "the default context should stay 3");
            Assert(new DiffOptions().ContextLines == 3, "a bare DiffOptions should default to -U3");
            Assert(DiffOptions.ClampContextLines(-1) == 0, "negative context clamps to 0");
            Assert(DiffOptions.ClampContextLines(0) == 0, "zero context passes through");
            Assert(DiffOptions.ClampContextLines(20000) == DiffOptions.MaxContextLines,
                "oversized context clamps to the cap");

            var repoPath = NewTempRepo(baseDir, "gitcraft-m11-context");
            var lines = Enumerable.Range(1, 30).Select(i => $"line {i:D2}").ToList();
            await CommitFileAsync(repoPath, "lines.txt", string.Join("\n", lines) + "\n", "base");

            var changed = lines.ToList();
            changed[14] = "changed";
            await File.WriteAllTextAsync(
                Path.Combine(repoPath, "lines.txt"), string.Join("\n", changed) + "\n");

            var change = (await _git.GetChangesAsync(repoPath)).Single(c => c.Path == "lines.txt");
            var standard = await _git.GetChangeDiffAsync(repoPath, change, staged: false);
            var standardContext = standard.Lines.Count(l => l.Kind == DiffLineKind.Context);
            Assert(standardContext == 6, $"default -U3 context lines={standardContext}");

            var expanded = await _git.GetChangeDiffAsync(
                repoPath, change, staged: false,
                new DiffOptions { ContextLines = 10 });
            var expandedContext = expanded.Lines.Where(l => l.Kind == DiffLineKind.Context).ToList();
            Assert(expandedContext.Count == 20, $"expanded -U10 context lines={expandedContext.Count}");
            Assert(expandedContext[0].OldLineNumber == 5,
                $"first expanded context line should be old line 5, got {expandedContext[0].OldLineNumber}");
            Assert(expanded.Lines.Single(l => l.Kind == DiffLineKind.Addition).NewLineNumber == 15,
                "the changed line keeps its real new-side number under expansion");

            // An absurd value is clamped by the service, not handed to git: the whole 30-line
            // file comes back as one expanded hunk instead of an error.
            var whole = await _git.GetChangeDiffAsync(
                repoPath, change, staged: false,
                new DiffOptions { ContextLines = 20000 });
            Assert(whole.Lines.Count(l => l.Kind == DiffLineKind.Context) == 29,
                "a clamped-to-cap expansion should show the whole file as context");

            // Commit diffs expand the same way (the header toggle is not change-only).
            var commitSha = await CommitFileAsync(
                repoPath, "lines.txt", string.Join("\n", changed) + "\n", "change line 15");
            var commitExpanded = await _git.GetCommitDiffAsync(
                repoPath, commitSha, new DiffOptions { ContextLines = 10 });
            Assert(commitExpanded.Lines.Count(l => l.Kind == DiffLineKind.Context) == 20,
                "commit diffs should honour ContextLines too");

            // And per-file commit diffs (file history) share the same option plumbing.
            var history = await _git.GetFileHistoryAsync(repoPath, "lines.txt");
            var entry = history[0];
            var fileExpanded = await _git.GetFileDiffAsync(
                repoPath, entry.Sha, entry.Path, entry.OldPath, new DiffOptions { ContextLines = 10 });
            Assert(fileExpanded.Lines.Count(l => l.Kind == DiffLineKind.Context) == 20,
                "file diffs should honour ContextLines too");

            // Parser-level: -U10 output numbers lines from the hunk header, context included.
            var raw = new StringBuilder();
            raw.Append("diff --git a/f.txt b/f.txt\n--- a/f.txt\n+++ b/f.txt\n@@ -5,21 +5,21 @@\n");
            for (var i = 5; i <= 14; i++) raw.Append(' ').Append($"line {i:D2}").Append('\n');
            raw.Append("-line 15\n+changed\n");
            for (var i = 16; i <= 25; i++) raw.Append(' ').Append($"line {i:D2}").Append('\n');
            var parsed = DiffParser.Parse(raw.ToString());
            var parsedContext = parsed.Lines.Where(l => l.Kind == DiffLineKind.Context).ToList();
            Assert(parsedContext.Count == 20 && parsedContext[0].OldLineNumber == 5,
                $"parser -U10 numbering: context={parsedContext.Count}, first={parsedContext[0].OldLineNumber}");
            Assert(parsed.Lines.Single(l => l.Kind == DiffLineKind.Addition).NewLineNumber == 15,
                "parser should keep the real new-side number under -U10");
        });

        await Test("Image parser: magic-byte formats and dimensions", () =>
        {
            var png = CreatePngBytes(800, 600);
            AssertSame("PNG", DiffImageParser.DetectFormat(png));
            var (pngW, pngH) = DiffImageParser.ReadDimensions(png, "PNG");
            Assert(pngW == 800 && pngH == 600, $"png dims={pngW}x{pngH}");

            var jpeg = CreateJpegBytes(1024, 768);
            AssertSame("JPEG", DiffImageParser.DetectFormat(jpeg));
            var (jpegW, jpegH) = DiffImageParser.ReadDimensions(jpeg, "JPEG");
            Assert(jpegW == 1024 && jpegH == 768, $"jpeg dims={jpegW}x{jpegH}");

            var gif = CreateGifBytes(320, 200);
            AssertSame("GIF", DiffImageParser.DetectFormat(gif));
            var (gifW, gifH) = DiffImageParser.ReadDimensions(gif, "GIF");
            Assert(gifW == 320 && gifH == 200, $"gif dims={gifW}x{gifH}");

            // The extension/signature text means nothing without the magic bytes.
            AssertSame("Unknown", DiffImageParser.DetectFormat(
                Encoding.ASCII.GetBytes("PNG is just text here\n")));
            AssertSame("Unknown", DiffImageParser.DetectFormat(ReadOnlySpan<byte>.Empty));
            AssertSame("Unknown", DiffImageParser.DetectFormat(new byte[] { 0x89, 0x50 }));

            var side = DiffImageParser.CreateSide(png);
            Assert(side.IsImage && side.HasDimensions, "a created PNG side should be a dimensioned image");
            AssertSame("800 × 600", side.DimensionsText);
            Assert(side.Caption.StartsWith("PNG · 800 × 600", StringComparison.Ordinal),
                $"caption={side.Caption}");
            return Task.CompletedTask;
        });

        await Test("Image pair: commit before/after, new, deleted, staged and working tree", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m11-images");
            var v1 = CreatePngBytes(10, 10, fill: 0x11);
            var v2 = CreatePngBytes(10, 10, fill: 0x22);
            var sha1 = await CommitBinaryFileAsync(repoPath, "logo.png", v1, "add logo");
            var sha2 = await CommitBinaryFileAsync(repoPath, "logo.png", v2, "update logo");

            var pair = await _git.GetImagePairAsync(repoPath, "logo.png", sha2 + "^1", sha2);
            Assert(pair is not null && pair.HasImage, "a changed image should produce a preview pair");
            Assert(pair!.Before!.IsImage && pair.After!.IsImage, "both sides should decode as images");
            AssertSame("PNG", pair.Before.Format);
            Assert(pair.Before.Width == 10 && pair.After!.Height == 10, "side dimensions should round-trip");
            Assert(pair.Before.Bytes.SequenceEqual(v1), "before bytes should be the parent blob verbatim");
            Assert(pair.After!.Bytes.SequenceEqual(v2), "after bytes should be the commit blob verbatim");

            // Root commit: the parent side legitimately does not exist.
            var born = await _git.GetImagePairAsync(repoPath, "logo.png", sha1 + "^1", sha1);
            Assert(born is not null && born.Before is null && born.After?.IsImage == true,
                "a new image should have no before side");

            // Deleted image: the after side is the missing one.
            RunGit(repoPath, "rm", "-q", "logo.png");
            RunGit(repoPath, "commit", "-m", "delete logo");
            var sha3 = RunGit(repoPath, "rev-parse", "HEAD").Trim();
            var deleted = await _git.GetImagePairAsync(repoPath, "logo.png", sha3 + "^1", sha3);
            Assert(deleted is not null && deleted.Before?.IsImage == true && deleted.After is null,
                "a deleted image should have no after side");

            // Working tree (afterRev null) and staged (afterRev ":") read the uncommitted sides.
            var v3 = CreatePngBytes(12, 8, fill: 0x33);
            await File.WriteAllBytesAsync(Path.Combine(repoPath, "logo.png"), v3);
            var working = await _git.GetImagePairAsync(repoPath, "logo.png", null, null);
            Assert(working is not null && working.Before is null && working.After?.IsImage == true,
                "a working-tree image should preview with no before side");
            Assert(working!.After!.Bytes.SequenceEqual(v3), "working bytes should match the file on disk");

            await _git.StageAsync(repoPath, new[] { "logo.png" });
            var staged = await _git.GetImagePairAsync(repoPath, "logo.png", "HEAD", ":");
            Assert(staged is not null && staged.After?.IsImage == true
                && staged.After.Bytes.SequenceEqual(v3),
                "the ':' rev should read the staged blob");
            Assert(staged!.Before is null, "HEAD has no logo.png after the deletion commit");

            // A rename keeps the old name available for the before side.
            RunGit(repoPath, "commit", "-m", "stage logo v3");
            RunGit(repoPath, "mv", "logo.png", "brand.png");
            var v4 = CreatePngBytes(12, 8, fill: 0x44);
            await File.WriteAllBytesAsync(Path.Combine(repoPath, "brand.png"), v4);
            RunGit(repoPath, "add", "--", "brand.png");
            RunGit(repoPath, "commit", "-m", "rename and update logo");
            var sha5 = RunGit(repoPath, "rev-parse", "HEAD").Trim();
            var renamed = await _git.GetImagePairAsync(
                repoPath, "brand.png", sha5 + "^1", sha5, beforePath: "logo.png");
            Assert(renamed is not null && renamed.Before?.IsImage == true
                && renamed.Before.Bytes.SequenceEqual(v3)
                && renamed.After!.Bytes.SequenceEqual(v4),
                "beforePath should resolve the pre-rename blob");
        });

        await Test("Image pair: non-image binary, oversized payloads and invalid inputs", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m11-binary");
            var exeBytes = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 }
                .Concat(Enumerable.Range(0, 64).Select(i => (byte)i)).ToArray();
            var sha = await CommitBinaryFileAsync(repoPath, "tool.exe", exeBytes, "add tool");

            var binary = await _git.GetImagePairAsync(repoPath, "tool.exe", sha + "^1", sha);
            Assert(binary is not null && !binary.HasImage, "an exe is binary preview info, not an image");
            Assert(binary!.After is not null && !binary.After.IsImage, "the exe side should not claim to be an image");
            AssertSame("Unknown", binary.After!.Format);
            Assert(binary.After!.SizeBytes == exeBytes.Length, $"exe size={binary.After.SizeBytes}");
            Assert(binary.BinarySummary.Contains("Binary file", StringComparison.Ordinal),
                $"summary={binary.BinarySummary}");

            // A .png name does not make text an image: magic bytes decide.
            var fakeSha = await CommitFileAsync(repoPath, "fake.png", "hello, not a png\n", "add fake");
            var fake = await _git.GetImagePairAsync(repoPath, "fake.png", fakeSha + "^1", fakeSha);
            Assert(fake is not null && !fake.HasImage && fake.After!.Format == "Unknown",
                "a text file named .png must stay Unknown");

            // Oversized working-tree payload: flagged with its real size, bytes never loaded.
            var bigPath = Path.Combine(repoPath, "big.bin");
            using (var stream = new FileStream(bigPath, FileMode.Create, FileAccess.Write))
            {
                stream.SetLength(21 * 1024 * 1024);
            }

            var oversized = await _git.GetImagePairAsync(repoPath, "big.bin", null, null);
            Assert(oversized is not null, "an oversized file should still produce preview info");
            Assert(oversized!.After is { IsTooLarge: true }, "the oversized side should be flagged too large");
            Assert(oversized.After!.SizeBytes == 21L * 1024 * 1024,
                $"real size should be reported, got {oversized.After.SizeBytes}");
            Assert(oversized.After.Bytes.Length == 0, "oversized bytes must not be loaded");
            Assert(oversized.Message is not null && oversized.Message.Contains("20 MB", StringComparison.Ordinal),
                $"message={oversized.Message}");

            // Invalid paths and revisions are refused before anything reaches git.
            Assert(await _git.GetImagePairAsync(repoPath, "../outside.png", null, null) is null,
                "an escaping path must be rejected");
            Assert(await _git.GetImagePairAsync(repoPath, ".git/config", null, null) is null,
                "a .git path must be rejected");
            Assert(await _git.GetImagePairAsync(repoPath, "tool.exe", "--evil", sha) is null,
                "a leading-dash revision must be rejected");
            Assert(await _git.GetImagePairAsync(repoPath, "tool.exe", "zzzz", sha) is null,
                "a non-hex revision must be rejected");
            Assert(await _git.GetImagePairAsync(repoPath, "tool.exe", ":", sha) is null,
                "the index sentinel is after-side only");
            Assert(await _git.GetImagePairAsync(repoPath, "tool.exe", sha, "HEAD:tool.exe") is null,
                "a rev:path spec must never be accepted as a revision");
            Assert(await _git.GetImagePairAsync(repoPath, "missing.png", "HEAD", "HEAD") is null,
                "a file missing on both sides produces no pair");
        });

        await Test("Merge modes: squash stages without committing, no-commit stages, plain merge commits", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m12-merge-modes");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
            var baseSha = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            RunGit(repoPath, "checkout", "-b", "feature");
            var featureSha = await CommitFileAsync(repoPath, "feature.txt", "feature\n", "feature work");
            RunGit(repoPath, "checkout", "main");

            // Squash: changes land staged, HEAD does not move, no merge is left in progress.
            var squashed = await _git.MergeBranchAsync(
                repoPath, "feature", new MergeOptions { Mode = MergeMode.Squash });
            Assert(squashed.Success, squashed.Message);
            Assert(squashed.Message.Contains("index", StringComparison.OrdinalIgnoreCase)
                   && squashed.Message.Contains("Changes", StringComparison.Ordinal),
                $"squash should say the result is staged for the composer: {squashed.Message}");
            var info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame(baseSha, info.HeadSha);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            var changes = await _git.GetChangesAsync(repoPath);
            Assert(changes.Any(c => c.Path == "feature.txt" && c.IsStaged),
                "squash should leave the merged file staged");

            // Discard the squashed index/worktree result. A --no-commit merge of a
            // fast-forwardable branch fast-forwards instead (nothing to stage or commit).
            RunGit(repoPath, "reset", "--hard", "HEAD");

            var fastForward = await _git.MergeBranchAsync(
                repoPath, "feature", new MergeOptions { Mode = MergeMode.NoCommit });
            Assert(fastForward.Success, fastForward.Message);
            Assert(fastForward.Message.Contains("fast-forward", StringComparison.OrdinalIgnoreCase),
                $"a fast-forwarded no-commit merge should say so: {fastForward.Message}");
            info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame(featureSha, info.HeadSha);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0,
                "a fast-forward leaves a clean tree");

            // Diverge main so the merge is a real one: now --no-commit stages the result
            // and leaves the merge resumable from the banner.
            RunGit(repoPath, "reset", "--hard", baseSha);
            var mainSha = await CommitFileAsync(repoPath, "main.txt", "main\n", "main work");

            var noCommit = await _git.MergeBranchAsync(
                repoPath, "feature", new MergeOptions { Mode = MergeMode.NoCommit });
            Assert(noCommit.Success, noCommit.Message);
            Assert(noCommit.Message.Contains("without committing", StringComparison.OrdinalIgnoreCase),
                $"no-commit message should say nothing was committed: {noCommit.Message}");
            info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame(mainSha, info.HeadSha);
            Assert(info.Operation == RepositoryOperation.Merge,
                $"no-commit merge stays resumable, operation={info.Operation}");
            Assert((await _git.GetChangesAsync(repoPath)).Any(c => c.Path == "feature.txt" && c.IsStaged),
                "no-commit merge should leave the result staged");

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);

            // Null options delegate to the plain merge; a leading-dash branch never reaches git.
            var plain = await _git.MergeBranchAsync(repoPath, "feature", null);
            Assert(plain.Success, plain.Message);
            Assert((await _git.GetRepositoryInfoAsync(repoPath)).HeadSha != mainSha,
                "plain merge should move HEAD");
            Assert(!(await _git.MergeBranchAsync(
                    repoPath, "-evil", new MergeOptions { Mode = MergeMode.Squash })).Success,
                "a leading-dash branch name should fail friendly");
            Assert(!(await _git.MergeBranchAsync(repoPath, "  ")).Success,
                "an empty branch name should fail friendly");
        });

        await Test("Merge modes: conflicts (no-commit uses the banner, squash does not)", async () =>
        {
            var (repoPath, _, _) = await NewConflictRepoAsync(baseDir, "gitcraft-m12-merge-conflicts");

            var noCommit = await _git.MergeBranchAsync(
                repoPath, "feature", new MergeOptions { Mode = MergeMode.NoCommit });
            Assert(!noCommit.Success, "no-commit merge should conflict");
            Assert(noCommit.Message.Contains("Continue", StringComparison.Ordinal),
                $"no-commit conflict should point at the banner: {noCommit.Message}");
            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Merge, $"operation={info.Operation}");
            Assert(info.HasOperationInProgress && info.ConflictedFileCount == 1,
                $"conflicts={info.ConflictedFileCount}");
            Assert((await _git.AbortOperationAsync(repoPath)).Success, "abort should clean up");

            // A squash stops without MERGE_HEAD, so there is no banner to continue from:
            // the message must tell the user to resolve and commit (or discard) instead.
            var squash = await _git.MergeBranchAsync(
                repoPath, "feature", new MergeOptions { Mode = MergeMode.Squash });
            Assert(!squash.Success, "squash merge should conflict");
            Assert(squash.Message.Contains("commit the result", StringComparison.Ordinal),
                $"squash conflict should explain the manual finish: {squash.Message}");
            Assert(!squash.Message.Contains("banner", StringComparison.OrdinalIgnoreCase),
                $"squash conflict must not promise a banner: {squash.Message}");
            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None,
                $"squash leaves no operation in progress, operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");
            RunGit(repoPath, "reset", "--hard", "HEAD");
            Assert((await _git.GetChangesAsync(repoPath)).Count == 0, "reset should clean the tree");
        });

        await Test("Rebase branch onto: clean rebase moves the source and leaves it checked out", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m12-rebase-onto");
            await CommitFileAsync(repoPath, "shared.txt", "base\n", "base");

            RunGit(repoPath, "checkout", "-b", "feature");
            var featureSha = await CommitFileAsync(repoPath, "feature.txt", "feature\n", "feature work");
            RunGit(repoPath, "checkout", "main");
            var mainSha = await CommitFileAsync(repoPath, "main.txt", "main\n", "main work");

            var result = await _git.RebaseBranchOntoAsync(repoPath, "feature", "main");
            Assert(result.Success, result.Message);
            Assert(result.Message.Contains("now checked out", StringComparison.Ordinal),
                $"rebase should name the branch left checked out: {result.Message}");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("feature", info.CurrentBranch);
            Assert(info.HeadSha != featureSha, "rebase should rewrite the feature commit");

            var commits = await _git.GetCommitsAsync(repoPath, 3);
            AssertSame("feature work", commits[0].Subject);
            Assert(commits[0].Parents.Contains(mainSha), "rebased commit should sit on main");

            // The source cannot be rebased onto itself, and dashed names never reach git.
            Assert(!(await _git.RebaseBranchOntoAsync(repoPath, "feature", "feature")).Success,
                "rebasing a branch onto itself should fail friendly");
            Assert(!(await _git.RebaseBranchOntoAsync(repoPath, "-evil", "main")).Success,
                "a leading-dash source should fail friendly");
            Assert(!(await _git.RebaseBranchOntoAsync(repoPath, "feature", "-evil")).Success,
                "a leading-dash target should fail friendly");
        });

        await Test("Rebase branch onto: conflict stops on the source branch for the banner", async () =>
        {
            var (repoPath, featureSha, _) = await NewConflictRepoAsync(baseDir, "gitcraft-m12-rebase-conflict");

            var result = await _git.RebaseBranchOntoAsync(repoPath, "feature", "main");
            Assert(!result.Success, "conflicting rebase should fail");
            Assert(result.Message.Contains("'feature' remains checked out", StringComparison.Ordinal),
                $"conflict message should name the checked-out branch: {result.Message}");
            Assert(result.Message.Contains("banner", StringComparison.OrdinalIgnoreCase),
                $"conflict message should point at the banner: {result.Message}");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            // Mid-rebase HEAD is detached at the commit being replayed; the feature ref
            // itself only moves when the rebase finishes (or abort puts HEAD back on it).
            Assert(info.IsDetached, "a stopped rebase sits on a detached HEAD");
            Assert(info.Operation == RepositoryOperation.Rebase, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);
            info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("feature", info.CurrentBranch);
            AssertSame(featureSha, info.HeadSha);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
        });

        await Test("Branch hygiene: merged flags and per-branch ahead/behind", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m12-hygiene");
            var barePath = Path.Combine(baseDir, "gitcraft-m12-remote.git");
            if (Directory.Exists(barePath)) Directory.Delete(barePath, true);
            RunGit(baseDir, "init", "--bare", barePath);
            RunGit(repoPath, "remote", "add", "origin", barePath);

            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
            RunGit(repoPath, "push", "-u", "origin", "main");

            // merged-feat fast-forwards into main; unmerged-feat keeps a commit main lacks.
            RunGit(repoPath, "checkout", "-b", "merged-feat");
            await CommitFileAsync(repoPath, "merged.txt", "merged\n", "merged work");
            RunGit(repoPath, "checkout", "main");
            Assert((await _git.MergeBranchAsync(repoPath, "merged-feat")).Success, "setup merge failed");
            RunGit(repoPath, "push", "origin", "main");

            RunGit(repoPath, "checkout", "-b", "unmerged-feat");
            await CommitFileAsync(repoPath, "unmerged.txt", "unmerged\n", "unmerged work");
            RunGit(repoPath, "checkout", "main");

            // tracking diverges from its upstream by one commit on each side.
            RunGit(repoPath, "checkout", "-b", "tracking");
            await CommitFileAsync(repoPath, "track1.txt", "one\n", "track one");
            RunGit(repoPath, "push", "-u", "origin", "tracking");
            await CommitFileAsync(repoPath, "track2.txt", "two\n", "track two");
            RunGit(repoPath, "push", "origin", "tracking");
            RunGit(repoPath, "reset", "--hard", "HEAD~1");
            await CommitFileAsync(repoPath, "track3.txt", "three\n", "track three divergent");
            RunGit(repoPath, "checkout", "main");

            var branches = await _git.GetBranchesAsync(repoPath);

            var merged = branches.Single(b => b.Name == "merged-feat" && !b.IsRemote);
            Assert(merged.IsMergedIntoCurrent, "merged-feat should be flagged merged");
            Assert(merged.ShowMergedPill, "merged-feat should show the merged pill");

            var unmerged = branches.Single(b => b.Name == "unmerged-feat" && !b.IsRemote);
            Assert(!unmerged.IsMergedIntoCurrent, "unmerged-feat must not be flagged merged");
            Assert(!unmerged.ShowMergedPill, "unmerged-feat must not show the pill");
            Assert(!unmerged.HasAheadBehind, "a branch without upstream has no sync counts");

            var main = branches.Single(b => b.Name == "main" && !b.IsRemote);
            Assert(main.IsMergedIntoCurrent, "the current branch is trivially merged into HEAD");
            Assert(!main.ShowMergedPill, "the current branch never shows the pill");
            Assert(main.Ahead == 0 && main.Behind == 0,
                $"main is in sync with origin/main, ahead={main.Ahead} behind={main.Behind}");

            var tracking = branches.Single(b => b.Name == "tracking" && !b.IsRemote);
            Assert(tracking.Ahead == 1 && tracking.Behind == 1,
                $"tracking should be 1/1 against its upstream, ahead={tracking.Ahead} behind={tracking.Behind}");
            AssertSame("↑1 ↓1", tracking.AheadBehindText);
            Assert(tracking.HasAheadBehind, "tracking should report sync counts");

            var remoteTracking = branches.Single(b => b.Name == "origin/tracking");
            Assert(!remoteTracking.IsMergedIntoCurrent,
                "merged flags are computed for local branches only");
            Assert(remoteTracking.Ahead == 0 && remoteTracking.Behind == 0,
                "remote branches carry no per-branch sync counts");
        });

        await Test("Delete merged branches: sweep keeps current, default, unmerged and worktree branches", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m12-delete-merged");
            var baseSha = await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            // merged-a lands on main by fast-forward; merged-b stays behind at the base commit.
            RunGit(repoPath, "checkout", "-b", "merged-a");
            await CommitFileAsync(repoPath, "a.txt", "a\n", "a work");
            RunGit(repoPath, "checkout", "main");
            Assert((await _git.MergeBranchAsync(repoPath, "merged-a")).Success, "setup merge failed");
            RunGit(repoPath, "branch", "merged-b", baseSha);

            // work becomes the current branch on top of main, so main is merged into it
            // (but it is the default branch and must survive anyway).
            RunGit(repoPath, "checkout", "-b", "work");
            await CommitFileAsync(repoPath, "work.txt", "work\n", "work work");

            // unmerged has a commit work does not contain.
            RunGit(repoPath, "checkout", "-b", "unmerged", baseSha);
            await CommitFileAsync(repoPath, "u.txt", "u\n", "unmerged work");
            RunGit(repoPath, "checkout", "work");

            // merged-a is checked out in a linked worktree, so the sweep must skip it silently.
            var worktreePath = Path.Combine(baseDir, "gitcraft-m12-linked-worktree");
            if (Directory.Exists(worktreePath)) Directory.Delete(worktreePath, true);
            RunGit(repoPath, "worktree", "add", worktreePath, "merged-a");

            try
            {
                var result = await _git.DeleteMergedBranchesAsync(repoPath);
                Assert(result.Success, result.Message);
                Assert(result.Message.Contains("merged-b", StringComparison.Ordinal),
                    $"the sweep message should name what it deleted: {result.Message}");
                Assert(!result.Message.Contains("Could not delete", StringComparison.Ordinal),
                    $"a clean sweep reports no per-branch failures: {result.Message}");

                var names = (await _git.GetBranchesAsync(repoPath))
                    .Where(b => !b.IsRemote)
                    .Select(b => b.Name)
                    .ToList();
                Assert(!names.Contains("merged-b"), "merged-b should be deleted");
                Assert(names.Contains("main"), "the default branch must survive");
                Assert(names.Contains("work"), "the current branch must survive");
                Assert(names.Contains("unmerged"), "an unmerged branch must survive");
                Assert(names.Contains("merged-a"), "a worktree branch must survive");

                // Nothing deletable remains (merged-a is protected by its worktree).
                var second = await _git.DeleteMergedBranchesAsync(repoPath);
                Assert(second.Success, second.Message);
                Assert(second.Message.Contains("No merged branches", StringComparison.Ordinal),
                    $"second sweep should be a no-op: {second.Message}");

                Assert(!(await _git.DeleteMergedBranchesAsync(
                        Path.Combine(baseDir, "gitcraft-m12-does-not-exist"))).Success,
                    "a missing folder should fail friendly");
            }
            finally
            {
                RunGit(repoPath, "worktree", "remove", "--force", worktreePath);
            }
        });

        await Test("Worktrees: porcelain parsing", () =>
        {
            var output = string.Join("\r\n", new[]
            {
                "worktree C:/repos/GitCraft",
                $"HEAD {new string('1', 40)}",
                "branch refs/heads/main",
                "",
                "worktree C:/repos/GitCraft feature",
                $"HEAD {new string('2', 40)}",
                "branch refs/heads/feature/login",
                "locked in use by build",
                "",
                "worktree C:/repos/old location",
                $"HEAD {new string('3', 40)}",
                "detached",
                "prunable gitdir file points to non-existent location",
                ""
            });

            var list = WorktreeParser.Parse(output);
            Assert(list.Count == 3, $"count={list.Count}");

            var main = list[0];
            Assert(main.IsMain, "the first record is the main worktree");
            AssertSame("main", main.Branch);
            AssertSame("1111111", main.ShortSha);
            AssertSame("GitCraft", main.FolderName);
            Assert(main.CanOpen && !main.CanRemove, "the main worktree opens but cannot be removed");

            var feature = list[1];
            Assert(!feature.IsMain);
            AssertSame("feature/login", feature.Branch);
            AssertSame("GitCraft feature", feature.FolderName);
            Assert(feature.IsLocked, "locked flag should parse");
            AssertSame("in use by build", feature.LockReason);
            Assert(feature.CanOpen && feature.CanRemove, "a linked worktree opens and removes");

            var stale = list[2];
            Assert(stale.IsDetached, "detached flag should parse");
            Assert(stale.Branch is null, "a detached worktree has no branch");
            AssertSame("(detached HEAD)", stale.BranchDisplay);
            Assert(stale.IsPrunable, "prunable flag should parse");
            Assert(stale.PruneReason?.Contains("non-existent", StringComparison.Ordinal) == true,
                $"prune reason should carry git's text: {stale.PruneReason}");
            AssertSame("old location", stale.FolderName);
            Assert(!stale.CanOpen && !stale.CanRemove, "a prunable worktree can only be pruned");

            var bare = WorktreeParser.Parse(
                "worktree C:/repos/GitCraft.git\nbare\n\n"
                + "worktree C:/repos/linked\n"
                + $"HEAD {new string('4', 40)}\n"
                + "branch refs/heads/topic\n");
            Assert(bare.Count == 2 && bare[0].IsBare && bare[0].IsMain, "bare main entry should parse");
            Assert(bare[0].HeadSha is null && bare[0].Branch is null, "bare entries carry no HEAD/branch");
            AssertSame("(bare)", bare[0].BranchDisplay);
            Assert(!bare[0].CanOpen, "a bare entry cannot be opened");
            AssertSame("topic", bare[1].Branch);

            Assert(WorktreeParser.Parse("").Count == 0, "empty output parses to no worktrees");
            return Task.CompletedTask;
        });

        await Test("Worktrees: add on a new branch, commit there, remove clean", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m14-add");
            var linkedPath = Path.Combine(baseDir, "gitcraft-m14-add-linked");
            if (Directory.Exists(linkedPath)) Directory.Delete(linkedPath, true);
            try
            {
                var mainHead = await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

                var add = await _git.AddWorktreeAsync(repoPath, linkedPath, "wt-feature", createBranch: true);
                Assert(add.Success, add.Message);
                Assert(Directory.Exists(linkedPath), "the linked folder should exist");

                var list = await _git.GetWorktreesAsync(repoPath);
                Assert(list.Count == 2, $"worktrees={list.Count}");
                var main = list.Single(w => w.IsMain);
                AssertSame("main", main.Branch);
                var linked = list.Single(w => !w.IsMain);
                AssertSame("wt-feature", linked.Branch);
                Assert(SameFolder(linked.Path, linkedPath), $"linked path={linked.Path}");
                AssertSame(mainHead, linked.HeadSha);

                // Work lands in the linked folder only; the main tree and HEAD stay put.
                var linkedHead = await CommitFileAsync(linkedPath, "linked-only.txt", "linked\n", "linked work");
                Assert(File.Exists(Path.Combine(linkedPath, "linked-only.txt")));
                Assert(!File.Exists(Path.Combine(repoPath, "linked-only.txt")),
                    "the main tree must stay untouched");
                AssertSame(mainHead, RunGit(repoPath, "rev-parse", "HEAD").Trim());

                var fromLinked = await _git.GetWorktreesAsync(linkedPath);
                Assert(fromLinked.Count == 2, "the list is the same from inside the linked tree");
                AssertSame(linkedHead, fromLinked.Single(w => !w.IsMain).HeadSha);

                var remove = await _git.RemoveWorktreeAsync(repoPath, linkedPath);
                Assert(remove.Success, remove.Message);
                Assert(!Directory.Exists(linkedPath), "the linked folder should be gone");
                var remaining = await _git.GetWorktreesAsync(repoPath);
                Assert(remaining.Count == 1 && remaining[0].IsMain, "only the main worktree remains");
            }
            finally
            {
                try { RunGit(repoPath, "worktree", "remove", "--force", "--force", linkedPath); }
                catch { /* already gone */ }

                if (Directory.Exists(linkedPath)) Directory.Delete(linkedPath, true);
            }
        });

        await Test("Worktrees: dirty and locked removals refuse, force removes", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m14-dirty");
            var linkedPath = Path.Combine(baseDir, "gitcraft-m14-dirty-linked");
            var lockedPath = Path.Combine(baseDir, "gitcraft-m14-locked-linked");
            foreach (var path in new[] { linkedPath, lockedPath })
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }

            try
            {
                await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
                var add = await _git.AddWorktreeAsync(repoPath, linkedPath, "wt-dirty", createBranch: true);
                Assert(add.Success, add.Message);

                // A modified tracked file blocks removal; the refusal must say force is the way.
                await File.WriteAllTextAsync(Path.Combine(linkedPath, "file.txt"), "dirty\n");
                var refused = await _git.RemoveWorktreeAsync(repoPath, linkedPath);
                Assert(!refused.Success, "a dirty worktree must refuse removal");
                Assert(refused.Message.Contains("force", StringComparison.OrdinalIgnoreCase),
                    $"the refusal should mention force: {refused.Message}");
                Assert(Directory.Exists(linkedPath), "nothing should be removed on refusal");

                // An untracked file blocks it too, even with a clean tracked tree.
                await CommitFileAsync(linkedPath, "file.txt", "committed\n", "dirty work");
                await File.WriteAllTextAsync(Path.Combine(linkedPath, "untracked.txt"), "u\n");
                Assert(!(await _git.RemoveWorktreeAsync(repoPath, linkedPath)).Success,
                    "an untracked file must refuse removal");
                Assert(Directory.Exists(linkedPath));

                var forced = await _git.RemoveWorktreeAsync(repoPath, linkedPath, force: true);
                Assert(forced.Success, forced.Message);
                Assert(!Directory.Exists(linkedPath));

                // A locked worktree refuses without force and needs git's double force with it.
                var addLocked = await _git.AddWorktreeAsync(repoPath, lockedPath, "wt-locked", createBranch: true);
                Assert(addLocked.Success, addLocked.Message);
                RunGit(repoPath, "worktree", "lock", "--reason", "in use by build", lockedPath);

                var locked = (await _git.GetWorktreesAsync(repoPath))
                    .Single(w => SameFolder(w.Path, lockedPath));
                Assert(locked.IsLocked, "the lock should be listed");
                AssertSame("in use by build", locked.LockReason);

                var lockedRefused = await _git.RemoveWorktreeAsync(repoPath, lockedPath);
                Assert(!lockedRefused.Success, "a locked worktree must refuse removal");
                Assert(lockedRefused.Message.Contains("locked", StringComparison.OrdinalIgnoreCase),
                    $"the refusal should mention the lock: {lockedRefused.Message}");

                var lockedForced = await _git.RemoveWorktreeAsync(repoPath, lockedPath, force: true);
                Assert(lockedForced.Success, lockedForced.Message);
                Assert(!Directory.Exists(lockedPath));
            }
            finally
            {
                foreach (var path in new[] { linkedPath, lockedPath })
                {
                    try { RunGit(repoPath, "worktree", "remove", "--force", "--force", path); }
                    catch { /* already gone */ }

                    if (Directory.Exists(path)) Directory.Delete(path, true);
                }
            }
        });

        await Test("Worktrees: invalid adds and removals fail friendly", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m14-invalid");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            var insidePath = Path.Combine(repoPath, "inner-wt");
            var outsidePath = Path.Combine(baseDir, "gitcraft-m14-invalid-linked");
            if (Directory.Exists(outsidePath)) Directory.Delete(outsidePath, true);

            var inside = await _git.AddWorktreeAsync(repoPath, insidePath, "wt-x", createBranch: true);
            Assert(!inside.Success, "a folder inside the repository must be refused");
            Assert(!Directory.Exists(insidePath), "nothing should be created inside the repo");

            Assert(!(await _git.AddWorktreeAsync(repoPath, "relative-wt", "wt-x", true)).Success,
                "a relative folder must be refused");
            Assert(!(await _git.AddWorktreeAsync(repoPath, outsidePath, "wt-x", true, "-bad-start")).Success,
                "an option-like start point must be refused");

            // main is already checked out in the main worktree.
            var checkedOut = await _git.AddWorktreeAsync(repoPath, outsidePath, "main", createBranch: false);
            Assert(!checkedOut.Success, "checking out main twice must fail");
            Assert(checkedOut.Message.Contains("only one worktree", StringComparison.Ordinal),
                $"the refusal should explain git's one-worktree rule: {checkedOut.Message}");

            var duplicate = await _git.AddWorktreeAsync(repoPath, outsidePath, "main", createBranch: true);
            Assert(!duplicate.Success, "creating an existing branch must fail");
            Assert(duplicate.Message.Contains("already exists", StringComparison.Ordinal),
                $"the refusal should name the duplicate: {duplicate.Message}");

            Assert(!(await _git.AddWorktreeAsync(repoPath, outsidePath, "-bad", true)).Success,
                "an option-like branch name must be refused");
            Assert(!(await _git.AddWorktreeAsync(repoPath, outsidePath, "bad..name", true)).Success,
                "an invalid branch name must be refused");
            Assert(!(await _git.AddWorktreeAsync(repoPath, outsidePath, "no-such-branch", false)).Success,
                "an unknown existing branch must be refused");
            Assert(!Directory.Exists(outsidePath), "failed adds create no folder");

            Assert(!(await _git.AddWorktreeAsync(
                    Path.Combine(baseDir, "gitcraft-m14-does-not-exist"), outsidePath, "wt-x", true)).Success,
                "a missing repository folder must fail friendly");
            Assert((await _git.GetWorktreesAsync(Path.Combine(baseDir, "gitcraft-m14-does-not-exist"))).Count == 0,
                "listing a missing folder yields no worktrees");

            Assert(!(await _git.RemoveWorktreeAsync(repoPath, repoPath)).Success,
                "the main worktree cannot be removed");
            Assert(!(await _git.RemoveWorktreeAsync(
                    repoPath, Path.Combine(baseDir, "gitcraft-m14-not-a-wt"))).Success,
                "an unknown folder cannot be removed");
            Assert(!(await _git.PruneWorktreesAsync(
                    Path.Combine(baseDir, "gitcraft-m14-does-not-exist"))).Success,
                "pruning a missing folder must fail friendly");

            if (Directory.Exists(outsidePath)) Directory.Delete(outsidePath, true);
        });

        await Test("Worktrees: prunable registration is listed and pruned", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m14-prune");
            var linkedPath = Path.Combine(baseDir, "gitcraft-m14-prune-linked");
            if (Directory.Exists(linkedPath)) Directory.Delete(linkedPath, true);
            try
            {
                await CommitFileAsync(repoPath, "file.txt", "base\n", "base");
                RunGit(repoPath, "branch", "prune-feat");
                var add = await _git.AddWorktreeAsync(repoPath, linkedPath, "prune-feat", createBranch: false);
                Assert(add.Success, add.Message);

                Directory.Delete(linkedPath, true);

                var stale = (await _git.GetWorktreesAsync(repoPath))
                    .Single(w => SameFolder(w.Path, linkedPath));
                Assert(stale.IsPrunable, "a deleted folder should list as prunable");
                Assert(!stale.CanOpen && !stale.CanRemove, "a prunable entry is prune-only");

                var prune = await _git.PruneWorktreesAsync(repoPath);
                Assert(prune.Success, prune.Message);
                Assert(prune.Message.Contains("Pruned 1", StringComparison.Ordinal),
                    $"prune should count what it cleared: {prune.Message}");
                Assert((await _git.GetWorktreesAsync(repoPath)).Count == 1,
                    "the stale registration should be gone");

                var again = await _git.PruneWorktreesAsync(repoPath);
                Assert(again.Success, again.Message);
                Assert(again.Message.Contains("No stale", StringComparison.Ordinal),
                    $"a second prune is a no-op: {again.Message}");
            }
            finally
            {
                try { RunGit(repoPath, "worktree", "remove", "--force", "--force", linkedPath); }
                catch { /* already gone */ }

                try { RunGit(repoPath, "worktree", "prune"); }
                catch { /* best effort */ }

                if (Directory.Exists(linkedPath)) Directory.Delete(linkedPath, true);
            }
        });

        await Test("Interactive rebase plan: chronological entries, published count and guards", async () =>
        {
            var (repoPath, baseSha, shas) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-plan");

            var plan = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(plan.Error is null, $"plan should load: {plan.Error}");
            Assert(plan.CanRebase, "plan should be runnable");
            AssertSame("main", plan.BranchName);
            AssertSame(baseSha, plan.BaseSha);
            Assert(plan.Entries.Count == 4, $"entries={plan.Entries.Count}");
            AssertSame("Commit A", plan.Entries[0].Subject);
            AssertSame("Commit B", plan.Entries[1].Subject);
            AssertSame("Commit C", plan.Entries[2].Subject);
            AssertSame("Commit D", plan.Entries[3].Subject);
            Assert(plan.Entries.All(e => e.Action == RebaseAction.Pick), "plan rows should start as Pick");
            Assert(plan.Entries[0].Sha == shas[0] && plan.Entries[3].Sha == shas[3],
                "plan rows should carry the full commit ids in todo order");
            Assert(plan.Entries[1].OriginalMessage.Contains("Commit B", StringComparison.Ordinal),
                "plan rows should carry the original message for reword prefill");
            Assert(plan.Upstream is null && plan.PublishedCommitCount == 0,
                "a repo without upstream publishes nothing");
            Assert(plan.PublishedWarningText.Length == 0, "no warning without an upstream");

            var headSha = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            var empty = await _git.GetRebasePlanAsync(repoPath, headSha);
            Assert(empty.Error?.Contains("no commits after", StringComparison.Ordinal) == true,
                $"empty range should be refused: {empty.Error}");

            var invalid = await _git.GetRebasePlanAsync(repoPath, "-evil");
            Assert(invalid.Error?.Contains("not valid", StringComparison.Ordinal) == true,
                $"a dashed base should be refused: {invalid.Error}");

            // A commit on a side branch is not an ancestor of HEAD.
            RunGit(repoPath, "checkout", "-b", "side", baseSha);
            var sideSha = await CommitFileAsync(repoPath, "side.txt", "side\n", "side commit");
            RunGit(repoPath, "checkout", "main");
            var nonAncestor = await _git.GetRebasePlanAsync(repoPath, sideSha);
            Assert(nonAncestor.Error?.Contains("not an ancestor", StringComparison.Ordinal) == true,
                $"a non-ancestor base should be refused: {nonAncestor.Error}");

            // Detached HEAD cannot be rebased (there is no branch to rewrite).
            Assert((await _git.CheckoutCommitAsync(repoPath, headSha)).Success, "setup detach failed");
            var detached = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(detached.Error?.Contains("detached", StringComparison.OrdinalIgnoreCase) == true,
                $"detached HEAD should be refused: {detached.Error}");
            RunGit(repoPath, "checkout", "main");

            // Tracked changes block the plan; untracked files do not.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "a.txt"), "dirty\n");
            var dirty = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(dirty.Error?.Contains("tracked changes", StringComparison.Ordinal) == true,
                $"a dirty tracked tree should be refused: {dirty.Error}");
            RunGit(repoPath, "checkout", "--", "a.txt");

            var untrackedPath = Path.Combine(repoPath, "scratch.txt");
            await File.WriteAllTextAsync(untrackedPath, "scratch\n");
            var withUntracked = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(withUntracked.Error is null,
                $"untracked files should not block the plan: {withUntracked.Error}");
            File.Delete(untrackedPath);

            // Published warning data: two of the four commits are already on origin/main.
            var publishedRepo = NewTempRepo(baseDir, "gitcraft-m13-published");
            var barePath = Path.Combine(baseDir, "gitcraft-m13-remote.git");
            if (Directory.Exists(barePath)) Directory.Delete(barePath, true);
            RunGit(baseDir, "init", "--bare", barePath);
            RunGit(publishedRepo, "remote", "add", "origin", barePath);
            var publishedBase = await CommitFileAsync(publishedRepo, "base.txt", "base\n", "Base commit");
            await CommitFileAsync(publishedRepo, "a.txt", "A\n", "Commit A");
            await CommitFileAsync(publishedRepo, "b.txt", "B\n", "Commit B");
            RunGit(publishedRepo, "push", "-u", "origin", "main");
            await CommitFileAsync(publishedRepo, "c.txt", "C\n", "Commit C");
            await CommitFileAsync(publishedRepo, "d.txt", "D\n", "Commit D");

            var publishedPlan = await _git.GetRebasePlanAsync(publishedRepo, publishedBase);
            Assert(publishedPlan.Error is null, $"published plan should load: {publishedPlan.Error}");
            AssertSame("origin/main", publishedPlan.Upstream);
            Assert(publishedPlan.PublishedCommitCount == 2,
                $"published={publishedPlan.PublishedCommitCount}");
            Assert(publishedPlan.PublishedWarningText.Contains("2", StringComparison.Ordinal)
                   && publishedPlan.PublishedWarningText.Contains("origin/main", StringComparison.Ordinal)
                   && publishedPlan.PublishedWarningText.Contains("force push", StringComparison.OrdinalIgnoreCase),
                $"warning={publishedPlan.PublishedWarningText}");

            // A merge commit inside the range is refused with an explanation.
            var mergeRepo = NewTempRepo(baseDir, "gitcraft-m13-plan-merge");
            var mergeBase = await CommitFileAsync(mergeRepo, "base.txt", "base\n", "Base commit");
            RunGit(mergeRepo, "checkout", "-b", "side");
            await CommitFileAsync(mergeRepo, "side.txt", "side\n", "side work");
            RunGit(mergeRepo, "checkout", "main");
            await CommitFileAsync(mergeRepo, "main.txt", "main\n", "main work");
            RunGit(mergeRepo, "merge", "--no-ff", "-m", "Merge side", "side");
            var mergePlan = await _git.GetRebasePlanAsync(mergeRepo, mergeBase);
            Assert(mergePlan.Error?.Contains("merge commit", StringComparison.Ordinal) == true,
                $"a merge in range should be refused: {mergePlan.Error}");
        });

        await Test("Interactive rebase: reorder swaps subjects", async () =>
        {
            var (repoPath, baseSha, _) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-reorder");
            var plan = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(plan.Error is null, plan.Error);

            // Todo order B, A, D, C swaps both pairs.
            var entries = new List<RebaseTodoEntry>
            {
                plan.Entries[1], plan.Entries[0], plan.Entries[3], plan.Entries[2]
            };
            var result = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, entries);
            Assert(result.Success, result.Message);
            Assert(result.Message.Contains("finished", StringComparison.OrdinalIgnoreCase),
                $"message={result.Message}");

            // git log prints newest first, i.e. the reverse of the todo order.
            var subjects = SubjectsAfter(repoPath, baseSha);
            AssertSame("Commit C|Commit D|Commit A|Commit B", string.Join("|", subjects));

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("main", info.CurrentBranch);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert(!Directory.Exists(Path.Combine(repoPath, ".git", "gitcraft-rebase")),
                "the prepared plan folder should be cleaned up after a finished rebase");
        });

        await Test("Interactive rebase: drop removes a commit", async () =>
        {
            var (repoPath, baseSha, _) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-drop");
            var plan = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(plan.Error is null, plan.Error);

            plan.Entries[1].Action = RebaseAction.Drop;
            var result = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, plan.Entries);
            Assert(result.Success, result.Message);

            var subjects = SubjectsAfter(repoPath, baseSha);
            AssertSame("Commit D|Commit C|Commit A", string.Join("|", subjects));
            Assert(!File.Exists(Path.Combine(repoPath, "b.txt")), "the dropped commit's file should be gone");
            Assert(File.Exists(Path.Combine(repoPath, "a.txt")), "kept commits should stay");
        });

        await Test("Interactive rebase: squash (prepared and default) and fixup", async () =>
        {
            // A picked, B squashed into A with a prepared combined message, C fixed up
            // into that same commit, D picked: two commits remain.
            var (repoPath, baseSha, _) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-squash");
            var plan = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(plan.Error is null, plan.Error);

            plan.Entries[1].Action = RebaseAction.Squash;
            plan.Entries[1].Message = "Combined AB subject\n\nCombined AB body.";
            plan.Entries[2].Action = RebaseAction.Fixup;
            var result = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, plan.Entries);
            Assert(result.Success, result.Message);

            var subjects = SubjectsAfter(repoPath, baseSha);
            AssertSame("Commit D|Combined AB subject", string.Join("|", subjects));

            var combinedSha = RunGit(repoPath, "rev-list", "--max-count=1", baseSha + "..HEAD~1").Trim();
            var combined = FullMessage(repoPath, combinedSha);
            AssertSame("Combined AB subject\n\nCombined AB body.", combined);
            Assert(File.Exists(Path.Combine(repoPath, "b.txt"))
                   && File.Exists(Path.Combine(repoPath, "c.txt")),
                "squashed and fixed-up files should be in the combined commit");

            // Without a prepared message, squash combines previous + this message by default.
            var (repoPath2, baseSha2, _) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-squash-default");
            var plan2 = await _git.GetRebasePlanAsync(repoPath2, baseSha2);
            Assert(plan2.Error is null, plan2.Error);

            plan2.Entries[1].Action = RebaseAction.Squash;
            plan2.Entries[2].Action = RebaseAction.Drop;
            plan2.Entries[3].Action = RebaseAction.Drop;
            var result2 = await _git.StartInteractiveRebaseAsync(repoPath2, baseSha2, plan2.Entries);
            Assert(result2.Success, result2.Message);

            var subjects2 = SubjectsAfter(repoPath2, baseSha2);
            AssertSame("Commit A", string.Join("|", subjects2));
            var onlySha = RunGit(repoPath2, "rev-parse", "HEAD").Trim();
            AssertSame("Commit A\n\nCommit B", FullMessage(repoPath2, onlySha));
        });

        await Test("Interactive rebase: reword keeps the prepared message, edit stops for Continue", async () =>
        {
            var (repoPath, baseSha, _) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-reword-edit");
            var plan = await _git.GetRebasePlanAsync(repoPath, baseSha);
            Assert(plan.Error is null, plan.Error);

            plan.Entries[0].Action = RebaseAction.Reword;
            plan.Entries[0].Message = "Reworded A subject\n\nReworded A body.";
            plan.Entries[1].Action = RebaseAction.Edit;
            var result = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, plan.Entries);
            Assert(result.Success, result.Message);
            Assert(result.Message.Contains("edit", StringComparison.OrdinalIgnoreCase),
                $"an edit stop should say so: {result.Message}");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Rebase,
                $"an edit stop stays in progress, operation={info.Operation}");
            Assert(Directory.Exists(Path.Combine(repoPath, ".git", "gitcraft-rebase")),
                "the prepared plan should survive an edit stop");

            var continued = await _git.ContinueOperationAsync(repoPath);
            Assert(continued.Success, continued.Message);
            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert(!Directory.Exists(Path.Combine(repoPath, ".git", "gitcraft-rebase")),
                "the prepared plan should be cleaned up when the rebase finishes");

            var subjects = SubjectsAfter(repoPath, baseSha);
            AssertSame("Commit D|Commit C|Commit B|Reworded A subject", string.Join("|", subjects));

            var aSha = RunGit(repoPath, "rev-list", "--max-count=1", baseSha + "..HEAD~3").Trim();
            AssertSame("Reworded A subject\n\nReworded A body.", FullMessage(repoPath, aSha));
        });

        await Test("Interactive rebase: conflict stops, abort restores, continue applies the reword", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m13-conflict");
            var baseSha = await CommitFileAsync(repoPath, "f.txt", "base\n", "Base commit");
            var shaA = await CommitFileAsync(repoPath, "f.txt", "A\n", "Commit A");
            var shaB = await CommitFileAsync(repoPath, "f.txt", "B\n", "Commit B");
            var headBefore = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            RebaseTodoEntry Entry(string sha, string subject, RebaseAction action, string? message = null) => new()
            {
                Sha = sha,
                ShortSha = sha[..7],
                Subject = subject,
                Action = action,
                Message = message
            };

            // Replay B (its diff expects A's line) before A: the first pick conflicts.
            List<RebaseTodoEntry> Plan() => new()
            {
                Entry(shaB, "Commit B", RebaseAction.Reword, "Reworded B"),
                Entry(shaA, "Commit A", RebaseAction.Pick)
            };

            var stopped = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, Plan());
            Assert(!stopped.Success, "a conflicting rebase should report failure");
            Assert(stopped.Message.Contains("banner", StringComparison.OrdinalIgnoreCase),
                $"the conflict should point at the banner: {stopped.Message}");

            var info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Rebase, $"operation={info.Operation}");
            Assert(info.ConflictedFileCount == 1, $"conflicts={info.ConflictedFileCount}");

            // A second rebase cannot start while one is in progress.
            var refused = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, Plan());
            Assert(!refused.Success
                   && refused.Message.Contains("already in progress", StringComparison.Ordinal),
                $"starting over a stopped rebase should be refused: {refused.Message}");

            var aborted = await _git.AbortOperationAsync(repoPath);
            Assert(aborted.Success, aborted.Message);
            AssertSame(headBefore, RunGit(repoPath, "rev-parse", "HEAD").Trim());
            AssertSame("Commit B|Commit A", string.Join("|", SubjectsAfter(repoPath, baseSha)));
            Assert(!Directory.Exists(Path.Combine(repoPath, ".git", "gitcraft-rebase")),
                "abort should clean up the prepared plan");

            // Same plan again: resolve and continue twice (B reword, then A conflicts).
            Assert(!(await _git.StartInteractiveRebaseAsync(repoPath, baseSha, Plan())).Success,
                "the replayed plan should conflict again");
            Assert((await _git.WriteResolvedFileAsync(repoPath, "f.txt", "resolved\n")).Success,
                "resolving B should stage");

            var afterFirst = await _git.ContinueOperationAsync(repoPath);
            Assert(!afterFirst.Success, "the next pick should conflict again");
            info = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(info.Operation == RepositoryOperation.Rebase, $"operation={info.Operation}");

            Assert((await _git.WriteResolvedFileAsync(repoPath, "f.txt", "resolved again\n")).Success,
                "resolving A should stage");
            var finished = await _git.ContinueOperationAsync(repoPath);
            Assert(finished.Success, finished.Message);

            // The reword prepared before the conflict survived the stop and the continues.
            AssertSame("Commit A|Reworded B", string.Join("|", SubjectsAfter(repoPath, baseSha)));
            info = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("main", info.CurrentBranch);
            Assert(info.Operation == RepositoryOperation.None, $"operation={info.Operation}");
            Assert(!Directory.Exists(Path.Combine(repoPath, ".git", "gitcraft-rebase")),
                "finishing via Continue should clean up the prepared plan");
        });

        await Test("Interactive rebase: invalid plans and refusals leave the repo untouched", async () =>
        {
            var (repoPath, baseSha, shas) = await NewRebaseRepoAsync(baseDir, "gitcraft-m13-invalid");
            var headBefore = RunGit(repoPath, "rev-parse", "HEAD").Trim();

            async Task RefusedAsync(string what, IReadOnlyList<RebaseTodoEntry> entries, string? baseForRun = null)
            {
                var result = await _git.StartInteractiveRebaseAsync(repoPath, baseForRun ?? baseSha, entries);
                Assert(!result.Success, $"{what} should be refused");
                AssertSame(headBefore, RunGit(repoPath, "rev-parse", "HEAD").Trim());
                Assert((await _git.GetRepositoryInfoAsync(repoPath)).Operation == RepositoryOperation.None,
                    $"{what} should not leave an operation in progress");
                return;
            }

            List<RebaseTodoEntry> FreshPlan(Action<List<RebaseTodoEntry>>? mutate = null)
            {
                var fresh = new List<RebaseTodoEntry>();
                string[] subjects = { "Commit A", "Commit B", "Commit C", "Commit D" };
                for (var i = 0; i < shas.Length; i++)
                {
                    fresh.Add(new RebaseTodoEntry
                    {
                        Sha = shas[i],
                        ShortSha = shas[i][..7],
                        Subject = subjects[i],
                        Action = RebaseAction.Pick
                    });
                }

                mutate?.Invoke(fresh);
                return fresh;
            }

            var leadingSquash = FreshPlan(entries => entries[0].Action = RebaseAction.Squash);
            var squashResult = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, leadingSquash);
            Assert(!squashResult.Success
                   && squashResult.Message.Contains("Squash", StringComparison.Ordinal),
                $"a leading squash should be refused: {squashResult.Message}");
            AssertSame(headBefore, RunGit(repoPath, "rev-parse", "HEAD").Trim());

            await RefusedAsync("squash after dropping everything before it", FreshPlan(entries =>
            {
                entries[0].Action = RebaseAction.Drop;
                entries[1].Action = RebaseAction.Squash;
            }));

            await RefusedAsync("dropping everything", FreshPlan(entries =>
            {
                foreach (var entry in entries) entry.Action = RebaseAction.Drop;
            }));

            await RefusedAsync("reword without a message", FreshPlan(entries =>
                entries[1].Action = RebaseAction.Reword));

            var duplicate = FreshPlan(entries => entries.Add(entries[0]));
            var duplicateResult = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, duplicate);
            Assert(!duplicateResult.Success, $"a duplicate commit should be refused: {duplicateResult.Message}");
            AssertSame(headBefore, RunGit(repoPath, "rev-parse", "HEAD").Trim());

            await RefusedAsync("a plan missing a commit", FreshPlan(entries => entries.RemoveAt(entries.Count - 1)));
            await RefusedAsync("an empty plan", new List<RebaseTodoEntry>());
            await RefusedAsync("a dashed base", FreshPlan(), "-evil");
            await RefusedAsync("a non-hex base", FreshPlan(), "zzzz");

            // Dirty tracked tree (unstaged, then staged) refuses; untracked files may stay.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "a.txt"), "dirty\n");
            var dirtyResult = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, FreshPlan());
            Assert(!dirtyResult.Success
                   && dirtyResult.Message.Contains("tracked changes", StringComparison.Ordinal),
                $"an unstaged change should refuse the rebase: {dirtyResult.Message}");
            AssertSame(headBefore, RunGit(repoPath, "rev-parse", "HEAD").Trim());

            RunGit(repoPath, "add", "--", "a.txt");
            var stagedResult = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, FreshPlan());
            Assert(!stagedResult.Success, "a staged change should refuse the rebase");
            RunGit(repoPath, "reset", "--hard", "HEAD");

            var scratch = Path.Combine(repoPath, "scratch.txt");
            await File.WriteAllTextAsync(scratch, "scratch\n");
            var swapped = FreshPlan(entries => (entries[0], entries[1]) = (entries[1], entries[0]));
            var withUntracked = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, swapped);
            Assert(withUntracked.Success, $"untracked files may stay: {withUntracked.Message}");
            Assert(File.Exists(scratch), "the untracked file should survive the rebase");
            File.Delete(scratch);
            RunGit(repoPath, "reset", "--hard", headBefore);

            // Detached HEAD refuses (and stays where it was put).
            Assert((await _git.CheckoutCommitAsync(repoPath, shas[2])).Success, "setup detach failed");
            var detachedResult = await _git.StartInteractiveRebaseAsync(repoPath, baseSha, FreshPlan());
            Assert(!detachedResult.Success
                   && detachedResult.Message.Contains("detached", StringComparison.OrdinalIgnoreCase),
                $"a detached HEAD should refuse the rebase: {detachedResult.Message}");
            AssertSame(shas[2], RunGit(repoPath, "rev-parse", "HEAD").Trim());
            RunGit(repoPath, "checkout", "main");

            // A base that is not an ancestor of HEAD refuses.
            RunGit(repoPath, "checkout", "-b", "elsewhere", baseSha);
            var elsewhereSha = await CommitFileAsync(repoPath, "elsewhere.txt", "elsewhere\n", "elsewhere commit");
            RunGit(repoPath, "checkout", "main");
            var ancestorResult = await _git.StartInteractiveRebaseAsync(repoPath, elsewhereSha, FreshPlan());
            Assert(!ancestorResult.Success
                   && ancestorResult.Message.Contains("not an ancestor", StringComparison.Ordinal),
                $"a non-ancestor base should refuse the rebase: {ancestorResult.Message}");
            AssertSame(headBefore, RunGit(repoPath, "rev-parse", "HEAD").Trim());
        });

        await Test("Submodules: status and .gitmodules parsing", () =>
        {
            var shaA = new string('a', 40);
            var shaB = new string('b', 40);
            var shaC = new string('c', 40);
            var shaD = new string('d', 40);
            var shaE = new string('e', 40);

            var statusOutput = string.Join("\r\n", new[]
            {
                " " + shaA + " libs/my sub (heads/main)",
                "-" + shaB + " libs/pending",
                "+" + shaC + " libs/ahead (v1.0)",
                "U" + shaD + " libs/conflicted (pull/1/merge)",
                " " + shaE + " libs/mid/deps/inner (remotes/origin/main)",
                "x this line is not a submodule row",
                string.Empty
            });

            // The -z shape git actually emits: key\nvalue\0, names with spaces intact.
            var configOutput =
                "submodule.libs/my sub.path\nlibs/my sub\0"
                + "submodule.libs/my sub.url\nhttps://example.com/my sub.git\0"
                + "submodule.libs/pending.path\nlibs/pending\0"
                + "submodule.libs/pending.url\n..\\pending.git\0"
                + "submodule.orphan.url\nhttps://example.com/orphan.git\0";

            var modules = SubmoduleParser.ParseGitModulesConfig(configOutput);
            Assert(modules.Count == 2, $"modules={modules.Count} (the path-less orphan is skipped)");
            AssertSame("libs/my sub", modules["libs/my sub"].Name);
            AssertSame("https://example.com/my sub.git", modules["libs/my sub"].Url);
            AssertSame(@"..\pending.git", modules["libs/pending"].Url);

            var list = SubmoduleParser.ParseStatus(statusOutput, modules);
            Assert(list.Count == 5, $"count={list.Count} (malformed lines are skipped)");

            var inSync = list[0];
            Assert(inSync.State == SubmoduleState.Initialized, $"state={inSync.State}");
            AssertSame("libs/my sub", inSync.Path);
            AssertSame("libs/my sub", inSync.Name);
            AssertSame("https://example.com/my sub.git", inSync.Url);
            AssertSame(shaA, inSync.HeadSha);
            AssertSame("heads/main", inSync.Describe);
            Assert(inSync.CanOpen && !inSync.NeedsUpdate, "in-sync opens and needs no update");
            AssertSame("Initialized", inSync.StateText);

            var pending = list[1];
            Assert(pending.State == SubmoduleState.Uninitialized, $"state={pending.State}");
            Assert(pending.NeedsUpdate && !pending.CanOpen, "uninitialized needs update, cannot open");
            AssertSame(shaB, pending.HeadSha);
            AssertSame("Not initialized", pending.StateText);

            var ahead = list[2];
            Assert(ahead.State == SubmoduleState.OutOfDate, $"state={ahead.State}");
            Assert(ahead.NeedsUpdate && ahead.CanOpen, "out-of-date needs update and can open");
            AssertSame("v1.0", ahead.Describe);
            AssertSame("Out of date", ahead.StateText);

            var conflicted = list[3];
            Assert(conflicted.State == SubmoduleState.Conflicted, $"state={conflicted.State}");
            Assert(conflicted.CanOpen && !conflicted.NeedsUpdate,
                "a conflicted submodule opens (to resolve it) and is not auto-updated");
            AssertSame("Conflicted", conflicted.StateText);

            var nested = list[4];
            AssertSame("libs/mid/deps/inner", nested.Path);
            AssertSame("libs/mid/deps/inner", nested.Name);
            Assert(nested.Url is null, "nested submodules have no top-level URL");
            AssertSame("remotes/origin/main", nested.Describe);
            AssertSame("inner", nested.FolderName);

            Assert(SubmoduleParser.ParseStatus("").Count == 0, "empty status parses to none");
            Assert(SubmoduleParser.ParseStatus(null).Count == 0, "null status parses to none");
            Assert(SubmoduleParser.ParseGitModulesConfig("").Count == 0, "empty config parses to none");
            Assert(SubmoduleParser.ParseGitModulesConfig(null).Count == 0, "null config parses to none");
            return Task.CompletedTask;
        });

        await Test("Submodules: list, deinit/update round-trip and out-of-date restore", async () =>
        {
            var innerPath = NewTempRepo(baseDir, "gitcraft-m15-inner-src");
            var repoPath = NewTempRepo(baseDir, "gitcraft-m15-sub");

            // Fixture-only: local-path submodule URLs need the file protocol allowed.
            // Production respects the user's config instead of forcing this.
            RunGit(innerPath, "config", "protocol.file.allow", "always");
            RunGit(repoPath, "config", "protocol.file.allow", "always");

            var innerHead = await CommitFileAsync(innerPath, "data.txt", "v1\n", "inner v1");
            Assert((await _git.GetSubmodulesAsync(repoPath)).Count == 0,
                "a repository without submodules lists none");

            RunGit(repoPath, "-c", "protocol.file.allow=always", "submodule", "add", innerPath, "libs/my sub");
            RunGit(repoPath, "commit", "-m", "add submodule");

            var listed = await _git.GetSubmodulesAsync(repoPath);
            Assert(listed.Count == 1, $"submodules={listed.Count}");
            var submodule = listed[0];
            AssertSame("libs/my sub", submodule.Path);
            AssertSame("libs/my sub", submodule.Name);
            AssertSame(innerPath, submodule.Url);
            AssertSame(innerHead, submodule.HeadSha);
            Assert(submodule.State == SubmoduleState.Initialized, $"state={submodule.State}");
            Assert(submodule.CanOpen && !submodule.NeedsUpdate, "fresh submodule is in sync");

            // Deinit → Uninitialized (recorded commit still reported), Update restores it.
            RunGit(repoPath, "submodule", "deinit", "-f", "--", "libs/my sub");
            var deinitialized = (await _git.GetSubmodulesAsync(repoPath)).Single();
            Assert(deinitialized.State == SubmoduleState.Uninitialized, $"state={deinitialized.State}");
            Assert(deinitialized.NeedsUpdate && !deinitialized.CanOpen,
                "deinitialized needs update and cannot open");
            AssertSame(innerHead, deinitialized.HeadSha);

            var update = await _git.UpdateSubmoduleAsync(repoPath, "libs/my sub");
            Assert(update.Success, update.Message);
            var subFolder = Path.Combine(repoPath, "libs", "my sub");
            Assert(File.Exists(Path.Combine(subFolder, "data.txt")), "update clones the submodule");
            var restored = (await _git.GetSubmodulesAsync(repoPath)).Single();
            Assert(restored.State == SubmoduleState.Initialized, $"state={restored.State}");

            // Out of date: move the inner repo ahead and check that commit out inside
            // (fetch first — the clone's object store does not have the new commit yet).
            var innerHead2 = await CommitFileAsync(innerPath, "data.txt", "v2\n", "inner v2");
            RunGit(subFolder, "fetch", "-q");
            RunGit(subFolder, "checkout", "-q", innerHead2);
            var stale = (await _git.GetSubmodulesAsync(repoPath)).Single();
            Assert(stale.State == SubmoduleState.OutOfDate, $"state={stale.State}");
            AssertSame(innerHead2, stale.HeadSha);
            Assert(stale.NeedsUpdate, "an out-of-date submodule needs its recorded commit");

            var fix = await _git.UpdateSubmoduleAsync(repoPath, "libs/my sub");
            Assert(fix.Success, fix.Message);
            var back = (await _git.GetSubmodulesAsync(repoPath)).Single();
            Assert(back.State == SubmoduleState.Initialized, $"state={back.State}");
            AssertSame(innerHead, back.HeadSha);
            Assert(_git.Log.Snapshot().Any(entry => entry.Operation == "Update submodule"),
                "the update should be recorded in the operation log");
        });

        await Test("Submodules: nested paths update through their parent", async () =>
        {
            // Fixture-only: git ignores a superproject's local protocol.file.allow for
            // submodule clones below the first level, but honours config handed over via
            // the environment (which propagates to the clone child processes). Production
            // never sets this — it respects the user's own configuration.
            var previousConfigCount = Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT");
            var previousConfigKey = Environment.GetEnvironmentVariable("GIT_CONFIG_KEY_0");
            var previousConfigValue = Environment.GetEnvironmentVariable("GIT_CONFIG_VALUE_0");
            Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
            Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "protocol.file.allow");
            Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "always");

            var innerPath = NewTempRepo(baseDir, "gitcraft-m15-nested-inner");
            var midPath = NewTempRepo(baseDir, "gitcraft-m15-nested-mid");
            var topPath = NewTempRepo(baseDir, "gitcraft-m15-nested-top");
            foreach (var path in new[] { innerPath, midPath, topPath })
            {
                RunGit(path, "config", "protocol.file.allow", "always");
            }

            await CommitFileAsync(innerPath, "i.txt", "i\n", "inner work");
            await CommitFileAsync(midPath, "m.txt", "m\n", "mid work");
            RunGit(midPath, "-c", "protocol.file.allow=always", "submodule", "add", innerPath, "deps/inner");
            RunGit(midPath, "commit", "-m", "add inner");
            var innerRecorded = RunGit(Path.Combine(midPath, "deps", "inner"), "rev-parse", "HEAD").Trim();

            await CommitFileAsync(topPath, "t.txt", "t\n", "top work");
            RunGit(topPath, "-c", "protocol.file.allow=always", "submodule", "add", midPath, "libs/mid");
            RunGit(topPath, "commit", "-m", "add mid");

            // Adding mid clones mid only; its own submodule starts uninitialized.
            var listed = await _git.GetSubmodulesAsync(topPath);
            Assert(listed.Count == 2, $"submodules={listed.Count}");
            var mid = listed.Single(s => s.Path == "libs/mid");
            Assert(mid.State == SubmoduleState.Initialized && mid.Url == midPath, "mid is in sync with its URL");
            var nested = listed.Single(s => s.Path == "libs/mid/deps/inner");
            Assert(nested.State == SubmoduleState.Uninitialized, $"nested state={nested.State}");
            Assert(nested.Url is null, "nested rows carry no top-level URL");

            // A single nested update runs inside the parent submodule (git rejects the
            // superproject-relative pathspec) and succeeds.
            var nestedUpdate = await _git.UpdateSubmoduleAsync(topPath, "libs/mid/deps/inner");
            Assert(nestedUpdate.Success, nestedUpdate.Message);
            var afterNested = (await _git.GetSubmodulesAsync(topPath))
                .Single(s => s.Path == "libs/mid/deps/inner");
            Assert(afterNested.State == SubmoduleState.Initialized, $"nested state={afterNested.State}");
            AssertSame(innerRecorded, afterNested.HeadSha);

            // Deinit the nested submodule from inside mid, then Update all restores both levels.
            var midFolder = Path.Combine(topPath, "libs", "mid");
            RunGit(midFolder, "submodule", "deinit", "-f", "--", "deps/inner");
            Assert((await _git.GetSubmodulesAsync(topPath))
                    .Single(s => s.Path == "libs/mid/deps/inner")
                    .State == SubmoduleState.Uninitialized,
                "nested submodule should be uninitialized again");

            var updateAll = await _git.UpdateSubmoduleAsync(topPath, null);
            Assert(updateAll.Success, updateAll.Message);
            Assert(updateAll.Message.Contains("all submodules", StringComparison.Ordinal),
                $"update-all should say so: {updateAll.Message}");
            var finalList = await _git.GetSubmodulesAsync(topPath);
            Assert(finalList.All(s => s.State == SubmoduleState.Initialized),
                $"states={string.Join(",", finalList.Select(s => s.State))}");

            Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", previousConfigCount);
            Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", previousConfigKey);
            Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", previousConfigValue);
        });

        await Test("Submodules: invalid updates fail friendly and absent .gitmodules is empty", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-m15-invalid");
            await CommitFileAsync(repoPath, "file.txt", "base\n", "base");

            Assert((await _git.GetSubmodulesAsync(repoPath)).Count == 0,
                "no .gitmodules means no submodules, not an error");

            Assert(!(await _git.UpdateSubmoduleAsync(repoPath, "-evil")).Success,
                "an option-like path must be refused before git runs");
            Assert(!(await _git.UpdateSubmoduleAsync(repoPath, "../outside")).Success,
                "a path escaping the repository must be refused");
            Assert(!(await _git.UpdateSubmoduleAsync(
                    Path.Combine(baseDir, "gitcraft-m15-does-not-exist"), null)).Success,
                "a missing repository folder must fail friendly");
            Assert((await _git.GetSubmodulesAsync(
                    Path.Combine(baseDir, "gitcraft-m15-does-not-exist"))).Count == 0,
                "listing a missing folder yields no submodules");

            // Update-all on a submodule-free repository is a no-op success.
            Assert((await _git.UpdateSubmoduleAsync(repoPath, null)).Success,
                "updating a repository without submodules should succeed");
        });

        await Test("LFS: ls-files JSON and pointer parsing", () =>
        {
            var oid1 = new string('a', 64);
            var oid2 = new string('b', 64);
            var json =
                "{ \"files\": ["
                + "{ \"name\": \"data file.bin\", \"size\": 256, \"checkout\": true,"
                + "  \"downloaded\": false, \"oid_type\": \"sha256\", \"oid\": \"" + oid1 + "\","
                + "  \"version\": \"https://git-lfs.github.com/spec/v1\" },"
                + "{ \"name\": \"pics/logo.png\", \"size\": 1048576, \"checkout\": false,"
                + "  \"downloaded\": true, \"oid_type\": \"sha256\", \"oid\": \"" + oid2 + "\","
                + "  \"version\": \"https://git-lfs.github.com/spec/v1\" }"
                + "] }";

            var files = LfsPointerParser.ParseLsFilesJson(json);
            Assert(files.Count == 2, $"files={files.Count}");

            var first = files[0];
            AssertSame("data file.bin", first.Path);
            AssertSame(oid1, first.Oid);
            Assert(first.SizeBytes == 256, $"size={first.SizeBytes}");
            Assert(first.IsCheckedOut && !first.IsDownloaded, "checkout/downloaded flags should parse");
            AssertSame("256 B", first.SizeText);

            var second = files[1];
            AssertSame("pics/logo.png", second.Path);
            AssertSame("1 MB", second.SizeText);
            Assert(!second.IsCheckedOut && second.IsDownloaded, "flags should parse per file");

            Assert(LfsPointerParser.ParseLsFilesJson("{ \"files\": null }").Count == 0,
                "a null files array (no LFS files) parses to none");
            Assert(LfsPointerParser.ParseLsFilesJson("{ not json").Count == 0,
                "malformed JSON degrades to none");
            Assert(LfsPointerParser.ParseLsFilesJson("").Count == 0, "empty input parses to none");
            Assert(LfsPointerParser.ParseLsFilesJson(null).Count == 0, "null input parses to none");

            var pointerText =
                "version https://git-lfs.github.com/spec/v1\n"
                + "oid sha256:" + oid1 + "\n"
                + "size 256\n";
            Assert(LfsPointerParser.TryParsePointer(pointerText, out var pointer), "a pointer should parse");
            AssertSame(oid1, pointer.Oid);
            Assert(pointer.HasSize && pointer.SizeBytes == 256, $"size={pointer.SizeBytes}");
            AssertSame("256 B", pointer.SizeText);

            Assert(!LfsPointerParser.TryParsePointer("just some text\nsize 3\n", out _),
                "text without the version line is not a pointer");
            Assert(!LfsPointerParser.TryParsePointer(null, out _), "null is not a pointer");
            Assert(LfsPointerParser.TryParsePointer(
                    "version https://git-lfs.github.com/spec/v1\nsize 42\n", out var sizeOnly),
                "a size-only pointer still identifies by its version line");
            Assert(sizeOnly.HasSize && !sizeOnly.HasOid && sizeOnly.SizeBytes == 42,
                "the size-only pointer keeps what it has");

            // A pointer diff prefers the new side (additions) over context/deletions.
            var lines = new List<DiffLine>
            {
                new() { Kind = DiffLineKind.Context, Text = "version https://git-lfs.github.com/spec/v1" },
                new() { Kind = DiffLineKind.Deletion, Text = "oid sha256:" + oid1 },
                new() { Kind = DiffLineKind.Deletion, Text = "size 256" },
                new() { Kind = DiffLineKind.Addition, Text = "oid sha256:" + oid2 },
                new() { Kind = DiffLineKind.Addition, Text = "size 3" }
            };
            Assert(LfsPointerParser.TryParseDiff(lines, out var diffPointer),
                "a pointer diff should parse");
            AssertSame(oid2, diffPointer.Oid);
            Assert(diffPointer.SizeBytes == 3, $"size={diffPointer.SizeBytes}");

            var plainLines = new List<DiffLine>
            {
                new() { Kind = DiffLineKind.Addition, Text = "hello" },
                new() { Kind = DiffLineKind.Addition, Text = "size 3" }
            };
            Assert(!LfsPointerParser.TryParseDiff(plainLines, out _),
                "a diff without the version line is not a pointer diff");
            Assert(!LfsPointerParser.TryParseDiff(null, out _), "null lines are not a pointer diff");
            return Task.CompletedTask;
        });

        await Test("LFS: availability, listing, snapshot flag, pointer diff and pull", async () =>
        {
            bool lfsPresent;
            try
            {
                RunGit(baseDir, "lfs", "version");
                lfsPresent = true;
            }
            catch
            {
                lfsPresent = false;
            }

            var repoPath = NewTempRepo(baseDir, "gitcraft-m15-lfs");
            await CommitFileAsync(repoPath, "plain.txt", "plain\n", "base");

            if (!lfsPresent)
            {
                Assert(!await _git.IsLfsAvailableAsync(), "without git-lfs the probe reports unavailable");
                Assert((await _git.GetLfsFilesAsync(repoPath)).Count == 0,
                    "without git-lfs there is no LFS info, never an error");
                var refused = await _git.PullLfsFileAsync(repoPath, "plain.txt");
                Assert(!refused.Success
                       && refused.Message.Contains("not found", StringComparison.OrdinalIgnoreCase),
                    $"pull without git-lfs should say so: {refused.Message}");
                return;
            }

            Assert(await _git.IsLfsAvailableAsync(), "git-lfs should probe as available (and stay cached)");
            Assert((await _git.GetLfsFilesAsync(repoPath)).Count == 0, "no LFS files yet");
            Assert((await _git.GetSnapshotAsync(repoPath)).LfsFiles.Count == 0,
                "a snapshot without LFS files carries none");

            RunGit(repoPath, "lfs", "install", "--local");
            await File.WriteAllTextAsync(
                Path.Combine(repoPath, ".gitattributes"),
                "*.bin filter=lfs diff=lfs merge=lfs -text\n");
            var binPath = Path.Combine(repoPath, "data file.bin");
            var content = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(binPath, content);
            RunGit(repoPath, "add", "--", ".gitattributes", "data file.bin");
            RunGit(repoPath, "commit", "-m", "add lfs file");

            var files = await _git.GetLfsFilesAsync(repoPath);
            Assert(files.Count == 1, $"lfs files={files.Count}");
            var file = files[0];
            AssertSame("data file.bin", file.Path);
            Assert(file.SizeBytes == 256, $"size={file.SizeBytes}");
            var expectedOid = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            AssertSame(expectedOid, file.Oid);
            Assert(file.IsDownloaded, "a freshly added object is in the local store");

            // Change it and stage: the snapshot flags the row, and the staged diff is a
            // pointer diff whose new side parses to the new object.
            var newContent = new byte[] { 9, 8, 7 };
            await File.WriteAllBytesAsync(binPath, newContent);
            RunGit(repoPath, "add", "--", "data file.bin");

            var snapshot = await _git.GetSnapshotAsync(repoPath);
            Assert(snapshot.LfsFiles.Count == 1, $"snapshot lfs={snapshot.LfsFiles.Count}");
            var change = snapshot.Changes.Single(c => c.Path == "data file.bin");
            Assert(change.IsLfs, "the snapshot change should carry the LFS flag for the pill");
            Assert(change.StatusDescription.Contains("Git LFS", StringComparison.Ordinal),
                $"tooltip should name LFS: {change.StatusDescription}");

            var diff = await _git.GetChangeDiffAsync(repoPath, change, staged: true);
            Assert(LfsPointerParser.TryParseDiff(diff.Lines, out var pointer),
                "the staged diff should parse as a pointer diff");
            var expectedNewOid = Convert.ToHexString(SHA256.HashData(newContent)).ToLowerInvariant();
            AssertSame(expectedNewOid, pointer.Oid);
            Assert(pointer.SizeBytes == 3, $"pointer size={pointer.SizeBytes}");

            RunGit(repoPath, "commit", "-m", "change lfs file");
            var pull = await _git.PullLfsFileAsync(repoPath, "data file.bin");
            Assert(pull.Success, pull.Message);
            Assert(!(await _git.PullLfsFileAsync(repoPath, "-evil")).Success,
                "an option-like path must be refused before git runs");
            Assert(!(await _git.PullLfsFileAsync(
                    Path.Combine(baseDir, "gitcraft-m15-lfs-does-not-exist"), "x.bin")).Success,
                "a missing repository folder must fail friendly");
            Assert((await _git.GetLfsFilesAsync(
                    Path.Combine(baseDir, "gitcraft-m15-lfs-does-not-exist"))).Count == 0,
                "listing a missing folder yields no LFS info");
            Assert(_git.Log.Snapshot().Any(entry => entry.Operation == "Pull LFS file"),
                "the pull should be recorded in the operation log");
        });

        await Test("Update: versions, assets and digests", () =>
        {
            AssertSame("1.8.0", UpdateReleaseParser.ParseVersion("v1.8.0")?.ToString());
            AssertSame("1.8.0", UpdateReleaseParser.ParseVersion("1.8")?.ToString());
            AssertSame("2.0.0", UpdateReleaseParser.ParseVersion(" V2.0.0 ")?.ToString());
            Assert(UpdateReleaseParser.ParseVersion("v1.8.0-beta") is null, "pre-release tags are not updates");
            Assert(UpdateReleaseParser.ParseVersion("latest") is null, "non-version tags are ignored");
            Assert(UpdateReleaseParser.ParseVersion(null) is null, "missing tag");

            Assert(UpdateReleaseParser.ParseVersion("v1.10.0")! > UpdateReleaseParser.ParseVersion("v1.9.0")!,
                "1.10 must be newer than 1.9 (numeric, not text, comparison)");
            Assert(UpdateReleaseParser.Normalize(new Version(1, 7, 0, 0)) == UpdateReleaseParser.ParseVersion("v1.7.0"),
                "an assembly version 1.7.0.0 equals the tag v1.7.0");

            AssertSame("win-x64", UpdateReleaseParser.RuntimeIdentifierFor(System.Runtime.InteropServices.Architecture.X64));
            AssertSame("win-arm64", UpdateReleaseParser.RuntimeIdentifierFor(System.Runtime.InteropServices.Architecture.Arm64));
            Assert(UpdateReleaseParser.RuntimeIdentifierFor(System.Runtime.InteropServices.Architecture.X86) is null,
                "no x86 release exists");
            AssertSame("GitCraft-v1.8.0-win-arm64.zip",
                UpdateReleaseParser.AssetNameFor(new Version(1, 8, 0), "win-arm64"));

            var hex = new string('a', 32) + new string('0', 32);
            AssertSame(hex, UpdateReleaseParser.ParseSha256Digest("sha256:" + hex.ToUpperInvariant()));
            Assert(UpdateReleaseParser.ParseSha256Digest(null) is null, "missing digest");
            Assert(UpdateReleaseParser.ParseSha256Digest("sha512:" + hex) is null, "other algorithms are not SHA-256");
            Assert(UpdateReleaseParser.ParseSha256Digest("sha256:abc") is null, "short digest");
            Assert(UpdateReleaseParser.ParseSha256Digest("sha256:" + new string('g', 64)) is null, "non-hex digest");
            return Task.CompletedTask;
        });

        await Test("Update: the service starts without a network call and stays off in dev builds", () =>
        {
            // The main window creates the service and reads the version in its constructor; a
            // static-initialization mistake here crashes GitCraft at startup.
            _ = new UpdateService();
            var version = UpdateService.CurrentVersionText;
            Assert(UpdateReleaseParser.ParseVersion(version) is not null, $"version text '{version}'");
            Assert(!UpdateService.IsSupported, "a dotnet-run build must never try to replace itself");
            Assert(UpdateService.UpdatableExecutablePath is null, "no updatable exe outside a published build");
            return Task.CompletedTask;
        });

        await Test("Update: latest-release JSON picks the zip for this machine", () =>
        {
            // Shape copied from the real GET /repos/CodeZoomies/GitCraft/releases/latest (v1.7.0),
            // with the tag raised so it is newer than the "running" 1.7.0.
            static string Release(string tag, bool draft = false, bool prerelease = false, string? digest = "sha256:c8735e43bfedefbcd3f89667400a449582ecd24beebb9cfa8bf087b4e1ee52db", string host = "github.com")
            {
                var version = tag.TrimStart('v');
                var digestJson = digest is null ? "null" : "\"" + digest + "\"";
                return "{\"tag_name\":\"" + tag + "\",\"draft\":" + (draft ? "true" : "false")
                    + ",\"prerelease\":" + (prerelease ? "true" : "false")
                    + ",\"html_url\":\"https://github.com/CodeZoomies/GitCraft/releases/tag/" + tag + "\""
                    + ",\"body\":\"## What's Changed\\n* Faster refresh by @someone\""
                    + ",\"assets\":["
                    + "{\"name\":\"GitCraft-v" + version + "-win-arm64.zip\",\"size\":53393713,\"digest\":" + digestJson
                    + ",\"browser_download_url\":\"https://" + host + "/CodeZoomies/GitCraft/releases/download/" + tag + "/GitCraft-v" + version + "-win-arm64.zip\"},"
                    + "{\"name\":\"GitCraft-v" + version + "-win-x64.zip\",\"size\":58282300,\"digest\":" + digestJson
                    + ",\"browser_download_url\":\"https://" + host + "/CodeZoomies/GitCraft/releases/download/" + tag + "/GitCraft-v" + version + "-win-x64.zip\"}"
                    + "]}";
            }

            var running = new Version(1, 7, 0, 0);

            var x64 = UpdateReleaseParser.ParseLatest(Release("v1.8.0"), running, "win-x64");
            Assert(x64 is not null, "a newer release should be offered");
            AssertSame("1.8.0", x64!.DisplayVersion);
            AssertSame("v1.8.0", x64.Tag);
            AssertSame("GitCraft-v1.8.0-win-x64.zip", x64.AssetName);
            AssertSame("https://github.com/CodeZoomies/GitCraft/releases/download/v1.8.0/GitCraft-v1.8.0-win-x64.zip", x64.DownloadUrl);
            Assert(x64.Size == 58282300, $"size={x64.Size}");
            AssertSame("c8735e43bfedefbcd3f89667400a449582ecd24beebb9cfa8bf087b4e1ee52db", x64.Sha256);
            AssertSame("https://github.com/CodeZoomies/GitCraft/releases/tag/v1.8.0", x64.PageUrl);
            Assert(x64.Notes.Contains("What's Changed"), "release notes come from the body");

            var arm = UpdateReleaseParser.ParseLatest(Release("v1.8.0"), running, "win-arm64");
            AssertSame("GitCraft-v1.8.0-win-arm64.zip", arm?.AssetName);

            Assert(UpdateReleaseParser.ParseLatest(Release("v1.7.0"), running, "win-x64") is null, "same version is not an update");
            Assert(UpdateReleaseParser.ParseLatest(Release("v1.6.1"), running, "win-x64") is null, "older version is not an update");
            Assert(UpdateReleaseParser.ParseLatest(Release("v1.8.0", draft: true), running, "win-x64") is null, "drafts are ignored");
            Assert(UpdateReleaseParser.ParseLatest(Release("v1.8.0", prerelease: true), running, "win-x64") is null, "pre-releases are ignored");
            Assert(UpdateReleaseParser.ParseLatest(Release("v1.8.0"), running, "win-x86") is null, "no zip for this machine");
            Assert(UpdateReleaseParser.ParseLatest(Release("v1.8.0", host: "example.com"), running, "win-x64") is null,
                "downloads only from github.com");
            Assert(UpdateReleaseParser.ParseLatest("not json", running, "win-x64") is null, "bad JSON");
            Assert(UpdateReleaseParser.ParseLatest("{\"message\":\"API rate limit exceeded\"}", running, "win-x64") is null,
                "an API error body is not a release");

            var noDigest = UpdateReleaseParser.ParseLatest(Release("v1.8.0", digest: null), running, "win-x64");
            Assert(noDigest is not null && noDigest.Sha256 is null,
                "a release without a digest is still found (the download step refuses it)");

            Assert(UpdateReleaseParser.ShouldOffer(x64, null), "nothing skipped");
            Assert(!UpdateReleaseParser.ShouldOffer(x64, "1.8.0"), "the skipped version is not offered");
            Assert(UpdateReleaseParser.ShouldOffer(x64, "1.7.5"), "a later release than the skipped one is offered");
            Assert(!UpdateReleaseParser.ShouldOffer(null, null), "no release");
            return Task.CompletedTask;
        });

        await Test("Refresh: porcelain v2 status for renames, spaces, untracked, conflicts and HEAD states", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-refresh-status");

            var unborn = await _git.GetRepositoryInfoAsync(repoPath);
            AssertSame("main", unborn.CurrentBranch);
            Assert(!unborn.HasCommits && !unborn.IsDetached, "unborn branch");

            await CommitFileAsync(repoPath, "old name.txt", "one\ntwo\nthree\n", "base");
            RunGit(repoPath, "mv", "old name.txt", "new name.txt");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "new name.txt"), "one\ntwo\nthree\nfour\n");
            Directory.CreateDirectory(Path.Combine(repoPath, "sub dir"));
            await File.WriteAllTextAsync(Path.Combine(repoPath, "sub dir", "fresh file.txt"), "x\n");

            var changes = await _git.GetChangesAsync(repoPath);
            var renamed = changes.Single(c => c.Path == "new name.txt");
            AssertSame("old name.txt", renamed.OriginalPath);
            Assert(renamed.Kind == ChangeKind.Renamed, $"kind={renamed.Kind}");
            Assert(renamed.IsStaged && renamed.IsUnstaged, "staged rename with an unstaged edit");
            Assert(renamed.IndexStatus == 'R' && renamed.WorkTreeStatus == 'M',
                $"codes={renamed.IndexStatus}{renamed.WorkTreeStatus}");
            var untracked = changes.Single(c => c.Path == "sub dir/fresh file.txt");
            Assert(untracked.IsUntracked && untracked.Kind == ChangeKind.Untracked, "untracked file in a new folder");
            RunGit(repoPath, "commit", "-m", "rename");

            RunGit(repoPath, "checkout", "--detach");
            var detached = await _git.GetRepositoryInfoAsync(repoPath);
            Assert(detached.IsDetached, "detached HEAD");
            AssertSame(RunGit(repoPath, "rev-parse", "--short", "HEAD").Trim(), detached.CurrentBranch);
            RunGit(repoPath, "checkout", "main");

            var (conflictPath, _, _) = await NewConflictRepoAsync(baseDir, "gitcraft-refresh-status-conflict");
            try { RunGit(conflictPath, "merge", "feature"); } catch (InvalidOperationException) { }
            var conflictInfo = await _git.GetRepositoryInfoAsync(conflictPath);
            Assert(conflictInfo.Operation == RepositoryOperation.Merge, $"operation={conflictInfo.Operation}");
            Assert(conflictInfo.ConflictedFileCount == 1, $"conflicts={conflictInfo.ConflictedFileCount}");
            var conflicted = (await _git.GetChangesAsync(conflictPath)).Single(c => c.Path == "shared.txt");
            Assert(conflicted.IsConflicted && conflicted.IsUnstaged && !conflicted.IsStaged, "conflicted row");
        });

        await Test("Refresh: upstream, ahead/behind and gone come from one status and one ref listing", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-refresh-upstream");
            RunGit(repoPath, "remote", "add", "origin", "https://example.invalid/refresh.git");
            await CommitFileAsync(repoPath, "a.txt", "1\n", "one");
            var shared = await CommitFileAsync(repoPath, "a.txt", "2\n", "two");
            RunGit(repoPath, "update-ref", "refs/remotes/origin/main", shared);
            RunGit(repoPath, "branch", "-u", "origin/main");
            await CommitFileAsync(repoPath, "a.txt", "3\n", "three");

            RunGit(repoPath, "branch", "topic", shared);
            RunGit(repoPath, "update-ref", "refs/remotes/origin/topic", "HEAD");
            RunGit(repoPath, "branch", "-u", "origin/topic", "topic");

            var snapshot = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            AssertSame("origin/main", snapshot.Info.Upstream);
            Assert(snapshot.Info.Ahead == 1 && snapshot.Info.Behind == 0,
                $"HEAD ahead={snapshot.Info.Ahead} behind={snapshot.Info.Behind}");
            var main = snapshot.Branches.Single(b => b.Name == "main");
            Assert(main.Ahead == 1 && main.Behind == 0, $"main ahead={main.Ahead} behind={main.Behind}");
            var topic = snapshot.Branches.Single(b => b.Name == "topic");
            Assert(topic.Ahead == 0 && topic.Behind == 1, $"topic ahead={topic.Ahead} behind={topic.Behind}");

            RunGit(repoPath, "update-ref", "-d", "refs/remotes/origin/main");
            var gone = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            Assert(gone.Info.Upstream is null, $"gone upstream should read as none, got {gone.Info.Upstream}");
            var goneMain = gone.Branches.Single(b => b.Name == "main");
            Assert(goneMain.IsUpstreamGone && goneMain.Ahead == 0 && goneMain.Behind == 0, "main upstream gone");
        });

        await Test("Refresh: unchanged refs reuse the previous snapshot, every ref change invalidates it", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-refresh-cache");
            RunGit(repoPath, "remote", "add", "origin", "https://example.invalid/cache.git");
            await CommitFileAsync(repoPath, "a.txt", "1\n", "one");
            RunGit(repoPath, "branch", "side");

            var first = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            var idle = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            Assert(ReferenceEquals(first.Branches, idle.Branches), "idle refresh should reuse branches");
            Assert(ReferenceEquals(first.Commits, idle.Commits), "idle refresh should reuse history");

            // Working-tree edits never touch refs but must still show up.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "a.txt"), "edited\n");
            var edited = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            Assert(edited.Changes.Any(c => c.Path == "a.txt" && c.IsUnstaged), "working-tree edit");
            Assert(ReferenceEquals(first.Branches, edited.Branches), "an edit keeps the ref data");

            // A different History query recomputes history only.
            var paged = await _git.GetSnapshotAsync(repoPath, new HistoryQuery { MaxCount = 1 });
            Assert(paged.Commits.Count == 1 && ReferenceEquals(first.Branches, paged.Branches), "query change");

            // Config-only change: setting an upstream moves no ref.
            RunGit(repoPath, "update-ref", "refs/remotes/origin/side", "HEAD");
            RunGit(repoPath, "branch", "-u", "origin/side", "side");
            var tracked = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            AssertSame("origin/side", tracked.Branches.Single(b => b.Name == "side").Upstream);

            // Dropping an older stash rewrites the stash reflog without moving refs/stash.
            RunGit(repoPath, "stash", "push", "-m", "first");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "a.txt"), "again\n");
            RunGit(repoPath, "stash", "push", "-m", "second");
            var stashed = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            Assert(stashed.Stashes.Count == 2, $"stashes={stashed.Stashes.Count}");
            RunGit(repoPath, "stash", "drop", "stash@{1}");
            var dropped = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            Assert(dropped.Stashes.Count == 1, $"after drop stashes={dropped.Stashes.Count}");

            // Commits, branch switches and tags made outside GitCraft.
            var sha = await CommitFileAsync(repoPath, "b.txt", "b\n", "outside commit");
            var committed = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            AssertSame(sha, committed.Commits[0].Sha);
            RunGit(repoPath, "checkout", "side");
            var switched = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            AssertSame("side", switched.Info.CurrentBranch);
            Assert(switched.Branches.Single(b => b.Name == "side").IsCurrent, "side is current");
            RunGit(repoPath, "tag", "v1");
            var tagged = await _git.GetSnapshotAsync(repoPath, new HistoryQuery());
            Assert(tagged.Tags.Any(t => t.Name == "v1"), "new tag");
        });

        await Test("Refresh: branch chips computed from the loaded graph match git branch --contains", async () =>
        {
            var repoPath = NewTempRepo(baseDir, "gitcraft-refresh-contains");
            await CommitFileAsync(repoPath, "a.txt", "1\n", "root");
            await CommitFileAsync(repoPath, "a.txt", "2\n", "main two");
            RunGit(repoPath, "checkout", "-b", "feature");
            await CommitFileAsync(repoPath, "f.txt", "f1\n", "feature one");
            await CommitFileAsync(repoPath, "f.txt", "f2\n", "feature two");
            RunGit(repoPath, "checkout", "-b", "nested");
            await CommitFileAsync(repoPath, "n.txt", "n\n", "nested one");
            RunGit(repoPath, "checkout", "main");
            await CommitFileAsync(repoPath, "a.txt", "3\n", "main three");
            RunGit(repoPath, "merge", "--no-ff", "-m", "merge feature", "feature");
            RunGit(repoPath, "branch", "old", "HEAD~2");

            var commits = (await _git.GetSnapshotAsync(repoPath, new HistoryQuery())).Commits;
            Assert(commits.Count == 7, $"commits={commits.Count}");
            foreach (var commit in commits)
            {
                var expected = RunGit(repoPath, "branch", "--contains", commit.Sha, "--format=%(refname:short)")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(name => name.Trim())
                    .ToHashSet(StringComparer.Ordinal);
                var actual = commit.ContainingBranches.ToHashSet(StringComparer.Ordinal);
                Assert(expected.SetEquals(actual),
                    $"{commit.Subject}: expected [{string.Join(",", expected.Order())}] got [{string.Join(",", actual.Order())}]");
                if (actual.Contains("main")) AssertSame("main", commit.ContainingBranches[0]);
            }
        });

        await Test("Refresh: branch parentage survives more branch tips than fit on a command line", async () =>
        {
            // 850 distinct tips x 41 characters is past Windows' 32,767-character command line.
            const int count = 850;
            var repoPath = NewTempRepo(baseDir, "gitcraft-refresh-many-branches");
            var import = new StringBuilder();
            for (var i = 0; i <= count; i++)
            {
                import.Append("commit refs/heads/").Append(i == 0 ? "main" : $"bulk/{i:D4}").Append('\n');
                import.Append("mark :").Append(i + 1).Append('\n');
                import.Append("committer Smoke <smoke@example.com> ").Append(1_700_000_000 + i).Append(" +0000\n");
                import.Append("data 1\nc\n");
                if (i > 0) import.Append("from :").Append(i).Append('\n');
                import.Append('\n');
            }

            RunGitInput(repoPath, import.ToString(), "fast-import", "--quiet");
            RunGit(repoPath, "checkout", "-q", "main");

            var branches = await _git.GetBranchesAsync(repoPath);
            Assert(branches.Count == count + 1, $"branches={branches.Count}");
            AssertSame("refs/heads/bulk/0004", branches.Single(b => b.Name == "bulk/0005").ParentFullName);
            AssertSame("refs/heads/bulk/0849", branches.Single(b => b.Name == "bulk/0850").ParentFullName);
        });

        Console.WriteLine();
        Console.WriteLine($"Passed: {_passed}   Failed: {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// Builds a linear repo for interactive-rebase tests: a base commit plus four
    /// independent single-file commits (A–D), so reordering/dropping/squashing never
    /// conflicts. Returns the repo path, the base sha and the four commit shas (A first).
    /// </summary>
    private static async Task<(string RepoPath, string BaseSha, string[] Shas)> NewRebaseRepoAsync(
        string baseDir,
        string name)
    {
        var repoPath = NewTempRepo(baseDir, name);
        var baseSha = await CommitFileAsync(repoPath, "base.txt", "base\n", "Base commit");
        var shas = new List<string>(4);
        foreach (var (file, subject) in new[]
                 {
                     ("a.txt", "Commit A"), ("b.txt", "Commit B"),
                     ("c.txt", "Commit C"), ("d.txt", "Commit D")
                 })
        {
            shas.Add(await CommitFileAsync(repoPath, file, file + "\n", subject));
        }

        return (repoPath, baseSha, shas.ToArray());
    }

    /// <summary>Subjects in <c>base..HEAD</c>, newest first (the reverse of todo order).</summary>
    private static List<string> SubjectsAfter(string repoPath, string baseSha) =>
        RunGit(repoPath, "log", "--format=%s", baseSha + "..HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .ToList();

    /// <summary>Full commit message with CRLF normalized and git's trailing newline removed.</summary>
    private static string FullMessage(string repoPath, string sha) =>
        NormalizeNewlines(RunGit(repoPath, "show", "-s", "--format=%B", sha)).TrimEnd('\n');

    private static string NewTempRepo(string baseDir, string name)
    {
        var path = Path.Combine(baseDir, name);
        if (Directory.Exists(path)) Directory.Delete(path, true);
        Directory.CreateDirectory(path);
        RunGit(path, "init", "-b", "main");
        RunGit(path, "config", "user.email", "smoke@example.com");
        RunGit(path, "config", "user.name", "Smoke");
        return path;
    }

    /// <summary>
    /// Builds a repo whose <c>main</c> and <c>feature</c> branches both rewrote the same
    /// single-line file, so merging/picking/rebasing one onto the other conflicts.
    /// Returns to <c>main</c>; also returns the feature and main tip SHAs.
    /// </summary>
    private static async Task<(string RepoPath, string FeatureSha, string MainSha)> NewConflictRepoAsync(
        string baseDir,
        string name)
    {
        var repoPath = NewTempRepo(baseDir, name);
        await CommitFileAsync(repoPath, "shared.txt", "base\n", "base");

        RunGit(repoPath, "checkout", "-b", "feature");
        var featureSha = await CommitFileAsync(repoPath, "shared.txt", "feature\n", "feature change");

        RunGit(repoPath, "checkout", "main");
        var mainSha = await CommitFileAsync(repoPath, "shared.txt", "main\n", "main change");

        return (repoPath, featureSha, mainSha);
    }

    private static async Task<string> CommitFileAsync(
        string repoPath,
        string relativePath,
        string content,
        string message)
    {
        var fullPath = Path.Combine(repoPath, relativePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await File.WriteAllTextAsync(fullPath, content);
        RunGit(repoPath, "add", "--", relativePath);
        RunGit(repoPath, "commit", "-m", message);
        return RunGit(repoPath, "rev-parse", "HEAD").Trim();
    }

    /// <summary>Commits one file with an explicit author and author/committer date (ISO 8601).</summary>
    private static async Task<string> CommitWithMetadataAsync(
        string repoPath,
        string relativePath,
        string content,
        string subject,
        string author,
        string isoDate)
    {
        var fullPath = Path.Combine(repoPath, relativePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await File.WriteAllTextAsync(fullPath, content);
        RunGit(repoPath, "add", "--", relativePath);
        var env = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_DATE"] = isoDate,
            ["GIT_COMMITTER_DATE"] = isoDate
        };
        RunGitEnv(repoPath, env, "commit", "--author=" + author, "-m", subject);
        return RunGit(repoPath, "rev-parse", "HEAD").Trim();
    }

    /// <summary>
    /// Commits one file with the message taken verbatim from a UTF-8 file, so multi-line
    /// bodies, trailers and unusual characters reach the commit exactly as written.
    /// </summary>
    private static async Task<string> CommitWithMessageFileAsync(
        string repoPath,
        string relativePath,
        string content,
        string message)
    {
        var fullPath = Path.Combine(repoPath, relativePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await File.WriteAllTextAsync(fullPath, content);
        RunGit(repoPath, "add", "--", relativePath);

        var messagePath = Path.Combine(repoPath, ".git", "gitcraft-smoke-msg.txt");
        await File.WriteAllTextAsync(messagePath, message, new UTF8Encoding(false));
        RunGit(repoPath, "commit", "--cleanup=verbatim", "-F", messagePath);
        return RunGit(repoPath, "rev-parse", "HEAD").Trim();
    }

    private static string NormalizeNewlines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Choices that apply <paramref name="choice"/> to every conflict chunk in a document.</summary>
    private static Dictionary<int, ConflictSideChoice> AllChunksChoice(
        ConflictDocument document,
        ConflictSideChoice choice) =>
        document.Conflicts.ToDictionary(chunk => chunk.Index, _ => choice);

    /// <summary>
    /// Builds a repo, merges <c>feature</c> into <c>main</c> and leaves it stopped on a
    /// content conflict in <paramref name="relativePath"/> (common lines around the change).
    /// </summary>
    private static async Task<string> NewMergedConflictRepoAsync(
        string baseDir,
        string name,
        string relativePath = "shared.txt")
    {
        var repoPath = NewTempRepo(baseDir, name);
        await CommitFileAsync(repoPath, relativePath, "line1\nbase\nline3\n", "base");

        RunGit(repoPath, "checkout", "-b", "feature");
        await CommitFileAsync(repoPath, relativePath, "line1\ntheirs\nline3\n", "feature change");
        RunGit(repoPath, "checkout", "main");
        await CommitFileAsync(repoPath, relativePath, "line1\nours\nline3\n", "main change");

        var merge = await _git.MergeBranchAsync(repoPath, "feature");
        Assert(!merge.Success, "merge should stop on a conflict");
        return repoPath;
    }

    /// <summary>Commits a file whose bytes start with a UTF-8 BOM.</summary>
    private static async Task<string> CommitFileWithBomAsync(
        string repoPath,
        string relativePath,
        string content,
        string message)
    {
        var fullPath = Path.Combine(repoPath, relativePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var payload = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(Encoding.UTF8.GetBytes(content))
            .ToArray();
        await File.WriteAllBytesAsync(fullPath, payload);
        RunGit(repoPath, "add", "--", relativePath);
        RunGit(repoPath, "commit", "-m", message);
        return RunGit(repoPath, "rev-parse", "HEAD").Trim();
    }

    /// <summary>Commits one binary file (image fixtures, executables) and returns the new HEAD sha.</summary>
    private static async Task<string> CommitBinaryFileAsync(
        string repoPath,
        string relativePath,
        byte[] bytes,
        string message)
    {
        var fullPath = Path.Combine(repoPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await File.WriteAllBytesAsync(fullPath, bytes);
        RunGit(repoPath, "add", "--", relativePath);
        RunGit(repoPath, "commit", "-m", message);
        return RunGit(repoPath, "rev-parse", "HEAD").Trim();
    }

    /// <summary>A minimal PNG header (signature + IHDR) with filler bytes; enough for magic/dimension parsing.</summary>
    private static byte[] CreatePngBytes(int width, int height, byte fill = 0x11, int extraBytes = 32)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        bytes.AddRange(BigEndianBytes(width));
        bytes.AddRange(BigEndianBytes(height));
        bytes.AddRange(new byte[] { 8, 2, 0, 0, 0, 0, 0, 0, 0 });
        for (var i = 0; i < extraBytes; i++) bytes.Add(fill);
        return bytes.ToArray();
    }

    /// <summary>A minimal JPEG: SOI, one APP0 segment, then a SOF0 segment carrying the dimensions.</summary>
    private static byte[] CreateJpegBytes(int width, int height)
    {
        var bytes = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 };
        bytes.AddRange(new byte[] { 0xFF, 0xC0, 0x00, 0x11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1 });
        for (var i = 0; i < 16; i++) bytes.Add(0x7F);
        return bytes.ToArray();
    }

    /// <summary>A minimal GIF89a header with little-endian logical screen dimensions.</summary>
    private static byte[] CreateGifBytes(int width, int height)
    {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("GIF89a"));
        bytes.AddRange(new byte[] { (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0xF0, 0, 0 });
        for (var i = 0; i < 16; i++) bytes.Add(0x3C);
        return bytes.ToArray();
    }

    private static byte[] BigEndianBytes(int value) => new[]
    {
        (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value
    };

    private static void AssertNoNullSubjects(IReadOnlyList<CommitInfo> commits)
    {
        Assert(commits.All(c => !string.IsNullOrEmpty(c.Sha) && !string.IsNullOrEmpty(c.Subject)));
    }

    private static async Task Test(string name, Func<Task> action)
    {
        try
        {
            await action();
            _passed++;
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL  {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string? message = null)
    {
        if (!condition) throw new InvalidOperationException(message ?? "assertion failed");
    }

    /// <summary>Compares two Windows folders whatever separator style git reported them with.</summary>
    private static bool SameFolder(string left, string right) =>
        string.Equals(
            left.Replace('\\', '/').TrimEnd('/'),
            right.Replace('\\', '/').TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private static void AssertSame(string? expected, string? actual)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException($"expected '{expected}', got '{actual}'");
    }

    private static string? FindSetupScript()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "create-demo-repo.ps1")
        };

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "tools", "create-demo-repo.ps1"));
        }

        candidates.Add(Path.Combine(Environment.CurrentDirectory, "tools", "create-demo-repo.ps1"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task RunDemoSetupAsync(string script, string baseDir)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in new[]
                 {
                     "-NoLogo", "-NoProfile", "-NonInteractive",
                     "-ExecutionPolicy", "Bypass",
                     "-File", script,
                     "-Base", baseDir
                 })
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start PowerShell.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"create-demo-repo.ps1 exited with {process.ExitCode}.{Environment.NewLine}{stderr}{stdout}");
        }

        Console.WriteLine($"Demo lab rebuilt at {baseDir}");
    }

    private static string RunGit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {stderr}");
        return stdout;
    }

    private static string RunGitInput(string workingDirectory, string input, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {stderrTask.Result}");
        return stdoutTask.Result;
    }

    private static string RunGitEnv(
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var (key, value) in environment)
        {
            psi.EnvironmentVariables[key] = value;
        }

        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {stderr}");
        return stdout;
    }
}
