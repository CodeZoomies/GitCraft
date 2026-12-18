using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// All repository operations, implemented on top of the git CLI via <see cref="GitCommandRunner"/>.
/// Expected git failures are returned as <see cref="GitOperationResult"/> or empty collections;
/// only an unusable git installation may throw.
/// </summary>
public sealed class GitService : IGitService
{
    private const int DefaultMaxCommits = 200;
    private const int MaxUntrackedBytes = 2 * 1024 * 1024;
    private const int MaxUntrackedLines = 5_000;
    private const int MaxFileHistoryCommits = 500;
    private const int MaxBlameBytes = 2 * 1024 * 1024;
    private const int MaxBlameLines = 5_000;
    private const int MaxFileContentChars = 2_000_000;

    // Image/binary preview payloads (M11c): one side larger than this is reported as a
    // too-large side with its real size, never read into memory whole.
    private const int MaxImageBytes = 20 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static readonly Regex[] ProgressNoisePatterns =
    {
        new(@"^(remote:\s*)?(Enumerating|Counting|Compressing|Receiving|Resolving|Writing|Finding|Updating files|Checking out files|Checking connectivity|Delta compression|Unpacking|Expanding|Filtering)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^(remote:\s*)?Total \d+ \(delta",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
    };

    private readonly GitCommandRunner _runner;

    // The mutating operation currently running on this logical flow, if any. RunAsync
    // appends every command it executes to the scope so LogOperationAsync can store the
    // whole operation as one log entry. AsyncLocal keeps parallel tabs/flows separate.
    private readonly AsyncLocal<OperationScope?> _operationScope = new();

    // Git LFS availability probe (M15), cached per service instance (= per app session) and
    // re-probed when the configured git executable changes. The lock keeps parallel snapshot
    // refreshes from probing twice; a cancelled/timed-out probe is not cached.
    private readonly SemaphoreSlim _lfsProbeLock = new(1, 1);
    private bool? _lfsAvailable;
    private string? _lfsAvailableForExecutable;

    /// <summary>The session operation log (see <see cref="IGitService.Log"/>).</summary>
    public OperationLog Log { get; }

    /// <summary>The git executable from Settings; the runner skips it when it does not exist.</summary>
    public string? GitExecutablePath
    {
        get => _runner.ConfiguredExecutablePath;
        set => _runner.ConfiguredExecutablePath = value;
    }

    public GitService()
        : this(new GitCommandRunner(), null)
    {
    }

    public GitService(GitCommandRunner runner)
        : this(runner, null)
    {
    }

    public GitService(OperationLog log)
        : this(new GitCommandRunner(), log)
    {
    }

    public GitService(GitCommandRunner runner, OperationLog? log)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        Log = log ?? new OperationLog();
    }

    public async Task<bool> IsRepositoryAsync(string path, CancellationToken cancellationToken = default)
    {
        var workingDirectory = GetWorkingDirectory(path);
        if (workingDirectory is null)
        {
            return false;
        }

        var result = await RunAsync(
                workingDirectory,
                new[] { "rev-parse", "--is-inside-work-tree" },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded
            && string.Equals(result.StdOut.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> FindRepositoryRootAsync(string path, CancellationToken cancellationToken = default)
    {
        var workingDirectory = GetWorkingDirectory(path);
        if (workingDirectory is null)
        {
            return null;
        }

        var result = await RunAsync(
                workingDirectory,
                new[] { "-C", workingDirectory, "rev-parse", "--show-toplevel" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return null;
        }

        var root = result.StdOut.Trim();
        return root.Length == 0 ? null : NormalizeRootPath(root);
    }

    public async Task<RepositoryInfo> GetRepositoryInfoAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return new RepositoryInfo();
        }

        var headTask = RunAsync(root, new[] { "rev-parse", "HEAD" }, cancellationToken);
        var branchTask = RunAsync(root, new[] { "rev-parse", "--abbrev-ref", "HEAD" }, cancellationToken);
        var shortShaTask = RunAsync(root, new[] { "rev-parse", "--short", "HEAD" }, cancellationToken);
        var rootTask = RunAsync(root, new[] { "rev-parse", "--show-toplevel" }, cancellationToken);
        var remotesTask = RunAsync(root, new[] { "remote" }, cancellationToken);
        var gitDirTask = RunAsync(root, new[] { "rev-parse", "--absolute-git-dir" }, cancellationToken);
        var conflictsTask = RunAsync(
            root,
            new[] { "diff", "--name-only", "-z", "--diff-filter=U" },
            cancellationToken);

        await Task.WhenAll(headTask, branchTask, shortShaTask, rootTask, remotesTask, gitDirTask, conflictsTask)
            .ConfigureAwait(false);

        var headResult = await headTask.ConfigureAwait(false);
        var branchResult = await branchTask.ConfigureAwait(false);
        var shortShaResult = await shortShaTask.ConfigureAwait(false);
        var rootResult = await rootTask.ConfigureAwait(false);
        var remotesResult = await remotesTask.ConfigureAwait(false);
        var gitDirResult = await gitDirTask.ConfigureAwait(false);
        var conflictsResult = await conflictsTask.ConfigureAwait(false);

        var rootPath = rootResult.Succeeded && rootResult.StdOut.Trim().Length > 0
            ? NormalizeRootPath(rootResult.StdOut.Trim())
            : NormalizeRootPath(root);

        var headSha = headResult.Succeeded ? headResult.StdOut.Trim() : string.Empty;

        var currentBranch = string.Empty;
        var isDetached = false;

        if (branchResult.Succeeded)
        {
            var abbreviated = branchResult.StdOut.Trim();
            if (string.Equals(abbreviated, "HEAD", StringComparison.Ordinal))
            {
                if (headSha.Length > 0)
                {
                    isDetached = true;
                    currentBranch = shortShaResult.Succeeded && shortShaResult.StdOut.Trim().Length > 0
                        ? shortShaResult.StdOut.Trim()
                        : ShortSha(headSha);
                }
            }
            else if (abbreviated.Length > 0)
            {
                currentBranch = abbreviated;
            }
        }

        if (!isDetached && currentBranch.Length == 0)
        {
            // Empty repository (unborn branch): HEAD is symbolic but rev-parse HEAD has no object.
            var symbolic = await RunAsync(root, new[] { "symbolic-ref", "--short", "HEAD" }, cancellationToken)
                .ConfigureAwait(false);
            if (symbolic.Succeeded && symbolic.StdOut.Trim().Length > 0)
            {
                currentBranch = symbolic.StdOut.Trim();
            }
            else if (headSha.Length > 0)
            {
                isDetached = true;
                currentBranch = shortShaResult.Succeeded && shortShaResult.StdOut.Trim().Length > 0
                    ? shortShaResult.StdOut.Trim()
                    : ShortSha(headSha);
            }
        }

        string? upstream = null;
        var upstreamResult = await RunAsync(
                root,
                new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" },
                cancellationToken)
            .ConfigureAwait(false);
        if (upstreamResult.Succeeded && upstreamResult.StdOut.Trim().Length > 0)
        {
            upstream = upstreamResult.StdOut.Trim();
        }

        var ahead = 0;
        var behind = 0;
        if (upstream is not null)
        {
            var counts = await RunAsync(
                    root,
                    new[] { "rev-list", "--left-right", "--count", upstream + "...HEAD" },
                    cancellationToken)
                .ConfigureAwait(false);

            if (counts.Succeeded)
            {
                var parts = counts.StdOut.Trim().Split(
                    new[] { ' ', '\t', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var behindCount)
                    && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var aheadCount))
                {
                    // --left-right prints "<upstream-only> <HEAD-only>" = behind, ahead.
                    behind = behindCount;
                    ahead = aheadCount;
                }
            }
        }

        var remotes = ParseLines(remotesResult.Succeeded ? remotesResult.StdOut : string.Empty);

        // The git directory (not "<root>/.git") is where git records a stopped operation;
        // resolving it through git also covers linked worktrees and submodules.
        var gitDir = gitDirResult.Succeeded ? gitDirResult.StdOut.Trim() : string.Empty;
        var operation = DetectOperationInGitDir(gitDir);
        var conflictedFileCount = conflictsResult.Succeeded
            ? CountNulSeparated(conflictsResult.StdOut)
            : 0;

        return new RepositoryInfo
        {
            RootPath = rootPath,
            Name = GetFolderName(rootPath),
            CurrentBranch = currentBranch,
            HeadSha = headSha,
            Upstream = upstream,
            Ahead = ahead,
            Behind = behind,
            IsDetached = isDetached,
            Remotes = remotes,
            Operation = operation,
            ConflictedFileCount = conflictedFileCount
        };
    }

    public async Task<IReadOnlyList<ChangeEntry>> GetChangesAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<ChangeEntry>();
        }

        var result = await RunAsync(
                root,
                new[] { "status", "--porcelain=v1", "-z", "--untracked-files=all" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return Array.Empty<ChangeEntry>();
        }

        return ParseStatus(result.StdOut);
    }

