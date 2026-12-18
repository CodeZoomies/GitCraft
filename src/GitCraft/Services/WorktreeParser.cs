using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Parses <c>git worktree list --porcelain</c> into <see cref="WorktreeInfo"/> records. The
/// output is blank-line-separated records of <c>key value</c> lines: <c>worktree</c> (the
/// folder — everything after the key, so paths with spaces survive), <c>HEAD</c>,
/// <c>branch refs/heads/…</c>, <c>detached</c>, <c>bare</c>, <c>locked [reason]</c> and
/// <c>prunable [reason]</c>. The first record is the main worktree. Pure C#, no UI
/// dependencies; unknown keys are ignored so newer git fields do not break older builds.
/// </summary>
public static class WorktreeParser
{
    /// <summary>Parses porcelain output; empty or malformed input yields an empty list.</summary>
    public static IReadOnlyList<WorktreeInfo> Parse(string? output)
    {
        var worktrees = new List<WorktreeInfo>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return worktrees;
        }

        string? path = null;
        string? headSha = null;
        string? branch = null;
        string? lockReason = null;
        string? pruneReason = null;
        var isLocked = false;
        var isPrunable = false;
        var isDetached = false;
        var isBare = false;

        void Flush()
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            worktrees.Add(new WorktreeInfo
            {
                Path = path,
                HeadSha = string.IsNullOrWhiteSpace(headSha) ? null : headSha,
                Branch = string.IsNullOrWhiteSpace(branch) ? null : branch,
                IsMain = worktrees.Count == 0,
                IsLocked = isLocked,
                // A bare "locked"/"prunable" line carries no reason; keep that distinct from
                // "not locked at all" via the flags above.
                LockReason = string.IsNullOrWhiteSpace(lockReason) ? null : lockReason,
                IsPrunable = isPrunable,
                PruneReason = string.IsNullOrWhiteSpace(pruneReason) ? null : pruneReason,
                IsDetached = isDetached,
                IsBare = isBare
            });

            path = null;
            headSha = null;
            branch = null;
            lockReason = null;
            pruneReason = null;
            isLocked = false;
            isPrunable = false;
            isDetached = false;
            isBare = false;
        }

        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                // A new record may also start without a preceding blank line.
                Flush();
                path = line["worktree ".Length..].Trim();
                continue;
            }

            switch (line)
            {
                case "detached":
                    isDetached = true;
                    break;
                case "bare":
                    isBare = true;
                    break;
                case "locked":
                    isLocked = true;
                    break;
                case "prunable":
                    isPrunable = true;
                    break;
                default:
                    if (line.StartsWith("HEAD ", StringComparison.Ordinal))
                    {
                        headSha = line["HEAD ".Length..].Trim();
                    }
                    else if (line.StartsWith("branch ", StringComparison.Ordinal))
                    {
                        branch = StripHeadsPrefix(line["branch ".Length..].Trim());
                    }
                    else if (line.StartsWith("locked ", StringComparison.Ordinal))
                    {
                        isLocked = true;
                        lockReason = line["locked ".Length..].Trim();
                    }
                    else if (line.StartsWith("prunable ", StringComparison.Ordinal))
                    {
                        isPrunable = true;
                        pruneReason = line["prunable ".Length..].Trim();
                    }

                    // Unknown keys are ignored on purpose (forward compatibility).
                    break;
            }
        }

        Flush();
        return worktrees;
    }

    private static string StripHeadsPrefix(string reference)
    {
        const string prefix = "refs/heads/";
        return reference.StartsWith(prefix, StringComparison.Ordinal)
            ? reference[prefix.Length..]
            : reference;
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var line in normalized.Split('\n'))
        {
            yield return line;
        }
    }
}
