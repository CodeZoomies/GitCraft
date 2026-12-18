using System.IO;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Lists the subfolders of a chosen folder for the repository browser, marking the ones that
/// are Git repositories. A folder counts as a repository when it contains a <c>.git</c> entry —
/// a directory in a normal clone, or a file in a linked worktree or submodule. Pure file-system
/// probing (no git processes), so each level lists quickly and failures on individual entries
/// (permissions, folders vanishing mid-list) skip that entry instead of failing the listing.
/// </summary>
public static class RepositoryFolderBrowser
{
    /// <summary>True when <paramref name="path"/> is a folder containing a <c>.git</c> entry.</summary>
    public static bool IsRepositoryFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            var gitEntry = Path.Combine(path.Trim(), ".git");
            return Directory.Exists(gitEntry) || File.Exists(gitEntry);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or NotSupportedException or PathTooLongException
                                       or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The subfolders of <paramref name="path"/> (never the <c>.git</c> folder itself), with
    /// repositories first and then names A–Z. Throws when the folder itself cannot be listed
    /// (missing or inaccessible); an unreadable subfolder just reports no subfolders.
    /// </summary>
    public static IReadOnlyList<RepositoryFolderEntry> ListSubfolders(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new DirectoryNotFoundException("No folder was selected.");
        }

        var fullPath = NormalizeFolder(path);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Folder not found: {fullPath}");
        }

        var entries = new List<RepositoryFolderEntry>();
        foreach (var directory in Directory.EnumerateDirectories(fullPath))
        {
            var name = new DirectoryInfo(directory).Name;
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) continue;

            entries.Add(new RepositoryFolderEntry
            {
                Name = name,
                Path = NormalizeFolder(directory),
                IsRepository = IsRepositoryFolder(directory),
                HasSubfolders = HasSubfolders(directory)
            });
        }

        return entries
            .OrderByDescending(entry => entry.IsRepository)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The folder suggested when no repository root has been chosen: <c>~/source/repos</c> when
    /// it exists (the Visual Studio default), otherwise <c>~/GitCraft</c>.
    /// </summary>
    public static string SuggestRootFolder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
        {
            profile = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        var sourceRepos = Path.Combine(profile, "source", "repos");
        return Directory.Exists(sourceRepos) ? sourceRepos : Path.Combine(profile, "GitCraft");
    }

    /// <summary>Full path with no trailing separator (except at a drive root), for stable display.</summary>
    internal static string NormalizeFolder(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return full.Length > 3
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static bool HasSubfolders(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).Any(directory =>
                !string.Equals(
                    new DirectoryInfo(directory).Name,
                    ".git",
                    StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or NotSupportedException or PathTooLongException
                                       or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