    public async Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<BranchInfo>();
        }

        const string format =
            "%(refname)%09%(refname:short)%09%(objectname)%09%(objectname:short)%09%(upstream:short)%09%(HEAD)%09%(symref)%09%(upstream:track)";

        var result = await RunAsync(
                root,
                new[] { "for-each-ref", "--format=" + format, "refs/heads", "refs/remotes" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return Array.Empty<BranchInfo>();
        }

        var branches = new List<BranchInfo>();

        foreach (var line in SplitLines(result.StdOut))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split('\t');
            var fullName = Field(fields, 0);
            if (fullName.Length == 0)
            {
                continue;
            }

            // refs/remotes/origin/HEAD -> refs/remotes/origin/main is a symbolic alias, not a branch.
            var symref = Field(fields, 6);
            if (symref.Length > 0)
            {
                continue;
            }

            var shortName = Field(fields, 1);
            if (shortName.Length == 0)
            {
                continue;
            }

            var isRemote = fullName.StartsWith("refs/remotes/", StringComparison.Ordinal);
            var isLocal = fullName.StartsWith("refs/heads/", StringComparison.Ordinal);
            if (!isRemote && !isLocal)
            {
                continue;
            }

            var upstreamField = Field(fields, 4);
            var headField = Field(fields, 5);
            var upstreamTrack = Field(fields, 7);
            var isCurrent = headField == "*";

            string? remoteName = null;
            if (isRemote)
            {
                var slash = shortName.IndexOf('/');
                if (slash > 0)
                {
                    remoteName = shortName[..slash];
                }
            }

            branches.Add(new BranchInfo
            {
                Name = shortName,
                FullName = fullName,
                TipSha = Field(fields, 2),
                ShortSha = Field(fields, 3),
                IsRemote = isRemote,
                IsCurrent = isCurrent,
                IsHead = isCurrent,
                Upstream = upstreamField.Length == 0 ? null : upstreamField,
                IsUpstreamGone = isLocal && upstreamTrack.Contains("gone", StringComparison.OrdinalIgnoreCase),
                RemoteName = remoteName
            });
        }

        branches.Sort(static (a, b) =>
        {
            if (a.IsCurrent != b.IsCurrent)
            {
                return a.IsCurrent ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        await AssignBranchParentsAsync(root, branches, cancellationToken).ConfigureAwait(false);
        await ApplyReflogParentsAsync(root, branches, cancellationToken).ConfigureAwait(false);
        await ApplyBranchHygieneAsync(root, branches, cancellationToken).ConfigureAwait(false);

        return branches;
    }

    /// <summary>
    /// Fills the branch-hygiene fields the sidebar shows: which local branches are already
    /// merged into the current HEAD (<c>git branch --merged HEAD</c>, one call) and each local
    /// branch's ahead/behind counts against its upstream
    /// (<c>git rev-list --left-right --count &lt;upstream&gt;...&lt;branch&gt;</c>, locals only so
    /// the cost stays proportional to the local branch count). Failures degrade to the defaults
    /// (not merged, 0/0) — the branch list itself must never fail over hygiene data.
    /// </summary>
    private async Task ApplyBranchHygieneAsync(
        string root,
        List<BranchInfo> branches,
        CancellationToken cancellationToken)
    {
        var locals = branches.Where(b => !b.IsRemote && b.Name.Length > 0).ToList();
        if (locals.Count == 0)
        {
            return;
        }

        var mergedResult = await RunAsync(
                root,
                new[] { "branch", "--merged", "HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        if (mergedResult.Succeeded)
        {
            var merged = ParseMergedBranchNames(mergedResult.StdOut);
            foreach (var branch in locals)
            {
                if (merged.Contains(branch.Name))
                {
                    branch.IsMergedIntoCurrent = true;
                }
            }
        }

        var tracked = locals
            .Where(b => !string.IsNullOrWhiteSpace(b.Upstream)
                        && !b.IsUpstreamGone
                        && !b.Upstream!.StartsWith("-", StringComparison.Ordinal)
                        && !b.Name.StartsWith("-", StringComparison.Ordinal))
            .ToList();
        if (tracked.Count == 0)
        {
            return;
        }

        await Task.WhenAll(tracked.Select(async branch =>
        {
            // The full ref name on the branch side avoids resolving a same-named tag instead.
            var revs = branch.Upstream + "..." + (branch.FullName.Length > 0 ? branch.FullName : branch.Name);
            var counts = await RunAsync(
                    root,
                    new[] { "rev-list", "--left-right", "--count", revs },
                    cancellationToken)
                .ConfigureAwait(false);
            if (counts.Succeeded
                && TryParseLeftRightCounts(counts.StdOut, out var behind, out var ahead))
            {
                branch.Behind = behind;
                branch.Ahead = ahead;
            }
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses <c>git branch --merged</c> output. Each line carries a two-column marker
    /// ("* " current, "+ " checked out in a linked worktree, "  " otherwise) before the name.
    /// </summary>
    private static HashSet<string> ParseMergedBranchNames(string output)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in SplitLines(output))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var name = line.Length > 2 && line[1] == ' ' && (line[0] == '*' || line[0] == '+' || line[0] == ' ')
                ? line[2..].Trim()
                : line.Trim();
            if (name.Length > 0)
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// Parses <c>git rev-list --left-right --count A...B</c> output ("&lt;A-only&gt; &lt;B-only&gt;")
    /// into behind (A-only) and ahead (B-only) counts.
    /// </summary>
    private static bool TryParseLeftRightCounts(string output, out int behind, out int ahead)
    {
        behind = 0;
        ahead = 0;
        var parts = output.Trim().Split(
            new[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
               && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out behind)
               && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ahead);
    }

    public async Task<IReadOnlyList<StashEntry>> GetStashesAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<StashEntry>();
        }

        var result = await RunAsync(
                root,
                new[] { "stash", "list", "--format=%gd%x09%gs%x09%H" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return Array.Empty<StashEntry>();
        }

        var stashes = new List<StashEntry>();
        foreach (var line in SplitLines(result.StdOut))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split('\t');
            var refName = Field(fields, 0);
            if (refName.Length == 0)
            {
                continue;
            }

            var (branch, message) = ParseStashSubject(Field(fields, 1));
            stashes.Add(new StashEntry
            {
                Index = stashes.Count,
                RefName = refName,
                Message = message,
                Branch = branch,
                TipSha = Field(fields, 2)
            });
        }

        return stashes;
    }

    public async Task<IReadOnlyList<TagInfo>> GetTagsAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<TagInfo>();
        }

        // NUL separators keep names and messages containing tabs or spaces unambiguous. The peeled
        // object name (*objectname) is only present for annotated tags and is the commit to display.
        const string format =
            "%(refname:short)%00%(objectname)%00%(*objectname)%00%(contents:subject)%00%(creatordate:iso-strict)%00%(taggername)";

        var result = await RunAsync(
                root,
                new[] { "for-each-ref", "--format=" + format, "refs/tags" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return Array.Empty<TagInfo>();
        }

        var tags = new List<TagInfo>();
        foreach (var line in SplitLines(result.StdOut))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split('\0');
            var name = Field(fields, 0);
            if (name.Length == 0)
            {
                continue;
            }

            var objectSha = Field(fields, 1);
            var peeledSha = Field(fields, 2);
            var isAnnotated = peeledSha.Length > 0;
            var targetSha = isAnnotated ? peeledSha : objectSha;
            if (targetSha.Length == 0)
            {
                continue;
            }

            DateTimeOffset? createdAt = null;
            var dateText = Field(fields, 4);
            if (isAnnotated
                && DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                createdAt = parsed;
            }

            var creator = Field(fields, 5).Trim();
            tags.Add(new TagInfo
            {
                Name = name,
                TargetSha = targetSha,
                TargetShortSha = ShortSha(targetSha),
                IsAnnotated = isAnnotated,
                Message = isAnnotated ? Field(fields, 3) : string.Empty,
                CreatedAt = createdAt,
                Creator = creator.Length == 0 ? null : creator
            });
        }

        return tags;
    }

    public async Task<IReadOnlyList<ReflogEntry>> GetReflogAsync(
        string root,
        int maxEntries = 300,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null || maxEntries <= 0)
        {
            return Array.Empty<ReflogEntry>();
        }

        // Keep the cap small enough to render instantly; a long reflog is not more useful.
        var limit = Math.Min(maxEntries, 1_000);

        // %H (not %h) keeps enough information to reset to the entry exactly, while %h is what the
        // reader expects to see. NUL separators make the action text safe to parse.
        const string format = "%H%x00%h%x00%gd%x00%gs%x00%cd";

        var result = await RunAsync(
                root,
                new[]
                {
                    "reflog",
                    "--date=iso-strict",
                    "-n", limit.ToString(CultureInfo.InvariantCulture),
                    "--format=" + format
                },
                cancellationToken)
            .ConfigureAwait(false);

        // An empty repository has no reflog at all; that is a normal state, not an error.
        if (!result.Succeeded)
        {
            return Array.Empty<ReflogEntry>();
        }

        var entries = new List<ReflogEntry>();
        foreach (var line in SplitLines(result.StdOut))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split('\0');
            var sha = Field(fields, 0);
            if (sha.Length == 0)
            {
                continue;
            }

            DateTimeOffset? date = null;
            var dateText = Field(fields, 4);
            if (DateTimeOffset.TryParse(
                    dateText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsedDate))
            {
                date = parsedDate;
            }

            var selector = Field(fields, 2);
            entries.Add(new ReflogEntry
            {
                Sha = sha,
                ShortSha = Field(fields, 1),
                Selector = selector,
                Action = Field(fields, 3),
                Date = date,
                IsHead = selector.StartsWith("HEAD", StringComparison.OrdinalIgnoreCase)
            });
        }

        return entries;
    }

    /// <summary>
    /// Git records "branch: Created from &lt;start&gt;" in each local branch's reflog. That is the
    /// exact parent when a branch was just created from another branch (even before it has its
    /// own commits), so it takes precedence over the commit-graph heuristic.
    /// </summary>
    private async Task ApplyReflogParentsAsync(
        string root,
        List<BranchInfo> branches,
        CancellationToken cancellationToken)
    {
        var locals = branches.Where(b => !b.IsRemote && !string.IsNullOrEmpty(b.Name)).ToList();
        if (locals.Count < 2)
        {
            return;
        }

        var gitDirResult = await RunAsync(
                root,
                new[] { "rev-parse", "--absolute-git-dir" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!gitDirResult.Succeeded)
        {
            return;
        }

        var gitDir = gitDirResult.StdOut.Trim();
        if (gitDir.Length == 0 || !Directory.Exists(gitDir))
        {
            return;
        }

        var byName = new Dictionary<string, BranchInfo>(StringComparer.Ordinal);
        foreach (var branch in locals)
        {
            byName[branch.Name] = branch;
        }

        const string createdPrefix = "branch: Created from ";

        foreach (var branch in locals)
        {
            var relative = Path.Combine(
                "logs",
                ("refs/heads/" + branch.Name).Replace('/', Path.DirectorySeparatorChar));
            var path = Path.Combine(gitDir, relative);

            string? firstLine;
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                using var reader = new StreamReader(path);
                firstLine = reader.ReadLine();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (string.IsNullOrEmpty(firstLine))
            {
                continue;
            }

            var tab = firstLine.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            var message = firstLine[(tab + 1)..];
            if (!message.StartsWith(createdPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var start = message[createdPrefix.Length..].Trim().Trim('\'', '"');
            if (start.Length == 0 || string.Equals(start, "HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            if (byName.TryGetValue(start, out var parent) && !ReferenceEquals(parent, branch))
            {
                branch.ParentFullName = parent.FullName;
            }
        }
    }

    /// <summary>
    /// Infers which branch each branch was created from. Git does not store that, so this walks
    /// the first-parent history of every branch tip and picks the branch whose history diverged
    /// most recently. Branches that are ancestors of another branch are never nested below it.
    /// </summary>
    private async Task AssignBranchParentsAsync(
        string root,
        List<BranchInfo> branches,
        CancellationToken cancellationToken)
    {
        if (branches.Count < 2)
        {
            return;
        }

        var tips = branches
            .Select(b => b.TipSha)
            .Where(sha => sha.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (tips.Count < 2)
        {
            return;
        }

        // One process gives us the whole (bounded) commit graph. The cap keeps this fast on
        // very large repositories; branches older than the cap simply become roots.
        const int maxCommits = 20_000;
        var arguments = new List<string> { "rev-list", "--parents", "--max-count=" + maxCommits };
        arguments.AddRange(tips);

        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromSeconds(60))
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return;
        }

        var firstParent = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var line in SplitLines(result.StdOut))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            firstParent[parts[0]] = parts.Length > 1 ? parts[1] : null;
        }

        var chains = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var chainIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        foreach (var branch in branches)
        {
            var chain = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? current = branch.TipSha;

            while (!string.IsNullOrEmpty(current)
                   && firstParent.ContainsKey(current)
                   && seen.Add(current))
            {
                chain.Add(current);
                current = firstParent[current];
            }

            chains[branch.FullName] = chain;

            var index = new Dictionary<string, int>(chain.Count, StringComparer.Ordinal);
            for (var i = 0; i < chain.Count; i++)
            {
                index[chain[i]] = i;
            }

            chainIndex[branch.FullName] = index;
        }

        foreach (var group in branches.GroupBy(GetGroupKey, StringComparer.Ordinal))
        {
            var siblings = group.ToList();
            var defaultBranch = FindDefaultBranch(siblings);

            foreach (var child in siblings)
            {
                if (ReferenceEquals(child, defaultBranch))
                {
                    child.ParentFullName = null;
                    continue;
                }

                var rootOffset = defaultBranch is null ? -1 : ForkOffset(child, defaultBranch, chains, chainIndex);
                BranchInfo? bestAncestor = null;
                var bestAncestorOffset = int.MaxValue;
                BranchInfo? bestFork = null;
                var bestForkOffset = int.MaxValue;

                foreach (var candidate in siblings)
                {
                    if (ReferenceEquals(candidate, child) || ReferenceEquals(candidate, defaultBranch))
                    {
                        continue;
                    }

                    // The candidate contains this branch's tip, so the candidate is a descendant.
                    // Nesting below it would create a cycle.
                    if (IsDescendantOf(candidate, child, chainIndex))
                    {
                        continue;
                    }

                    var offset = ForkOffset(child, candidate, chains, chainIndex);
                    if (offset < 0)
                    {
                        continue;
                    }

                    if (IsAncestorOf(candidate, child, chainIndex))
                    {
                        // The branch was created from this one: the closest ancestor wins.
                        if (offset < bestAncestorOffset)
                        {
                            bestAncestor = candidate;
                            bestAncestorOffset = offset;
                        }
                    }
                    else if (offset < bestForkOffset)
                    {
                        bestFork = candidate;
                        bestForkOffset = offset;
                    }
                }

                // Prefer a real ancestor. Otherwise nest below a branch that shares a more
                // recent fork than the default branch, and fall back to the default branch.
                BranchInfo? parent = null;
                if (bestAncestor is not null)
                {
                    parent = bestAncestor;
                }
                else if (bestFork is not null && (rootOffset < 0 || bestForkOffset < rootOffset))
                {
                    parent = bestFork;
                }
                else if (rootOffset >= 0)
                {
                    parent = defaultBranch;
                }

                child.ParentFullName = parent?.FullName;
            }
        }

        // Defensive: the heuristic can only produce a cycle when branches share a fork point,
        // but a cycle would hide branches from the sidebar, so break any that appear.
        var byName = branches
            .Where(b => !string.IsNullOrEmpty(b.FullName))
            .GroupBy(b => b.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var branch in branches)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { branch.FullName };
            var current = branch.ParentFullName;
            var guard = 0;

            while (!string.IsNullOrEmpty(current) && guard++ <= branches.Count)
            {
                if (!seen.Add(current))
                {
                    branch.ParentFullName = null;
                    break;
                }

                current = byName.TryGetValue(current, out var parent) ? parent.ParentFullName : null;
            }
        }
    }

    private static string GetGroupKey(BranchInfo branch) =>
        branch.IsRemote ? branch.RemoteName ?? string.Empty : string.Empty;

    private static BranchInfo? FindDefaultBranch(IReadOnlyList<BranchInfo> branches)
    {
        static string Leaf(BranchInfo branch)
        {
            var name = branch.Name;
            if (branch.IsRemote && !string.IsNullOrEmpty(branch.RemoteName)
                && name.StartsWith(branch.RemoteName + "/", StringComparison.Ordinal))
            {
                return name[(branch.RemoteName.Length + 1)..];
            }

            return name;
        }

        return branches.FirstOrDefault(b => string.Equals(Leaf(b), "main", StringComparison.OrdinalIgnoreCase))
               ?? branches.FirstOrDefault(b => string.Equals(Leaf(b), "master", StringComparison.OrdinalIgnoreCase))
               ?? branches.FirstOrDefault(b => string.Equals(Leaf(b), "trunk", StringComparison.OrdinalIgnoreCase))
               ?? branches.FirstOrDefault(b => b.IsCurrent);
    }

    private static int ForkOffset(
        BranchInfo child,
        BranchInfo parent,
        IReadOnlyDictionary<string, List<string>> chains,
        IReadOnlyDictionary<string, Dictionary<string, int>> chainIndex)
    {
        if (!chains.TryGetValue(child.FullName, out var chain)
            || !chainIndex.TryGetValue(parent.FullName, out var parentIndex))
        {
            return -1;
        }

        for (var i = 0; i < chain.Count; i++)
        {
            if (parentIndex.ContainsKey(chain[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsDescendantOf(
        BranchInfo candidate,
        BranchInfo child,
        IReadOnlyDictionary<string, Dictionary<string, int>> chainIndex)
    {
        if (string.Equals(candidate.TipSha, child.TipSha, StringComparison.Ordinal))
        {
            // Same tip: never create an edge between two labels pointing at one commit.
            return true;
        }

        return chainIndex.TryGetValue(candidate.FullName, out var index)
               && index.TryGetValue(child.TipSha, out var position)
               && position > 0;
    }

    /// <summary>True when <paramref name="candidate"/>'s tip is part of the child's own history.</summary>
    private static bool IsAncestorOf(
        BranchInfo candidate,
        BranchInfo child,
        IReadOnlyDictionary<string, Dictionary<string, int>> chainIndex)
    {
        return chainIndex.TryGetValue(child.FullName, out var index)
               && index.TryGetValue(candidate.TipSha, out var position)
               && position > 0;
    }

    public Task<IReadOnlyList<CommitInfo>> GetCommitsAsync(
        string root,
        int maxCount = 200,
        bool includeRemoteBranches = true,
        CancellationToken cancellationToken = default) =>
        GetCommitsAsync(
            root,
            new HistoryQuery { MaxCount = maxCount, IncludeRemoteBranches = includeRemoteBranches },
            cancellationToken);

    /// <summary>
    /// Fetches commits for <paramref name="query"/>. Author, path and date range are passed to
    /// git so only matching commits come back (that is what makes History search useful past the
    /// first page); <see cref="HistoryQuery.Text"/> is intentionally not a git argument — the
    /// text search keeps running client-side over the returned rows. Invalid filter values
    /// (leading <c>-</c>, a path outside the repository, an inverted date range) return an
    /// empty list instead of reaching the command line.
    /// The full message (<c>%B</c>) rides along in the same invocation: timing the log with and
    /// without it on a real repository showed no measurable difference (one process either way,
    /// and the per-branch containment below dominates the cost), so bodies stay eager rather
    /// than needing a lazy per-commit fetch.
    /// </summary>
    public async Task<IReadOnlyList<CommitInfo>> GetCommitsAsync(
        string root,
        HistoryQuery? query,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<CommitInfo>();
        }

        query ??= new HistoryQuery();
        var limit = HistoryQuery.ClampMaxCount(query.MaxCount);

        var author = query.Author?.Trim();
        if (!string.IsNullOrEmpty(author)
            && (author.StartsWith("-", StringComparison.Ordinal)
                || author.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0))
        {
            return Array.Empty<CommitInfo>();
        }

        string? path = null;
        if (!string.IsNullOrWhiteSpace(query.Path))
        {
            path = NormalizeRepoFilePath(root, query.Path);
            if (path is null)
            {
                return Array.Empty<CommitInfo>();
            }
        }

        if (query.Since is { } since && query.Until is { } until && since > until)
        {
            return Array.Empty<CommitInfo>();
        }

        // Log every local branch and, by default, every remote-tracking branch. Remote branches
        // are where most feature work lives between PRs, so omitting them made merged histories
        // look like a single straight line. Parents always follow their children (topo order).
        // %B (the whole message, newlines and trailers included) is the last field, just before
        // the \x1e record separator; the parser is built to be robust when a body happens to
        // contain separator-like text.
        var arguments = new List<string>
        {
            "log",
            "-n",
            limit.ToString(CultureInfo.InvariantCulture),
            "--date=iso-strict",
            "--pretty=format:%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%P%x1f%D%x1f%s%x1f%B%x1e",
            "--no-color",
            "--no-show-signature",
            "--topo-order"
        };
        if (!string.IsNullOrEmpty(author))
        {
            arguments.Add("--author=" + author);
        }

        if (query.Since is { } sinceValue)
        {
            arguments.Add("--since=" + FormatHistoryDate(sinceValue));
        }

        if (query.Until is { } untilValue)
        {
            arguments.Add("--until=" + FormatHistoryDate(untilValue));
        }

        arguments.Add("--branches");
        if (query.IncludeRemoteBranches) arguments.Add("--remotes");
        arguments.Add("HEAD");

        if (path is not null)
        {
            // No --follow here: the History list is about commits touching this path now,
            // not about tracing one file across renames (the file-history view does that).
            arguments.Add("--");
            arguments.Add(path);
        }

        var result = await RunAsync(root, arguments, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            // An empty repository has no commits; that is not an error for the UI.
            return Array.Empty<CommitInfo>();
        }

        var commits = ParseCommits(result.StdOut);
        if (commits.Count > 0)
        {
            CommitGraphLayout.Apply(commits);
            await AttachContainingBranchesAsync(root, commits, limit, cancellationToken)
                .ConfigureAwait(false);
        }

        return commits;
    }

    private static string FormatHistoryDate(DateTimeOffset value) =>
        value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// Fills <see cref="CommitInfo.ContainingBranches"/> with the local branches whose history includes
    /// each commit, current branch first. Git has no "branch a commit was made on" field; this is the
    /// accurate thing the UI can show.
    /// </summary>
    private async Task AttachContainingBranchesAsync(
        string root,
        IReadOnlyList<CommitInfo> commits,
        int maxCount,
        CancellationToken cancellationToken)
    {
        var wanted = new HashSet<string>(
            commits.Select(commit => commit.Sha),
            StringComparer.OrdinalIgnoreCase);

        var refs = await RunAsync(
                root,
                new[] { "for-each-ref", "--format=%(HEAD)%(refname:short)", "refs/heads" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!refs.Succeeded || string.IsNullOrWhiteSpace(refs.StdOut))
        {
            return;
        }

        var branches = new List<(string Name, bool IsCurrent)>();
        foreach (var raw in refs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var isCurrent = line[0] == '*';
            var name = line[(isCurrent ? 1 : 0)..].Trim();
            if (name.Length > 0)
            {
                branches.Add((name, isCurrent));
            }
        }

        if (branches.Count == 0)
        {
            return;
        }

        // Current branch first, then alphabetical, so the chips read naturally.
        branches = branches
            .OrderByDescending(branch => branch.IsCurrent)
            .ThenBy(branch => branch.Name, StringComparer.Ordinal)
            .ToList();

        var containment = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // Collect each branch's hits independently, then merge them in branch order. Appending
        // directly from the parallel tasks made the resulting order depend on which git process
        // finished first, which broke the documented "current branch first" ordering.
        var tasks = branches.Select(async branch =>
        {
            var rev = await RunAsync(
                    root,
                    new[] { "rev-list", "-n", maxCount.ToString(CultureInfo.InvariantCulture), branch.Name },
                    cancellationToken)
                .ConfigureAwait(false);

            if (!rev.Succeeded)
            {
                return (branch.Name, Shas: (List<string>?)null);
            }

            var hits = new List<string>();
            foreach (var raw in rev.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var sha = raw.TrimEnd('\r');
                if (wanted.Contains(sha))
                {
                    hits.Add(sha);
                }
            }

            return (branch.Name, Shas: (List<string>?)hits);
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var result in results)
        {
            if (result.Shas is null)
            {
                continue;
            }

            foreach (var sha in result.Shas)
            {
                if (!containment.TryGetValue(sha, out var list))
                {
                    containment[sha] = list = new List<string>();
                }

                list.Add(result.Name);
            }
        }

        foreach (var commit in commits)
        {
            if (containment.TryGetValue(commit.Sha, out var list))
            {
                commit.ContainingBranches = list;
            }
        }
    }

    public Task<RepositorySnapshot> GetSnapshotAsync(
        string root,
        int maxCommits = 200,
        bool includeRemoteBranches = true,
        CancellationToken cancellationToken = default) =>
        GetSnapshotAsync(
            root,
            new HistoryQuery { MaxCount = maxCommits, IncludeRemoteBranches = includeRemoteBranches },
            cancellationToken);

    public async Task<RepositorySnapshot> GetSnapshotAsync(
        string root,
        HistoryQuery? query,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return RepositorySnapshot.Empty;
        }

        var infoTask = GetRepositoryInfoAsync(root, cancellationToken);
        var branchesTask = GetBranchesAsync(root, cancellationToken);
        var stashesTask = GetStashesAsync(root, cancellationToken);
        var tagsTask = GetTagsAsync(root, cancellationToken);
        var commitsTask = GetCommitsAsync(root, query ?? new HistoryQuery(), cancellationToken);
        var changesTask = GetChangesAsync(root, cancellationToken);

        // LFS files ride along once per refresh, but only when git-lfs answered the probe:
        // repositories without LFS (the common case) pay one cached check, nothing more.
        var lfsTask = GetLfsFilesAsync(root, cancellationToken);

        await Task.WhenAll(infoTask, branchesTask, stashesTask, tagsTask, commitsTask, changesTask, lfsTask)
            .ConfigureAwait(false);

        var changes = await changesTask.ConfigureAwait(false);
        var lfsFiles = await lfsTask.ConfigureAwait(false);
        if (lfsFiles.Count > 0)
        {
            var lfsPaths = new HashSet<string>(
                lfsFiles.Select(file => file.Path),
                StringComparer.Ordinal);
            foreach (var change in changes)
            {
                if (lfsPaths.Contains(change.Path))
                {
                    change.IsLfs = true;
                }
            }
        }

        return new RepositorySnapshot
        {
            Info = await infoTask.ConfigureAwait(false),
            Branches = await branchesTask.ConfigureAwait(false),
            Stashes = await stashesTask.ConfigureAwait(false),
            Tags = await tagsTask.ConfigureAwait(false),
            Changes = changes,
            Commits = await commitsTask.ConfigureAwait(false),
            LfsFiles = lfsFiles
        };
    }

    public async Task<DiffDocument> GetChangeDiffAsync(
        string root,
        ChangeEntry entry,
        bool staged,
        DiffOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
        {
            return DiffDocument.Empty;
        }

        var path = NormalizeRepoPath(entry.Path);
        if (path.Length == 0)
        {
            return DiffDocument.Empty;
        }

        if (entry.IsUntracked || entry.Kind == ChangeKind.Untracked)
        {
            return await BuildUntrackedDiffAsync(root, path, cancellationToken).ConfigureAwait(false);
        }

        if (GetWorkingDirectory(root) is null)
        {
            return DiffDocument.Empty;
        }

        var diffArguments = staged
            ? new List<string> { "diff", "--cached", "--no-color", "-M" }
            : new List<string> { "diff", "--no-color", "-M" };

        ApplyDiffOptions(diffArguments, options);

        diffArguments.Add("--");

        diffArguments.Add(path);

        // Include the source path for renames so git can emit rename metadata even when the
        // caller selected only the new path.
        if (!string.IsNullOrWhiteSpace(entry.OriginalPath))
        {
            var originalPath = NormalizeRepoPath(entry.OriginalPath);
            if (originalPath.Length > 0 && !string.Equals(originalPath, path, StringComparison.Ordinal))
            {
                diffArguments.Add(originalPath);
            }
        }

        var result = await RunAsync(root, diffArguments, cancellationToken, TimeSpan.FromSeconds(60))
            .ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return DiffDocument.Empty;
        }

        return DiffParser.Parse(result.StdOut);
    }

    public async Task<DiffDocument> GetCommitDiffAsync(
        string root,
        string sha,
        DiffOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sha) || GetWorkingDirectory(root) is null)
        {
            return DiffDocument.Empty;
        }

        sha = sha.Trim();

        var parentsResult = await RunAsync(
                root,
                new[] { "rev-list", "--parents", "-n", "1", sha },
                cancellationToken)
            .ConfigureAwait(false);

        var parentCount = 0;
        if (parentsResult.Succeeded)
        {
            var tokens = parentsResult.StdOut.Trim().Split(
                new[] { ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);
            // "sha parent1 parent2" -> 3 tokens means a merge.
            parentCount = tokens.Length;
        }

        GitCommandResult result;
        if (parentCount > 2)
        {
            var arguments = new List<string> { "diff", "--no-color", "-M" };
            ApplyDiffOptions(arguments, options);
            arguments.Add(sha + "^1");
            arguments.Add(sha);
            arguments.Add("--");

            result = await RunAsync(
                    root,
                    arguments,
                    cancellationToken,
                    TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);
        }
        else
        {
            var arguments = new List<string>
            {
                "show", "--no-color", "--no-show-signature", "--format=", "--patch", "--find-renames"
            };
            ApplyDiffOptions(arguments, options);
            arguments.Add(sha);
            arguments.Add("--");

            result = await RunAsync(
                    root,
                    arguments,
                    cancellationToken,
                    TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);
        }

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return DiffDocument.Empty;
        }

        return DiffParser.Parse(result.StdOut);
    }

    public async Task<IReadOnlyList<FileHistoryEntry>> GetFileHistoryAsync(
        string root,
        string path,
        int maxCount = DefaultMaxCommits,
        bool followRenames = true,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<FileHistoryEntry>();
        }

        var relative = NormalizeRepoFilePath(root, path);
        if (relative is null)
        {
            return Array.Empty<FileHistoryEntry>();
        }

        var limit = maxCount <= 0
            ? DefaultMaxCommits
            : Math.Min(maxCount, MaxFileHistoryCommits);

        // NUL-separated fields keep author names and subjects unambiguous, and --name-status
        // follows each commit line with "<status>\t<path>[\t<new path>]" — one per commit for a
        // single-file pathspec. ParseCommits-style parsing plus that status line is all we need.
        const string format = "%H%x00%h%x00%an%x00%ae%x00%aI%x00%s";

        var arguments = new List<string>
        {
            "log",
            "-n", limit.ToString(CultureInfo.InvariantCulture),
            "--no-color",
            "--no-show-signature",
            "--find-renames",
            "--name-status",
            "--format=" + format
        };
        if (followRenames)
        {
            arguments.Add("--follow");
        }

        arguments.Add("--");
        arguments.Add(relative);

        // --follow re-walks rename chains; give it longer than a plain log, but it is still a
        // read the user is waiting on, so keep a bound.
        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromSeconds(60))
            .ConfigureAwait(false);

        // No commits yet (or a path git has never seen) is a normal empty history, not an error.
        if (!result.Succeeded)
        {
            return Array.Empty<FileHistoryEntry>();
        }

        return ParseFileHistory(result.StdOut, relative);
    }

    /// <summary>
    /// Splits <c>git log --name-status</c> output into one entry per commit: a NUL-separated
    /// commit line, then its status line. Anything else (blank separators) is ignored.
    /// </summary>
    private static IReadOnlyList<FileHistoryEntry> ParseFileHistory(string output, string fallbackPath)
    {
        if (string.IsNullOrEmpty(output))
        {
            return Array.Empty<FileHistoryEntry>();
        }

        var entries = new List<FileHistoryEntry>();

        CommitInfo? pendingCommit = null;
        var pendingKind = ChangeKind.Unknown;
        var pendingPath = fallbackPath;
        string? pendingOldPath = null;
        var pendingHasStatus = false;

        void Flush()
        {
            if (pendingCommit is null)
            {
                return;
            }

            entries.Add(new FileHistoryEntry
            {
                Commit = pendingCommit,
                Kind = pendingKind,
                Path = pendingPath,
                OldPath = pendingOldPath
            });
            pendingCommit = null;
            pendingHasStatus = false;
        }

        foreach (var line in SplitLines(output))
        {
            if (line.Contains('\0'))
            {
                var fields = line.Split('\0');
                var sha = Field(fields, 0);
                if (fields.Length >= 6 && sha.Length >= 4 && sha.All(static c => char.IsAsciiHexDigit(c)))
                {
                    Flush();

                    var date = DateTimeOffset.TryParse(
                        fields[4],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var parsedDate)
                        ? parsedDate
                        : default;

                    pendingCommit = new CommitInfo
                    {
                        Sha = sha,
                        ShortSha = Field(fields, 1),
                        Author = fields[2],
                        AuthorEmail = fields[3],
                        Date = date,
                        Subject = string.Join("\0", fields[5..])
                    };
                    pendingKind = ChangeKind.Unknown;
                    pendingPath = fallbackPath;
                    pendingOldPath = null;
                    pendingHasStatus = false;
                }

                continue;
            }

            if (pendingCommit is null || pendingHasStatus)
            {
                continue;
            }

            if (TryParseNameStatusLine(line, out var kind, out var statusPath, out var statusOldPath))
            {
                pendingKind = kind;
                pendingPath = statusPath;
                pendingOldPath = statusOldPath;
                pendingHasStatus = true;
            }
        }

        Flush();
        return entries;
    }

    /// <summary>
    /// Parses one <c>--name-status</c> line: "M\tpath", "R100\told\tnew", and friends. The new
    /// path is returned as <paramref name="path"/>; the source of a rename/copy as <paramref name="oldPath"/>.
    /// </summary>
    private static bool TryParseNameStatusLine(
        string line,
        out ChangeKind kind,
        out string path,
        out string? oldPath)
    {
        kind = ChangeKind.Unknown;
        path = string.Empty;
        oldPath = null;

        var tab = line.IndexOf('\t');
        // Status token is one letter plus an optional similarity score ("R100").
        if (tab <= 0 || tab > 4)
        {
            return false;
        }

        var token = line[..tab];
        var letter = token[0];
        if (token.Length > 1 && !token[1..].All(static c => char.IsAsciiDigit(c)))
        {
            return false;
        }

        var paths = line[(tab + 1)..].Split('\t');
        if (paths.Length == 0 || paths[0].Length == 0)
        {
            return false;
        }

        switch (letter)
        {
            case 'A':
                kind = ChangeKind.Added;
                path = NormalizeRepoPath(paths[0]);
                break;
            case 'M':
                kind = ChangeKind.Modified;
                path = NormalizeRepoPath(paths[0]);
                break;
            case 'D':
                kind = ChangeKind.Deleted;
                path = NormalizeRepoPath(paths[0]);
                break;
            case 'T':
                kind = ChangeKind.TypeChanged;
                path = NormalizeRepoPath(paths[0]);
                break;
            case 'U':
                kind = ChangeKind.Conflicted;
                path = NormalizeRepoPath(paths[0]);
                break;
            case 'R':
            case 'C':
                if (paths.Length < 2 || paths[1].Length == 0)
                {
                    return false;
                }

                kind = letter == 'R' ? ChangeKind.Renamed : ChangeKind.Copied;
                oldPath = NormalizeRepoPath(paths[0]);
                path = NormalizeRepoPath(paths[1]);
                break;
            default:
                return false;
        }

        return path.Length > 0;
    }

    public async Task<DiffDocument> GetFileDiffAsync(
        string root,
        string sha,
        string path,
        string? oldPath = null,
        DiffOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return DiffDocument.Empty;
        }

        var commit = NormalizeCommitSha(sha);
        if (commit is null)
        {
            return DiffDocument.Empty;
        }

        var relative = NormalizeRepoFilePath(root, path);
        if (relative is null)
        {
            return DiffDocument.Empty;
        }

        // A rename commit filters to nothing sensible with only the new name (git reports an
        // add plus a delete). Passing both names lets rename detection pair them up.
        string? relativeOld = null;
        if (!string.IsNullOrWhiteSpace(oldPath))
        {
            var candidate = NormalizeRepoFilePath(root, oldPath);
            if (candidate is not null && !string.Equals(candidate, relative, StringComparison.Ordinal))
            {
                relativeOld = candidate;
            }
        }

        GitCommandResult result;
        if (await IsMergeCommitAsync(root, commit, cancellationToken).ConfigureAwait(false))
        {
            // "git show" prints no diff for merges, so diff against the first parent instead.
            var arguments = new List<string> { "diff", "--no-color", "-M" };
            ApplyDiffOptions(arguments, options);
            arguments.Add(commit + "^1");
            arguments.Add(commit);
            arguments.Add("--");
            arguments.Add(relative);
            if (relativeOld is not null) arguments.Add(relativeOld);

            result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);
        }
        else
        {
            var arguments = new List<string>
            {
                "show", "--no-color", "--no-show-signature", "--format=", "--patch", "--find-renames"
            };
            ApplyDiffOptions(arguments, options);
            arguments.Add(commit);
            arguments.Add("--");
            arguments.Add(relative);
            if (relativeOld is not null) arguments.Add(relativeOld);

            result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);
        }

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return DiffDocument.Empty;
        }

        return DiffParser.Parse(result.StdOut);
    }

    public async Task<BlameDocument> GetBlameAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return new BlameDocument { Message = "The repository folder does not exist." };
        }

        var relative = NormalizeRepoFilePath(root, path);
        if (relative is null)
        {
            return new BlameDocument { Message = "That file path is not valid." };
        }

        var fullPath = ResolveFullPath(root, relative);
        var existsOnDisk = fullPath is not null && File.Exists(fullPath);

        // git happily blames binary files into garbage lines, so guard before running it: a NUL
        // in the head of the file, or a file past the size cap, is reported instead of blamed.
        if (existsOnDisk)
        {
            try
            {
                await using var stream = new FileStream(
                    fullPath!,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 8192,
                    useAsync: true);

                if (stream.Length > MaxBlameBytes)
                {
                    return new BlameDocument
                    {
                        Message = $"\"{relative}\" is too large to blame (over 2 MB on disk)."
                    };
                }

                var head = new byte[(int)Math.Min(stream.Length, 8192)];
                var read = await stream.ReadAsync(head.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (read > 0 && Array.IndexOf(head, (byte)0, 0, read) >= 0)
                {
                    return new BlameDocument
                    {
                        Message = $"\"{relative}\" looks like a binary file. Blame is only available for text files."
                    };
                }
            }
            catch (OperationCanceledException)
            {
                return new BlameDocument { Message = "Blame was cancelled." };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall through and let git try; its failure is reported below.
            }
        }

        // A file deleted in the working tree can still be blamed at HEAD; a present one is blamed
        // as-is, so uncommitted lines show up as "Not Committed".
        var arguments = new List<string> { "blame", "--line-porcelain" };
        if (!existsOnDisk)
        {
            arguments.Add("HEAD");
        }

        arguments.Add("--");
        arguments.Add(relative);

        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromSeconds(60))
            .ConfigureAwait(false);

        if (result.Canceled)
        {
            return new BlameDocument { Message = "Blame was cancelled." };
        }

        if (!result.Succeeded)
        {
            return new BlameDocument
            {
                Message = existsOnDisk
                    ? $"Could not blame \"{relative}\". The file may be untracked or have no committed version yet."
                    : $"Could not blame \"{relative}\". The file may not exist in the last commit."
            };
        }

        var (lines, truncated) = ParseBlame(result.StdOut);
        if (lines.Count == 0)
        {
            return new BlameDocument { Message = $"\"{relative}\" has no lines to blame." };
        }

        return new BlameDocument { Lines = lines, IsTruncated = truncated };
    }

    /// <summary>
    /// Parses <c>git blame --line-porcelain</c>: one header ("sha orig final [count]"), metadata
    /// lines, then a tab-prefixed content line per source line. Stops at the display cap.
    /// </summary>
    private static (IReadOnlyList<BlameLine> Lines, bool Truncated) ParseBlame(string output)
    {
        var lines = new List<BlameLine>();

        var sha = string.Empty;
        var author = string.Empty;
        var authorEmail = string.Empty;
        var summary = string.Empty;
        DateTimeOffset date = default;
        var lineNumber = 0;

        foreach (var rawLine in SplitLines(output))
        {
            if (rawLine.Length > 0 && rawLine[0] == '\t')
            {
                if (sha.Length == 0)
                {
                    continue;
                }

                if (lines.Count >= MaxBlameLines)
                {
                    return (lines, true);
                }

                lines.Add(new BlameLine
                {
                    LineNumber = lineNumber,
                    Text = rawLine[1..],
                    Sha = sha,
                    ShortSha = ShortSha(sha),
                    Author = author,
                    AuthorEmail = authorEmail,
                    Date = date,
                    Summary = summary
                });
                continue;
            }

            var parts = rawLine.Split(' ');
            if (parts.Length >= 3
                && parts[0].Length >= 4
                && parts[0].All(static c => char.IsAsciiHexDigit(c))
                && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var finalNumber))
            {
                sha = parts[0];
                lineNumber = finalNumber;
                author = string.Empty;
                authorEmail = string.Empty;
                summary = string.Empty;
                date = default;
                continue;
            }

            if (rawLine.StartsWith("author-mail ", StringComparison.Ordinal))
            {
                authorEmail = rawLine["author-mail ".Length..].Trim().Trim('<', '>');
            }
            else if (rawLine.StartsWith("author-time ", StringComparison.Ordinal))
            {
                if (long.TryParse(
                        rawLine["author-time ".Length..].Trim(),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var unixSeconds))
                {
                    try
                    {
                        date = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                    }
                    catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
                    {
                        date = default;
                    }
                }
            }
            else if (rawLine.StartsWith("author ", StringComparison.Ordinal))
            {
                author = rawLine["author ".Length..];
            }
            else if (rawLine.StartsWith("summary ", StringComparison.Ordinal))
            {
                summary = rawLine["summary ".Length..];
            }
        }

        for (var index = 0; index < lines.Count; index++)
        {
            lines[index].IsFirstInGroup = index == 0
                || !string.Equals(lines[index].Sha, lines[index - 1].Sha, StringComparison.Ordinal);
        }

        return (lines, false);
    }

    public async Task<string?> GetFileContentAtCommitAsync(
        string root,
        string sha,
        string path,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return null;
        }

        var commit = NormalizeCommitSha(sha);
        var relative = NormalizeRepoFilePath(root, path);
        if (commit is null || relative is null)
        {
            return null;
        }

        var result = await RunAsync(
                root,
                new[] { "show", commit + ":" + relative },
                cancellationToken,
                TimeSpan.FromSeconds(60))
            .ConfigureAwait(false);

        if (!result.Succeeded || result.StdOut.Contains('\0') || result.StdOut.Length > MaxFileContentChars)
        {
            return null;
        }

        return result.StdOut;
    }

    /// <summary>
    /// Appends the review-diff options to a <c>diff</c>/<c>show</c> argument list: <c>-w</c> when
    /// whitespace is being ignored, and <c>-U&lt;n&gt;</c> with the clamped context size (always
    /// explicit, so the default context does not depend on the user's git configuration).
    /// Hunk staging never goes through here — it applies the raw patch text instead.
    /// </summary>
    private static void ApplyDiffOptions(List<string> arguments, DiffOptions? options)
    {
        if (options?.IgnoreWhitespace == true)
        {
            arguments.Add("-w");
        }

        var contextLines = DiffOptions.ClampContextLines(
            options?.ContextLines ?? DiffOptions.DefaultContextLines);
        arguments.Add("-U" + contextLines.ToString(CultureInfo.InvariantCulture));
    }

    public async Task<DiffImagePair?> GetImagePairAsync(
        string root,
        string path,
        string? beforeRev,
        string? afterRev,
        string? beforePath = null,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return null;
        }

        var relative = NormalizeRepoFilePath(root, path);
        if (relative is null)
        {
            return null;
        }

        // Renames: the old side may live under a different name than the new side.
        var relativeBefore = beforePath is null ? relative : NormalizeRepoFilePath(root, beforePath);
        if (relativeBefore is null)
        {
            return null;
        }

        if (!TryParseImageRevision(beforeRev, isAfterSide: false, out var beforeSource, out var beforeRevision)
            || !TryParseImageRevision(afterRev, isAfterSide: true, out var afterSource, out var afterRevision))
        {
            return null;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var before = await ReadImageSideAsync(
                root, relativeBefore, beforeSource, beforeRevision, cancellationToken)
            .ConfigureAwait(false);
        var after = cancellationToken.IsCancellationRequested
            ? null
            : await ReadImageSideAsync(root, relative, afterSource, afterRevision, cancellationToken)
                .ConfigureAwait(false);

        // Neither side exists at the given revisions (a wrong path, or a root commit's parent):
        // there is nothing to preview, so the caller keeps the plain text/binary diff.
        if (before is null && after is null)
        {
            return null;
        }

        string? message = null;
        if (before?.IsTooLarge == true || after?.IsTooLarge == true)
        {
            message = "One side of this file is larger than 20 MB, so it cannot be previewed here.";
        }

        return new DiffImagePair
        {
            Path = relative,
            Before = before,
            After = after,
            Message = message
        };
    }

    /// <summary>Where one side of an image preview comes from; see <see cref="TryParseImageRevision"/>.</summary>
    private enum ImageBlobSource
    {
        /// <summary>The file did not exist on this side (null revision on the before side).</summary>
        Missing,

        /// <summary>The file as it is on disk right now (null revision on the after side).</summary>
        WorkingTree,

        /// <summary>The staged blob in the index (the exact revision "<c>:</c>").</summary>
        Index,

        /// <summary>A validated revision (<c>HEAD</c> or a hex object id with an optional parent suffix).</summary>
        Revision
    }

    /// <summary>
    /// Validates one side's revision <em>before</em> it is built into a <c>rev:path</c> spec, so an
    /// arbitrary string can never reach the git command line. Accepted forms: null (missing before /
    /// working tree after), the exact "<c>:</c>" sentinel for the index (after side only), the literal
    /// <c>HEAD</c>, and a 4–64 digit hex object id with an optional <c>^</c>, <c>^1</c> or <c>~1</c> suffix.
    /// </summary>
    private static bool TryParseImageRevision(
        string? revision,
        bool isAfterSide,
        out ImageBlobSource source,
        out string? normalizedRevision)
    {
        source = isAfterSide ? ImageBlobSource.WorkingTree : ImageBlobSource.Missing;
        normalizedRevision = null;

        if (string.IsNullOrWhiteSpace(revision))
        {
            return true;
        }

        var value = revision.Trim();

        if (value == ":")
        {
            if (!isAfterSide) return false;
            source = ImageBlobSource.Index;
            return true;
        }

        if (string.Equals(value, "HEAD", StringComparison.Ordinal))
        {
            source = ImageBlobSource.Revision;
            normalizedRevision = "HEAD";
            return true;
        }

        var core = value;
        foreach (var suffix in new[] { "^1", "~1", "^" })
        {
            if (core.EndsWith(suffix, StringComparison.Ordinal))
            {
                core = core[..^suffix.Length];
                break;
            }
        }

        if (core.Length is < 4 or > 64 || !core.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        source = ImageBlobSource.Revision;
        normalizedRevision = value;
        return true;
    }

    private async Task<DiffImageSide?> ReadImageSideAsync(
        string root,
        string relativePath,
        ImageBlobSource source,
        string? revision,
        CancellationToken cancellationToken)
    {
        switch (source)
        {
            case ImageBlobSource.Missing:
                return null;

            case ImageBlobSource.WorkingTree:
                return await ReadWorkingTreeImageSideAsync(root, relativePath, cancellationToken)
                    .ConfigureAwait(false);

            case ImageBlobSource.Index:
            case ImageBlobSource.Revision:
                var spec = source == ImageBlobSource.Index
                    ? ":" + relativePath
                    : revision + ":" + relativePath;
                return await ReadRevisionImageSideAsync(root, spec, cancellationToken)
                    .ConfigureAwait(false);

            default:
                return null;
        }
    }

    /// <summary>Reads one side from a revision (<c>git show rev:path</c>) as raw bytes, size-capped.</summary>
    private async Task<DiffImageSide?> ReadRevisionImageSideAsync(
        string root,
        string spec,
        CancellationToken cancellationToken)
    {
        var result = await _runner.RunBytesAsync(
                root,
                new[] { "show", spec },
                TimeSpan.FromSeconds(60),
                environment: null,
                cancellationToken: cancellationToken,
                maxOutputBytes: MaxImageBytes + 1)
            .ConfigureAwait(false);

        if (result.OutputTruncated)
        {
            // The real size matters for the caption even though the bytes are dropped; one extra
            // probe only on this rare path.
            long size = result.StdOut.Length;
            var sizeResult = await RunAsync(
                    root,
                    new[] { "cat-file", "-s", spec },
                    cancellationToken,
                    TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);
            if (sizeResult.Succeeded
                && long.TryParse(sizeResult.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var reported))
            {
                size = reported;
            }

            var detected = DiffImageParser.DetectFormat(result.StdOut);
            var (width, height) = DiffImageParser.ReadDimensions(result.StdOut, detected);
            return new DiffImageSide
            {
                Format = detected,
                Width = width,
                Height = height,
                SizeBytes = size,
                IsTooLarge = true
            };
        }

        if (!result.Succeeded)
        {
            // Missing path at this revision (added/deleted file, root commit's parent, …) is a
            // normal absent side, not an error.
            return null;
        }

        return DiffImageParser.CreateSide(result.StdOut);
    }

    /// <summary>Reads one side from the working tree file, refusing to load an oversized file whole.</summary>
    private static async Task<DiffImageSide?> ReadWorkingTreeImageSideAsync(
        string root,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var fullPath = ResolveFullPath(root, relativePath);
        if (fullPath is null || !File.Exists(fullPath))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 81920,
                useAsync: true);

            if (stream.Length > MaxImageBytes)
            {
                // Keep only a header sample for the format/dimension caption; the bytes stay on disk.
                var header = new byte[(int)Math.Min(stream.Length, 65536)];
                var headerRead = 0;
                while (headerRead < header.Length)
                {
                    var chunk = await stream.ReadAsync(
                            header.AsMemory(headerRead, header.Length - headerRead), cancellationToken)
                        .ConfigureAwait(false);
                    if (chunk == 0) break;
                    headerRead += chunk;
                }

                if (headerRead < header.Length)
                {
                    Array.Resize(ref header, headerRead);
                }

                var detected = DiffImageParser.DetectFormat(header);
                var (width, height) = DiffImageParser.ReadDimensions(header, detected);
                return new DiffImageSide
                {
                    Format = detected,
                    Width = width,
                    Height = height,
                    SizeBytes = stream.Length,
                    IsTooLarge = true
                };
            }

            var bytes = new byte[(int)stream.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var chunk = await stream.ReadAsync(
                        bytes.AsMemory(read, bytes.Length - read), cancellationToken)
                    .ConfigureAwait(false);
                if (chunk == 0) break;
                read += chunk;
            }

            if (read < bytes.Length)
            {
                Array.Resize(ref bytes, read);
            }

            return DiffImageParser.CreateSide(bytes);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validates a repo-relative file path for the read-only history/blame commands, reusing the
    /// same guards as the conflict tools: inside the repository, never under <c>.git</c>, never
    /// an option-like leading dash.
    /// </summary>
    private static string? NormalizeRepoFilePath(string root, string? path)
    {
        var relative = ToRepoRelative(root, path);
        if (relative is null || relative.StartsWith("-", StringComparison.Ordinal))
        {
            return null;
        }

        return relative.Split('/')
            .Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
            ? null
            : relative;
    }

    public Task<GitOperationResult> StageAsync(
        string root,
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Stage files", root, () => StageCoreAsync(root, paths, cancellationToken));

    private async Task<GitOperationResult> StageCoreAsync(
        string root,
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var prepared = PreparePaths(root, paths);
        if (prepared.Count == 0)
        {
            return GitOperationResult.Fail("No files were selected.");
        }

        var arguments = new List<string> { "add", "-A", "--" };
        arguments.AddRange(prepared);

        var result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? GitOperationResult.Ok(CountMessage("Staged", prepared.Count))
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> UnstageAsync(
        string root,
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Unstage files", root, () => UnstageCoreAsync(root, paths, cancellationToken));

    private async Task<GitOperationResult> UnstageCoreAsync(
        string root,
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var prepared = PreparePaths(root, paths);
        if (prepared.Count == 0)
        {
            return GitOperationResult.Fail("No files were selected.");
        }

        var hasHead = await HasHeadAsync(root, cancellationToken).ConfigureAwait(false);

        GitCommandResult result;
        if (hasHead)
        {
            var arguments = new List<string> { "restore", "--staged", "--" };
            arguments.AddRange(prepared);
            result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);

            if (!result.Succeeded && LooksLikeUnsupportedRestore(result))
            {
                var fallback = new List<string> { "reset", "--" };
                fallback.AddRange(prepared);
                result = await RunAsync(root, fallback, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            var arguments = new List<string> { "rm", "-r", "--cached", "--" };
            arguments.AddRange(prepared);
            result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        }

        return result.Succeeded
            ? GitOperationResult.Ok(CountMessage("Unstaged", prepared.Count))
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    /// <summary>Stages one hunk from an unstaged working-tree diff.</summary>
    public Task<GitOperationResult> StageHunkAsync(
        string root,
        DiffHunk hunk,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Stage hunk", root, () => ApplyHunkAsync(root, hunk, cached: true, reverse: false, cancellationToken));

    /// <summary>Removes one hunk from the index (reverse-applies a staged hunk).</summary>
    public Task<GitOperationResult> UnstageHunkAsync(
        string root,
        DiffHunk hunk,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Unstage hunk", root, () => ApplyHunkAsync(root, hunk, cached: true, reverse: true, cancellationToken));

    /// <summary>Discards one hunk from the working tree (reverse-applies an unstaged hunk).</summary>
    public Task<GitOperationResult> DiscardHunkAsync(
        string root,
        DiffHunk hunk,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Discard hunk", root, () => ApplyHunkAsync(root, hunk, cached: false, reverse: true, cancellationToken));

    private async Task<GitOperationResult> ApplyHunkAsync(
        string root,
        DiffHunk hunk,
        bool cached,
        bool reverse,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var patch = BuildHunkPatch(hunk);
        if (patch is null)
        {
            return GitOperationResult.Fail("That hunk cannot be applied.");
        }

        var arguments = new List<string> { "apply", "--whitespace=nowarn" };
        if (cached)
        {
            arguments.Add("--cached");
        }

        if (reverse)
        {
            arguments.Add("--reverse");
        }

        arguments.Add("-");

        var result = await RunAsync(
                root,
                arguments,
                timeout: TimeSpan.FromSeconds(60),
                cancellationToken: cancellationToken,
                standardInput: patch)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("patch does not apply", StringComparison.OrdinalIgnoreCase)
                || text.Contains("does not match index", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail(
                    "That hunk no longer matches the file. Refresh the repository and try again.");
            }

            return GitOperationResult.Fail(DescribeFailure(result));
        }

        return GitOperationResult.Ok(reverse
            ? (cached ? "Unstaged hunk." : "Discarded hunk.")
            : "Staged hunk.");
    }

    private static string? BuildHunkPatch(DiffHunk? hunk)
    {
        if (hunk is null || !hunk.HasPatch)
        {
            return null;
        }

        var lines = new List<string>(hunk.FileHeaderLines.Count + hunk.RawLines.Count + 1);
        lines.AddRange(hunk.FileHeaderLines);
        lines.Add(hunk.Header);
        lines.AddRange(hunk.RawLines);

        return string.Join('\n', lines) + "\n";
    }

    public Task<GitOperationResult> StageAllAsync(string root, CancellationToken cancellationToken = default)
        => LogOperationAsync("Stage all", root, () => StageAllCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> StageAllCoreAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var result = await RunAsync(root, new[] { "add", "-A" }, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? GitOperationResult.Ok("Staged all changes.")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> UnstageAllAsync(string root, CancellationToken cancellationToken = default)
        => LogOperationAsync("Unstage all", root, () => UnstageAllCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> UnstageAllCoreAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var hasHead = await HasHeadAsync(root, cancellationToken).ConfigureAwait(false);

        var arguments = hasHead
            ? new[] { "reset" }
            : new[] { "rm", "-r", "--cached", "." };

        var result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? GitOperationResult.Ok("Unstaged all changes.")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> DiscardAsync(
        string root,
        ChangeEntry entry,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Discard file", root, () => DiscardCoreAsync(root, entry, cancellationToken));

    private async Task<GitOperationResult> DiscardCoreAsync(
        string root,
        ChangeEntry entry,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
        {
            return GitOperationResult.Fail("No file was specified.");
        }

        var relativePath = ToRepoRelative(root, entry.Path);
        if (relativePath is null)
        {
            return GitOperationResult.Fail("Refusing to discard a file outside the repository.");
        }

        if (relativePath.Split('/').Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)))
        {
            return GitOperationResult.Fail("Refusing to discard files inside the .git folder.");
        }

        var fullPath = ResolveFullPath(root, relativePath);
        if (fullPath is null)
        {
            return GitOperationResult.Fail("Refusing to discard a file outside the repository.");
        }

        if (entry.IsUntracked || entry.Kind == ChangeKind.Untracked
            || (entry.IndexStatus == '?' && entry.WorkTreeStatus == '?'))
        {
            return DeleteUntracked(fullPath, relativePath);
        }

        var restoreArguments = new List<string>
        {
            "restore", "--source=HEAD", "--staged", "--worktree", "--", relativePath
        };

        // A rename needs both sides of the pathspec so git can restore the source and remove
        // the staged destination in one step.
        if (!string.IsNullOrWhiteSpace(entry.OriginalPath))
        {
            var originalPath = ToRepoRelative(root, entry.OriginalPath);
            if (originalPath is not null
                && !string.Equals(originalPath, relativePath, StringComparison.Ordinal)
                && !originalPath.Split('/').Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)))
            {
                restoreArguments.Add(originalPath);
            }
        }

        var result = await RunAsync(root, restoreArguments, cancellationToken)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Discarded '{relativePath}'.");
        }

        // A staged new file has no HEAD version to restore; unstage it and remove it from disk.
        if (entry.IndexStatus == 'A' || entry.Kind == ChangeKind.Added)
        {
            var unstage = await UnstageAsync(root, new[] { relativePath }, cancellationToken)
                .ConfigureAwait(false);
            if (!unstage.Success)
            {
                return unstage;
            }

            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
                else if (Directory.Exists(fullPath))
                {
                    Directory.Delete(fullPath, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return GitOperationResult.Fail($"The file was unstaged but could not be deleted: {ex.Message}");
            }

            return GitOperationResult.Ok($"Discarded '{relativePath}'.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> DiscardUnstagedAsync(
        string root,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Discard unstaged changes", root, () => DiscardUnstagedCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> DiscardUnstagedCoreAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        // Tracked files go back to the version in the index, so anything already staged survives.
        var restore = await RunAsync(
                root,
                new[] { "restore", "--worktree", "--", "." },
                cancellationToken)
            .ConfigureAwait(false);

        if (!restore.Succeeded && LooksLikeUnsupportedRestore(restore))
        {
            restore = await RunAsync(root, new[] { "checkout", "--", "." }, cancellationToken)
                .ConfigureAwait(false);
        }

        // An empty repository reports "pathspec did not match"; there is simply nothing to restore.
        if (!restore.Succeeded && !IsMissingPathspec(restore))
        {
            return GitOperationResult.Fail(DescribeFailure(restore));
        }

        // Untracked files are listed as unstaged in the UI, so clear them as well.
        var clean = await RunAsync(root, new[] { "clean", "-f", "-d" }, cancellationToken)
            .ConfigureAwait(false);

        return clean.Succeeded
            ? GitOperationResult.Ok("Discarded all unstaged changes.")
            : GitOperationResult.Fail(DescribeFailure(clean));
    }

    public Task<GitOperationResult> DiscardAllAsync(
        string root,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Discard all changes", root, () => DiscardAllCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> DiscardAllCoreAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var hasHead = await HasHeadAsync(root, cancellationToken).ConfigureAwait(false);

        // reset --hard is the one-shot "throw every uncommitted change away" command: it rewinds the
        // index and the working tree to HEAD. An unborn branch has no HEAD to reset to, so drop the
        // index entries instead.
        var reset = hasHead
            ? await RunAsync(root, new[] { "reset", "--hard" }, cancellationToken).ConfigureAwait(false)
            : await RunAsync(
                    root,
                    new[] { "rm", "-r", "--cached", "--ignore-unmatch", "." },
                    cancellationToken)
                .ConfigureAwait(false);

        if (!reset.Succeeded)
        {
            return GitOperationResult.Fail(DescribeFailure(reset));
        }

        // Clean removes untracked files and folders; ignored files stay put (no -x).
        var clean = await RunAsync(root, new[] { "clean", "-f", "-d" }, cancellationToken)
            .ConfigureAwait(false);

        return clean.Succeeded
            ? GitOperationResult.Ok("Discarded all uncommitted changes.")
            : GitOperationResult.Fail(DescribeFailure(clean));
    }

    public Task<GitOperationResult> CommitAsync(
        string root,
        string message,
        bool amend = false,
        bool signOff = false,
        bool sign = false,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            amend ? "Amend commit" : "Commit",
            root,
            () => CommitCoreAsync(root, message, amend, signOff, sign, cancellationToken));

    private async Task<GitOperationResult> CommitCoreAsync(
        string root,
        string message,
        bool amend = false,
        bool signOff = false,
        bool sign = false,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return GitOperationResult.Fail("Enter a commit message.");
        }

        var arguments = new List<string> { "commit", "-m", message };
        if (amend)
        {
            arguments.Add("--amend");
        }

        if (signOff)
        {
            arguments.Add("--signoff");
        }

        if (sign)
        {
            arguments.Add("-S");
        }

        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);

            if (IsIdentityFailure(text))
            {
                return GitOperationResult.Fail(
                    "Git does not know who you are. Set your identity, then try again:\n"
                    + "git config --global user.name \"Your Name\"\n"
                    + "git config --global user.email \"you@example.com\"");
            }

            if (IsNothingStaged(text))
            {
                return GitOperationResult.Fail("There is nothing staged to commit.");
            }

            if (text.Contains("You have not concluded your merge", StringComparison.OrdinalIgnoreCase)
                || text.Contains("MERGE_HEAD exists", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail(
                    "A merge is still in progress. Resolve the conflicted files and commit the merge first.");
            }

            return GitOperationResult.Fail(DescribeFailure(result));
        }

        var summary = FirstLine(NormalizeGitText(result.StdOut));
        return GitOperationResult.Ok(summary.Length > 0
            ? summary
            : amend ? "Commit amended." : "Commit created.");
    }

    public Task<GitOperationResult> PushAsync(string root, CancellationToken cancellationToken = default)
        => LogOperationAsync("Push", root, () => PushCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> PushCoreAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var branchResult = await RunAsync(root, new[] { "rev-parse", "--abbrev-ref", "HEAD" }, cancellationToken)
            .ConfigureAwait(false);

        if (!branchResult.Succeeded)
        {
            return GitOperationResult.Fail("Could not determine the current branch.");
        }

        var branch = branchResult.StdOut.Trim();
        if (branch.Length == 0 || string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("Cannot push from a detached HEAD. Check out a branch first.");
        }

        var upstreamResult = await RunAsync(
                root,
                new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" },
                cancellationToken)
            .ConfigureAwait(false);

        var upstream = upstreamResult.Succeeded ? upstreamResult.StdOut.Trim() : string.Empty;

        string target;
        string[] arguments;

        if (upstream.Length == 0)
        {
            var remotes = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
            if (remotes.Count == 0)
            {
                return GitOperationResult.Fail("No remotes are configured. Add a remote before pushing.");
            }

            var remote = remotes[0];
            arguments = new[] { "push", "-u", remote, "HEAD" };
            target = remote;
        }
        else
        {
            arguments = new[] { "push" };
            target = upstream;
        }

        var result = await RunAsync(root, arguments, cancellationToken, GitCommandRunner.NetworkTimeout)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok(upstream.Length == 0
                ? $"Pushed '{branch}' to '{target}' and set the upstream."
                : $"Pushed '{branch}' to '{target}'.");
        }

        var pushText = CombinedText(result);
        if (pushText.Contains("src refspec HEAD does not match any", StringComparison.OrdinalIgnoreCase)
            || pushText.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail("There are no commits to push yet.");
        }

        return GitOperationResult.Fail(AddRemoteFailureHint(DescribeFailure(result), result));
    }

    public Task<GitOperationResult> PullAsync(
        string root,
        bool rebase = false,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            rebase ? "Pull (rebase)" : "Pull", root, () => PullCoreAsync(root, rebase, cancellationToken));

    private async Task<GitOperationResult> PullCoreAsync(
        string root,
        bool rebase = false,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var arguments = new List<string> { "pull", "--no-edit" };
        if (rebase)
        {
            arguments.Add("--rebase");
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_MERGE_AUTOEDIT"] = "no"
        };

        var result = await RunAsync(
                root,
                arguments,
                cancellationToken,
                GitCommandRunner.NetworkTimeout,
                environment)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            var summary = FirstLine(NormalizeGitText(result.StdOut));
            return GitOperationResult.Ok(summary.Length > 0 ? summary : "Pull completed.");
        }

        if (LooksLikeMergeConflict(result))
        {
            var abortCommand = rebase ? "git rebase --abort" : "git merge --abort";
            return GitOperationResult.Fail(
                "Pulling resulted in conflicts. Resolve the conflicted files and continue the pull, "
                + $"or run '{abortCommand}' to return to the previous state.");
        }

        var pullText = CombinedText(result);
        if (pullText.Contains("There is no tracking information", StringComparison.OrdinalIgnoreCase)
            || pullText.Contains("no upstream configured", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail(
                "The current branch has no upstream. Push the branch first to set up tracking.");
        }

        return GitOperationResult.Fail(AddRemoteFailureHint(DescribeFailure(result), result));
    }

    public Task<GitOperationResult> FetchAsync(string root, CancellationToken cancellationToken = default)
        => LogOperationAsync("Fetch", root, () => FetchCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> FetchCoreAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var result = await RunAsync(
                root,
                new[] { "fetch", "--all", "--prune" },
                cancellationToken,
                GitCommandRunner.NetworkTimeout)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            // Fetch writes ref updates to stderr and says nothing when there is nothing new.
            // Returning that detail lets background fetch decide whether a refresh is needed.
            var detail = NormalizeGitText(CombinedText(result));
            return GitOperationResult.Ok(detail.Length > 0 ? detail : "Fetched from all remotes.");
        }

        return GitOperationResult.Fail(RedactUrlCredentials(AddRemoteFailureHint(DescribeFailure(result), result)));
    }

    public async Task<IReadOnlyList<RemoteInfo>> GetRemotesAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<RemoteInfo>();
        }

        var names = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        if (names.Count == 0)
        {
            return Array.Empty<RemoteInfo>();
        }

        var remotes = new List<RemoteInfo>(names.Count);
        foreach (var name in names)
        {
            var fetchTask = RunAsync(root, new[] { "remote", "get-url", name }, cancellationToken);
            var pushTask = RunAsync(root, new[] { "remote", "get-url", "--push", name }, cancellationToken);
            await Task.WhenAll(fetchTask, pushTask).ConfigureAwait(false);

            var fetchResult = await fetchTask.ConfigureAwait(false);
            var pushResult = await pushTask.ConfigureAwait(false);

            var url = fetchResult.Succeeded ? fetchResult.StdOut.Trim() : string.Empty;
            // get-url --push falls back to the fetch URL when no separate push URL is set.
            var pushUrl = pushResult.Succeeded && pushResult.StdOut.Trim().Length > 0
                ? pushResult.StdOut.Trim()
                : url;

            remotes.Add(new RemoteInfo { Name = name, Url = url, PushUrl = pushUrl });
        }

        return remotes;
    }

    public Task<GitOperationResult> AddRemoteAsync(
        string root,
        string name,
        string url,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Add remote", root, () => AddRemoteCoreAsync(root, name, url, cancellationToken));

    private async Task<GitOperationResult> AddRemoteCoreAsync(
        string root,
        string name,
        string url,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var remoteName = NormalizeRemoteName(name);
        if (remoteName is null)
        {
            return GitOperationResult.Fail("Enter a valid remote name. Remote names cannot contain spaces or start with '-'.");
        }

        var remoteUrl = NormalizeRemoteUrl(url);
        if (remoteUrl is null)
        {
            return GitOperationResult.Fail("Enter a valid remote URL.");
        }

        var existing = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        if (existing.Contains(remoteName, StringComparer.Ordinal))
        {
            return GitOperationResult.Fail($"A remote named \"{remoteName}\" already exists.");
        }

        var result = await RunAsync(root, new[] { "remote", "add", remoteName, remoteUrl }, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"A remote named \"{remoteName}\" already exists.");
            }

            if (text.Contains("not a valid remote name", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"\"{remoteName}\" is not a valid remote name.");
            }

            return GitOperationResult.Fail(RedactUrlCredentials(DescribeFailure(result)));
        }

        // The URL is deliberately not echoed: it may carry credentials.
        return GitOperationResult.Ok($"Added remote '{remoteName}'.");
    }

    public Task<GitOperationResult> RemoveRemoteAsync(
        string root,
        string name,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Remove remote", root, () => RemoveRemoteCoreAsync(root, name, cancellationToken));

    private async Task<GitOperationResult> RemoveRemoteCoreAsync(
        string root,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var remoteName = NormalizeRemoteName(name);
        if (remoteName is null)
        {
            return GitOperationResult.Fail("That remote name is not valid.");
        }

        var existing = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        if (!existing.Contains(remoteName, StringComparer.Ordinal))
        {
            return GitOperationResult.Fail($"Remote '{remoteName}' was not found.");
        }

        var result = await RunAsync(root, new[] { "remote", "remove", remoteName }, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("No such remote", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"Remote '{remoteName}' was not found.");
            }

            return GitOperationResult.Fail(RedactUrlCredentials(DescribeFailure(result)));
        }

        return GitOperationResult.Ok($"Removed remote '{remoteName}'.");
    }

    public Task<GitOperationResult> SetRemoteUrlAsync(
        string root,
        string name,
        string url,
        bool pushOnly = false,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            pushOnly ? "Edit push URL" : "Edit remote URL",
            root,
            () => SetRemoteUrlCoreAsync(root, name, url, pushOnly, cancellationToken));

    private async Task<GitOperationResult> SetRemoteUrlCoreAsync(
        string root,
        string name,
        string url,
        bool pushOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var remoteName = NormalizeRemoteName(name);
        if (remoteName is null)
        {
            return GitOperationResult.Fail("That remote name is not valid.");
        }

        var remoteUrl = NormalizeRemoteUrl(url);
        if (remoteUrl is null)
        {
            return GitOperationResult.Fail("Enter a valid remote URL.");
        }

        var existing = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        if (!existing.Contains(remoteName, StringComparer.Ordinal))
        {
            return GitOperationResult.Fail($"Remote '{remoteName}' was not found.");
        }

        var arguments = new List<string> { "remote", "set-url" };
        if (pushOnly)
        {
            arguments.Add("--push");
        }

        arguments.Add(remoteName);
        arguments.Add(remoteUrl);

        var result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("No such remote", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"Remote '{remoteName}' was not found.");
            }

            return GitOperationResult.Fail(RedactUrlCredentials(DescribeFailure(result)));
        }

        return GitOperationResult.Ok(pushOnly
            ? $"Updated push URL for '{remoteName}'."
            : $"Updated URL for '{remoteName}'.");
    }

    public Task<GitOperationResult> FetchRemoteAsync(
        string root,
        string name,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Fetch remote", root, () => FetchRemoteCoreAsync(root, name, cancellationToken));

    private async Task<GitOperationResult> FetchRemoteCoreAsync(
        string root,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var remoteName = NormalizeRemoteName(name);
        if (remoteName is null)
        {
            return GitOperationResult.Fail("That remote name is not valid.");
        }

        var existing = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        if (!existing.Contains(remoteName, StringComparer.Ordinal))
        {
            return GitOperationResult.Fail($"Remote '{remoteName}' was not found.");
        }

        var result = await RunAsync(
                root,
                new[] { "fetch", "--prune", remoteName },
                cancellationToken,
                GitCommandRunner.NetworkTimeout)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            var detail = NormalizeGitText(CombinedText(result));
            return GitOperationResult.Ok(detail.Length > 0 ? detail : $"Fetched from '{remoteName}'.");
        }

        return GitOperationResult.Fail(RedactUrlCredentials(AddRemoteFailureHint(DescribeFailure(result), result)));
    }

    public Task<GitOperationResult> PushToRemoteAsync(
        string root,
        string remote,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Push to remote", root, () => PushToRemoteCoreAsync(root, remote, cancellationToken));

    private async Task<GitOperationResult> PushToRemoteCoreAsync(
        string root,
        string remote,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var remoteName = NormalizeRemoteName(remote);
        if (remoteName is null)
        {
            return GitOperationResult.Fail("That remote name is not valid.");
        }

        var existing = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        if (!existing.Contains(remoteName, StringComparer.Ordinal))
        {
            return GitOperationResult.Fail($"Remote '{remoteName}' was not found.");
        }

        var branchResult = await RunAsync(root, new[] { "rev-parse", "--abbrev-ref", "HEAD" }, cancellationToken)
            .ConfigureAwait(false);

        if (!branchResult.Succeeded)
        {
            return GitOperationResult.Fail("Could not determine the current branch.");
        }

        var branch = branchResult.StdOut.Trim();
        if (branch.Length == 0 || string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("Cannot push from a detached HEAD. Check out a branch first.");
        }

        // HEAD (not the branch name) keeps this working from any checkout, and without -u the
        // configured upstream is left alone: the branch may already track a different remote.
        var result = await RunAsync(
                root,
                new[] { "push", remoteName, "HEAD" },
                cancellationToken,
                GitCommandRunner.NetworkTimeout)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Pushed '{branch}' to '{remoteName}'.");
        }

        var pushText = CombinedText(result);
        if (pushText.Contains("src refspec HEAD does not match any", StringComparison.OrdinalIgnoreCase)
            || pushText.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail("There are no commits to push yet.");
        }

        return GitOperationResult.Fail(RedactUrlCredentials(AddRemoteFailureHint(DescribeFailure(result), result)));
    }

    public Task<GitOperationResult> AddToGitIgnoreAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Add to .gitignore", root, () => AddToGitIgnoreCoreAsync(root, path, cancellationToken));

    private async Task<GitOperationResult> AddToGitIgnoreCoreAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var relative = ToRepoRelative(root, path);
        if (relative is null)
        {
            return GitOperationResult.Fail("That path is not inside this repository.");
        }

        if (relative.Split('/').Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)))
        {
            return GitOperationResult.Fail("Refusing to add a path inside the .git folder to .gitignore.");
        }

        var fullPath = ResolveFullPath(root, relative);
        if (fullPath is null)
        {
            return GitOperationResult.Fail("That path is not inside this repository.");
        }

        // .gitignore cannot untrack a file: once git tracks a path the entry would do nothing and
        // only confuse. `ls-files --error-unmatch` succeeds for anything in the index (committed
        // or newly staged), which is exactly the tracked set.
        var tracked = await RunAsync(
                root,
                new[] { "ls-files", "--error-unmatch", "--", relative },
                cancellationToken)
            .ConfigureAwait(false);
        if (tracked.Canceled)
        {
            return GitOperationResult.Fail(DescribeFailure(tracked));
        }

        if (tracked.Succeeded)
        {
            return GitOperationResult.Fail(
                $"'{relative}' is already tracked by git, so ignoring it would have no effect. "
                + $"Remove it from the index first with `git rm --cached -- {relative}` if you want to ignore it.");
        }

        var entry = "/" + EscapeGitIgnorePattern(relative) + (Directory.Exists(fullPath) ? "/" : string.Empty);

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                   or UnauthorizedAccessException or PathTooLongException)
        {
            return GitOperationResult.Fail($"Could not update '.gitignore': {ex.Message}");
        }

        var gitignorePath = Path.Combine(fullRoot, ".gitignore");

        string existing;
        try
        {
            existing = File.Exists(gitignorePath)
                ? await File.ReadAllTextAsync(gitignorePath, cancellationToken).ConfigureAwait(false)
                : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return GitOperationResult.Fail($"Could not read '.gitignore': {ex.Message}");
        }

        // Adding the same entry twice is harmless but noisy; compare normalized spellings so an
        // existing `foo.log`, `/foo.log` or `/build/` (for a directory) counts as already listed.
        var normalizedEntry = NormalizeGitIgnoreEntry(entry);
        if (SplitLines(existing).Any(line =>
                string.Equals(NormalizeGitIgnoreEntry(line), normalizedEntry, StringComparison.OrdinalIgnoreCase)))
        {
            return GitOperationResult.Ok($"'{relative}' is already listed in .gitignore.");
        }

        var newline = DetectLineEnding(existing);
        var content = existing;
        if (content.Length > 0 && !content.EndsWith('\n'))
        {
            content += newline;
        }

        content += entry + newline;

        try
        {
            var payload = Utf8NoBom.GetBytes(content);
            if (await FileStartsWithUtf8BomAsync(gitignorePath, cancellationToken).ConfigureAwait(false))
            {
                var withBom = new byte[payload.Length + 3];
                withBom[0] = 0xEF;
                withBom[1] = 0xBB;
                withBom[2] = 0xBF;
                payload.CopyTo(withBom, 3);
                payload = withBom;
            }

            await File.WriteAllBytesAsync(gitignorePath, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return GitOperationResult.Fail($"Could not update '.gitignore': {ex.Message}");
        }

        return GitOperationResult.Ok($"Added '{entry}' to .gitignore.");
    }

    public Task<GitOperationResult> StashAsync(
        string root,
        string? message = null,
        bool includeUntracked = true,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Stash changes", root, () => StashCoreAsync(root, message, includeUntracked, cancellationToken));

    private async Task<GitOperationResult> StashCoreAsync(
        string root,
        string? message = null,
        bool includeUntracked = true,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var arguments = new List<string> { "stash", "push" };
        if (includeUntracked)
        {
            arguments.Add("--include-untracked");
        }

        var trimmedMessage = message?.Trim();
        if (!string.IsNullOrEmpty(trimmedMessage))
        {
            arguments.Add("-m");
            arguments.Add(trimmedMessage);
        }

        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return GitOperationResult.Fail(DescribeFailure(result));
        }

        var text = CombinedText(result);
        if (text.Contains("No local changes to save", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail("There are no changes to stash.");
        }

        return GitOperationResult.Ok(string.IsNullOrWhiteSpace(trimmedMessage)
            ? "Stashed changes."
            : $"Stashed changes: {trimmedMessage}");
    }

    public Task<GitOperationResult> ApplyStashAsync(
        string root,
        StashEntry stash,
        bool pop = false,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            pop ? "Pop stash" : "Apply stash", root, () => ApplyStashCoreAsync(root, stash, pop, cancellationToken));

    private async Task<GitOperationResult> ApplyStashCoreAsync(
        string root,
        StashEntry stash,
        bool pop = false,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (stash is null || !IsValidStashRef(stash.RefName))
        {
            return GitOperationResult.Fail("No stash was specified.");
        }

        var result = await RunAsync(
                root,
                new[] { "stash", pop ? "pop" : "apply", stash.RefName },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                || text.Contains("conflict", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail(
                    "The stash was applied with conflicts. Resolve the conflicted files, then drop the stash "
                    + "when you no longer need it.");
            }

            return GitOperationResult.Fail(DescribeFailure(result));
        }

        return GitOperationResult.Ok(pop
            ? $"Popped {stash.RefName}."
            : $"Applied {stash.RefName}.");
    }

    public Task<GitOperationResult> DropStashAsync(
        string root,
        StashEntry stash,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Drop stash", root, () => DropStashCoreAsync(root, stash, cancellationToken));

    private async Task<GitOperationResult> DropStashCoreAsync(
        string root,
        StashEntry stash,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (stash is null || !IsValidStashRef(stash.RefName))
        {
            return GitOperationResult.Fail("No stash was specified.");
        }

        var result = await RunAsync(
                root,
                new[] { "stash", "drop", stash.RefName },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Dropped {stash.RefName}.")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public async Task<DiffDocument> GetStashDiffAsync(
        string root,
        StashEntry stash,
        CancellationToken cancellationToken = default)
    {
        if (stash is null || !IsValidStashRef(stash.RefName) || GetWorkingDirectory(root) is null)
        {
            return DiffDocument.Empty;
        }

        // --include-untracked is load-bearing: without it git shows only the tracked diff of
        // the stash commit, silently omitting files that were untracked when the stash was
        // made (and showing nothing at all for a stash that holds only untracked files).
        var result = await RunAsync(
                root,
                new[] { "stash", "show", "--no-color", "-M", "-p", "--include-untracked", stash.RefName.Trim() },
                cancellationToken,
                TimeSpan.FromSeconds(60))
            .ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return DiffDocument.Empty;
        }

        return DiffParser.Parse(result.StdOut);
    }

    public Task<GitOperationResult> CreateBranchFromStashAsync(
        string root,
        string name,
        StashEntry stash,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Create branch from stash", root, () => CreateBranchFromStashCoreAsync(root, name, stash, cancellationToken));

    private async Task<GitOperationResult> CreateBranchFromStashCoreAsync(
        string root,
        string name,
        StashEntry stash,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (stash is null || !IsValidStashRef(stash.RefName))
        {
            return GitOperationResult.Fail("No stash was specified.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return GitOperationResult.Fail("Enter a branch name.");
        }

        var branchName = name.Trim();
        if (branchName.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail($"'{branchName}' is not a valid branch name.");
        }

        var validation = await RunAsync(
                root,
                new[] { "check-ref-format", "--branch", branchName },
                cancellationToken)
            .ConfigureAwait(false);

        if (!validation.Succeeded)
        {
            return GitOperationResult.Fail($"'{branchName}' is not a valid branch name.");
        }

        // Remember whether the branch exists before git runs: git stash branch creates and
        // checks out the branch first and only then applies the stash, so on an apply
        // failure the branch is new but the stash entry survived. That distinction decides
        // what the failure message must tell the user.
        var existedBefore = await BranchExistsAsync(root, branchName, cancellationToken)
            .ConfigureAwait(false);
        if (existedBefore)
        {
            return GitOperationResult.Fail($"A branch named '{branchName}' already exists.");
        }

        var result = await RunAsync(
                root,
                new[] { "stash", "branch", branchName, stash.RefName.Trim() },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            // Verified against git: a clean "stash branch" applies the stash and drops the
            // stash entry, so the status text says the stash is gone.
            return GitOperationResult.Ok(
                $"Created branch '{branchName}' from {stash.RefName.Trim()}, checked it out, "
                + "applied the stash and removed it.");
        }

        var text = CombinedText(result);
        if (text.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail($"A branch named '{branchName}' already exists.");
        }

        var createdAnyway = await BranchExistsAsync(root, branchName, cancellationToken)
            .ConfigureAwait(false);
        if (createdAnyway)
        {
            return GitOperationResult.Fail(
                $"Branch '{branchName}' was created and checked out, but the stash could not be applied. "
                + $"The stash is still saved ({stash.RefName.Trim()}).\n\n{DescribeFailure(result)}");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    private async Task<bool> BranchExistsAsync(
        string root,
        string branchName,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "rev-parse", "--verify", "-q", "refs/heads/" + branchName },
                cancellationToken)
            .ConfigureAwait(false);
        return result.Succeeded;
    }

    public Task<GitOperationResult> CreateTagAsync(
        string root,
        TagRequest request,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Create tag", root, () => CreateTagCoreAsync(root, request, cancellationToken));

    private async Task<GitOperationResult> CreateTagCoreAsync(
        string root,
        TagRequest request,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (request is null)
        {
            return GitOperationResult.Fail("No tag was specified.");
        }

        var name = NormalizeTagName(request.Name);
        if (name is null)
        {
            return GitOperationResult.Fail("Enter a valid tag name.");
        }

        var target = string.IsNullOrWhiteSpace(request.Target) ? "HEAD" : request.Target.Trim();
        if (target.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("The tag target is not valid.");
        }

        // check-ref-format is the same validation git tag applies, so users get the friendly
        // message before the command runs and the UI never offers names git will always reject.
        var check = await RunAsync(
                root,
                new[] { "check-ref-format", "refs/tags/" + name },
                cancellationToken)
            .ConfigureAwait(false);
        if (!check.Succeeded)
        {
            return GitOperationResult.Fail($"\"{name}\" is not a valid tag name.");
        }

        var arguments = new List<string> { "tag" };
        if (request.Annotated)
        {
            arguments.Add("-a");
            arguments.Add(name);
            arguments.Add("-m");
            arguments.Add(request.Message?.Trim() ?? string.Empty);
        }
        else
        {
            arguments.Add(name);
        }

        arguments.Add(target);

        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"A tag named \"{name}\" already exists.");
            }

            if (text.Contains("is not a valid tag name", StringComparison.OrdinalIgnoreCase)
                || text.Contains("not a valid ref", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"\"{name}\" is not a valid tag name.");
            }

            if (text.Contains("Failed to resolve", StringComparison.OrdinalIgnoreCase)
                || text.Contains("not a valid object name", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"\"{target}\" is not a commit that can be tagged.");
            }

            return GitOperationResult.Fail(DescribeFailure(result));
        }

        return request.Annotated
            ? GitOperationResult.Ok($"Created annotated tag {name} at {target}.")
            : GitOperationResult.Ok($"Created tag {name} at {target}.");
    }

    public Task<GitOperationResult> DeleteTagAsync(
        string root,
        string name,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Delete tag", root, () => DeleteTagCoreAsync(root, name, cancellationToken));

    private async Task<GitOperationResult> DeleteTagCoreAsync(
        string root,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var tagName = NormalizeTagName(name);
        if (tagName is null)
        {
            return GitOperationResult.Fail("No tag was specified.");
        }

        var result = await RunAsync(root, new[] { "tag", "-d", tagName }, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"Tag \"{tagName}\" was not found.");
            }

            return GitOperationResult.Fail(DescribeFailure(result));
        }

        return GitOperationResult.Ok($"Deleted tag {tagName}.");
    }

    public Task<GitOperationResult> PushTagAsync(
        string root,
        string name,
        string remote = "origin",
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Push tag", root, () => PushTagCoreAsync(root, name, remote, cancellationToken));

    private async Task<GitOperationResult> PushTagCoreAsync(
        string root,
        string name,
        string remote = "origin",
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var tagName = NormalizeTagName(name);
        if (tagName is null)
        {
            return GitOperationResult.Fail("No tag was specified.");
        }

        var remoteName = string.IsNullOrWhiteSpace(remote) ? "origin" : remote.Trim();
        if (remoteName.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That remote name is not valid.");
        }

        var result = await RunAsync(
                root,
                new[] { "push", remoteName, "refs/tags/" + tagName },
                cancellationToken,
                TimeSpan.FromMinutes(5))
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Pushed tag {tagName} to {remoteName}.")
            : GitOperationResult.Fail(AddRemoteFailureHint(DescribeFailure(result), result));
    }

    public Task<GitOperationResult> CloneAsync(
        string url,
        string destination,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Clone", destination, () => CloneCoreAsync(url, destination, cancellationToken));

    private async Task<GitOperationResult> CloneCoreAsync(
        string url,
        string destination,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return GitOperationResult.Fail("Enter a repository URL.");
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            return GitOperationResult.Fail("Choose a folder for the cloned repository.");
        }

        string target;
        string? parent;
        try
        {
            target = Path.GetFullPath(destination.Trim());
            parent = Path.GetDirectoryName(target);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                       or PathTooLongException)
        {
            return GitOperationResult.Fail($"That local folder is not valid: {ex.Message}");
        }

        if (string.IsNullOrEmpty(parent))
        {
            return GitOperationResult.Fail("Choose a valid local folder for the clone.");
        }

        if (File.Exists(target))
        {
            return GitOperationResult.Fail($"\"{target}\" is a file, not a folder.");
        }

        try
        {
            Directory.CreateDirectory(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or ArgumentException)
        {
            return GitOperationResult.Fail($"Could not create the parent folder: {ex.Message}");
        }

        if (Directory.Exists(target)
            && Directory.EnumerateFileSystemEntries(target).Any())
        {
            return GitOperationResult.Fail(
                $"\"{target}\" is not empty. Choose a new or empty folder for the clone.");
        }

        var result = await RunAsync(
                parent,
                new[] { "clone", "--", url.Trim(), target },
                cancellationToken,
                GitCommandRunner.NetworkTimeout)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Cloned into {target}");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> CheckoutBranchAsync(
        string root,
        BranchInfo branch,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Checkout branch", root, () => CheckoutBranchCoreAsync(root, branch, cancellationToken));

    private async Task<GitOperationResult> CheckoutBranchCoreAsync(
        string root,
        BranchInfo branch,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (branch is null || string.IsNullOrWhiteSpace(branch.Name))
        {
            return GitOperationResult.Fail("No branch was specified.");
        }

        var name = branch.Name.Trim();
        if (name.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That branch name is not valid.");
        }

        if (!branch.IsRemote)
        {
            var result = await RunAsync(root, new[] { "checkout", name }, cancellationToken, TimeSpan.FromMinutes(2))
                .ConfigureAwait(false);

            return result.Succeeded
                ? GitOperationResult.Ok($"Checked out '{name}'.")
                : GitOperationResult.Fail(DescribeFailure(result));
        }

        var shortName = GetShortRemoteBranchName(branch);
        if (shortName.Length == 0 || shortName.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That remote branch name is not valid.");
        }

        var localExists = await LocalBranchExistsAsync(root, shortName, cancellationToken).ConfigureAwait(false);

        var checkoutResult = localExists
            ? await RunAsync(root, new[] { "checkout", shortName }, cancellationToken, TimeSpan.FromMinutes(2))
                .ConfigureAwait(false)
            : await RunAsync(
                    root,
                    new[] { "checkout", "-b", shortName, "--track", name },
                    cancellationToken,
                    TimeSpan.FromMinutes(2))
                .ConfigureAwait(false);

        return checkoutResult.Succeeded
            ? GitOperationResult.Ok(localExists
                ? $"Checked out '{shortName}'."
                : $"Checked out '{shortName}' tracking '{name}'.")
            : GitOperationResult.Fail(DescribeFailure(checkoutResult));
    }

    public Task<GitOperationResult> CreateBranchAsync(
        string root,
        string name,
        string? startPoint = null,
        bool checkout = true,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Create branch", root, () => CreateBranchCoreAsync(root, name, startPoint, checkout, cancellationToken));

    private async Task<GitOperationResult> CreateBranchCoreAsync(
        string root,
        string name,
        string? startPoint = null,
        bool checkout = true,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return GitOperationResult.Fail("Enter a branch name.");
        }

        name = name.Trim();

        var validation = await RunAsync(root, new[] { "check-ref-format", "--branch", name }, cancellationToken)
            .ConfigureAwait(false);

        if (!validation.Succeeded)
        {
            return GitOperationResult.Fail($"'{name}' is not a valid branch name.");
        }

        var start = string.IsNullOrWhiteSpace(startPoint) ? "HEAD" : startPoint.Trim();
        if (start.Length == 0 || start.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("The branch start point is not valid.");
        }

        var arguments = checkout
            ? new[] { "checkout", "-b", name, start }
            : new[] { "branch", name, start };

        var result = await RunAsync(root, arguments, cancellationToken, TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            var text = CombinedText(result);
            if (text.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail($"A branch named '{name}' already exists.");
            }

            return GitOperationResult.Fail(DescribeFailure(result));
        }

        return GitOperationResult.Ok(checkout
            ? $"Created and checked out '{name}'."
            : $"Created branch '{name}'.");
    }

    public Task<GitOperationResult> DeleteBranchAsync(
        string root,
        string branchName,
        bool force = false,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Delete branch", root, () => DeleteBranchCoreAsync(root, branchName, force, cancellationToken));

    private async Task<GitOperationResult> DeleteBranchCoreAsync(
        string root,
        string branchName,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            return GitOperationResult.Fail("No branch was specified.");
        }

        var name = branchName.Trim();
        if (name.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That branch name is not valid.");
        }

        var flag = force ? "-D" : "-d";
        var result = await RunAsync(root, new[] { "branch", flag, name }, cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Deleted branch '{name}'.")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> DeleteRemoteBranchAsync(
        string root,
        BranchInfo branch,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Delete remote branch", root, () => DeleteRemoteBranchCoreAsync(root, branch, cancellationToken));

    private async Task<GitOperationResult> DeleteRemoteBranchCoreAsync(
        string root,
        BranchInfo branch,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (branch is null || !branch.IsRemote || string.IsNullOrWhiteSpace(branch.Name))
        {
            return GitOperationResult.Fail("No remote branch was specified.");
        }

        var remote = branch.RemoteName;
        if (string.IsNullOrWhiteSpace(remote))
        {
            var slash = branch.Name.IndexOf('/');
            if (slash > 0)
            {
                remote = branch.Name[..slash];
            }
        }

        var shortName = GetShortRemoteBranchName(branch);

        if (string.IsNullOrWhiteSpace(remote)
            || remote.StartsWith("-", StringComparison.Ordinal)
            || shortName.Length == 0
            || shortName.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That remote branch name is not valid.");
        }

        // Pushing a deletion is how a remote branch is removed; the local remote-tracking
        // ref is updated by the same command, so no extra prune is needed.
        var result = await RunAsync(
                root,
                new[] { "push", remote, "--delete", shortName },
                cancellationToken,
                TimeSpan.FromMinutes(5))
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Deleted remote branch '{branch.Name}'.")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> SetUpstreamAsync(
        string root,
        string branchName,
        string upstream,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Set upstream", root, () => SetUpstreamCoreAsync(root, branchName, upstream, cancellationToken));

    private async Task<GitOperationResult> SetUpstreamCoreAsync(
        string root,
        string branchName,
        string upstream,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            return GitOperationResult.Fail("No local branch was specified.");
        }

        if (string.IsNullOrWhiteSpace(upstream))
        {
            return GitOperationResult.Fail("Choose an upstream branch.");
        }

        var branch = branchName.Trim();
        var target = upstream.Trim();
        if (branch.StartsWith("-", StringComparison.Ordinal)
            || target.StartsWith("-", StringComparison.Ordinal)
            || target.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
        {
            return GitOperationResult.Fail("That upstream is not valid.");
        }

        var result = await RunAsync(
                root,
                new[] { "branch", "--set-upstream-to=" + target, branch },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Upstream for '{branch}' set to '{target}'.");
        }

        var text = CombinedText(result);
        if (text.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail(
                $"'{target}' was not found. Fetch the remote branch first, then try again.");
        }

        if (text.Contains("no such branch", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not a valid branch", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail($"Local branch '{branch}' was not found.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> UnsetUpstreamAsync(
        string root,
        string branchName,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Unset upstream", root, () => UnsetUpstreamCoreAsync(root, branchName, cancellationToken));

    private async Task<GitOperationResult> UnsetUpstreamCoreAsync(
        string root,
        string branchName,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            return GitOperationResult.Fail("No local branch was specified.");
        }

        var branch = branchName.Trim();
        if (branch.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That branch name is not valid.");
        }

        var result = await RunAsync(root, new[] { "branch", "--unset-upstream", branch }, cancellationToken)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Removed the upstream of '{branch}'.");
        }

        var text = CombinedText(result);
        if (text.Contains("no upstream", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail($"'{branch}' does not have an upstream.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> MergeBranchAsync(
        string root,
        string branchName,
        CancellationToken cancellationToken = default)
        => MergeBranchAsync(root, branchName, MergeOptions.Default, cancellationToken);

    public Task<GitOperationResult> MergeBranchAsync(
        string root,
        string branchName,
        MergeOptions? options,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Merge branch", root, () => MergeBranchCoreAsync(root, branchName, options, cancellationToken));

    private async Task<GitOperationResult> MergeBranchCoreAsync(
        string root,
        string branchName,
        MergeOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            return GitOperationResult.Fail("No branch was specified.");
        }

        var name = branchName.Trim();
        if (name.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That branch name is not valid.");
        }

        var mode = options?.Mode ?? MergeMode.Merge;
        var arguments = mode switch
        {
            MergeMode.Squash => new[] { "merge", "--squash", "--no-edit", name },
            MergeMode.NoCommit => new[] { "merge", "--no-commit", "--no-edit", name },
            MergeMode.Merge => new[] { "merge", "--no-edit", name },
            _ => Array.Empty<string>()
        };
        if (arguments.Length == 0)
        {
            return GitOperationResult.Fail("That merge mode is not supported.");
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_MERGE_AUTOEDIT"] = "no"
        };

        // Squash never moves HEAD, but --no-commit fast-forwards it when that is possible
        // (there is then nothing to stage); remember HEAD so the result can say which happened.
        string? headBefore = null;
        if (mode != MergeMode.Merge)
        {
            var head = await RunAsync(root, new[] { "rev-parse", "HEAD" }, cancellationToken)
                .ConfigureAwait(false);
            if (head.Succeeded)
            {
                headBefore = head.StdOut.Trim();
            }
        }

        var result = await RunAsync(
                root,
                arguments,
                cancellationToken,
                TimeSpan.FromMinutes(2),
                environment)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            var summary = FirstLine(NormalizeGitText(result.StdOut));
            if (summary.Contains("Already up to date", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Ok("Already up to date.");
            }

            if (headBefore is not null)
            {
                var head = await RunAsync(root, new[] { "rev-parse", "HEAD" }, cancellationToken)
                    .ConfigureAwait(false);
                if (head.Succeeded
                    && !string.Equals(headBefore, head.StdOut.Trim(), StringComparison.Ordinal))
                {
                    return GitOperationResult.Ok(
                        $"Merged '{name}' by fast-forward (no new commit was created).");
                }
            }

            return GitOperationResult.Ok(mode switch
            {
                MergeMode.Squash =>
                    $"Squashed '{name}' into the index. No commit was created: review the staged "
                    + "changes in the Changes tab and commit them to finish.",
                MergeMode.NoCommit =>
                    $"Merged '{name}' without committing. The result is staged: review it in the "
                    + "Changes tab and commit when ready.",
                _ => $"Merged '{name}'."
            });
        }

        var text = CombinedText(result);
        if (text.Contains("CONFLICT", StringComparison.Ordinal)
            || text.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase))
        {
            // A squash stops without MERGE_HEAD, so there is no operation banner to continue
            // from: the conflicted files are resolved and committed (or discarded) by hand.
            return GitOperationResult.Fail(mode == MergeMode.Squash
                ? $"Squashing '{name}' resulted in conflicts. Resolve the conflicted files in the "
                  + "Changes tab, then commit the result when ready (or discard the changes to cancel)."
                : $"Merging '{name}' resulted in conflicts. Resolve the conflicted files in the Changes tab, "
                  + "then use Continue in the banner above the changes (or Abort to cancel the merge).");
        }

        if (text.Contains("not something we can merge", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail($"Branch or revision '{name}' was not found.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> RebaseBranchOntoAsync(
        string root,
        string branchName,
        string ontoBranch,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Rebase branch", root, () => RebaseBranchOntoCoreAsync(root, branchName, ontoBranch, cancellationToken));

    private async Task<GitOperationResult> RebaseBranchOntoCoreAsync(
        string root,
        string branchName,
        string ontoBranch,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            return GitOperationResult.Fail("No branch was specified.");
        }

        if (string.IsNullOrWhiteSpace(ontoBranch))
        {
            return GitOperationResult.Fail("No target branch was specified.");
        }

        var source = branchName.Trim();
        var onto = ontoBranch.Trim();
        if (source.StartsWith("-", StringComparison.Ordinal)
            || onto.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That branch name is not valid.");
        }

        if (string.Equals(source, onto, StringComparison.Ordinal))
        {
            return GitOperationResult.Fail($"'{source}' cannot be rebased onto itself.");
        }

        // The source branch is checked out first and stays checked out: a rebase that stops
        // on conflicts must be resolved and continued on the branch being rebased.
        var checkout = await RunAsync(
                root,
                new[] { "checkout", source },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);
        if (!checkout.Succeeded)
        {
            return GitOperationResult.Fail(
                $"Could not check out '{source}' to rebase it: {FirstLine(DescribeFailure(checkout))}");
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_MERGE_AUTOEDIT"] = "no",
            ["GIT_EDITOR"] = "true"
        };

        var result = await RunAsync(
                root,
                new[] { "rebase", onto },
                cancellationToken,
                TimeSpan.FromMinutes(2),
                environment)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            var summary = FirstLine(NormalizeGitText(result.StdOut));
            if (summary.Contains("is up to date", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Ok(
                    $"'{source}' is already up to date with '{onto}' and remains checked out.");
            }

            return GitOperationResult.Ok(
                $"Rebased '{source}' onto '{onto}'. '{source}' is now checked out.");
        }

        var text = CombinedText(result);
        if (text.Contains("CONFLICT", StringComparison.Ordinal)
            || text.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("could not apply", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail(
                $"Rebasing '{source}' onto '{onto}' resulted in conflicts. '{source}' remains checked out: "
                + "resolve the conflicted files in the Changes tab, then use Continue in the banner "
                + "above the changes (or Abort to cancel the rebase).");
        }

        return GitOperationResult.Fail(
            $"Could not rebase '{source}' onto '{onto}': {FirstLine(DescribeFailure(result))}");
    }

    public Task<GitOperationResult> DeleteMergedBranchesAsync(
        string root,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Delete merged branches", root, () => DeleteMergedBranchesCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> DeleteMergedBranchesCoreAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        // Reuse the branch list (merged flags included) so the sweep deletes exactly what
        // the sidebar badges as merged.
        var branches = await GetBranchesAsync(root, cancellationToken).ConfigureAwait(false);
        var locals = branches.Where(b => !b.IsRemote).ToList();
        var defaultBranch = await GetDefaultBranchNameAsync(root, locals, cancellationToken)
            .ConfigureAwait(false);
        var worktreeBranches = await GetWorktreeBranchNamesAsync(root, cancellationToken)
            .ConfigureAwait(false);

        var candidates = locals
            .Where(b => b.IsMergedIntoCurrent
                        && !b.IsCurrent
                        && !string.Equals(b.Name, defaultBranch, StringComparison.Ordinal)
                        && !worktreeBranches.Contains(b.Name))
            .Select(b => b.Name)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 0)
        {
            return GitOperationResult.Ok("No merged branches to delete.");
        }

        var deleted = new List<string>();
        var failures = new List<string>();
        foreach (var name in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // -d (never -D): a branch that became unmerged mid-sweep refuses and is reported,
            // without stopping the rest of the sweep.
            var result = await RunAsync(root, new[] { "branch", "-d", name }, cancellationToken)
                .ConfigureAwait(false);
            if (result.Succeeded)
            {
                deleted.Add(name);
            }
            else
            {
                failures.Add($"{name}: {FirstLine(DescribeFailure(result))}");
            }
        }

        var parts = new List<string>();
        if (deleted.Count > 0)
        {
            parts.Add($"Deleted {deleted.Count} merged {(deleted.Count == 1 ? "branch" : "branches")}: "
                      + string.Join(", ", deleted) + ".");
        }

        if (failures.Count > 0)
        {
            parts.Add("Could not delete: " + string.Join("; ", failures) + ".");
        }

        // A completed sweep reports its per-branch failures in the message; only a sweep that
        // deleted nothing at all is a failure the caller should surface as an error.
        return deleted.Count > 0
            ? GitOperationResult.Ok(string.Join(" ", parts))
            : GitOperationResult.Fail(string.Join(" ", parts));
    }

    public async Task<IReadOnlyList<WorktreeInfo>> GetWorktreesAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<WorktreeInfo>();
        }

        var result = await RunAsync(
                root,
                new[] { "worktree", "list", "--porcelain" },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded
            ? WorktreeParser.Parse(result.StdOut)
            : Array.Empty<WorktreeInfo>();
    }

    public Task<GitOperationResult> AddWorktreeAsync(
        string root,
        string path,
        string branchName,
        bool createBranch,
        string? startPoint = null,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Add worktree",
            root,
            () => AddWorktreeCoreAsync(root, path, branchName, createBranch, startPoint, cancellationToken));

    private async Task<GitOperationResult> AddWorktreeCoreAsync(
        string root,
        string path,
        string branchName,
        bool createBranch,
        string? startPoint,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var folder = NormalizeWorktreeFolder(path);
        if (folder is null)
        {
            return GitOperationResult.Fail(
                "Choose an absolute folder path for the new worktree.");
        }

        // Branch names share the remote-name guards (no leading '-', no whitespace);
        // check-ref-format below stays the authority on what git accepts.
        var branch = NormalizeRemoteName(branchName);
        if (branch is null)
        {
            return GitOperationResult.Fail(
                "Enter a valid branch name. Branch names cannot contain spaces or start with '-'.");
        }

        string? start = null;
        if (createBranch && !string.IsNullOrWhiteSpace(startPoint))
        {
            start = startPoint.Trim();
            if (start.StartsWith("-", StringComparison.Ordinal)
                || start.Any(char.IsWhiteSpace)
                || start.Contains('\0'))
            {
                return GitOperationResult.Fail("That start point is not valid.");
            }
        }

        // The new folder must not sit inside (or around) any existing worktree: git would
        // happily nest one (it only refuses some shapes), and the result reads as untracked
        // files in the host worktree.
        var repoRoot = await ResolveRepositoryRootAsync(root, cancellationToken).ConfigureAwait(false);
        var existing = await GetWorktreesAsync(root, cancellationToken).ConfigureAwait(false);

        var overlapping = existing.FirstOrDefault(w =>
            PathsOverlap(NormalizeRootPath(w.Path), folder));
        if (overlapping is not null)
        {
            return GitOperationResult.Fail(
                $"'{folder}' overlaps the existing worktree at '{overlapping.Path}'. "
                + "Choose a folder outside every worktree of this repository.");
        }

        if (PathsOverlap(repoRoot, folder))
        {
            return GitOperationResult.Fail(
                "Choose a folder outside this repository. A worktree inside the repository "
                + "tree would show up as untracked files there.");
        }

        if (File.Exists(folder))
        {
            return GitOperationResult.Fail(
                "That path is a file. Choose a folder for the new worktree.");
        }

        if (Directory.Exists(folder))
        {
            bool isEmpty;
            try
            {
                isEmpty = !Directory.EnumerateFileSystemEntries(folder).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return GitOperationResult.Fail(
                    $"Could not use folder '{folder}': {FirstLine(ex.Message)}");
            }

            if (!isEmpty)
            {
                return GitOperationResult.Fail(
                    "That folder already exists and is not empty. Choose a new or empty folder.");
            }
        }

        if (createBranch)
        {
            if (await LocalBranchExistsAsync(root, branch, cancellationToken).ConfigureAwait(false))
            {
                return GitOperationResult.Fail(
                    $"A branch named '{branch}' already exists. "
                    + "Use the existing-branch option to check it out in a worktree.");
            }

            var format = await RunAsync(
                    root,
                    new[] { "check-ref-format", "--branch", branch },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!format.Succeeded)
            {
                return GitOperationResult.Fail($"'{branch}' is not a valid branch name.");
            }
        }
        else
        {
            if (!await LocalBranchExistsAsync(root, branch, cancellationToken).ConfigureAwait(false))
            {
                return GitOperationResult.Fail($"Branch '{branch}' was not found.");
            }

            var holder = existing.FirstOrDefault(w =>
                string.Equals(w.Branch, branch, StringComparison.Ordinal));
            if (holder is not null)
            {
                return GitOperationResult.Fail(
                    $"Branch '{branch}' is already checked out at '{holder.Path}'. "
                    + "Git allows a branch in only one worktree at a time.");
            }
        }

        var arguments = new List<string> { "worktree", "add" };
        if (createBranch)
        {
            arguments.Add("-b");
            arguments.Add(branch);
        }

        arguments.Add(folder);
        if (createBranch)
        {
            if (start is not null)
            {
                arguments.Add(start);
            }
        }
        else
        {
            arguments.Add(branch);
        }

        var result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Added worktree at '{folder}' on branch '{branch}'.");
        }

        var text = CombinedText(result);
        if (text.Contains("is already used by worktree", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail(
                $"Branch '{branch}' is already checked out in another worktree. "
                + "Git allows a branch in only one worktree at a time.");
        }

        if (createBranch && text.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail($"A branch named '{branch}' already exists.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> RemoveWorktreeAsync(
        string root,
        string path,
        bool force = false,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Remove worktree",
            root,
            () => RemoveWorktreeCoreAsync(root, path, force, cancellationToken));

    private async Task<GitOperationResult> RemoveWorktreeCoreAsync(
        string root,
        string path,
        bool force,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var folder = NormalizeWorktreeFolder(path);
        if (folder is null)
        {
            return GitOperationResult.Fail("That worktree folder is not valid.");
        }

        var existing = await GetWorktreesAsync(root, cancellationToken).ConfigureAwait(false);
        var info = existing.FirstOrDefault(w =>
            string.Equals(NormalizeRootPath(w.Path), folder, StringComparison.OrdinalIgnoreCase));
        if (info is null)
        {
            return GitOperationResult.Fail($"'{folder}' is not a worktree of this repository.");
        }

        if (info.IsMain)
        {
            return GitOperationResult.Fail(
                "The main worktree cannot be removed — it is the repository itself.");
        }

        if (info.IsBare)
        {
            return GitOperationResult.Fail("A bare repository entry cannot be removed as a worktree.");
        }

        var arguments = new List<string> { "worktree", "remove" };
        if (force)
        {
            arguments.Add("--force");
            if (info.IsLocked)
            {
                // Git answers a locked refusal with "use 'remove -f -f'", and means it:
                // a single --force still refuses a locked worktree.
                arguments.Add("--force");
            }
        }

        arguments.Add(folder);

        var result = await RunAsync(root, arguments, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Removed worktree at '{folder}'.");
        }

        var text = CombinedText(result);
        if (text.Contains("contains modified or untracked files", StringComparison.OrdinalIgnoreCase))
        {
            return GitOperationResult.Fail(
                $"'{folder}' has modified or untracked files, so nothing was removed. "
                + "Commit or stash them in that folder first, or remove the worktree with force "
                + "to discard them.");
        }

        if (text.Contains("locked", StringComparison.OrdinalIgnoreCase))
        {
            var reason = string.IsNullOrWhiteSpace(info.LockReason) ? string.Empty : $": {info.LockReason}";
            return GitOperationResult.Fail(
                $"'{folder}' is locked{reason}, so nothing was removed. "
                + "Unlock it first, or remove it with force.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> PruneWorktreesAsync(
        string root,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Prune worktrees", root, () => PruneWorktreesCoreAsync(root, cancellationToken));

    private async Task<GitOperationResult> PruneWorktreesCoreAsync(
        string root,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var result = await RunAsync(
                root,
                new[] { "worktree", "prune", "-v" },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return GitOperationResult.Fail(DescribeFailure(result));
        }

        // -v reports one "Removing worktrees/…" line per registration cleared — on stderr,
        // like git's other progress output, so count both streams.
        var pruned = ParseLines(result.StdOut).Count + ParseLines(result.StdErr).Count;
        return GitOperationResult.Ok(
            pruned == 0
                ? "No stale worktrees to prune."
                : $"Pruned {pruned} stale {(pruned == 1 ? "worktree registration" : "worktree registrations")}.");
    }

    // ────────────────────── Submodules + Git LFS (M15) ──────────────────────

    public async Task<IReadOnlyList<SubmoduleInfo>> GetSubmodulesAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<SubmoduleInfo>();
        }

        // Status paths are relative to the superproject root, and .gitmodules lives there
        // too, so resolve the top level first (the caller may hand us a subfolder).
        var top = await ResolveRepositoryRootAsync(root, cancellationToken).ConfigureAwait(false);

        var status = await RunAsync(
                top,
                new[] { "submodule", "status", "--recursive" },
                cancellationToken)
            .ConfigureAwait(false);

        // No .gitmodules is not an error: git prints nothing and succeeds.
        if (!status.Succeeded || string.IsNullOrWhiteSpace(status.StdOut))
        {
            return Array.Empty<SubmoduleInfo>();
        }

        // Names/URLs come from the top-level .gitmodules via -z records (key\nvalue\0),
        // which keeps submodule names containing spaces unambiguous. Nested submodules
        // have no top-level entry and keep Url null.
        IReadOnlyDictionary<string, SubmoduleParser.SubmoduleModule>? modules = null;
        var gitModulesPath = Path.Combine(top, ".gitmodules");
        if (File.Exists(gitModulesPath))
        {
            var config = await RunAsync(
                    top,
                    new[]
                    {
                        "config", "--file", gitModulesPath,
                        "--get-regexp", "-z", @"submodule\..*"
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (config.Succeeded)
            {
                modules = SubmoduleParser.ParseGitModulesConfig(config.StdOut);
            }
        }

        return SubmoduleParser.ParseStatus(status.StdOut, modules);
    }

    public Task<GitOperationResult> UpdateSubmoduleAsync(
        string root,
        string? path,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            string.IsNullOrWhiteSpace(path) ? "Update submodules" : "Update submodule",
            root,
            () => UpdateSubmoduleCoreAsync(root, path, cancellationToken));

    private async Task<GitOperationResult> UpdateSubmoduleCoreAsync(
        string root,
        string? path,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var top = await ResolveRepositoryRootAsync(root, cancellationToken).ConfigureAwait(false);

        string? relative = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            relative = NormalizeRepoFilePath(top, path);
            if (relative is null)
            {
                return GitOperationResult.Fail("That submodule path is not valid.");
            }
        }

        var workingDirectory = top;
        var argumentPath = relative;

        if (relative is not null)
        {
            // A nested submodule path ("libs/mid/deps/inner") is not a pathspec the
            // superproject knows — git refuses it. Run the update inside the nearest
            // enclosing submodule instead, initializing that parent first when needed.
            var submodules = await GetSubmodulesAsync(top, cancellationToken).ConfigureAwait(false);
            var parent = submodules
                .Where(candidate => !string.Equals(candidate.Path, relative, StringComparison.Ordinal)
                                    && relative.StartsWith(candidate.Path + "/", StringComparison.Ordinal))
                .OrderByDescending(candidate => candidate.Path.Length)
                .FirstOrDefault();
            if (parent is not null)
            {
                var parentFolder = Path.Combine(
                    Path.GetFullPath(top),
                    parent.Path.Replace('/', Path.DirectorySeparatorChar));
                if (parent.State == SubmoduleState.Uninitialized || !Directory.Exists(parentFolder))
                {
                    var initParent = await RunSubmoduleUpdateAsync(
                            top, parent.Path, cancellationToken)
                        .ConfigureAwait(false);
                    if (!initParent.Succeeded)
                    {
                        return GitOperationResult.Fail(
                            RedactUrlCredentials(StripAnsiCodes(DescribeFailure(initParent))));
                    }

                    parentFolder = Path.Combine(
                        Path.GetFullPath(top),
                        parent.Path.Replace('/', Path.DirectorySeparatorChar));
                }

                if (Directory.Exists(parentFolder))
                {
                    workingDirectory = parentFolder;
                    argumentPath = relative[(parent.Path.Length + 1)..];
                }
            }
        }

        var result = await RunSubmoduleUpdateAsync(
                workingDirectory, argumentPath, cancellationToken)
            .ConfigureAwait(false);
        if (result.Succeeded)
        {
            return GitOperationResult.Ok(relative is null
                ? "Updated all submodules."
                : $"Updated submodule '{relative}'.");
        }

        // Submodule URLs may embed credentials and git echoes them in its output; redact
        // like the remote operations do, and drop any colour codes git may have emitted.
        return GitOperationResult.Fail(
            RedactUrlCredentials(StripAnsiCodes(DescribeFailure(result))));
    }

    /// <summary>
    /// One <c>git submodule update --init --recursive [-- &lt;path&gt;]</c> run. The
    /// <c>--recursive</c> flag matters: without it, updating a parent leaves its own nested
    /// submodules uninitialized even though the status list shows them.
    /// </summary>
    private async Task<GitCommandResult> RunSubmoduleUpdateAsync(
        string workingDirectory,
        string? path,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "submodule", "update", "--init", "--recursive" };
        if (!string.IsNullOrWhiteSpace(path))
        {
            arguments.Add("--");
            arguments.Add(path);
        }

        return await RunAsync(
                workingDirectory,
                arguments,
                cancellationToken,
                TimeSpan.FromMinutes(5))
            .ConfigureAwait(false);
    }

    public Task<bool> IsLfsAvailableAsync(CancellationToken cancellationToken = default) =>
        ProbeLfsAvailableAsync(Path.GetTempPath(), cancellationToken);

    /// <summary>
    /// Probes <c>git lfs version</c> once per session (and again when the configured git
    /// executable changes). A probe that was cancelled or timed out reports false for this
    /// call only — availability is not a fact worth caching from an interrupted run.
    /// </summary>
    private async Task<bool> ProbeLfsAvailableAsync(
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var configured = _runner.ConfiguredExecutablePath;
        if (_lfsAvailable is { } cached
            && string.Equals(_lfsAvailableForExecutable, configured, StringComparison.OrdinalIgnoreCase))
        {
            return cached;
        }

        await _lfsProbeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lfsAvailable is { } rechecked
                && string.Equals(_lfsAvailableForExecutable, configured, StringComparison.OrdinalIgnoreCase))
            {
                return rechecked;
            }

            GitCommandResult result;
            try
            {
                result = await RunAsync(
                        workingDirectory,
                        new[] { "lfs", "version" },
                        cancellationToken,
                        TimeSpan.FromSeconds(15))
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // git itself cannot be started; every other service call fails the same way,
                // so report "no LFS" instead of masking that with a probe exception.
                return false;
            }

            if (result.Canceled || result.TimedOut)
            {
                return false;
            }

            _lfsAvailable = result.Succeeded;
            _lfsAvailableForExecutable = configured;
            return _lfsAvailable.Value;
        }
        finally
        {
            _lfsProbeLock.Release();
        }
    }

    public async Task<IReadOnlyList<LfsFileInfo>> GetLfsFilesAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        var workingDirectory = GetWorkingDirectory(root);
        if (workingDirectory is null)
        {
            return Array.Empty<LfsFileInfo>();
        }

        // Silence is the contract here (mirrors background fetch): no LFS installed, no LFS
        // files, or any listing failure all degrade to "no info", never an error.
        if (!await ProbeLfsAvailableAsync(workingDirectory, cancellationToken).ConfigureAwait(false))
        {
            return Array.Empty<LfsFileInfo>();
        }

        GitCommandResult result;
        try
        {
            result = await RunAsync(
                    workingDirectory,
                    new[] { "lfs", "ls-files", "--json" },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return Array.Empty<LfsFileInfo>();
        }

        return result.Succeeded
            ? LfsPointerParser.ParseLsFilesJson(result.StdOut)
            : Array.Empty<LfsFileInfo>();
    }

    public Task<GitOperationResult> PullLfsFileAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Pull LFS file", root, () => PullLfsFileCoreAsync(root, path, cancellationToken));

    private async Task<GitOperationResult> PullLfsFileCoreAsync(
        string root,
        string path,
        CancellationToken cancellationToken)
    {
        var workingDirectory = GetWorkingDirectory(root);
        if (workingDirectory is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var relative = NormalizeRepoFilePath(root, path);
        if (relative is null)
        {
            return GitOperationResult.Fail("That file path is not valid.");
        }

        if (!await ProbeLfsAvailableAsync(workingDirectory, cancellationToken).ConfigureAwait(false))
        {
            return GitOperationResult.Fail(
                "Git LFS was not found on this machine. Install Git LFS to pull LFS objects.");
        }

        var result = await RunAsync(
                workingDirectory,
                new[] { "lfs", "pull", "--include=" + relative },
                cancellationToken,
                TimeSpan.FromMinutes(5))
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Pulled LFS objects for '{relative}'.")
            : GitOperationResult.Fail(
                RedactUrlCredentials(StripAnsiCodes(DescribeFailure(result))));
    }

    /// <summary>Removes ANSI colour escapes git may emit despite <c>color.ui=false</c> (submodule scripts are chatty).</summary>
    private static string StripAnsiCodes(string text) =>
        Regex.Replace(text, "\u001b\\[[0-9;]*m", string.Empty);

    // ────────────────────── Interactive rebase (M13) ──────────────────────
    //
    // Spike (Phase A, proven on Git for Windows 2.51): `git rebase -i` is driven by two
    // tiny PowerShell scripts GitCraft writes into "<git-dir>/gitcraft-rebase/" and points
    // GIT_SEQUENCE_EDITOR / GIT_EDITOR at. The sequence script copies the prepared todo
    // plan over the file git hands it; the message script copies the next prepared
    // message (reword / squash) from a numbered queue, tracked by a counter file. The
    // state directory lives in the git dir (not %TEMP%) so a rebase stopped by a conflict
    // or an `edit` keeps its remaining prepared messages: ContinueOperationAsync reuses
    // the same message script, which is what makes a conflicted reword keep its new
    // message. PowerShell was chosen over a bundled-sh script because both approaches
    // work, but PowerShell needs no path translation between Windows and MSYS forms and
    // is guaranteed present wherever GitCraft runs (Windows PowerShell 5.1).

    private const string RebaseStateDirectoryName = "gitcraft-rebase";
    private const int MaxRebaseOriginalMessages = 200;

    private const string RebaseSequenceEditorScript = """
        param([Parameter(Mandatory = $true)][string]$File)
        Copy-Item -LiteralPath (Join-Path $env:GITCRAFT_REBASE_DIR 'todo.txt') -Destination $File -Force
        """;

    private const string RebaseMessageEditorScript = """
        param([Parameter(Mandatory = $true)][string]$File)
        $dir = $env:GITCRAFT_REBASE_DIR
        $counterPath = Join-Path $dir 'counter.txt'
        $n = 0
        if (Test-Path -LiteralPath $counterPath) { $n = [int]((Get-Content -LiteralPath $counterPath -Raw).Trim()) }
        $msg = Join-Path $dir ("msg{0:D3}.txt" -f $n)
        if (Test-Path -LiteralPath $msg) {
            Copy-Item -LiteralPath $msg -Destination $File -Force
            Set-Content -LiteralPath $counterPath -Value ($n + 1) -NoNewline
        }
        """;

    public async Task<RebasePlan> GetRebasePlanAsync(
        string root,
        string baseSha,
        CancellationToken cancellationToken = default)
    {
        RebasePlan ErrorPlan(string error) => new() { BaseSha = baseSha?.Trim() ?? string.Empty, Error = error };

        if (GetWorkingDirectory(root) is null)
        {
            return ErrorPlan("The repository folder does not exist.");
        }

        var baseCommit = NormalizeCommitSha(baseSha);
        if (baseCommit is null)
        {
            return ErrorPlan("That commit is not valid.");
        }

        var operation = await DetectOperationAsync(root, cancellationToken).ConfigureAwait(false);
        if (operation != RepositoryOperation.None)
        {
            return ErrorPlan(
                $"A {OperationDisplayName(operation).ToLowerInvariant()} is already in progress. "
                + "Continue or abort it before starting an interactive rebase.");
        }

        var head = await RunAsync(root, new[] { "rev-parse", "HEAD" }, cancellationToken)
            .ConfigureAwait(false);
        if (!head.Succeeded)
        {
            return ErrorPlan("This repository has no commits to rebase yet.");
        }

        var branchResult = await RunAsync(
                root,
                new[] { "rev-parse", "--abbrev-ref", "HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        var branch = branchResult.Succeeded ? branchResult.StdOut.Trim() : string.Empty;
        if (branch.Length == 0 || string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return ErrorPlan(
                "Interactive rebase needs a checked-out branch. Check out a branch first "
                + "(HEAD is currently detached).");
        }

        var ancestor = await RunAsync(
                root,
                new[] { "merge-base", "--is-ancestor", baseCommit, "HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!ancestor.Succeeded)
        {
            return ErrorPlan(
                $"Commit {ShortSha(baseCommit)} is not an ancestor of HEAD, so there is no "
                + "range after it to replay. Pick a commit on the current branch as the base.");
        }

        if (await HasTrackedChangesAsync(root, cancellationToken).ConfigureAwait(false))
        {
            return ErrorPlan(
                "Commit, stash or discard your tracked changes before starting an interactive "
                + "rebase. Untracked files may stay.");
        }

        var shortTask = RunAsync(root, new[] { "rev-parse", "--short", baseCommit }, cancellationToken);
        var subjectTask = RunAsync(root, new[] { "show", "-s", "--format=%s", baseCommit }, cancellationToken);
        var logTask = RunAsync(
            root,
            new[] { "log", "--reverse", "--format=%H%x00%h%x00%P%x00%s", baseCommit + "..HEAD" },
            cancellationToken);
        await Task.WhenAll(shortTask, subjectTask, logTask).ConfigureAwait(false);

        var shortResult = await shortTask.ConfigureAwait(false);
        var subjectResult = await subjectTask.ConfigureAwait(false);
        var logResult = await logTask.ConfigureAwait(false);

        var baseShort = shortResult.Succeeded && shortResult.StdOut.Trim().Length > 0
            ? shortResult.StdOut.Trim()
            : ShortSha(baseCommit);
        var baseSubject = subjectResult.Succeeded ? FirstLine(subjectResult.StdOut) : string.Empty;

        if (!logResult.Succeeded)
        {
            return ErrorPlan(
                $"Could not load the commits after {baseShort}: {FirstLine(DescribeFailure(logResult))}");
        }

        var entries = new List<RebaseTodoEntry>();
        var hasMerge = false;
        foreach (var rawLine in logResult.StdOut.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split('\0');
            if (fields.Length < 4)
            {
                continue;
            }

            if (fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 1)
            {
                hasMerge = true;
            }

            entries.Add(new RebaseTodoEntry
            {
                Sha = fields[0].Trim(),
                ShortSha = fields[1].Trim(),
                Subject = fields[3],
                Action = RebaseAction.Pick
            });
        }

        if (hasMerge)
        {
            return ErrorPlan(
                $"The commits after {baseShort} contain a merge commit. Interactive rebase "
                + "rewrites a straight line of commits, so pick a base after the merge.");
        }

        if (entries.Count == 0)
        {
            return ErrorPlan(
                $"There are no commits after {baseShort} \"{baseSubject}\" to rebase. "
                + "Pick an older commit as the base.");
        }

        // Prefill each row's current message so rewording does not silently drop the body.
        // Bounded: a very long range skips prefetching (the reword prompt then starts from
        // the subject, and squash defaults still fetch on demand when the rebase runs).
        if (entries.Count <= MaxRebaseOriginalMessages)
        {
            var withMessages = new List<RebaseTodoEntry>(entries.Count);
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = await GetFullCommitMessageAsync(root, entry.Sha, cancellationToken)
                    .ConfigureAwait(false);
                withMessages.Add(new RebaseTodoEntry
                {
                    Sha = entry.Sha,
                    ShortSha = entry.ShortSha,
                    Subject = entry.Subject,
                    Action = entry.Action,
                    OriginalMessage = message
                });
            }

            entries = withMessages;
        }

        // Public-history warning data: how many commits in the range the upstream already
        // has (rewriting those needs a force push). Soft data, never a blocker.
        string? upstream = null;
        var published = 0;
        var upstreamResult = await RunAsync(
                root,
                new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" },
                cancellationToken)
            .ConfigureAwait(false);
        if (upstreamResult.Succeeded && upstreamResult.StdOut.Trim().Length > 0)
        {
            upstream = upstreamResult.StdOut.Trim();
            var count = await RunAsync(
                    root,
                    new[] { "rev-list", "--count", baseCommit + "..HEAD", "--not", upstream },
                    cancellationToken)
                .ConfigureAwait(false);
            if (count.Succeeded
                && int.TryParse(count.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                published = parsed;
            }
        }

        return new RebasePlan
        {
            BaseSha = baseCommit,
            BaseShortSha = baseShort,
            BaseSubject = baseSubject,
            BranchName = branch,
            Entries = entries,
            Upstream = upstream,
            PublishedCommitCount = published
        };
    }

    public Task<GitOperationResult> StartInteractiveRebaseAsync(
        string root,
        string baseSha,
        IReadOnlyList<RebaseTodoEntry> entries,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Interactive rebase",
            root,
            () => StartInteractiveRebaseCoreAsync(root, baseSha, entries, cancellationToken));

    private async Task<GitOperationResult> StartInteractiveRebaseCoreAsync(
        string root,
        string baseSha,
        IReadOnlyList<RebaseTodoEntry> entries,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var baseCommit = NormalizeCommitSha(baseSha);
        if (baseCommit is null)
        {
            return GitOperationResult.Fail("That base commit is not valid.");
        }

        if (entries is null || entries.Count == 0)
        {
            return GitOperationResult.Fail("The rebase plan is empty.");
        }

        // Canonicalize to full ids up front so the plan validation and range check below
        // compare like with like (callers may hand over abbreviated ids).
        var normalized = new List<RebaseTodoEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var sha = entry is null ? null : NormalizeCommitSha(entry.Sha);
            if (entry is null || sha is null)
            {
                return GitOperationResult.Fail(
                    "One of the commits in the rebase plan does not have a valid commit id.");
            }

            normalized.Add(new RebaseTodoEntry
            {
                Sha = sha,
                ShortSha = entry.ShortSha,
                Subject = entry.Subject ?? string.Empty,
                Action = entry.Action,
                Message = entry.Message,
                OriginalMessage = entry.OriginalMessage ?? string.Empty
            });
        }

        var planError = RebaseTodoEntry.ValidatePlan(normalized);
        if (planError is not null)
        {
            return GitOperationResult.Fail(planError);
        }

        var operation = await DetectOperationAsync(root, cancellationToken).ConfigureAwait(false);
        if (operation != RepositoryOperation.None)
        {
            return GitOperationResult.Fail(
                $"A {OperationDisplayName(operation).ToLowerInvariant()} is already in progress. "
                + "Continue or abort it before starting an interactive rebase.");
        }

        var head = await RunAsync(root, new[] { "rev-parse", "HEAD" }, cancellationToken)
            .ConfigureAwait(false);
        if (!head.Succeeded)
        {
            return GitOperationResult.Fail("This repository has no commits to rebase yet.");
        }

        var branchResult = await RunAsync(
                root,
                new[] { "rev-parse", "--abbrev-ref", "HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        var branch = branchResult.Succeeded ? branchResult.StdOut.Trim() : string.Empty;
        if (branch.Length == 0 || string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail(
                "Interactive rebase needs a checked-out branch. Check out a branch first "
                + "(HEAD is currently detached).");
        }

        var ancestor = await RunAsync(
                root,
                new[] { "merge-base", "--is-ancestor", baseCommit, "HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!ancestor.Succeeded)
        {
            return GitOperationResult.Fail(
                $"Commit {ShortSha(baseCommit)} is not an ancestor of HEAD, so there is no "
                + "range after it to replay.");
        }

        if (await HasTrackedChangesAsync(root, cancellationToken).ConfigureAwait(false))
        {
            return GitOperationResult.Fail(
                "Commit, stash or discard your tracked changes before starting an interactive "
                + "rebase. Untracked files may stay.");
        }

        // The plan must be exactly the commits in base..HEAD (any order): a stale editor
        // (HEAD moved while it was open) fails here instead of replaying the wrong range.
        var rangeResult = await RunAsync(
                root,
                new[] { "rev-list", baseCommit + "..HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!rangeResult.Succeeded)
        {
            return GitOperationResult.Fail(DescribeFailure(rangeResult));
        }

        var rangeShas = ParseLines(rangeResult.StdOut);
        var mergesResult = await RunAsync(
                root,
                new[] { "rev-list", "--merges", baseCommit + "..HEAD" },
                cancellationToken)
            .ConfigureAwait(false);
        if (mergesResult.Succeeded && ParseLines(mergesResult.StdOut).Count > 0)
        {
            return GitOperationResult.Fail(
                "The commits being rebased contain a merge commit. Interactive rebase rewrites "
                + "a straight line of commits, so pick a base after the merge.");
        }

        var canonical = new List<RebaseTodoEntry>(normalized.Count);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in normalized)
        {
            var match = rangeShas.FirstOrDefault(sha =>
                sha.StartsWith(entry.Sha, StringComparison.OrdinalIgnoreCase)
                && !claimed.Contains(sha));
            if (match is null)
            {
                return GitOperationResult.Fail(
                    $"The rebase plan does not match the commits after {ShortSha(baseCommit)} "
                    + "(the branch may have changed). Reopen the interactive rebase editor and try again.");
            }

            claimed.Add(match);
            canonical.Add(new RebaseTodoEntry
            {
                Sha = match,
                ShortSha = entry.ShortSha,
                Subject = entry.Subject,
                Action = entry.Action,
                Message = entry.Message,
                OriginalMessage = entry.OriginalMessage
            });
        }

        if (canonical.Count != rangeShas.Count)
        {
            return GitOperationResult.Fail(
                $"The rebase plan does not match the commits after {ShortSha(baseCommit)} "
                + "(the branch may have changed). Reopen the interactive rebase editor and try again.");
        }

        planError = RebaseTodoEntry.ValidatePlan(canonical);
        if (planError is not null)
        {
            return GitOperationResult.Fail(planError);
        }

        var gitDir = await GetGitDirAsync(root, cancellationToken).ConfigureAwait(false);
        if (gitDir is null)
        {
            return GitOperationResult.Fail("Could not find the repository's git directory.");
        }

        // Build the prepared-message queue in todo order. Git invokes the message editor
        // once per reword and once per squash, in exactly this order, so a plain counter
        // in the state directory keeps us in step. A squash without a prepared combined
        // message gets the default combination (previous kept message + blank line + this
        // commit's message), matching what git's own squash template would offer.
        var messageCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        async Task<string> OriginalMessageAsync(RebaseTodoEntry entry)
        {
            if (!string.IsNullOrWhiteSpace(entry.OriginalMessage))
            {
                return NormalizeCommitMessage(entry.OriginalMessage);
            }

            if (messageCache.TryGetValue(entry.Sha, out var cached))
            {
                return cached;
            }

            var fetched = await GetFullCommitMessageAsync(root, entry.Sha, cancellationToken)
                .ConfigureAwait(false);
            messageCache[entry.Sha] = fetched;
            return fetched;
        }

        var todoLines = new List<string>(canonical.Count);
        var queuedMessages = new List<string>();
        string? accumulatedMessage = null;
        foreach (var entry in canonical)
        {
            var subject = FirstLine(entry.Subject);
            todoLines.Add(entry.Action switch
            {
                RebaseAction.Reword => $"reword {entry.Sha} {subject}",
                RebaseAction.Squash => $"squash {entry.Sha} {subject}",
                RebaseAction.Fixup => $"fixup {entry.Sha} {subject}",
                RebaseAction.Drop => $"drop {entry.Sha} {subject}",
                RebaseAction.Edit => $"edit {entry.Sha} {subject}",
                _ => $"pick {entry.Sha} {subject}"
            });

            switch (entry.Action)
            {
                case RebaseAction.Pick:
                case RebaseAction.Edit:
                    accumulatedMessage = await OriginalMessageAsync(entry).ConfigureAwait(false);
                    break;
                case RebaseAction.Reword:
                    accumulatedMessage = NormalizeCommitMessage(entry.Message);
                    queuedMessages.Add(accumulatedMessage);
                    break;
                case RebaseAction.Squash:
                    var combined = !string.IsNullOrWhiteSpace(entry.Message)
                        ? NormalizeCommitMessage(entry.Message)
                        : CombineCommitMessages(
                            accumulatedMessage ?? await OriginalMessageAsync(entry).ConfigureAwait(false),
                            await OriginalMessageAsync(entry).ConfigureAwait(false));
                    queuedMessages.Add(combined);
                    accumulatedMessage = combined;
                    break;
                default:
                    // Fixup folds into the previous message; Drop leaves it alone.
                    break;
            }
        }

        var stateDir = GetRebaseStateDirectory(gitDir);
        try
        {
            TryDeleteRebaseStateDirectory(stateDir);
            Directory.CreateDirectory(stateDir);

            await File.WriteAllTextAsync(
                    Path.Combine(stateDir, "seq.ps1"), RebaseSequenceEditorScript + "\n", Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(
                    Path.Combine(stateDir, "msg.ps1"), RebaseMessageEditorScript + "\n", Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(
                    Path.Combine(stateDir, "todo.txt"), string.Join("\n", todoLines) + "\n", Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(
                    Path.Combine(stateDir, "counter.txt"), "0", Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);

            for (var index = 0; index < queuedMessages.Count; index++)
            {
                await File.WriteAllTextAsync(
                        Path.Combine(stateDir, $"msg{index:D3}.txt"),
                        queuedMessages[index] + "\n",
                        Utf8NoBom,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteRebaseStateDirectory(stateDir);
            return GitOperationResult.Fail(
                $"Could not prepare the interactive rebase plan: {FirstLine(ex.Message)}");
        }

        var powerShell = ResolvePowerShellPath();
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_SEQUENCE_EDITOR"] = BuildEditorCommand(powerShell, Path.Combine(stateDir, "seq.ps1")),
            ["GIT_EDITOR"] = BuildEditorCommand(powerShell, Path.Combine(stateDir, "msg.ps1")),
            ["GITCRAFT_REBASE_DIR"] = stateDir,
            ["GIT_MERGE_AUTOEDIT"] = "no"
        };

        var result = await RunAsync(
                root,
                new[] { "rebase", "-i", baseCommit },
                cancellationToken,
                TimeSpan.FromMinutes(5),
                environment)
            .ConfigureAwait(false);

        var operationAfter = await DetectOperationAsync(root, cancellationToken).ConfigureAwait(false);
        if (operationAfter == RepositoryOperation.Rebase)
        {
            // Stopped mid-rebase (conflict, or an `edit` row — git exits 0 for the latter
            // and simply waits). Keep the state directory: ContinueOperationAsync reuses
            // it so pending reword/squash messages survive the stop.
            if (result.Succeeded)
            {
                return GitOperationResult.Ok(
                    $"Interactive rebase stopped at an 'edit' commit on '{branch}'. Amend it if "
                    + "you like, then choose Continue in the banner above the changes "
                    + "(or Abort to cancel the rebase).");
            }

            var text = CombinedText(result);
            if (text.Contains("CONFLICT", StringComparison.Ordinal)
                || text.Contains("could not apply", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase))
            {
                return GitOperationResult.Fail(
                    "Interactive rebase stopped on conflicts. Resolve the conflicted files in "
                    + "the Changes tab, then choose Continue in the banner above the changes "
                    + "(or Abort to cancel the rebase).");
            }

            return GitOperationResult.Fail(
                DescribeFailure(result)
                + "\n\nThe rebase is still in progress: resolve the problem, then choose "
                + "Continue in the banner above the changes (or Abort to cancel).");
        }

        // Finished (or never started): the prepared scripts have done their job.
        TryDeleteRebaseStateDirectory(stateDir);

        if (result.Succeeded)
        {
            var kept = canonical.Count(entry => entry.Action != RebaseAction.Drop);
            return GitOperationResult.Ok(
                $"Interactive rebase finished on '{branch}': replayed {kept} "
                + (kept == 1 ? "commit" : "commits")
                + $" after {ShortSha(baseCommit)}.");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    /// <summary>The editor command git runs through its bundled shell for one of the prepared scripts.</summary>
    private static string BuildEditorCommand(string powerShellPath, string scriptPath) =>
        $"\"{powerShellPath.Replace('\\', '/')}\" -NoProfile -ExecutionPolicy Bypass -File "
        + $"\"{scriptPath.Replace('\\', '/')}\"";

    /// <summary>
    /// Windows PowerShell 5.1 by path when it exists (the editor string then needs no PATH
    /// lookup through git's shell), falling back to a bare <c>powershell.exe</c>.
    /// </summary>
    private static string ResolvePowerShellPath()
    {
        var locations = new List<string>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windows))
        {
            locations.Add(Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"));
        }

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrWhiteSpace(systemRoot))
        {
            locations.Add(Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"));
        }

        foreach (var candidate in locations)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "powershell.exe";
    }

    private static string GetRebaseStateDirectory(string gitDir) =>
        Path.Combine(gitDir, RebaseStateDirectoryName);

    private static void TryDeleteRebaseStateDirectory(string? stateDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(stateDir) && Directory.Exists(stateDir))
            {
                Directory.Delete(stateDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover state folder is overwritten by the next rebase.
        }
    }

    /// <summary>True when staged or unstaged tracked changes would block a rebase (untracked files may stay).</summary>
    private async Task<bool> HasTrackedChangesAsync(string root, CancellationToken cancellationToken)
    {
        var changes = await GetChangesAsync(root, cancellationToken).ConfigureAwait(false);
        return changes.Any(change =>
            change.IsConflicted
            || change.IsStaged
            || (change.IsUnstaged && !change.IsUntracked));
    }

    private async Task<string?> GetGitDirAsync(string root, CancellationToken cancellationToken)
    {
        var result = await RunAsync(root, new[] { "rev-parse", "--absolute-git-dir" }, cancellationToken)
            .ConfigureAwait(false);
        var gitDir = result.Succeeded ? result.StdOut.Trim() : string.Empty;
        return gitDir.Length == 0 ? null : gitDir;
    }

    /// <summary>Full commit message (<c>git show -s --format=%B</c>), CRLF-normalized; empty on failure.</summary>
    private async Task<string> GetFullCommitMessageAsync(
        string root,
        string sha,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(root, new[] { "show", "-s", "--format=%B", sha }, cancellationToken)
            .ConfigureAwait(false);
        return result.Succeeded ? NormalizeCommitMessage(result.StdOut) : string.Empty;
    }

    private static string NormalizeCommitMessage(string? message) =>
        (message ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static string CombineCommitMessages(string first, string second) =>
        $"{NormalizeCommitMessage(first).TrimEnd()}\n\n{NormalizeCommitMessage(second).TrimEnd()}";

    /// <summary>
    /// The repository's top-level folder (resolving a subfolder or a linked worktree the
    /// caller handed us), falling back to the normalized root when git cannot answer.
    /// </summary>
    private async Task<string> ResolveRepositoryRootAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "rev-parse", "--show-toplevel" },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded && result.StdOut.Trim().Length > 0
            ? NormalizeRootPath(result.StdOut.Trim())
            : NormalizeRootPath(root);
    }

    /// <summary>
    /// A worktree folder validated for the command line: rooted, trimmed, no leading dash
    /// (git would parse it as an option) and no line breaks. Null when unusable.
    /// </summary>
    private static string? NormalizeWorktreeFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith("-", StringComparison.Ordinal)
            || !Path.IsPathRooted(trimmed)
            || trimmed.Contains('\0')
            || trimmed.Contains('\n')
            || trimmed.Contains('\r'))
        {
            return null;
        }

        try
        {
            return NormalizeRootPath(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                       or UnauthorizedAccessException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>True when either normalized folder is the other one or sits inside it.</summary>
    private static bool PathsOverlap(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
        || IsInsideRoot(left, right)
        || IsInsideRoot(right, left);

    /// <summary>
    /// The branch cleanup must never delete: the remote HEAD target when one is known
    /// (<c>origin/HEAD</c> and friends), else the configured initial branch, else the
    /// conventional main/master/trunk heuristic, else the current branch.
    /// </summary>
    private async Task<string?> GetDefaultBranchNameAsync(
        string root,
        List<BranchInfo> locals,
        CancellationToken cancellationToken)
    {
        var remotes = await GetRemoteNamesAsync(root, cancellationToken).ConfigureAwait(false);
        var remoteHeads = new List<string> { "origin" };
        remoteHeads.AddRange(remotes.Where(r => !string.Equals(r, "origin", StringComparison.Ordinal)));
        foreach (var remote in remoteHeads)
        {
            var head = await RunAsync(
                    root,
                    new[] { "symbolic-ref", "--short", $"refs/remotes/{remote}/HEAD" },
                    cancellationToken)
                .ConfigureAwait(false);
            if (head.Succeeded)
            {
                var leaf = GetShortRemoteBranchName(new BranchInfo { Name = head.StdOut.Trim(), IsRemote = true });
                if (leaf.Length > 0
                    && locals.Any(b => string.Equals(b.Name, leaf, StringComparison.Ordinal)))
                {
                    return leaf;
                }
            }
        }

        var configured = await RunAsync(
                root,
                new[] { "config", "--get", "init.defaultBranch" },
                cancellationToken)
            .ConfigureAwait(false);
        if (configured.Succeeded)
        {
            var name = configured.StdOut.Trim();
            if (name.Length > 0
                && locals.Any(b => string.Equals(b.Name, name, StringComparison.Ordinal)))
            {
                return name;
            }
        }

        return FindDefaultBranch(locals)?.Name;
    }

    /// <summary>
    /// Local branch names checked out in any worktree (<c>git worktree list --porcelain</c>),
    /// so the merged-branch sweep never tries to delete one out from under a linked worktree.
    /// Empty when git cannot list worktrees.
    /// </summary>
    private async Task<HashSet<string>> GetWorktreeBranchNamesAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var worktrees = await GetWorktreesAsync(root, cancellationToken).ConfigureAwait(false);
        foreach (var worktree in worktrees)
        {
            if (!string.IsNullOrEmpty(worktree.Branch))
            {
                names.Add(worktree.Branch);
            }
        }

        return names;
    }

    public Task<GitOperationResult> CherryPickAsync(
        string root,
        string sha,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Cherry-pick", root, () => CherryPickCoreAsync(root, sha, cancellationToken));

    private async Task<GitOperationResult> CherryPickCoreAsync(
        string root,
        string sha,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var commit = NormalizeCommitSha(sha);
        if (commit is null)
        {
            return GitOperationResult.Fail("That commit id is not valid.");
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_MERGE_AUTOEDIT"] = "no"
        };

        var result = await RunAsync(
                root,
                new[] { "cherry-pick", "--no-edit", commit },
                cancellationToken,
                TimeSpan.FromMinutes(2),
                environment)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Cherry-picked {ShortSha(commit)}.");
        }

        var text = CombinedText(result);
        if (LooksLikeCherryPickConflict(text))
        {
            return GitOperationResult.Fail(
                $"Cherry-picking {ShortSha(commit)} resulted in conflicts. Resolve them in the Changes tab, "
                + "stage the files, then use Continue in the banner above the changes "
                + "(or Abort to cancel the cherry-pick).");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> RevertAsync(
        string root,
        string sha,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Revert", root, () => RevertCoreAsync(root, sha, cancellationToken));

    private async Task<GitOperationResult> RevertCoreAsync(
        string root,
        string sha,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var commit = NormalizeCommitSha(sha);
        if (commit is null)
        {
            return GitOperationResult.Fail("That commit id is not valid.");
        }

        // Reverting a merge needs a mainline parent; v1 always uses the first parent.
        var arguments = new List<string> { "revert", "--no-edit" };
        if (await IsMergeCommitAsync(root, commit, cancellationToken).ConfigureAwait(false))
        {
            arguments.Add("--mainline");
            arguments.Add("1");
        }

        arguments.Add(commit);

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_MERGE_AUTOEDIT"] = "no"
        };

        var result = await RunAsync(
                root,
                arguments,
                cancellationToken,
                TimeSpan.FromMinutes(2),
                environment)
            .ConfigureAwait(false);

        if (result.Succeeded)
        {
            return GitOperationResult.Ok($"Reverted {ShortSha(commit)}.");
        }

        var text = CombinedText(result);
        if (LooksLikeCherryPickConflict(text))
        {
            return GitOperationResult.Fail(
                $"Reverting {ShortSha(commit)} resulted in conflicts. Resolve them in the Changes tab, "
                + "stage the files, then use Continue in the banner above the changes "
                + "(or Abort to cancel the revert).");
        }

        return GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> ResetAsync(
        string root,
        string sha,
        ResetMode mode,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            $"Reset ({mode.ToString().ToLowerInvariant()})",
            root,
            () => ResetCoreAsync(root, sha, mode, cancellationToken));

    private async Task<GitOperationResult> ResetCoreAsync(
        string root,
        string sha,
        ResetMode mode,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var commit = NormalizeCommitSha(sha);
        if (commit is null)
        {
            return GitOperationResult.Fail("That commit id is not valid.");
        }

        var flag = mode switch
        {
            ResetMode.Soft => "--soft",
            ResetMode.Mixed => "--mixed",
            ResetMode.Hard => "--hard",
            _ => null
        };

        if (flag is null)
        {
            return GitOperationResult.Fail("That reset mode is not supported.");
        }

        var result = await RunAsync(
                root,
                new[] { "reset", flag, commit },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Reset to {ShortSha(commit)} ({mode.ToString().ToLowerInvariant()}).")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> CheckoutCommitAsync(
        string root,
        string sha,
        CancellationToken cancellationToken = default)
        => LogOperationAsync("Checkout commit", root, () => CheckoutCommitCoreAsync(root, sha, cancellationToken));

    private async Task<GitOperationResult> CheckoutCommitCoreAsync(
        string root,
        string sha,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var commit = NormalizeCommitSha(sha);
        if (commit is null)
        {
            return GitOperationResult.Fail("That commit id is not valid.");
        }

        var result = await RunAsync(
                root,
                new[] { "checkout", "--detach", commit },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        return result.Succeeded
            ? GitOperationResult.Ok($"Checked out {ShortSha(commit)} (detached).")
            : GitOperationResult.Fail(DescribeFailure(result));
    }

    public Task<GitOperationResult> ResolveConflictAsync(
        string root,
        ChangeEntry entry,
        ConflictResolution resolution,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            resolution switch
            {
                ConflictResolution.Ours => "Keep ours",
                ConflictResolution.Theirs => "Keep theirs",
                _ => "Mark resolved"
            },
            root,
            () => ResolveConflictCoreAsync(root, entry, resolution, cancellationToken));

    private async Task<GitOperationResult> ResolveConflictCoreAsync(
        string root,
        ChangeEntry entry,
        ConflictResolution resolution,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
        {
            return GitOperationResult.Fail("No conflicted file was specified.");
        }

        var path = NormalizeRepoPath(entry.Path);
        if (path.Length == 0 || path.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That file path is not valid.");
        }

        if (resolution is ConflictResolution.Ours or ConflictResolution.Theirs)
        {
            var side = resolution == ConflictResolution.Ours ? "--ours" : "--theirs";
            var checkout = await RunAsync(
                    root,
                    new[] { "checkout", side, "--", path },
                    cancellationToken,
                    TimeSpan.FromMinutes(2))
                .ConfigureAwait(false);

            if (!checkout.Succeeded)
            {
                return GitOperationResult.Fail(DescribeFailure(checkout));
            }
        }

        var stage = await RunAsync(
                root,
                new[] { "add", "--", path },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        if (!stage.Succeeded)
        {
            return GitOperationResult.Fail(DescribeFailure(stage));
        }

        return GitOperationResult.Ok(resolution switch
        {
            ConflictResolution.Ours => $"Kept the current version of '{path}' and marked it resolved.",
            ConflictResolution.Theirs => $"Kept the incoming version of '{path}' and marked it resolved.",
            _ => $"Marked '{path}' as resolved."
        });
    }

    private const int MaxConflictFileBytes = 10 * 1024 * 1024;

    public async Task<ConflictVersions?> GetConflictVersionsAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return null;
        }

        var relative = ToRepoRelative(root, path);
        if (relative is null
            || relative.StartsWith("-", StringComparison.Ordinal)
            || relative.Split('/').Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var baseTask = RunAsync(root, new[] { "show", ":1:" + relative }, cancellationToken);
        var oursTask = RunAsync(root, new[] { "show", ":2:" + relative }, cancellationToken);
        var theirsTask = RunAsync(root, new[] { "show", ":3:" + relative }, cancellationToken);
        var conflictsTask = RunAsync(
            root,
            new[] { "diff", "--name-only", "-z", "--diff-filter=U" },
            cancellationToken);

        await Task.WhenAll(baseTask, oursTask, theirsTask, conflictsTask).ConfigureAwait(false);

        var conflictsResult = await conflictsTask.ConfigureAwait(false);
        if (!conflictsResult.Succeeded || !IsConflictedPath(conflictsResult.StdOut, relative))
        {
            return null;
        }

        var baseResult = await baseTask.ConfigureAwait(false);
        var oursResult = await oursTask.ConfigureAwait(false);
        var theirsResult = await theirsTask.ConfigureAwait(false);

        var hasBom = false;
        var baseText = StageText(baseResult, ref hasBom);
        var oursText = StageText(oursResult, ref hasBom);
        var theirsText = StageText(theirsResult, ref hasBom);

        // The working file may carry no markers at all (delete/modify conflicts) and is the
        // text the editor edits, so read it from disk rather than reconstructing it.
        var workingRaw = string.Empty;
        var workingIsBinary = false;
        var fullPath = ResolveFullPath(root, relative);
        if (fullPath is not null && File.Exists(fullPath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
                if (bytes.Length > MaxConflictFileBytes)
                {
                    workingIsBinary = true;
                }
                else
                {
                    workingIsBinary = bytes.Contains((byte)0);
                    hasBom = hasBom || StartsWithUtf8Bom(bytes);
                    workingRaw = Utf8NoBom.GetString(bytes);
                    if (workingRaw.StartsWith('\uFEFF'))
                    {
                        workingRaw = workingRaw[1..];
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                workingRaw = string.Empty;
            }
        }

        var isBinary = workingIsBinary
            || ContainsNul(baseText)
            || ContainsNul(oursText)
            || ContainsNul(theirsText);

        return new ConflictVersions
        {
            Path = relative,
            BaseText = baseText,
            OursText = oursText,
            TheirsText = theirsText,
            WorkingText = ConflictParser.Normalize(workingRaw),
            HasBom = hasBom,
            LineEnding = DetectLineEnding(workingRaw, oursText, baseText, theirsText),
            IsBinary = isBinary
        };
    }

    public Task<GitOperationResult> WriteResolvedFileAsync(
        string root,
        string path,
        string? content,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            content is null ? "Delete conflicted file" : "Save resolved file",
            root,
            () => WriteResolvedFileCoreAsync(root, path, content, cancellationToken));

    private async Task<GitOperationResult> WriteResolvedFileCoreAsync(
        string root,
        string path,
        string? content,
        CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var relative = ToRepoRelative(root, path);
        if (relative is null || relative.StartsWith("-", StringComparison.Ordinal))
        {
            return GitOperationResult.Fail("That file path is not valid.");
        }

        if (relative.Split('/').Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)))
        {
            return GitOperationResult.Fail("Refusing to resolve a file inside the .git folder.");
        }

        var fullPath = ResolveFullPath(root, relative);
        if (fullPath is null)
        {
            return GitOperationResult.Fail("Refusing to write a file outside the repository.");
        }

        if (content is null)
        {
            // Deleting is a resolution too (the deleting side wins a delete/modify conflict):
            // remove the file and stage the deletion with git add -A.
            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return GitOperationResult.Fail($"Could not delete '{relative}': {ex.Message}");
            }

            var deleteStage = await RunAsync(
                    root,
                    new[] { "add", "-A", "--", relative },
                    cancellationToken,
                    TimeSpan.FromMinutes(2))
                .ConfigureAwait(false);

            return deleteStage.Succeeded
                ? GitOperationResult.Ok($"Deleted '{relative}' and marked it resolved.")
                : GitOperationResult.Fail(DescribeFailure(deleteStage));
        }

        // Refuse to stage leftover markers: a "resolved" file still carrying them would mark
        // the conflict resolved while keeping the conflict text in the tree.
        if (ConflictParser.Parse(content).HasConflicts)
        {
            return GitOperationResult.Fail(
                $"'{relative}' still contains conflict markers. Resolve every conflict before saving.");
        }

        var hasBom = content.StartsWith('\uFEFF');
        var text = hasBom ? content[1..] : content;
        if (!hasBom)
        {
            hasBom = await FileStartsWithUtf8BomAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = Utf8NoBom.GetBytes(text);
            if (hasBom)
            {
                var withBom = new byte[payload.Length + 3];
                withBom[0] = 0xEF;
                withBom[1] = 0xBB;
                withBom[2] = 0xBF;
                payload.CopyTo(withBom, 3);
                payload = withBom;
            }

            await File.WriteAllBytesAsync(fullPath, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return GitOperationResult.Fail($"Could not write '{relative}': {ex.Message}");
        }

        var stage = await RunAsync(
                root,
                new[] { "add", "--", relative },
                cancellationToken,
                TimeSpan.FromMinutes(2))
            .ConfigureAwait(false);

        return stage.Succeeded
            ? GitOperationResult.Ok($"Marked '{relative}' as resolved.")
            : GitOperationResult.Fail(DescribeFailure(stage));
    }

    /// <summary>Stage text with line endings normalized; a failed stage (no such index entry) is null.</summary>
    private static string? StageText(GitCommandResult result, ref bool hasBom)
    {
        if (!result.Succeeded)
        {
            return null;
        }

        var text = result.StdOut;
        if (text.StartsWith('\uFEFF'))
        {
            hasBom = true;
            text = text[1..];
        }

        return ConflictParser.Normalize(text);
    }

    private static bool IsConflictedPath(string? nulSeparatedPaths, string relative)
    {
        if (string.IsNullOrEmpty(nulSeparatedPaths))
        {
            return false;
        }

        foreach (var entry in nulSeparatedPaths.Split('\0'))
        {
            if (string.Equals(NormalizeRepoPath(entry), relative, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsNul(string? text) => text is not null && text.Contains('\0');

    private static bool StartsWithUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static async Task<bool> FileStartsWithUtf8BomAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 3,
                useAsync: true);
            if (stream.Length < 3)
            {
                return false;
            }

            var buffer = new byte[3];
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return read == 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    private static string DetectLineEnding(params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (text is not null && text.Contains("\r\n", StringComparison.Ordinal))
            {
                return "\r\n";
            }
        }

        return "\n";
    }

    public Task<GitOperationResult> ContinueOperationAsync(
        string root,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Continue operation", root, () => ContinueOrAbortOperationAsync(root, continueOperation: true, cancellationToken));

    public Task<GitOperationResult> AbortOperationAsync(
        string root,
        CancellationToken cancellationToken = default)
        => LogOperationAsync(
            "Abort operation", root, () => ContinueOrAbortOperationAsync(root, continueOperation: false, cancellationToken));

    private async Task<GitOperationResult> ContinueOrAbortOperationAsync(
        string root,
        bool continueOperation,
        CancellationToken cancellationToken)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return GitOperationResult.Fail("The repository folder does not exist.");
        }

        var operation = await DetectOperationAsync(root, cancellationToken).ConfigureAwait(false);
        if (operation == RepositoryOperation.None)
        {
            return GitOperationResult.Fail(
                "No merge, rebase, cherry-pick or revert is in progress.");
        }

        var verb = operation switch
        {
            RepositoryOperation.Merge => "merge",
            RepositoryOperation.Rebase => "rebase",
            RepositoryOperation.CherryPick => "cherry-pick",
            RepositoryOperation.Revert => "revert",
            _ => null
        };
        if (verb is null)
        {
            return GitOperationResult.Fail("No merge, rebase, cherry-pick or revert is in progress.");
        }

        var displayName = OperationDisplayName(operation);
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_MERGE_AUTOEDIT"] = "no"
        };

        // An interactive rebase GitCraft started keeps its prepared reword/squash messages in
        // "<git-dir>/gitcraft-rebase/" (see StartInteractiveRebaseCoreAsync). Point the editor
        // back at that script while continuing, so the next reword/squash after a conflict
        // stop still gets its prepared message instead of the original one. When no state
        // directory exists (a rebase started elsewhere), fall back to accepting git's
        // prepared message with "true".
        string? rebaseStateDir = null;
        if (operation == RepositoryOperation.Rebase)
        {
            var gitDir = await GetGitDirAsync(root, cancellationToken).ConfigureAwait(false);
            if (gitDir is not null)
            {
                var candidate = GetRebaseStateDirectory(gitDir);
                if (File.Exists(Path.Combine(candidate, "msg.ps1")))
                {
                    rebaseStateDir = candidate;
                }
            }
        }

        if (continueOperation)
        {
            // Continuing may want to edit the commit message (merge, cherry-pick, revert,
            // rebase reword). Accepting the prepared message with "true" keeps the app
            // from ever blocking on an editor it cannot show.
            if (rebaseStateDir is not null)
            {
                var powerShell = ResolvePowerShellPath();
                environment["GIT_EDITOR"] =
                    BuildEditorCommand(powerShell, Path.Combine(rebaseStateDir, "msg.ps1"));
                environment["GIT_SEQUENCE_EDITOR"] =
                    BuildEditorCommand(powerShell, Path.Combine(rebaseStateDir, "seq.ps1"));
                environment["GITCRAFT_REBASE_DIR"] = rebaseStateDir;
            }
            else
            {
                environment["GIT_EDITOR"] = "true";
            }
        }

        var result = await RunAsync(
                root,
                new[] { verb, continueOperation ? "--continue" : "--abort" },
                cancellationToken,
                TimeSpan.FromMinutes(2),
                environment)
            .ConfigureAwait(false);

        if (operation == RepositoryOperation.Rebase && rebaseStateDir is not null)
        {
            // Once git is no longer mid-rebase (finished, aborted, or it cleaned up after a
            // failure) the prepared plan is spent; a still-stopped rebase keeps it.
            var after = await DetectOperationAsync(root, cancellationToken).ConfigureAwait(false);
            if (after != RepositoryOperation.Rebase)
            {
                TryDeleteRebaseStateDirectory(rebaseStateDir);
            }
        }

        if (result.Succeeded)
        {
            return GitOperationResult.Ok(continueOperation
                ? $"{displayName} continued."
                : $"{displayName} aborted.");
        }

        // A failed continue usually means conflicts remain (or the next sequencer step
        // stopped on a new conflict); git's own text names the files or the reason.
        return GitOperationResult.Fail(DescribeFailure(result));
    }

    /// <summary>
    /// Reports which multi-step operation git stopped in the middle of, if any, by asking
    /// git for its git directory and checking the state files it leaves there. Callers get
    /// the answer as a model value; nobody else parses git-directory paths.
    /// </summary>
    private async Task<RepositoryOperation> DetectOperationAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "rev-parse", "--absolute-git-dir" },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded
            ? DetectOperationInGitDir(result.StdOut.Trim())
            : RepositoryOperation.None;
    }

    private static RepositoryOperation DetectOperationInGitDir(string? gitDir)
    {
        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return RepositoryOperation.None;
        }

        // A rebase owns the working tree while it runs, so it takes precedence over any
        // single-commit state file. Merge/cherry-pick/revert each leave exactly one.
        if (Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-apply")))
        {
            return RepositoryOperation.Rebase;
        }

        if (File.Exists(Path.Combine(gitDir, "MERGE_HEAD")))
        {
            return RepositoryOperation.Merge;
        }

        if (File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")))
        {
            return RepositoryOperation.CherryPick;
        }

        return File.Exists(Path.Combine(gitDir, "REVERT_HEAD"))
            ? RepositoryOperation.Revert
            : RepositoryOperation.None;
    }

    private static string OperationDisplayName(RepositoryOperation operation) => operation switch
    {
        RepositoryOperation.Merge => "Merge",
        RepositoryOperation.Rebase => "Rebase",
        RepositoryOperation.CherryPick => "Cherry-pick",
        RepositoryOperation.Revert => "Revert",
        _ => "Operation"
    };

    private static int CountNulSeparated(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return 0;
        }

        var count = 0;
        foreach (var entry in output.Split('\0'))
        {
            if (!string.IsNullOrWhiteSpace(entry))
            {
                count++;
            }
        }

        return count;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Accepts a full or abbreviated object id. Rejecting anything else (and any leading dash)
    /// keeps revision syntax and option injection out of the commands above.
    /// </summary>
    private static string? NormalizeCommitSha(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha))
        {
            return null;
        }

        var value = sha.Trim();
        if (value.Length is < 4 or > 40 || value.StartsWith("-", StringComparison.Ordinal))
        {
            return null;
        }

        return value.All(char.IsAsciiHexDigit) ? value : null;
    }

    /// <summary>
    /// Trims a tag name and rejects empty values and leading dashes. Git's own
    /// <c>check-ref-format</c> validates the rest before the tag is created.
    /// </summary>
    private static string? NormalizeTagName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var value = name.Trim();
        if (value.Length == 0 || value.StartsWith("-", StringComparison.Ordinal))
        {
            return null;
        }

        return value.Contains('\0') || value.Contains('\n') || value.Contains('\r') ? null : value;
    }

    private async Task<bool> IsMergeCommitAsync(
        string root,
        string sha,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "rev-list", "--parents", "-n", "1", sha },
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return false;
        }

        // "<sha> <parent1> <parent2> ..." - more than one parent means a merge commit.
        var tokens = result.StdOut.Trim().Split(
            new[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 2;
    }

    private static bool LooksLikeCherryPickConflict(string text) =>
        text.Contains("CONFLICT", StringComparison.Ordinal)
        || text.Contains("could not apply", StringComparison.OrdinalIgnoreCase)
        || text.Contains("cherry-pick is now in progress", StringComparison.OrdinalIgnoreCase)
        || text.Contains("revert is now in progress", StringComparison.OrdinalIgnoreCase)
        || text.Contains("after resolving the conflicts", StringComparison.OrdinalIgnoreCase);

    private async Task<GitCommandResult> RunAsync(
        string root,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? standardInput = null)
    {
        var result = await _runner.RunAsync(
                root,
                arguments,
                timeout ?? GitCommandRunner.DefaultTimeout,
                environment,
                cancellationToken,
                standardInput)
            .ConfigureAwait(false);

        // Inside a logged operation, remember every command (probes included) so the
        // entry can show what actually ran. Outside one (snapshot/diff polling) nothing
        // is kept: the log is for user operations, not background reads. The runner's
        // display string never contains environment values or stdin, so hunk patches
        // and credential-helper traffic cannot leak through here.
        if (_operationScope.Value is { } scope)
        {
            lock (scope.SyncRoot)
            {
                scope.Results.Add(result);
            }
        }

        return result;
    }

    /// <summary>
    /// Runs one high-level mutating operation and records exactly one entry in
    /// <see cref="Log"/>: the friendly name, the command(s) captured by
    /// <see cref="RunAsync"/>, success/message from the operation's own result, and the
    /// wall-clock duration. A nested service call (discard unwinding into unstage) runs
    /// inside the outer scope, so its commands join the outer entry instead of adding a
    /// second row. Exceptions are logged as failures and then rethrown unchanged.
    /// </summary>
    private async Task<GitOperationResult> LogOperationAsync(
        string operation,
        string? root,
        Func<Task<GitOperationResult>> runAsync)
    {
        if (_operationScope.Value is not null)
        {
            return await runAsync().ConfigureAwait(false);
        }

        var scope = new OperationScope(operation, root);
        _operationScope.Value = scope;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var result = await runAsync().ConfigureAwait(false);
            stopwatch.Stop();
            RecordOperation(scope, result.Success, result.Message, stopwatch.Elapsed);
            return result;
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            RecordOperation(scope, success: false, exception.Message, stopwatch.Elapsed);
            throw;
        }
        finally
        {
            _operationScope.Value = null;
        }
    }

    private void RecordOperation(OperationScope scope, bool success, string message, TimeSpan duration)
    {
        GitCommandResult[] results;
        lock (scope.SyncRoot)
        {
            results = scope.Results.ToArray();
        }

        // The exit code worth showing is the last command's when it decided the outcome.
        // A failure GitCraft reached after successful probes (push with no remote configured)
        // has no failing command to blame, so it stays null instead of showing a probe's 0
        // (or an upstream lookup's 128) next to "Failed".
        int? exitCode = null;
        if (results.Length > 0 && (success || !results[^1].Succeeded))
        {
            exitCode = results[^1].ExitCode;
        }

        var commandLine = string.Join(
            "\n",
            results.Select(result => result.CommandLine).Where(line => line.Length > 0));

        Log.Add(new OperationLogEntry
        {
            Timestamp = scope.StartedAt,
            RepoRoot = scope.RepoRoot,
            Operation = scope.Operation,
            CommandLine = commandLine,
            Success = success,
            ExitCode = exitCode,
            Duration = duration,
            Message = message ?? string.Empty
        });
    }

    /// <summary>Commands captured while one high-level operation runs; see <see cref="LogOperationAsync"/>.</summary>
    private sealed class OperationScope
    {
        public OperationScope(string operation, string? repoRoot)
        {
            Operation = operation;
            RepoRoot = repoRoot;
            StartedAt = DateTimeOffset.Now;
        }

        public string Operation { get; }

        public string? RepoRoot { get; }

        public DateTimeOffset StartedAt { get; }

        public object SyncRoot { get; } = new();

        public List<GitCommandResult> Results { get; } = new();
    }

    private static string? GetWorkingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            if (File.Exists(path))
            {
                return Path.GetDirectoryName(Path.GetFullPath(path));
            }

            return Directory.Exists(path) ? Path.GetFullPath(path) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                       or UnauthorizedAccessException or PathTooLongException)
        {
            return null;
        }
    }

    private static IReadOnlyList<ChangeEntry> ParseStatus(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return Array.Empty<ChangeEntry>();
        }

        var entries = new List<ChangeEntry>();
        var records = output.Split('\0');

        for (var index = 0; index < records.Length; index++)
        {
            var record = records[index];
            if (record.Length < 3)
            {
                continue;
            }

            var indexStatus = record[0];
            var workTreeStatus = record[1];

            if (indexStatus == '!' && workTreeStatus == '!')
            {
                // Ignored files are requested only if --ignored is passed; be safe anyway.
                continue;
            }

            var path = record.Length > 3 ? NormalizeRepoPath(record[3..]) : string.Empty;
            if (path.Length == 0)
            {
                continue;
            }

            string? originalPath = null;
            if (indexStatus is 'R' or 'C' || workTreeStatus is 'R' or 'C')
            {
                // Porcelain v1 -z emits the original path as the next NUL-separated field.
                if (index + 1 < records.Length)
                {
                    var original = records[++index];
                    if (original.Length > 0)
                    {
                        originalPath = NormalizeRepoPath(original);
                    }
                }
            }

            var conflicted = indexStatus == 'U' || workTreeStatus == 'U'
                || (indexStatus == 'A' && workTreeStatus == 'A')
                || (indexStatus == 'D' && workTreeStatus == 'D');

            var untracked = indexStatus == '?' && workTreeStatus == '?';

            var isStaged = !conflicted && !untracked && indexStatus != ' ' && indexStatus != '?';
            var isUnstaged = !conflicted && (untracked || (workTreeStatus != ' ' && workTreeStatus != '?'));

            if (conflicted)
            {
                // Conflicts are actionable in the working tree; the UI shows a banner as well.
                isStaged = false;
                isUnstaged = true;
            }

            entries.Add(new ChangeEntry
            {
                Path = path,
                OriginalPath = originalPath,
                IndexStatus = indexStatus,
                WorkTreeStatus = workTreeStatus,
                IsStaged = isStaged,
                IsUnstaged = isUnstaged,
                IsConflicted = conflicted,
                IsUntracked = untracked,
                Kind = ResolveKind(indexStatus, workTreeStatus, conflicted, untracked)
            });
        }

        return entries;
    }

    private static ChangeKind ResolveKind(char indexStatus, char workTreeStatus, bool conflicted, bool untracked)
    {
        if (conflicted)
        {
            return ChangeKind.Conflicted;
        }

        if (untracked)
        {
            return ChangeKind.Untracked;
        }

        if (indexStatus == 'R' || workTreeStatus == 'R')
        {
            return ChangeKind.Renamed;
        }

        if (indexStatus == 'C' || workTreeStatus == 'C')
        {
            return ChangeKind.Copied;
        }

        if (indexStatus == 'A' || workTreeStatus == 'A')
        {
            return ChangeKind.Added;
        }

        if (indexStatus == 'D' || workTreeStatus == 'D')
        {
            return ChangeKind.Deleted;
        }

        if (indexStatus == 'T' || workTreeStatus == 'T')
        {
            return ChangeKind.TypeChanged;
        }

        if (indexStatus == 'M' || workTreeStatus == 'M')
        {
            return ChangeKind.Modified;
        }

        return ChangeKind.Unknown;
    }

    private static IReadOnlyList<CommitInfo> ParseCommits(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return Array.Empty<CommitInfo>();
        }

        var commits = new List<CommitInfo>();

        foreach (var rawRecord in SplitCommitRecords(output))
        {
            var record = rawRecord.Trim('\r', '\n');
            if (record.Length == 0)
            {
                continue;
            }

            var fields = record.Split('\x1f');
            if (fields.Length < 8)
            {
                continue;
            }

            // Field 7 is the subject. Everything after it is the full message (%B), which may
            // itself contain \x1f characters in pathological cases, so it is rejoined verbatim.
            var subject = fields[7];
            var body = fields.Length > 8
                ? NormalizeCommitBody(string.Join("\x1f", fields[8..]))
                : string.Empty;

            var parents = fields[5].Split(
                new[] { ' ', '\t' },
                StringSplitOptions.RemoveEmptyEntries);

            var date = DateTimeOffset.TryParse(
                fields[4],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsedDate)
                ? parsedDate
                : default;

            commits.Add(new CommitInfo
            {
                Sha = fields[0],
                ShortSha = fields[1],
                Author = fields[2],
                AuthorEmail = fields[3],
                Date = date,
                Parents = parents,
                RefsRaw = fields[6],
                Subject = subject,
                Body = body
            });
        }

        return commits;
    }

    /// <summary>
    /// Splits <c>git log</c> output on the <c>%x1e</c> record separator. A separator only counts
    /// when what follows looks like the start of the next record (a full hex SHA and a field
    /// separator) or the end of the output, so a commit body that happens to contain separator
    /// characters stays part of its own record instead of spawning a bogus commit.
    /// </summary>
    private static IEnumerable<string> SplitCommitRecords(string output)
    {
        var start = 0;

        for (var index = 0; index < output.Length; index++)
        {
            if (output[index] != '\x1e' || !IsCommitRecordBoundary(output, index + 1))
            {
                continue;
            }

            yield return output[start..index];
            start = index + 1;
        }

        if (start < output.Length)
        {
            yield return output[start..];
        }
    }

    private static bool IsCommitRecordBoundary(string output, int index)
    {
        while (index < output.Length && (output[index] is '\r' or '\n'))
        {
            index++;
        }

        if (index >= output.Length)
        {
            return true;
        }

        var hexStart = index;
        while (index < output.Length && Uri.IsHexDigit(output[index]))
        {
            index++;
        }

        // A full SHA (40 hex chars, or 64 for a SHA-256 repository) followed by %x1f.
        return index - hexStart >= 40
               && index < output.Length
               && output[index] == '\x1f';
    }

    /// <summary>Commit bodies keep their text verbatim apart from CRLF normalization.</summary>
    private static string NormalizeCommitBody(string body) =>
        body.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private async Task<DiffDocument> BuildUntrackedDiffAsync(
        string root,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var fullPath = ResolveFullPath(root, relativePath);
        if (fullPath is null)
        {
            return DiffDocument.Empty;
        }

        if (!File.Exists(fullPath))
        {
            return BuildMetaDocument(relativePath, "The file no longer exists on disk.");
        }

        byte[] bytes;
        var truncatedBytes = false;

        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 81920,
                useAsync: true);

            var length = (int)Math.Min(stream.Length, MaxUntrackedBytes);
            bytes = new byte[length];
            var read = 0;
            while (read < length)
            {
                var chunk = await stream.ReadAsync(bytes.AsMemory(read, length - read), cancellationToken)
                    .ConfigureAwait(false);
                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
            }

            if (read < bytes.Length)
            {
                Array.Resize(ref bytes, read);
            }

            truncatedBytes = stream.Length > read;
        }
        catch (OperationCanceledException)
        {
            return DiffDocument.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return BuildMetaDocument(relativePath, $"Unable to read the file: {ex.Message}");
        }

        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            var binaryDiff = new StringBuilder()
                .Append("diff --git a/").Append(relativePath).Append(" b/").Append(relativePath).Append('\n')
                .Append("new file mode 100644\n")
                .Append("--- /dev/null\n")
                .Append("+++ b/").Append(relativePath).Append('\n')
                .Append("Binary files /dev/null and b/").Append(relativePath).Append(" differ\n")
                .ToString();

            return DiffParser.Parse(binaryDiff);
        }

        var text = Utf8NoBom.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        var allLines = text.Split('\n');
        var lineCount = allLines.Length;
        if (lineCount > 0 && allLines[^1].Length == 0)
        {
            lineCount--;
        }

        var truncatedLines = lineCount > MaxUntrackedLines;
        if (truncatedLines)
        {
            lineCount = MaxUntrackedLines;
        }

        var diff = new StringBuilder();
        diff.Append("diff --git a/").Append(relativePath).Append(" b/").Append(relativePath).Append('\n');
        diff.Append("new file mode 100644\n");
        diff.Append("index 0000000..0000000\n");
        diff.Append("--- /dev/null\n");
        diff.Append("+++ b/").Append(relativePath).Append('\n');
        diff.Append("@@ -0,0 +1,").Append(lineCount.ToString(CultureInfo.InvariantCulture)).Append(" @@\n");

        for (var index = 0; index < lineCount; index++)
        {
            diff.Append('+').Append(allLines[index]).Append('\n');
        }

        if (truncatedBytes || truncatedLines)
        {
            diff.Append("... file truncated ...\n");
        }

        return DiffParser.Parse(diff.ToString());
    }

    private static DiffDocument BuildMetaDocument(string relativePath, string message)
    {
        var raw = new StringBuilder()
            .Append("diff --git a/").Append(relativePath).Append(" b/").Append(relativePath).Append('\n')
            .Append(message).Append('\n')
            .ToString();

        return DiffParser.Parse(raw);
    }

    private static GitOperationResult DeleteUntracked(string fullPath, string relativePath)
    {
        try
        {
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
            else
            {
                return GitOperationResult.Ok($"'{relativePath}' was already removed.");
            }

            return GitOperationResult.Ok($"Discarded '{relativePath}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GitOperationResult.Fail($"Could not delete '{relativePath}': {ex.Message}");
        }
    }

    private async Task<bool> HasHeadAsync(string root, CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "rev-parse", "--verify", "--quiet", "HEAD" },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded && result.StdOut.Trim().Length > 0;
    }

    private async Task<bool> LocalBranchExistsAsync(
        string root,
        string branchName,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "show-ref", "--verify", "--quiet", "refs/heads/" + branchName },
                cancellationToken)
            .ConfigureAwait(false);

        return result.Succeeded;
    }

    private async Task<IReadOnlyList<string>> GetRemoteNamesAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(root, new[] { "remote" }, cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? ParseLines(result.StdOut) : Array.Empty<string>();
    }

    /// <summary>
    /// Trims a remote name and rejects empty values, leading dashes (option injection) and any
    /// whitespace, which git rejects as a remote name anyway.
    /// </summary>
    private static string? NormalizeRemoteName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var value = name.Trim();
        if (value.Length == 0 || value.StartsWith("-", StringComparison.Ordinal))
        {
            return null;
        }

        return value.Any(char.IsWhiteSpace) || value.Contains('\0') ? null : value;
    }

    /// <summary>
    /// Trims a remote URL and rejects empty values, leading dashes (`git remote add` would parse
    /// a dashed URL as an option rather than the URL) and line breaks. Inner spaces stay legal:
    /// a local-path remote on Windows may legitimately contain them.
    /// </summary>
    private static string? NormalizeRemoteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var value = url.Trim();
        if (value.Length == 0 || value.StartsWith("-", StringComparison.Ordinal))
        {
            return null;
        }

        return value.Contains('\0') || value.Contains('\n') || value.Contains('\r') ? null : value;
    }

    /// <summary>
    /// Masks passwords (and bare userinfo tokens) in URLs, e.g.
    /// <c>https://user:***@host/repo.git</c>. Git echoes remote URLs in network errors, and a
    /// remote URL may embed credentials the user would not expect in a status or error message.
    /// The pattern lives in <see cref="OperationLog.Redact"/> so messages and log entries
    /// redact identically.
    /// </summary>
    private static string RedactUrlCredentials(string? text) => OperationLog.Redact(text);

    /// <summary>
    /// Escapes the characters gitignore treats specially so a literal file name matches itself:
    /// <c>#</c> (comment), <c>!</c> (negation), <c>[</c>/<c>]</c> (character class) and
    /// <c>*</c>/<c>?</c> (wildcards) are backslash-escaped wherever they appear. A backslash
    /// before any of them is the documented way to match the character literally.
    /// </summary>
    private static string EscapeGitIgnorePattern(string relativePath)
    {
        var escaped = new StringBuilder(relativePath.Length);
        foreach (var c in relativePath)
        {
            if (c is '#' or '!' or '[' or ']' or '*' or '?')
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }

    /// <summary>
    /// Normalizes one .gitignore line for duplicate comparison: comments and blank lines become
    /// empty, backslash escapes are unwrapped (so <c>\#</c> and <c>#</c> spellings compare equal),
    /// and the root anchor and directory trailing slash are dropped.
    /// </summary>
    private static string NormalizeGitIgnoreEntry(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return string.Empty;
        }

        var trimmed = line.Trim();
        if (trimmed.StartsWith('#'))
        {
            return string.Empty;
        }

        var unescaped = new StringBuilder(trimmed.Length);
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == '\\' && i + 1 < trimmed.Length)
            {
                unescaped.Append(trimmed[++i]);
            }
            else
            {
                unescaped.Append(trimmed[i]);
            }
        }

        return unescaped.ToString().TrimStart('/').TrimEnd('/');
    }

    private static string GetShortRemoteBranchName(BranchInfo branch)
    {
        var name = branch.Name.Trim();

        if (!string.IsNullOrEmpty(branch.RemoteName)
            && name.StartsWith(branch.RemoteName + "/", StringComparison.Ordinal))
        {
            return name[(branch.RemoteName.Length + 1)..];
        }

        var slash = name.IndexOf('/');
        return slash >= 0 ? name[(slash + 1)..] : name;
    }

    /// <summary>
    /// Accepts only the exact <c>stash@{n}</c> selector git reports. Anything looser (a branch
    /// name, a leading dash, extra suffixes) must never reach the git command line as a stash ref.
    /// </summary>
    private static bool IsValidStashRef(string? refName)
    {
        if (string.IsNullOrWhiteSpace(refName))
        {
            return false;
        }

        var value = refName.Trim();
        const string prefix = "stash@{";
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith('}'))
        {
            return false;
        }

        var index = value[prefix.Length..^1];
        return index.Length > 0 && index.All(char.IsAsciiDigit);
    }

    private static (string Branch, string Message) ParseStashSubject(string subject)
    {
        var text = subject.Trim();
        if (text.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        string branch = string.Empty;

        if (text.StartsWith("WIP on ", StringComparison.Ordinal))
        {
            text = text["WIP on ".Length..];
        }
        else if (text.StartsWith("On ", StringComparison.Ordinal))
        {
            text = text["On ".Length..];
        }
        else
        {
            return (string.Empty, text);
        }

        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= 0)
        {
            return (string.Empty, text);
        }

        branch = text[..colon];
        text = text[(colon + 2)..];

        // "WIP on main: 1a2b3c4 message" -> drop the abbreviated commit id.
        var space = text.IndexOf(' ');
        if (space > 0 && text[..space].All(static c => char.IsAsciiHexDigit(c)))
        {
            text = text[(space + 1)..];
        }

        return (branch, text.Trim());
    }

    private static string DescribeFailure(GitCommandResult result)
    {
        if (result.Canceled)
        {
            return "The git operation was cancelled.";
        }

        var text = NormalizeGitText(result.StdErr);
        if (text.Length == 0)
        {
            text = NormalizeGitText(result.StdOut);
        }

        if (result.TimedOut)
        {
            const string timeoutMessage = "Git timed out before completing. Check your connection and try again.";
            return text.Length == 0 ? timeoutMessage : timeoutMessage + "\n" + text;
        }

        if (text.Length == 0)
        {
            return $"Git exited with code {result.ExitCode}.";
        }

        return text;
    }

    private static string AddRemoteFailureHint(string error, GitCommandResult result)
    {
        var text = CombinedText(result);

        if (LooksLikeAuthenticationFailure(text))
        {
            return error
                + "\n\nGit could not authenticate. Sign in with Git Credential Manager and try again.";
        }

        if (LooksLikeNetworkFailure(text))
        {
            return error
                + "\n\nCheck your network connection and remote URL. If the remote requires authentication, "
                + "sign in with Git Credential Manager.";
        }

        return error;
    }

    private static bool LooksLikeAuthenticationFailure(string text) =>
        text.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
        || text.Contains("could not read Username", StringComparison.OrdinalIgnoreCase)
        || text.Contains("could not read Password", StringComparison.OrdinalIgnoreCase)
        || text.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Permission denied (publickey)", StringComparison.OrdinalIgnoreCase)
        || text.Contains("access denied", StringComparison.OrdinalIgnoreCase)
        || text.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase)
        || text.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase)
        || text.Contains("returned error: 401", StringComparison.OrdinalIgnoreCase)
        || text.Contains("returned error: 403", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Repository not found", StringComparison.OrdinalIgnoreCase)
        || text.Contains("askpass", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeNetworkFailure(string text) =>
        text.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unable to access", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Connection timed out", StringComparison.OrdinalIgnoreCase)
        || text.Contains("network is unreachable", StringComparison.OrdinalIgnoreCase)
        || text.Contains("remote end hung up", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Could not read from remote repository", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase)
        || text.Contains("SSL", StringComparison.OrdinalIgnoreCase)
        || text.Contains("TLS", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeMergeConflict(GitCommandResult result)
    {
        var text = CombinedText(result);
        return text.Contains("CONFLICT", StringComparison.Ordinal)
            || text.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeUnsupportedRestore(GitCommandResult result)
    {
        var text = CombinedText(result);
        return text.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not a git command", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingPathspec(GitCommandResult result) =>
        CombinedText(result).Contains("did not match any file(s) known to git", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentityFailure(string text) =>
        text.Contains("Please tell me who you are", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unable to auto-detect email address", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Author identity unknown", StringComparison.OrdinalIgnoreCase)
        || text.Contains("empty ident name", StringComparison.OrdinalIgnoreCase);

    private static bool IsNothingStaged(string text) =>
        text.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase)
        || text.Contains("no changes added to commit", StringComparison.OrdinalIgnoreCase)
        || text.Contains("nothing added to commit", StringComparison.OrdinalIgnoreCase);

    private static string CombinedText(GitCommandResult result) =>
        (result.StdErr ?? string.Empty) + "\n" + (result.StdOut ?? string.Empty);

    private static string NormalizeGitText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var kept = new List<string>();

        foreach (var rawLine in normalized.Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.Trim().Length == 0)
            {
                if (kept.Count > 0 && kept[^1].Length != 0)
                {
                    kept.Add(string.Empty);
                }

                continue;
            }

            if (IsProgressNoise(line))
            {
                continue;
            }

            kept.Add(line);
        }

        while (kept.Count > 0 && kept[^1].Length == 0)
        {
            kept.RemoveAt(kept.Count - 1);
        }

        var result = string.Join("\n", kept).Trim();
        if (result.Length > 6000)
        {
            result = result[..6000].TrimEnd() + "\n…";
        }

        return result;
    }

    private static bool IsProgressNoise(string line)
    {
        foreach (var pattern in ProgressNoisePatterns)
        {
            if (pattern.IsMatch(line))
            {
                return true;
            }
        }

        return false;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var index = text.IndexOf('\n');
        return (index >= 0 ? text[..index] : text).Trim();
    }

    private static string CountMessage(string verb, int count) =>
        count == 1 ? $"{verb} 1 file." : $"{verb} {count} files.";

    private static string NormalizeRepoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    private static string? ToRepoRelative(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        string relative;

        if (Path.IsPathRooted(trimmed))
        {
            string fullRoot;
            string fullPath;
            try
            {
                fullRoot = Path.GetFullPath(root);
                fullPath = Path.GetFullPath(trimmed);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                           or UnauthorizedAccessException or PathTooLongException)
            {
                return null;
            }

            if (!IsInsideRoot(fullRoot, fullPath))
            {
                return null;
            }

            relative = Path.GetRelativePath(fullRoot, fullPath);
        }
        else
        {
            relative = trimmed;
        }

        relative = NormalizeRepoPath(relative);
        if (relative.Length == 0)
        {
            return null;
        }

        var segments = relative.Split('/');
        if (segments.Any(segment => segment is "." or ".."))
        {
            return null;
        }

        return relative;
    }

    private static string? ResolveFullPath(string root, string relativePath)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root);
            var fullPath = Path.GetFullPath(
                Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

            return IsInsideRoot(fullRoot, fullPath) ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                       or UnauthorizedAccessException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsInsideRoot(string fullRoot, string fullPath)
    {
        var root = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(root, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> PreparePaths(string root, IEnumerable<string>? paths)
    {
        var prepared = new List<string>();

        if (paths is null)
        {
            return prepared;
        }

        foreach (var path in paths)
        {
            var relative = ToRepoRelative(root, path);
            if (!string.IsNullOrEmpty(relative) && !prepared.Contains(relative, StringComparer.Ordinal))
            {
                prepared.Add(relative);
            }
        }

        return prepared;
    }

    private static IReadOnlyList<string> ParseLines(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var lines = new List<string>();
        foreach (var line in SplitLines(text))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                lines.Add(trimmed);
            }
        }

        return lines;
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var line in normalized.Split('\n'))
        {
            yield return line;
        }
    }

    private static string Field(string[] fields, int index) =>
        index < fields.Length ? fields[index].Trim() : string.Empty;

    private static string NormalizeRootPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            if (full.Length > 3)
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                       or UnauthorizedAccessException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static string GetFolderName(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var index = trimmed.LastIndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        return index >= 0 && index < trimmed.Length - 1 ? trimmed[(index + 1)..] : trimmed;
    }

    private static string ShortSha(string sha) => sha.Length <= 7 ? sha : sha[..7];
}
