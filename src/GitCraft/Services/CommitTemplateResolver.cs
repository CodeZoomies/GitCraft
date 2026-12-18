using System.IO;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Reads the configured commit-template file and decides whether it may prefill a commit draft.
/// The rule is deliberately narrow: only a brand-new, still-empty draft is prefilled, and typed
/// text is never overwritten. A missing, unreadable, oversized or whitespace-only template is
/// silently ignored, so a stale setting can never break committing.
/// </summary>
public static class CommitTemplateResolver
{
    /// <summary>Templates larger than this (in bytes, roughly chars) are ignored.</summary>
    public const int MaxTemplateBytes = 256 * 1024;

    /// <summary>
    /// Loads the template at <paramref name="templatePath"/>, or null when the path is blank,
    /// the file is missing/unreadable/oversized, or its content is only whitespace.
    /// </summary>
    public static string? LoadTemplate(string? templatePath)
    {
        var path = AppSettings.NormalizeOptionalPath(templatePath);
        if (path is null) return null;

        try
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > MaxTemplateBytes) return null;

            var text = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or PathTooLongException
                                       or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns <paramref name="templateText"/> when it should prefill the draft, otherwise null:
    /// only when the current draft is still empty/whitespace and the template has real content.
    /// </summary>
    public static string? ResolvePrefill(string? currentDraft, string? templateText)
    {
        if (!string.IsNullOrWhiteSpace(currentDraft)) return null;
        if (string.IsNullOrWhiteSpace(templateText)) return null;
        return templateText;
    }
}
