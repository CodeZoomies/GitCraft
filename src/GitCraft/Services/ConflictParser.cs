using System.Text;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Parses the conflict markers git writes into a working-tree file (the 2-way shape and the
/// diff3 shape with a base section) into <see cref="ConflictChunk"/>s. Pure C#, no UI
/// dependencies. Line endings are normalized to LF; chunk texts keep their trailing newline
/// (except at end of file) so concatenating chunks rebuilds the exact normalized input.
/// </summary>
public static class ConflictParser
{
    private enum State
    {
        Common,
        Ours,
        Base,
        Theirs
    }

    private enum MarkerKind
    {
        None,
        Start,
        Base,
        Separator,
        End
    }

    /// <summary>
    /// Splits <paramref name="text"/> into common and conflict chunks. A document whose
    /// markers are malformed (unterminated, or an end marker before the separator) still
    /// reports its conflicts but has <see cref="ConflictDocument.IsWellFormed"/> false, so
    /// callers can fall back to an external editor instead of guessing.
    /// </summary>
    public static ConflictDocument Parse(string? text)
    {
        var normalized = Normalize(text);
        if (normalized.Length == 0)
        {
            return new ConflictDocument { Text = string.Empty, IsWellFormed = true };
        }

        var lines = SplitLines(normalized);
        var chunks = new List<ConflictChunk>();

        var common = new StringBuilder();
        var ours = new StringBuilder();
        var baseText = new StringBuilder();
        var theirs = new StringBuilder();
        var raw = new StringBuilder();

        var state = State.Common;
        var hasBase = false;
        var oursLabel = string.Empty;
        var baseLabel = string.Empty;
        var theirsLabel = string.Empty;
        var wellFormed = true;
        string? error = null;

        void FlushCommon()
        {
            if (common.Length == 0) return;

            chunks.Add(new ConflictChunk
            {
                Index = chunks.Count,
                Kind = ConflictChunkKind.Common,
                Text = common.ToString(),
                RawText = common.ToString()
            });
            common.Clear();
        }

        void FlushConflict()
        {
            chunks.Add(new ConflictChunk
            {
                Index = chunks.Count,
                Kind = ConflictChunkKind.Conflict,
                OursText = ours.ToString(),
                BaseText = baseText.ToString(),
                HasBase = hasBase,
                TheirsText = theirs.ToString(),
                OursLabel = oursLabel,
                BaseLabel = baseLabel,
                TheirsLabel = theirsLabel,
                RawText = raw.ToString()
            });
            ours.Clear();
            baseText.Clear();
            theirs.Clear();
            raw.Clear();
            hasBase = false;
            oursLabel = string.Empty;
            baseLabel = string.Empty;
            theirsLabel = string.Empty;
        }

        foreach (var line in lines)
        {
            var content = line.EndsWith('\n') ? line[..^1] : line;
            var marker = Classify(content, out var label);

            switch (state)
            {
                case State.Common:
                    if (marker == MarkerKind.Start)
                    {
                        FlushCommon();
                        state = State.Ours;
                        oursLabel = label;
                        raw.Append(line);
                    }
                    else
                    {
                        // Separator/end/base markers outside a conflict are ordinary text.
                        common.Append(line);
                    }
                    break;

                case State.Ours:
                    raw.Append(line);
                    if (marker == MarkerKind.Base)
                    {
                        state = State.Base;
                        hasBase = true;
                        baseLabel = label;
                    }
                    else if (marker == MarkerKind.Separator)
                    {
                        state = State.Theirs;
                    }
                    else if (marker == MarkerKind.End)
                    {
                        wellFormed = false;
                        error = "A conflict is missing its ======= separator.";
                        theirsLabel = label;
                        FlushConflict();
                        state = State.Common;
                    }
                    else
                    {
                        // Includes nested start markers: they stay part of "ours" verbatim.
                        ours.Append(line);
                    }
                    break;

                case State.Base:
                    raw.Append(line);
                    if (marker == MarkerKind.Separator)
                    {
                        state = State.Theirs;
                    }
                    else if (marker == MarkerKind.End)
                    {
                        wellFormed = false;
                        error = "A conflict is missing its ======= separator.";
                        theirsLabel = label;
                        FlushConflict();
                        state = State.Common;
                    }
                    else
                    {
                        baseText.Append(line);
                    }
                    break;

                case State.Theirs:
                    raw.Append(line);
                    if (marker == MarkerKind.End)
                    {
                        theirsLabel = label;
                        FlushConflict();
                        state = State.Common;
                    }
                    else
                    {
                        theirs.Append(line);
                    }
                    break;
            }
        }

        if (state != State.Common)
        {
            wellFormed = false;
            error ??= "A conflict marker block is not terminated.";
            FlushConflict();
        }
        else
        {
            FlushCommon();
        }

        return new ConflictDocument
        {
            Text = normalized,
            Chunks = chunks,
            ConflictCount = chunks.Count(chunk => chunk.IsConflict),
            IsWellFormed = wellFormed,
            ParseError = wellFormed ? null : error
        };
    }

    /// <summary>The text <paramref name="choice"/> keeps for one conflict chunk.</summary>
    public static string ChooseText(ConflictChunk chunk, ConflictSideChoice choice)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        return choice switch
        {
            ConflictSideChoice.Ours => chunk.OursText,
            ConflictSideChoice.Theirs => chunk.TheirsText,
            _ => chunk.OursText + chunk.TheirsText
        };
    }

    /// <summary>
    /// Rebuilds the file with every conflict chunk replaced by <paramref name="resolveConflict"/>'s
    /// return value. Common chunks and conflicts the resolver leaves null keep their original text.
    /// </summary>
    public static string BuildResolvedText(ConflictDocument document, Func<ConflictChunk, string?> resolveConflict)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(resolveConflict);

        var builder = new StringBuilder(document.Text.Length);
        foreach (var chunk in document.Chunks)
        {
            builder.Append(chunk.IsConflict
                ? resolveConflict(chunk) ?? chunk.RawText
                : chunk.Text);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Rebuilds the file applying <paramref name="choices"/> (keyed by chunk index, see
    /// <see cref="ConflictChunk.Index"/>). Conflicts without a choice keep their markers.
    /// </summary>
    public static string BuildResolvedText(
        ConflictDocument document,
        IReadOnlyDictionary<int, ConflictSideChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);

        return BuildResolvedText(document, chunk => choices.TryGetValue(chunk.Index, out var choice)
            ? ChooseText(chunk, choice)
            : null);
    }

    /// <summary>Normalizes CRLF/CR line endings to LF.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static MarkerKind Classify(string line, out string label)
    {
        label = string.Empty;

        if (IsMarkerLine(line, '<'))
        {
            label = MarkerLabel(line);
            return MarkerKind.Start;
        }

        if (IsMarkerLine(line, '>'))
        {
            label = MarkerLabel(line);
            return MarkerKind.End;
        }

        if (IsMarkerLine(line, '|'))
        {
            label = MarkerLabel(line);
            return MarkerKind.Base;
        }

        // The separator is a line of only '=' characters (no label follows it).
        if (IsMarkerLine(line, '=') && line.TrimEnd().Trim('=').Length == 0)
        {
            return MarkerKind.Separator;
        }

        return MarkerKind.None;
    }

    /// <summary>
    /// A marker line is at least seven identical marker characters followed by end of line or
    /// whitespace (and an optional label). This mirrors what git writes with its default
    /// marker size while tolerating larger configured sizes.
    /// </summary>
    private static bool IsMarkerLine(string line, char marker)
    {
        var run = 0;
        while (run < line.Length && line[run] == marker)
        {
            run++;
        }

        if (run < 7) return false;

        return run == line.Length || line[run] is ' ' or '\t';
    }

    private static string MarkerLabel(string line)
    {
        var index = 0;
        while (index < line.Length && line[index] is '<' or '>' or '|')
        {
            index++;
        }

        return index < line.Length ? line[index..].Trim() : string.Empty;
    }

    /// <summary>Splits text into lines that keep their trailing LF (the last line may not have one).</summary>
    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;

        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n') continue;

            lines.Add(text[start..(index + 1)]);
            start = index + 1;
        }

        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }

        return lines;
    }
}
