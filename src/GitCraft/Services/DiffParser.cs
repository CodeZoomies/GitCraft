using System.Text.RegularExpressions;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Parses unified diff text into numbered <see cref="DiffLine"/>s. Pure C#, no UI dependencies.
/// Handles multi-file diffs, renames, binary diffs, CRLF, missing trailing newlines and truncation.
/// </summary>
public static class DiffParser
{
    private const int MaxLines = 30_000;

    private static readonly Regex HunkHeaderRegex = new(
        @"^@@\s*-(?<oldStart>\d+)(?:,(?<oldCount>\d+))?\s*\+(?<newStart>\d+)(?:,(?<newCount>\d+))?\s*@@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Word runs, whitespace runs and single punctuation marks. Together they always rebuild the
    // exact original text, which keeps highlighted runs faithful to the diff content.
    private static readonly Regex SegmentTokenRegex = new(
        @"\w+|\s+|[^\w\s]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const int MaxHighlightLineLength = 1_000;
    private const int MaxHighlightTokens = 256;
    private const double MinHighlightSimilarity = 0.20;

    public static DiffDocument Parse(string rawText)
    {
        if (string.IsNullOrEmpty(rawText) || rawText.Trim().Length == 0)
        {
            return DiffDocument.Empty;
        }

        // Normalize line endings first so a CRLF diff never leaves '\r' in rendered lines.
        var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var sourceLines = normalized.Split('\n');
        var sourceCount = sourceLines.Length;
        if (sourceCount > 0 && sourceLines[^1].Length == 0)
        {
            // Drop the empty entry produced by a trailing newline.
            sourceCount--;
        }

        var truncated = sourceCount > MaxLines;
        var parseCount = truncated ? MaxLines - 1 : sourceCount;

        var lines = new List<DiffLine>(Math.Min(parseCount, 4096));
        var files = new List<string>();
        var fileSet = new HashSet<string>(StringComparer.Ordinal);

        var additions = 0;
        var deletions = 0;

        var inHunk = false;
        var hunkHasCounts = false;
        var oldRemaining = 0;
        var newRemaining = 0;
        var oldLine = 0;
        var newLine = 0;

        string? pendingOldPath = null;

        for (var index = 0; index < parseCount; index++)
        {
            var line = sourceLines[index];

            if (inHunk && TryConsumeHunkLine(
                    line,
                    ref oldLine,
                    ref newLine,
                    ref oldRemaining,
                    ref newRemaining,
                    ref hunkHasCounts,
                    ref inHunk,
                    lines,
                    ref additions,
                    ref deletions))
            {
                continue;
            }

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                inHunk = false;
                pendingOldPath = null;

                AddFile(files, fileSet, ParseDiffGitNewPath(line));

                lines.Add(new DiffLine
                {
                    Text = line,
                    RawText = line,
                    Kind = DiffLineKind.FileHeader
                });
                continue;
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
                hunkHasCounts = false;
                oldRemaining = 0;
                newRemaining = 0;

                var match = HunkHeaderRegex.Match(line);
                if (match.Success)
                {
                    oldLine = ParseInt(match.Groups["oldStart"].Value);
                    newLine = ParseInt(match.Groups["newStart"].Value);
                    oldRemaining = match.Groups["oldCount"].Success
                        ? ParseInt(match.Groups["oldCount"].Value)
                        : 1;
                    newRemaining = match.Groups["newCount"].Success
                        ? ParseInt(match.Groups["newCount"].Value)
                        : 1;
                    hunkHasCounts = true;
                }

                lines.Add(new DiffLine
                {
                    Text = line,
                    RawText = line,
                    Kind = DiffLineKind.HunkHeader
                });
                continue;
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                pendingOldPath = ParsePathFromHeader(line, "--- ");
                lines.Add(new DiffLine
                {
                    Text = line,
                    RawText = line,
                    Kind = DiffLineKind.FileHeader
                });
                continue;
            }

            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var newPath = ParsePathFromHeader(line, "+++ ");
                if (newPath is not null)
                {
                    AddFile(files, fileSet, newPath);
                }
                else
                {
                    // "/dev/null": a deletion, so the old path is the file that changed.
                    AddFile(files, fileSet, pendingOldPath);
                }

                lines.Add(new DiffLine
                {
                    Text = line,
                    RawText = line,
                    Kind = DiffLineKind.FileHeader
                });
                continue;
            }

            if (line.StartsWith('\\'))
            {
                lines.Add(new DiffLine
                {
                    Text = line.Length > 1 ? line[1..].TrimStart() : "No newline at end of file",
                    RawText = line,
                    Kind = DiffLineKind.NoNewline
                });
                continue;
            }

            if (line.Trim().Length == 0)
            {
                // Blank separator between files; nothing useful to render.
                continue;
            }

            lines.Add(new DiffLine
            {
                Text = line,
                RawText = line,
                Kind = DiffLineKind.Meta
            });
        }

        if (truncated)
        {
            lines.Add(new DiffLine
            {
                Text = "... diff truncated ...",
                Kind = DiffLineKind.Meta
            });
        }

        ApplyIntraLineHighlights(lines);

        return new DiffDocument
        {
            RawText = rawText,
            Lines = lines,
            Files = files,
            FileSections = BuildFileSections(lines),
            Additions = additions,
            Deletions = deletions
        };
    }

