using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// The refresh path: everything <see cref="GetSnapshotAsync(string,HistoryQuery?,CancellationToken)"/>
/// needs to stay cheap on large repositories.
/// <list type="bullet">
/// <item>One <c>git status --porcelain=v2 --branch</c> answers both the change list and the
/// HEAD/branch/upstream/ahead-behind/conflict part of <see cref="RepositoryInfo"/>.</item>
/// <item>The top-level, git and common directories are resolved once per repository.</item>
/// <item>A ref fingerprint (one <c>for-each-ref</c> over every ref, plus HEAD and the stash
/// reflog) decides whether branches, tags, stashes and history can be reused from the previous
/// snapshot: on an idle repository a refresh costs a handful of cheap processes instead of a
/// full reload.</item>
/// </list>
/// </summary>
public sealed partial class GitService
{
    /// <summary>
    /// Environment for background reads. <c>GIT_OPTIONAL_LOCKS=0</c> stops <c>git status</c>
    /// from taking <c>index.lock</c> to write refreshed stat data back, so a refresh can never
    /// make the user's own git command fail with "index.lock exists" (git added the switch for
    /// exactly this kind of background tool). It also keeps the index file untouched while the
    /// repository is idle, which the LFS cache below relies on.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> BackgroundReadEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_OPTIONAL_LOCKS"] = "0" };

    /// <summary>
    /// Untranslated output for commands whose text is parsed (<c>%(upstream:track)</c> prints
    /// "ahead"/"behind"/"gone" through gettext, so a localized git would print other words).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> UntranslatedEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["LC_ALL"] = "C" };

    /// <summary>
    /// Every ref, with what a snapshot derives from it: the tip, the current-branch marker, the
    /// configured upstream (so <c>branch --set-upstream-to</c> invalidates too, although it only
    /// touches config) and the full name. This runs on every refresh, so it deliberately avoids
    /// fields that make git do real work per ref: <c>upstream:track</c> walks history, tag
    /// contents read objects, and <c>refname:short</c> checks each name for ambiguity against
    /// every other ref (about 400 ms with git.git's thousand tags, against 80 ms without).
    /// </summary>
    private const string RefFingerprintFormat =
        "%(objectname)%00%(HEAD)%00%(upstream)%00%(refname)";

    /// <summary>Local branches for branch chips; the short name is what the chips display.</summary>
    private const string LocalBranchesFormat = "%(objectname)%00%(HEAD)%00%(refname:short)";

