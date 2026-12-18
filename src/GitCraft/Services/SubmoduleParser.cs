using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Parses <c>git submodule status --recursive</c> and the top-level <c>.gitmodules</c>
/// configuration into <see cref="SubmoduleInfo"/> records. Status lines are
/// <c>&lt;prefix&gt;&lt;sha&gt; &lt;path&gt; [(&lt;describe&gt;)]</c> where the prefix is
/// <c>-</c> (not initialized), <c> </c> (in sync), <c>+</c> (different commit checked out) or
/// <c>U</c> (conflicts); the path is everything up to the optional trailing describe group, so
/// paths with spaces survive. The config side reads
/// <c>git config --get-regexp -z submodule\..*</c> output (<c>key\nvalue\0</c> records), which
/// also keeps submodule names containing spaces unambiguous. Pure C#, no UI dependencies.
/// </summary>
public static class SubmoduleParser
{
    /// <summary>
    /// Parses status output, joining each row with the matching <c>.gitmodules</c> entry
    /// (by path) for its name and URL. Rows without a top-level entry — nested submodules —
    /// fall back to their path as the name and a null URL. Empty or malformed input yields
    /// an empty list.
    /// </summary>
    public static IReadOnlyList<SubmoduleInfo> ParseStatus(
        string? output,
        IReadOnlyDictionary<string, SubmoduleModule>? modulesByPath = null)
    {
        var submodules = new List<SubmoduleInfo>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return submodules;
        }

        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var entry = ParseStatusLine(line);
            if (entry is null)
            {
                continue;
            }

            if (modulesByPath is not null
                && modulesByPath.TryGetValue(entry.Path, out var module))
            {
                entry = new SubmoduleInfo
                {
                    Name = module.Name,
                    Path = entry.Path,
                    Url = module.Url,
                    HeadSha = entry.HeadSha,
                    State = entry.State,
                    Describe = entry.Describe
                };
            }

            submodules.Add(entry);
        }

        return submodules;
    }

    /// <summary>
    /// Parses <c>git config --file .gitmodules --get-regexp -z submodule\..*</c> output into
    /// entries keyed by submodule path: each <c>submodule.&lt;name&gt;.path</c> /
    /// <c>.url</c> pair becomes one entry. Records are <c>key\nvalue</c> terminated by NUL;
    /// plain <c>key value</c> lines (no NUL anywhere) are tolerated for fixtures written by
    /// hand. Entries without a path cannot be keyed and are skipped.
    /// </summary>
    public static IReadOnlyDictionary<string, SubmoduleModule> ParseGitModulesConfig(string? output)
    {
        var byName = new Dictionary<string, ModuleParts>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(output))
        {
            return new Dictionary<string, SubmoduleModule>();
        }

        foreach (var (key, value) in SplitConfigRecords(output))
        {
            const string prefix = "submodule.";
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = key[prefix.Length..];
            string? name = null;
            var isPath = false;
            if (rest.EndsWith(".path", StringComparison.Ordinal))
            {
                name = rest[..^".path".Length];
                isPath = true;
            }
            else if (rest.EndsWith(".url", StringComparison.Ordinal))
            {
                name = rest[..^".url".Length];
            }

            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (!byName.TryGetValue(name, out var parts))
            {
                parts = new ModuleParts();
                byName[name] = parts;
            }

            if (isPath)
            {
                parts.Path = value.Trim();
            }
            else
            {
                parts.Url = value.Trim();
            }
        }

        var modules = new Dictionary<string, SubmoduleModule>(StringComparer.Ordinal);
        foreach (var (name, parts) in byName)
        {
            if (string.IsNullOrWhiteSpace(parts.Path))
            {
                continue;
            }

            modules[parts.Path] = new SubmoduleModule
            {
                Name = name,
                Url = string.IsNullOrWhiteSpace(parts.Url) ? null : parts.Url
            };
        }

        return modules;
    }

    /// <summary>One <c>.gitmodules</c> entry: the submodule's name and clone URL.</summary>
    public sealed class SubmoduleModule
    {
        public string Name { get; init; } = string.Empty;

        public string? Url { get; init; }
    }

    private sealed class ModuleParts
    {
        public string? Path { get; set; }

        public string? Url { get; set; }
    }

    private static SubmoduleInfo? ParseStatusLine(string line)
    {
        // Layout: <prefix><sha> <path>[ (<describe>)]. The prefix is exactly one character;
        // anything else (blank lines were filtered by the caller) does not parse.
        var state = line[0] switch
        {
            '-' => SubmoduleState.Uninitialized,
            '+' => SubmoduleState.OutOfDate,
            'U' => SubmoduleState.Conflicted,
            ' ' => SubmoduleState.Initialized,
            _ => (SubmoduleState?)null
        };
        if (state is null)
        {
            return null;
        }

        var rest = line[1..].TrimStart();
        var separator = rest.IndexOf(' ');
        if (separator <= 0)
        {
            return null;
        }

        var sha = rest[..separator].Trim();
        var pathAndDescribe = rest[(separator + 1)..].Trim();
        if (pathAndDescribe.Length == 0)
        {
            return null;
        }

        var (path, describe) = SplitDescribe(pathAndDescribe);
        if (path.Length == 0)
        {
            return null;
        }

        return new SubmoduleInfo
        {
            Name = path,
            Path = path,
            HeadSha = sha.Length == 0 ? null : sha,
            State = state.Value,
            Describe = describe
        };
    }

    /// <summary>
    /// Splits the trailing <c>(describe)</c> group git appends to initialized rows. The split
    /// happens at the last " (" so a path containing parentheses earlier in the line survives;
    /// a path that itself ends in a parenthesised group is indistinguishable from a describe
    /// suffix without the <c>.gitmodules</c> path list and is accepted as a limitation.
    /// </summary>
    private static (string Path, string? Describe) SplitDescribe(string pathAndDescribe)
    {
        if (!pathAndDescribe.EndsWith(')'))
        {
            return (NormalizePath(pathAndDescribe), null);
        }

        var open = pathAndDescribe.LastIndexOf(" (", StringComparison.Ordinal);
        if (open <= 0)
        {
            return (NormalizePath(pathAndDescribe), null);
        }

        var describe = pathAndDescribe[(open + 2)..^1].Trim();
        var path = pathAndDescribe[..open].Trim();
        return path.Length == 0
            ? (NormalizePath(pathAndDescribe), null)
            : (NormalizePath(path), describe.Length == 0 ? null : describe);
    }

    private static string NormalizePath(string path) => path.Trim().Replace('\\', '/');

    private static IEnumerable<(string Key, string Value)> SplitConfigRecords(string output)
    {
        if (output.Contains('\0'))
        {
            // -z format: "key\nvalue\0" records (a trailing record may lack the terminator).
            foreach (var record in output.Split('\0'))
            {
                if (record.Length == 0)
                {
                    continue;
                }

                var newline = record.IndexOf('\n');
                if (newline < 0)
                {
                    continue;
                }

                yield return (record[..newline].Trim(), record[(newline + 1)..]);
            }
        }
        else
        {
            foreach (var rawLine in SplitLines(output))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                var separator = line.IndexOf(' ');
                if (separator <= 0)
                {
                    // A key with an empty value still matters for paths (a submodule
                    // pointing at the repository root has path "." — never empty here).
                    continue;
                }

                yield return (line[..separator].Trim(), line[(separator + 1)..]);
            }
        }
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