    /// <summary>
    /// Pairs deletion and addition lines inside each contiguous change block and assigns word-level
    /// highlight runs. Only <see cref="DiffLine.Segments"/> changes; <see cref="DiffLine.RawText"/>
    /// stays untouched because hunk staging applies the original patch text.
    /// </summary>
    private static void ApplyIntraLineHighlights(List<DiffLine> lines)
    {
        var deletions = new List<DiffLine>();
        var additions = new List<DiffLine>();

        void Flush()
        {
            if (deletions.Count > 0 && additions.Count > 0)
            {
                PairChangeBlock(deletions, additions);
            }

            deletions.Clear();
            additions.Clear();
        }

        foreach (var line in lines)
        {
            switch (line.Kind)
            {
                case DiffLineKind.Deletion:
                    deletions.Add(line);
                    break;

                case DiffLineKind.Addition:
                    additions.Add(line);
                    break;

                case DiffLineKind.NoNewline:
                    // The "no newline" marker can split a deletion from its addition; keep pairing.
                    break;

                default:
                    Flush();
                    break;
            }
        }

        Flush();
    }

    private static void PairChangeBlock(List<DiffLine> deletions, List<DiffLine> additions)
    {
        if (deletions.Count == additions.Count)
        {
            for (var index = 0; index < deletions.Count; index++)
            {
                HighlightPair(deletions[index], additions[index]);
            }

            return;
        }

        // Uneven blocks (for example one line replaced by three) take the best-matching
        // neighbour for every deletion. Unpaired lines simply keep their row highlight.
        var used = new bool[additions.Count];
        foreach (var deletion in deletions)
        {
            var bestIndex = -1;
            var bestScore = double.MinValue;

            for (var index = 0; index < additions.Count; index++)
            {
                if (used[index]) continue;

                var score = Similarity(deletion.Text, additions[index].Text);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = index;
                }
            }

            if (bestIndex < 0) return;

            used[bestIndex] = true;
            HighlightPair(deletion, additions[bestIndex]);
        }
    }

    private static void HighlightPair(DiffLine deletion, DiffLine addition)
    {
        var oldText = deletion.Text;
        var newText = addition.Text;
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return;
        }

        var oldTokens = Tokenize(oldText);
        var newTokens = Tokenize(newText);
        if (oldTokens is null || newTokens is null)
        {
            MarkWholeLine(deletion);
            MarkWholeLine(addition);
            return;
        }

        var maxTokens = Math.Max(oldTokens.Count, newTokens.Count);
        if (maxTokens == 0)
        {
            return;
        }

        var prefix = CommonPrefixLength(oldTokens, newTokens);

        var suffix = 0;
        while (suffix < oldTokens.Count - prefix
               && suffix < newTokens.Count - prefix
               && string.Equals(oldTokens[oldTokens.Count - 1 - suffix],
                   newTokens[newTokens.Count - 1 - suffix],
                   StringComparison.Ordinal))
        {
            suffix++;
        }

        var matched = prefix + suffix;
        if (matched == 0 || (double)matched / maxTokens < MinHighlightSimilarity)
        {
            // A rewrite with almost nothing in common reads better as a solid highlight.
            MarkWholeLine(deletion);
            MarkWholeLine(addition);
            return;
        }

        deletion.Segments = BuildSegments(oldTokens, prefix, suffix);
        addition.Segments = BuildSegments(newTokens, prefix, suffix);
    }

    private static List<string>? Tokenize(string text)
    {
        if (text.Length > MaxHighlightLineLength) return null;

        var tokens = new List<string>();
        foreach (Match match in SegmentTokenRegex.Matches(text))
        {
            if (tokens.Count >= MaxHighlightTokens) return null;
            tokens.Add(match.Value);
        }

        return tokens;
    }

    private static int CommonPrefixLength(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var count = 0;
        while (count < left.Count
               && count < right.Count
               && string.Equals(left[count], right[count], StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static IReadOnlyList<DiffSegment> BuildSegments(
        IReadOnlyList<string> tokens,
        int prefix,
        int suffix)
    {
        var segments = new List<DiffSegment>(3);
        var changedEnd = tokens.Count - suffix;

        void Add(string text, bool changed)
        {
            if (text.Length == 0) return;

            if (segments.Count > 0 && segments[^1].Changed == changed)
            {
                var previous = segments[^1];
                segments[^1] = previous with { Text = previous.Text + text };
                return;
            }

            segments.Add(new DiffSegment(text, changed));
        }

        if (prefix > 0)
        {
            Add(JoinTokens(tokens, 0, prefix), changed: false);
        }

        if (changedEnd > prefix)
        {
            Add(JoinTokens(tokens, prefix, changedEnd - prefix), changed: true);
        }

        if (suffix > 0)
        {
            Add(JoinTokens(tokens, changedEnd, suffix), changed: false);
        }

        return segments;
    }

    private static void MarkWholeLine(DiffLine line)
    {
        line.Segments = line.Text.Length == 0
            ? Array.Empty<DiffSegment>()
            : new[] { new DiffSegment(line.Text, true) };
    }

    private static string JoinTokens(IReadOnlyList<string> tokens, int start, int count) =>
        string.Concat(tokens.Skip(start).Take(count));

    private static double Similarity(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return 1;

        var leftTokens = Tokenize(left);
        var rightTokens = Tokenize(right);
        if (leftTokens is null || rightTokens is null) return 0;

        var maxTokens = Math.Max(leftTokens.Count, rightTokens.Count);
        if (maxTokens == 0) return 1;

        var prefix = CommonPrefixLength(leftTokens, rightTokens);
        var suffix = 0;
        while (suffix < leftTokens.Count - prefix
               && suffix < rightTokens.Count - prefix
               && string.Equals(leftTokens[leftTokens.Count - 1 - suffix],
                   rightTokens[rightTokens.Count - 1 - suffix],
                   StringComparison.Ordinal))
        {
            suffix++;
        }

        return (double)(prefix + suffix) / maxTokens;
    }

    /// <summary>
    /// Groups rendered lines by their "diff --git" header so the UI can show one file at a time,
    /// and keeps raw hunk text so individual hunks can be applied to the index or working tree.
    /// </summary>
    private static List<DiffFileSection> BuildFileSections(List<DiffLine> lines)
    {
        var sections = new List<DiffFileSection>();
        List<DiffLine>? currentLines = null;
        string? currentPath = null;
        string? currentOldPath = null;
        var currentHeader = new List<string>();
        var currentHunks = new List<DiffHunk>();
        string? hunkHeader = null;
        List<DiffLine>? hunkLines = null;
        List<string>? hunkRawLines = null;

        void FinishHunk()
        {
            if (hunkHeader is null || hunkLines is null || hunkRawLines is null)
            {
                return;
            }

            var hunk = new DiffHunk
            {
                Index = currentHunks.Count,
                Header = hunkHeader,
                Lines = hunkLines,
                RawLines = hunkRawLines,
                FileHeaderLines = currentHeader.ToArray()
            };

            foreach (var hunkLine in hunkLines)
            {
                hunkLine.Hunk = hunk;
            }

            currentHunks.Add(hunk);
            hunkHeader = null;
            hunkLines = null;
            hunkRawLines = null;
        }

        void Flush()
        {
            FinishHunk();

            if (currentLines is null || currentLines.Count == 0)
            {
                return;
            }

            var additions = 0;
            var deletions = 0;
            var kind = ChangeKind.Modified;
            foreach (var line in currentLines)
            {
                if (line.Kind == DiffLineKind.Addition) additions++;
                else if (line.Kind == DiffLineKind.Deletion) deletions++;

                // The file-mode headers say what happened to the file; hunks alone only
                // tell us it changed. Rename/copy win over the mode lines that follow them.
                if (line.Text.StartsWith("rename ", StringComparison.Ordinal)) kind = ChangeKind.Renamed;
                else if (line.Text.StartsWith("copy ", StringComparison.Ordinal)) kind = ChangeKind.Copied;
                else if (kind == ChangeKind.Modified && line.Text.StartsWith("new file mode", StringComparison.Ordinal)) kind = ChangeKind.Added;
                else if (kind == ChangeKind.Modified && line.Text.StartsWith("deleted file mode", StringComparison.Ordinal)) kind = ChangeKind.Deleted;
                else if (kind == ChangeKind.Modified && line.Text.StartsWith("old mode", StringComparison.Ordinal)) kind = ChangeKind.TypeChanged;
            }

            sections.Add(new DiffFileSection
            {
                Path = currentPath ?? string.Empty,
                OldPath = currentOldPath is not null
                    && !string.Equals(currentOldPath, currentPath, StringComparison.Ordinal)
                    ? currentOldPath
                    : null,
                Lines = currentLines,
                Hunks = currentHunks.ToArray(),
                Additions = additions,
                Deletions = deletions,
                Kind = kind
            });
        }

        foreach (var line in lines)
        {
            if (line.Kind == DiffLineKind.FileHeader
                && line.Text.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                currentLines = new List<DiffLine>();
                currentPath = ParseDiffGitNewPath(line.Text);
                currentOldPath = null;
                currentHeader = new List<string>();
                currentHunks = new List<DiffHunk>();
                hunkHeader = null;
                hunkLines = null;
                hunkRawLines = null;
            }

            if (currentLines is null)
            {
                continue;
            }

            if (line.Kind == DiffLineKind.FileHeader)
            {
                if (line.Text.StartsWith("--- ", StringComparison.Ordinal))
                {
                    currentOldPath = ParsePathFromHeader(line.Text, "--- ");
                }
                else if (line.Text.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    currentPath = ParsePathFromHeader(line.Text, "+++ ") ?? currentOldPath ?? currentPath;
                }
            }

            currentLines.Add(line);

            switch (line.Kind)
            {
                case DiffLineKind.HunkHeader:
                    FinishHunk();
                    hunkHeader = line.RawText;
                    hunkLines = new List<DiffLine>();
                    hunkRawLines = new List<string>();
                    break;

                case DiffLineKind.Addition:
                case DiffLineKind.Deletion:
                case DiffLineKind.Context:
                case DiffLineKind.NoNewline:
                    if (hunkLines is not null)
                    {
                        hunkLines.Add(line);
                        hunkRawLines!.Add(line.RawText);
                    }
                    break;

                case DiffLineKind.FileHeader:
                case DiffLineKind.Meta:
                    if (hunkHeader is null && currentHunks.Count == 0)
                    {
                        currentHeader.Add(line.RawText);
                    }
                    else
                    {
                        FinishHunk();
                    }
                    break;
            }
        }

        Flush();
        return sections;
    }

    /// <summary>
    /// Consumes a line that belongs to the current hunk. Returns false when the hunk has ended
    /// (or the line is clearly not part of it), letting the caller handle headers/meta lines.
    /// </summary>
    private static bool TryConsumeHunkLine(
        string line,
        ref int oldLine,
        ref int newLine,
        ref int oldRemaining,
        ref int newRemaining,
        ref bool hunkHasCounts,
        ref bool inHunk,
        List<DiffLine> lines,
        ref int additions,
        ref int deletions)
    {
        if (hunkHasCounts && oldRemaining <= 0 && newRemaining <= 0)
        {
            inHunk = false;
            return false;
        }

        if (line.StartsWith("diff --git ", StringComparison.Ordinal))
        {
            inHunk = false;
            return false;
        }

        if (line.Length == 0)
        {
            // Tolerate diffs whose whitespace-only context lines were trimmed by a caller.
            lines.Add(new DiffLine
            {
                Text = string.Empty,
                RawText = " ",
                Kind = DiffLineKind.Context,
                OldLineNumber = oldLine++,
                NewLineNumber = newLine++
            });
            Decrement(ref oldRemaining, ref newRemaining, consumeOld: true, consumeNew: true);
            return true;
        }

        switch (line[0])
        {
            case '+':
                lines.Add(new DiffLine
                {
                    Text = line[1..],
                    RawText = line,
                    Kind = DiffLineKind.Addition,
                    NewLineNumber = newLine++
                });
                additions++;
                Decrement(ref oldRemaining, ref newRemaining, consumeOld: false, consumeNew: true);
                return true;

            case '-':
                lines.Add(new DiffLine
                {
                    Text = line[1..],
                    RawText = line,
                    Kind = DiffLineKind.Deletion,
                    OldLineNumber = oldLine++
                });
                deletions++;
                Decrement(ref oldRemaining, ref newRemaining, consumeOld: true, consumeNew: false);
                return true;

            case ' ':
                lines.Add(new DiffLine
                {
                    Text = line[1..],
                    RawText = line,
                    Kind = DiffLineKind.Context,
                    OldLineNumber = oldLine++,
                    NewLineNumber = newLine++
                });
                Decrement(ref oldRemaining, ref newRemaining, consumeOld: true, consumeNew: true);
                return true;

            case '\\':
                lines.Add(new DiffLine
                {
                    Text = line.Length > 1 ? line[1..].TrimStart() : "No newline at end of file",
                    RawText = line,
                    Kind = DiffLineKind.NoNewline
                });
                return true;

            default:
                // A hunk header with wrong/missing counts can leave us inside a hunk after the
                // real content ended. End it and let the caller classify this line.
                inHunk = false;
                hunkHasCounts = false;
                return false;
        }
    }

    private static void Decrement(
        ref int oldRemaining,
        ref int newRemaining,
        bool consumeOld,
        bool consumeNew)
    {
        if (consumeOld && oldRemaining > 0)
        {
            oldRemaining--;
        }

        if (consumeNew && newRemaining > 0)
        {
            newRemaining--;
        }
    }

    private static int ParseInt(string value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;

    private static void AddFile(List<string> files, HashSet<string> seen, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (seen.Add(path))
        {
            files.Add(path);
        }
    }

    private static string? ParseDiffGitNewPath(string line)
    {
        var rest = line["diff --git ".Length..];

        // Quoted form: diff --git "a/foo bar" "b/foo bar"
        if (rest.Length > 0 && rest[0] == '"')
        {
            var separator = rest.IndexOf("\" \"", StringComparison.Ordinal);
            if (separator >= 0)
            {
                var quotedNewPath = rest[(separator + 3)..];
                if (quotedNewPath.StartsWith("b/", StringComparison.Ordinal))
                {
                    quotedNewPath = quotedNewPath[2..];
                }

                return Unquote(quotedNewPath);
            }
        }

        // Unquoted: split on the last " b/" so paths containing spaces still work.
        var marker = rest.LastIndexOf(" b/", StringComparison.Ordinal);
        if (marker >= 0)
        {
            return Unquote(rest[(marker + 3)..]);
        }

        return null;
    }

    private static string? ParsePathFromHeader(string line, string prefix)
    {
        var path = line[prefix.Length..];

        // Some tools append a timestamp after a tab.
        var tab = path.IndexOf('\t');
        if (tab >= 0)
        {
            path = path[..tab];
        }

        path = path.Trim();
        if (path.Length == 0)
        {
            return null;
        }

        path = Unquote(path);

        if (string.Equals(path, "/dev/null", StringComparison.Ordinal))
        {
            return null;
        }

        if (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        return path.Length == 0 ? null : path;
    }

    private static string Unquote(string value)
    {
        var result = value.Trim();
        if (result.Length > 0 && result[0] == '"')
        {
            result = result[1..];
        }

        if (result.Length > 0 && result[^1] == '"')
        {
            result = result[..^1];
        }

        return result;
    }
}