    private static readonly Regex TrackAheadPattern =
        new(@"\bahead (\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TrackBehindPattern =
        new(@"\bbehind (\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, RepositoryPaths> _repositoryPaths =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, RefreshCache> _refreshCaches =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _commitGraphChecked =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Directories that never change for an open repository.</summary>
    private sealed record RepositoryPaths(string TopLevel, string GitDir, string CommonDir);

    /// <summary>A local branch as the ref listing reports it.</summary>
    private sealed record LocalBranchRef(string Name, string TipSha, bool IsCurrent);

    /// <summary>The parsed <c># branch.*</c> header of <c>git status --porcelain=v2 --branch</c>.</summary>
    private sealed class StatusHeader
    {
        /// <summary>HEAD's commit; null on an unborn branch (<c>(initial)</c>).</summary>
        public string? Oid { get; set; }

        /// <summary>The checked-out branch; null when HEAD is detached.</summary>
        public string? Head { get; set; }

        public bool IsDetached { get; set; }

        public string? Upstream { get; set; }

        /// <summary>
        /// False when no upstream is configured or the configured one no longer exists
        /// ("gone"): git prints <c>branch.ab</c> only when both sides can be compared.
        /// </summary>
        public bool HasAheadBehind { get; set; }

        public int Ahead { get; set; }

        public int Behind { get; set; }
    }

    private sealed record StatusResult(StatusHeader Header, IReadOnlyList<ChangeEntry> Changes);

    /// <summary>What the previous snapshot of one repository computed, and the keys it is valid for.</summary>
    private sealed record RefreshCache(
        string Fingerprint,
        IReadOnlyList<BranchInfo> Branches,
        IReadOnlyList<StashEntry> Stashes,
        IReadOnlyList<TagInfo> Tags,
        string CommitsQueryKey,
        IReadOnlyList<CommitInfo> Commits,
        string? LfsKey,
        IReadOnlyList<LfsFileInfo> LfsFiles);

    public async Task<RepositoryInfo> GetRepositoryInfoAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return new RepositoryInfo();
        }

        var pathsTask = GetRepositoryPathsAsync(root, cancellationToken);
        var statusTask = RunStatusAsync(root, cancellationToken);
        var remotesTask = RunAsync(root, new[] { "remote" }, cancellationToken);
        await Task.WhenAll(pathsTask, statusTask, remotesTask).ConfigureAwait(false);

        var status = await statusTask.ConfigureAwait(false);
        if (status is null)
        {
            // Status can fail where the individual probes still work (a timeout on a huge
            // working tree, for one); the probes keep the header bar populated.
            return await GetRepositoryInfoFromProbesAsync(root, cancellationToken).ConfigureAwait(false);
        }

        return await BuildRepositoryInfoAsync(
                root,
                await pathsTask.ConfigureAwait(false),
                status.Header,
                status.Changes,
                await remotesTask.ConfigureAwait(false),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ChangeEntry>> GetChangesAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return Array.Empty<ChangeEntry>();
        }

        var status = await RunStatusAsync(root, cancellationToken).ConfigureAwait(false);
        return status?.Changes ?? Array.Empty<ChangeEntry>();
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
        var workingDirectory = GetWorkingDirectory(root);
        if (workingDirectory is null)
        {
            return RepositorySnapshot.Empty;
        }

        query ??= new HistoryQuery();

        // Stage 1, always: the cheap reads that tell what changed.
        var pathsTask = GetRepositoryPathsAsync(root, cancellationToken);
        var statusTask = RunStatusAsync(root, cancellationToken);
        var remotesTask = RunAsync(root, new[] { "remote" }, cancellationToken);
        var refsTask = RunAsync(root, new[] { "for-each-ref", "--format=" + RefFingerprintFormat }, cancellationToken);
        await Task.WhenAll(pathsTask, statusTask, remotesTask, refsTask).ConfigureAwait(false);

        var paths = await pathsTask.ConfigureAwait(false);
        var status = await statusTask.ConfigureAwait(false);
        var refs = await refsTask.ConfigureAwait(false);

        var infoTask = status is null
            ? GetRepositoryInfoFromProbesAsync(root, cancellationToken)
            : BuildRepositoryInfoAsync(
                root,
                paths,
                status.Header,
                status.Changes,
                await remotesTask.ConfigureAwait(false),
                cancellationToken);
        var changes = status?.Changes ?? Array.Empty<ChangeEntry>();

        // Stage 2: reuse whatever the previous snapshot computed for the same refs.
        var fingerprint = refs.Succeeded && status is not null && paths is not null
            ? BuildRefFingerprint(refs.StdOut, status.Header, paths)
            : null;
        var queryKey = BuildHistoryQueryKey(query);
        var lfsKey = status is not null && paths is not null
            ? BuildLfsKey(status.Header, paths)
            : null;

        _refreshCaches.TryGetValue(workingDirectory, out var cache);
        var refsUnchanged = fingerprint is not null
                            && cache is not null
                            && string.Equals(cache.Fingerprint, fingerprint, StringComparison.Ordinal);

        var branchesTask = refsUnchanged
            ? Task.FromResult(cache!.Branches)
            : GetBranchesAsync(root, cancellationToken);
        var stashesTask = refsUnchanged
            ? Task.FromResult(cache!.Stashes)
            : GetStashesAsync(root, cancellationToken);
        var tagsTask = refsUnchanged
            ? Task.FromResult(cache!.Tags)
            : GetTagsAsync(root, cancellationToken);
        var commitsTask = refsUnchanged && string.Equals(cache!.CommitsQueryKey, queryKey, StringComparison.Ordinal)
            ? Task.FromResult(cache.Commits)
            : GetCommitsAsync(root, query, cancellationToken);

        // LFS files ride along once per refresh, but only when git-lfs answered the probe:
        // repositories without LFS (the common case) pay one cached check, nothing more. The
        // listing reflects HEAD and the index, so it is reused while neither changed.
        var lfsTask = lfsKey is not null
                      && cache?.LfsKey is not null
                      && string.Equals(cache.LfsKey, lfsKey, StringComparison.Ordinal)
            ? Task.FromResult(cache.LfsFiles)
            : GetLfsFilesAsync(root, cancellationToken);

        await Task.WhenAll(infoTask, branchesTask, stashesTask, tagsTask, commitsTask, lfsTask)
            .ConfigureAwait(false);

        var info = await infoTask.ConfigureAwait(false);
        var branches = await branchesTask.ConfigureAwait(false);
        var stashes = await stashesTask.ConfigureAwait(false);
        var tags = await tagsTask.ConfigureAwait(false);
        var commits = await commitsTask.ConfigureAwait(false);
        var lfsFiles = await lfsTask.ConfigureAwait(false);

        if (fingerprint is not null
            && !cancellationToken.IsCancellationRequested
            && LooksComplete(refs.StdOut, branches, info, commits, query))
        {
            _refreshCaches[workingDirectory] = new RefreshCache(
                fingerprint,
                branches,
                stashes,
                tags,
                queryKey,
                commits,
                lfsKey,
                lfsFiles);
        }
        else
        {
            // Never keep a cache entry next to data it no longer describes.
            _refreshCaches.TryRemove(workingDirectory, out _);
        }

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
            Info = info,
            Branches = branches,
            Stashes = stashes,
            Tags = tags,
            Changes = changes,
            Commits = commits,
            LfsFiles = lfsFiles
        };
    }

    public async Task<bool> EnsureCommitGraphAsync(string root, CancellationToken cancellationToken = default)
    {
        if (GetWorkingDirectory(root) is null)
        {
            return false;
        }

        var paths = await GetRepositoryPathsAsync(root, cancellationToken).ConfigureAwait(false);
        if (paths is null || !_commitGraphChecked.TryAdd(paths.CommonDir, 0))
        {
            return false;
        }

        try
        {
            var objectInfo = Path.Combine(paths.CommonDir, "objects", "info");
            if (File.Exists(Path.Combine(objectInfo, "commit-graph"))
                || Directory.Exists(Path.Combine(objectInfo, "commit-graphs")))
            {
                return false;
            }

            // Shallow clones do not use a commit-graph, so writing one would be wasted work.
            if (File.Exists(Path.Combine(paths.CommonDir, "shallow")))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        // Respect a repository (or user) that turned the commit-graph off on purpose.
        var setting = await RunAsync(
                root,
                new[] { "config", "--type=bool", "--get", "core.commitGraph" },
                cancellationToken)
            .ConfigureAwait(false);
        if (setting.Succeeded && string.Equals(setting.StdOut.Trim(), "false", StringComparison.Ordinal))
        {
            return false;
        }

        // A repository without commits has nothing to index.
        var head = await RunAsync(root, new[] { "rev-parse", "--verify", "-q", "HEAD" }, cancellationToken)
            .ConfigureAwait(false);
        if (!head.Succeeded)
        {
            return false;
        }

        // A local cache, never pushed: generation numbers let --topo-order, rev-list counts and
        // merge-base stop early instead of walking all of history, and --changed-paths adds the
        // Bloom filters that speed up path-limited history. Large repositories take a while to
        // index, hence the generous timeout; the command runs once per repository per session.
        var result = await RunAsync(
                root,
                new[] { "commit-graph", "write", "--reachable", "--changed-paths" },
                cancellationToken,
                TimeSpan.FromMinutes(30))
            .ConfigureAwait(false);
        return result.Succeeded;
    }

    /// <summary>
    /// The top-level, git and common directories, resolved with one <c>rev-parse</c> the first
    /// time and cached afterwards. Null when <paramref name="root"/> is not inside a repository.
    /// </summary>
    private async Task<RepositoryPaths?> GetRepositoryPathsAsync(string root, CancellationToken cancellationToken)
    {
        var workingDirectory = GetWorkingDirectory(root);
        if (workingDirectory is null)
        {
            return null;
        }

        if (_repositoryPaths.TryGetValue(workingDirectory, out var cached) && Directory.Exists(cached.GitDir))
        {
            return cached;
        }

        var result = await RunAsync(
                root,
                new[] { "rev-parse", "--show-toplevel", "--absolute-git-dir", "--git-common-dir" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        var lines = SplitLines(result.StdOut)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (lines.Count < 3)
        {
            return null;
        }

        RepositoryPaths paths;
        try
        {
            // --git-common-dir may be relative to the working directory (".git" at the top level).
            paths = new RepositoryPaths(
                NormalizeRootPath(lines[0]),
                Path.GetFullPath(lines[1]),
                Path.GetFullPath(Path.Combine(workingDirectory, lines[2])));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
                                       or PathTooLongException)
        {
            return null;
        }

        _repositoryPaths[workingDirectory] = paths;
        return paths;
    }

    private async Task<StatusResult?> RunStatusAsync(string root, CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all" },
                cancellationToken,
                environment: BackgroundReadEnvironment)
            .ConfigureAwait(false);

        return result.Succeeded ? ParseStatusV2(result.StdOut) : null;
    }

    /// <summary>
    /// Parses <c>git status --porcelain=v2 --branch -z</c>. Entry codes are the v1 codes with
    /// "." for "unmodified", so they map onto the same <see cref="ChangeEntry"/> rules.
    /// </summary>
    private static StatusResult ParseStatusV2(string output)
    {
        var header = new StatusHeader();
        var entries = new List<ChangeEntry>();
        if (string.IsNullOrEmpty(output))
        {
            return new StatusResult(header, entries);
        }

        var records = output.Split('\0');
        for (var index = 0; index < records.Length; index++)
        {
            var record = records[index];
            if (record.Length < 3)
            {
                continue;
            }

            ChangeEntry? entry = null;
            switch (record[0])
            {
                case '#':
                    ParseStatusHeaderLine(record, header);
                    continue;

                case '1':
                {
                    // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
                    var fields = record.Split(' ', 9);
                    if (fields.Length == 9 && fields[1].Length == 2)
                    {
                        entry = CreateChangeEntry(fields[1][0], fields[1][1], fields[8], originalPath: null);
                    }

                    break;
                }

                case '2':
                {
                    // 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path>, then <origPath>
                    // as the next NUL-separated field.
                    var fields = record.Split(' ', 10);
                    var original = index + 1 < records.Length ? records[++index] : null;
                    if (fields.Length == 10 && fields[1].Length == 2)
                    {
                        entry = CreateChangeEntry(fields[1][0], fields[1][1], fields[9], original);
                    }

                    break;
                }

                case 'u':
                {
                    // u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
                    var fields = record.Split(' ', 11);
                    if (fields.Length == 11 && fields[1].Length == 2)
                    {
                        entry = CreateChangeEntry(fields[1][0], fields[1][1], fields[10], originalPath: null);
                    }

                    break;
                }

                case '?':
                    entry = CreateChangeEntry('?', '?', record[2..], originalPath: null);
                    break;

                // '!' (ignored) is only printed with --ignored; skip anything unknown.
            }

            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return new StatusResult(header, entries);
    }

    private static void ParseStatusHeaderLine(string record, StatusHeader header)
    {
        // "# branch.<key> <value>"
        const string prefix = "# branch.";
        if (!record.StartsWith(prefix, StringComparison.Ordinal))
        {
            return;
        }

        var space = record.IndexOf(' ', prefix.Length);
        if (space < 0)
        {
            return;
        }

        var key = record[prefix.Length..space];
        var value = record[(space + 1)..];
        switch (key)
        {
            case "oid":
                header.Oid = string.Equals(value, "(initial)", StringComparison.Ordinal) ? null : value;
                break;

            case "head":
                header.IsDetached = string.Equals(value, "(detached)", StringComparison.Ordinal);
                header.Head = header.IsDetached ? null : value;
                break;

            case "upstream":
                header.Upstream = value.Length > 0 ? value : null;
                break;

            case "ab":
            {
                // "+<ahead> -<behind>"
                var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2
                    && int.TryParse(parts[0].TrimStart('+'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead)
                    && int.TryParse(parts[1].TrimStart('-'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind))
                {
                    header.HasAheadBehind = true;
                    header.Ahead = ahead;
                    header.Behind = behind;
                }

                break;
            }
        }
    }

    /// <summary>
    /// One change row from a pair of status codes (v1 spelling: ' ' for unmodified, "??" for
    /// untracked). Null for rows the change lists never show.
    /// </summary>
    private static ChangeEntry? CreateChangeEntry(char indexStatus, char workTreeStatus, string rawPath, string? originalPath)
    {
        indexStatus = indexStatus == '.' ? ' ' : indexStatus;
        workTreeStatus = workTreeStatus == '.' ? ' ' : workTreeStatus;

        if (indexStatus == '!' && workTreeStatus == '!')
        {
            return null;
        }

        var path = NormalizeRepoPath(rawPath);
        if (path.Length == 0)
        {
            return null;
        }

        var hasOriginal = indexStatus is 'R' or 'C' || workTreeStatus is 'R' or 'C';
        var original = hasOriginal && !string.IsNullOrEmpty(originalPath)
            ? NormalizeRepoPath(originalPath)
            : null;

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

        return new ChangeEntry
        {
            Path = path,
            OriginalPath = original,
            IndexStatus = indexStatus,
            WorkTreeStatus = workTreeStatus,
            IsStaged = isStaged,
            IsUnstaged = isUnstaged,
            IsConflicted = conflicted,
            IsUntracked = untracked,
            Kind = ResolveKind(indexStatus, workTreeStatus, conflicted, untracked)
        };
    }

    private async Task<RepositoryInfo> BuildRepositoryInfoAsync(
        string root,
        RepositoryPaths? paths,
        StatusHeader header,
        IReadOnlyList<ChangeEntry> changes,
        GitCommandResult remotesResult,
        CancellationToken cancellationToken)
    {
        var rootPath = paths?.TopLevel ?? NormalizeRootPath(root);
        var headSha = header.Oid ?? string.Empty;

        var currentBranch = header.Head ?? string.Empty;
        var isDetached = false;
        if (header.IsDetached && headSha.Length > 0)
        {
            // Detached HEAD shows git's own abbreviation, which grows past 7 characters in
            // large repositories to stay unique. Rare enough to justify the extra process.
            isDetached = true;
            var shortSha = await RunAsync(root, new[] { "rev-parse", "--short", "HEAD" }, cancellationToken)
                .ConfigureAwait(false);
            currentBranch = shortSha.Succeeded && shortSha.StdOut.Trim().Length > 0
                ? shortSha.StdOut.Trim()
                : ShortSha(headSha);
        }

        // git prints branch.ab only when the upstream exists; a configured upstream whose
        // remote branch is gone counts as no upstream, as it always has in the header bar.
        var upstream = header.HasAheadBehind ? header.Upstream : null;

        return new RepositoryInfo
        {
            RootPath = rootPath,
            Name = GetFolderName(rootPath),
            CurrentBranch = currentBranch,
            HeadSha = headSha,
            Upstream = upstream,
            Ahead = upstream is null ? 0 : header.Ahead,
            Behind = upstream is null ? 0 : header.Behind,
            IsDetached = isDetached,
            Remotes = ParseLines(remotesResult.Succeeded ? remotesResult.StdOut : string.Empty),
            Operation = DetectOperationInGitDir(paths?.GitDir),
            ConflictedFileCount = changes.Count(change => change.IsConflicted)
        };
    }

    /// <summary>
    /// Everything ref-derived snapshot data depends on. Equal fingerprints mean branches, tags,
    /// stashes, parentage, merged flags, ahead/behind counts and history are all unchanged.
    /// </summary>
    private static string BuildRefFingerprint(string refsOutput, StatusHeader header, RepositoryPaths paths)
    {
        var builder = new StringBuilder(refsOutput.Length + 256);
        builder.Append(refsOutput);
        builder.Append("\nHEAD ").Append(header.Oid ?? "(initial)");
        builder.Append(' ').Append(header.IsDetached ? "(detached)" : header.Head ?? string.Empty);

        // Dropping a stash other than the newest rewrites the stash reflog without moving
        // refs/stash, and deepening a shallow clone changes history without moving any ref.
        builder.Append("\nstash ").Append(FileStamp(Path.Combine(paths.CommonDir, "logs", "refs", "stash")));
        builder.Append("\nshallow ").Append(FileStamp(Path.Combine(paths.CommonDir, "shallow")));
        return builder.ToString();
    }

    /// <summary>
    /// <c>git lfs ls-files</c> lists LFS files in HEAD and the index, so the listing stays
    /// valid while neither changed. The index is per worktree, hence the git (not common) dir.
    /// </summary>
    private static string BuildLfsKey(StatusHeader header, RepositoryPaths paths) =>
        (header.Oid ?? "(initial)") + "\n" + FileStamp(Path.Combine(paths.GitDir, "index"));

    private static string FileStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists
                ? file.Length.ToString(CultureInfo.InvariantCulture) + ":"
                  + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                : "-";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            return "?";
        }
    }

    private static string BuildHistoryQueryKey(HistoryQuery query) => string.Join(
        '\u001f',
        HistoryQuery.ClampMaxCount(query.MaxCount).ToString(CultureInfo.InvariantCulture),
        query.IncludeRemoteBranches ? "remotes" : "local",
        query.Author?.Trim() ?? string.Empty,
        query.Path?.Trim() ?? string.Empty,
        query.Since?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        query.Until?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    /// <summary>
    /// Guards the cache against keeping a partial failure (a timed-out or interrupted command
    /// returns an empty list): a result is cached only when it is plausible for the refs seen.
    /// </summary>
    private static bool LooksComplete(
        string refsOutput,
        IReadOnlyList<BranchInfo> branches,
        RepositoryInfo info,
        IReadOnlyList<CommitInfo> commits,
        HistoryQuery query)
    {
        // objectname \0 HEAD \0 upstream \0 refname
        var hasBranchRefs = SplitLines(refsOutput)
            .Select(line => line.Split('\0'))
            .Any(fields => fields.Length >= 4
                           && (fields[3].StartsWith("refs/heads/", StringComparison.Ordinal)
                               || fields[3].StartsWith("refs/remotes/", StringComparison.Ordinal)));
        if (hasBranchRefs && branches.Count == 0)
        {
            return false;
        }

        // Unfiltered history of a repository with commits is never empty.
        return !(info.HasCommits && commits.Count == 0 && !query.HasServerFilters);
    }

    private static List<LocalBranchRef> ParseLocalBranchRefs(string output)
    {
        var branches = new List<LocalBranchRef>();
        foreach (var line in SplitLines(output))
        {
            // objectname \0 HEAD \0 refname:short
            var fields = line.Split('\0');
            if (fields.Length < 3 || fields[0].Length == 0 || fields[2].Length == 0)
            {
                continue;
            }

            branches.Add(new LocalBranchRef(fields[2], fields[0], fields[1] == "*"));
        }

        return branches;
    }

    private async Task<IReadOnlyList<LocalBranchRef>?> GetLocalBranchRefsAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                root,
                new[] { "for-each-ref", "--format=" + LocalBranchesFormat, "refs/heads" },
                cancellationToken)
            .ConfigureAwait(false);
        return result.Succeeded ? ParseLocalBranchRefs(result.StdOut) : null;
    }

    /// <summary>
    /// Fills <see cref="CommitInfo.ContainingBranches"/> from the loaded graph alone. The list
    /// comes from an unfiltered <c>--topo-order</c> log started at every local branch, so every
    /// descendant of a loaded commit is loaded too (topo order emits children first): a commit
    /// is in a branch exactly when the branch tip reaches it through loaded parents. One pass in
    /// list order (children first) pushes each commit's branch set onto its parents.
    /// </summary>
    private static void AttachContainingBranchesFromGraph(
        IReadOnlyList<CommitInfo> commits,
        IReadOnlyList<LocalBranchRef> localBranches)
    {
        if (commits.Count == 0 || localBranches.Count == 0)
        {
            return;
        }

        // Current branch first, then alphabetical, so the chips read naturally.
        var branches = localBranches
            .OrderByDescending(branch => branch.IsCurrent)
            .ThenBy(branch => branch.Name, StringComparer.Ordinal)
            .ToList();

        var position = new Dictionary<string, int>(commits.Count, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < commits.Count; index++)
        {
            position.TryAdd(commits[index].Sha, index);
        }

        var words = (branches.Count + 63) / 64;
        var sets = new ulong[commits.Count * words];
        for (var branchIndex = 0; branchIndex < branches.Count; branchIndex++)
        {
            if (position.TryGetValue(branches[branchIndex].TipSha, out var tip))
            {
                sets[(tip * words) + (branchIndex >> 6)] |= 1UL << (branchIndex & 63);
            }
        }

        for (var index = 0; index < commits.Count; index++)
        {
            var row = index * words;
            foreach (var parent in commits[index].Parents)
            {
                if (!position.TryGetValue(parent, out var parentIndex) || parentIndex <= index)
                {
                    continue;
                }

                var parentRow = parentIndex * words;
                for (var word = 0; word < words; word++)
                {
                    sets[parentRow + word] |= sets[row + word];
                }
            }
        }

        for (var index = 0; index < commits.Count; index++)
        {
            List<string>? names = null;
            var row = index * words;
            for (var branchIndex = 0; branchIndex < branches.Count; branchIndex++)
            {
                if ((sets[row + (branchIndex >> 6)] & (1UL << (branchIndex & 63))) != 0)
                {
                    (names ??= new List<string>()).Add(branches[branchIndex].Name);
                }
            }

            if (names is not null)
            {
                commits[index].ContainingBranches = names;
            }
        }
    }

    /// <summary>Ahead/behind counts from an untranslated <c>%(upstream:track)</c> ("[ahead 2, behind 5]").</summary>
    private static (int Ahead, int Behind) ParseTrackCounts(string track)
    {
        static int Read(Regex pattern, string text)
        {
            var match = pattern.Match(text);
            return match.Success
                   && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
        }

        return string.IsNullOrEmpty(track)
            ? (0, 0)
            : (Read(TrackAheadPattern, track), Read(TrackBehindPattern, track));
    }
}
