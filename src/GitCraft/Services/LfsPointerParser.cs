using System.Globalization;
using System.Text.Json;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Parses the two text shapes Git LFS produces that GitCraft displays: pointer file content
/// (and pointer diffs, which show the same three lines as add/delete/context) and
/// <c>git lfs ls-files --json</c> output. A pointer is
/// <c>version https://git-lfs.github.com/spec/v1</c>, <c>oid sha256:&lt;hex&gt;</c> and
/// <c>size &lt;bytes&gt;</c>. Pure C# (no WPF); malformed input never throws — it parses to
/// "not a pointer" / an empty list so callers can simply show no LFS explanation.
/// </summary>
public static class LfsPointerParser
{
    private const string VersionLine = "version https://git-lfs.github.com/spec/v1";

    /// <summary>
    /// Tries to read one pointer file's content. The version line must be present (it is what
    /// makes the text a pointer rather than an ordinary small file); the oid and size lines
    /// are read when they appear in the first lines of the content.
    /// </summary>
    public static bool TryParsePointer(string? content, out LfsPointer pointer)
    {
        pointer = new LfsPointer();
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        string? oid = null;
        long? size = null;
        var sawVersion = false;

        foreach (var rawLine in SplitLines(content))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Equals(VersionLine, StringComparison.Ordinal))
            {
                sawVersion = true;
            }
            else if (oid is null && TryParseOidLine(line, out var parsedOid))
            {
                oid = parsedOid;
            }
            else if (size is null && TryParseSizeLine(line, out var parsedSize))
            {
                size = parsedSize;
            }
        }

        if (!sawVersion)
        {
            return false;
        }

        pointer = new LfsPointer { Oid = oid ?? string.Empty, SizeBytes = size };
        return true;
    }

    /// <summary>
    /// Tries to read the pointer a diff is showing: any line carrying the version marker
    /// makes the diff a pointer diff, and the oid/size are taken from the new side when
    /// present (additions first, then context, then deletions — a staged new file only has
    /// additions, a deleted one only deletions).
    /// </summary>
    public static bool TryParseDiff(IReadOnlyList<DiffLine>? lines, out LfsPointer pointer)
    {
        pointer = new LfsPointer();
        if (lines is null || lines.Count == 0)
        {
            return false;
        }

        var sawVersion = false;
        string? oid = null;
        long? size = null;

        foreach (var preference in new[] { DiffLineKind.Addition, DiffLineKind.Context, DiffLineKind.Deletion })
        {
            oid ??= FindOid(lines, preference);
            size ??= FindSize(lines, preference);
            if (oid is not null && size is not null)
            {
                break;
            }
        }

        foreach (var line in lines)
        {
            if ((line.Kind is DiffLineKind.Addition or DiffLineKind.Context or DiffLineKind.Deletion)
                && line.Text.Trim().Equals(VersionLine, StringComparison.Ordinal))
            {
                sawVersion = true;
                break;
            }
        }

        if (!sawVersion)
        {
            return false;
        }

        pointer = new LfsPointer { Oid = oid ?? string.Empty, SizeBytes = size };
        return true;
    }

    /// <summary>True when the text is exactly a pointer version line (used for one-line probes).</summary>
    public static bool IsPointerVersionLine(string? line) =>
        line?.Trim().Equals(VersionLine, StringComparison.Ordinal) == true;

    /// <summary>
    /// Parses <c>git lfs ls-files --json</c>: an object with a <c>files</c> array (null when
    /// the tree has no LFS files) of <c>{ name, size, checkout, downloaded, oid, … }</c>.
    /// Malformed JSON, a missing array or missing fields degrade to an empty list — LFS
    /// listing must never fail the snapshot it rides along with.
    /// </summary>
    public static IReadOnlyList<LfsFileInfo> ParseLsFilesJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<LfsFileInfo>();
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("files", out var files)
                || files.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<LfsFileInfo>();
            }

            var result = new List<LfsFileInfo>();
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var path = GetString(file, "name");
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                long size = 0;
                if (file.TryGetProperty("size", out var sizeElement)
                    && sizeElement.ValueKind == JsonValueKind.Number
                    && sizeElement.TryGetInt64(out var parsedSize))
                {
                    size = parsedSize;
                }

                result.Add(new LfsFileInfo
                {
                    Path = path.Trim().Replace('\\', '/'),
                    Oid = GetString(file, "oid") ?? string.Empty,
                    SizeBytes = size,
                    IsDownloaded = GetBoolean(file, "downloaded"),
                    IsCheckedOut = GetBoolean(file, "checkout")
                });
            }

            return result;
        }
        catch (JsonException)
        {
            return Array.Empty<LfsFileInfo>();
        }
    }

    private static string? FindOid(IReadOnlyList<DiffLine> lines, DiffLineKind kind)
    {
        foreach (var line in lines)
        {
            if (line.Kind == kind && TryParseOidLine(line.Text.Trim(), out var oid))
            {
                return oid;
            }
        }

        return null;
    }

    private static long? FindSize(IReadOnlyList<DiffLine> lines, DiffLineKind kind)
    {
        foreach (var line in lines)
        {
            if (line.Kind == kind && TryParseSizeLine(line.Text.Trim(), out var size))
            {
                return size;
            }
        }

        return null;
    }

    private static bool TryParseOidLine(string line, out string oid)
    {
        oid = string.Empty;
        const string prefix = "oid sha256:";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var value = line[prefix.Length..].Trim();
        if (value.Length == 0 || !value.All(static c => char.IsAsciiHexDigit(c)))
        {
            return false;
        }

        oid = value;
        return true;
    }

    private static bool TryParseSizeLine(string line, out long size)
    {
        size = 0;
        const string prefix = "size ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        return long.TryParse(
            line[prefix.Length..].Trim(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out size);
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
        && value.GetBoolean();

    private static IEnumerable<string> SplitLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var line in normalized.Split('\n'))
        {
            yield return line;
        }
    }
}
