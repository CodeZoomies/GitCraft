using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Builds the folder tree behind a commit's changed-files list from its flat diff sections.
/// Folders come before files and both sort by name; folder rows carry the file count and
/// +/- totals of everything beneath them. Pure presentation: paths are repo-relative and
/// '/'-separated, exactly as git reports them.
/// </summary>
public static class CommitFileTreeBuilder
{
    /// <summary>
    /// Builds the root nodes for <paramref name="sections"/>. Folders whose full path is in
    /// <paramref name="expandedFolderPaths"/> start expanded, as do the ancestors of
    /// <paramref name="selectedPath"/> (whose leaf starts selected).
    /// </summary>
    public static IReadOnlyList<CommitFileTreeNode> Build(
        IReadOnlyList<DiffFileSection> sections,
        IReadOnlySet<string>? expandedFolderPaths = null,
        string? selectedPath = null)
    {
        ArgumentNullException.ThrowIfNull(sections);

        var roots = new List<CommitFileTreeNode>();
        var foldersByPath = new Dictionary<string, CommitFileTreeNode>(StringComparer.Ordinal);

        CommitFileTreeNode FolderFor(string folderPath)
        {
            if (foldersByPath.TryGetValue(folderPath, out var existing))
            {
                return existing;
            }

            var name = folderPath[(folderPath.LastIndexOf('/') + 1)..];
            var node = new CommitFileTreeNode
            {
                Name = name,
                FullPath = folderPath,
                IsFolder = true,
                IsExpanded = expandedFolderPaths?.Contains(folderPath) == true
                    || IsAncestorOf(folderPath, selectedPath)
            };
            foldersByPath[folderPath] = node;

            var parentPath = ParentPath(folderPath);
            if (parentPath.Length == 0)
            {
                roots.Add(node);
            }
            else
            {
                FolderFor(parentPath).Children.Add(node);
            }

            return node;
        }

        foreach (var section in sections)
        {
            if (string.IsNullOrEmpty(section.Path)) continue;

            var leaf = new CommitFileTreeNode
            {
                Name = section.FileName,
                FullPath = section.Path,
                IsFolder = false,
                File = section,
                FileCount = 1,
                Additions = section.Additions,
                Deletions = section.Deletions,
                IsSelected = string.Equals(section.Path, selectedPath, StringComparison.Ordinal)
            };

            var directory = section.DirectoryPath;
            if (directory.Length == 0)
            {
                roots.Add(leaf);
            }
            else
            {
                FolderFor(directory).Children.Add(leaf);
            }
        }

        foreach (var folder in foldersByPath.Values)
        {
            Aggregate(folder);
        }
        Sort(roots);

        return roots;
    }

    private static bool IsAncestorOf(string folderPath, string? selectedPath) =>
        selectedPath is not null
        && selectedPath.Length > folderPath.Length
        && selectedPath.StartsWith(folderPath, StringComparison.Ordinal)
        && selectedPath[folderPath.Length] == '/';

    private static string ParentPath(string folderPath)
    {
        var index = folderPath.LastIndexOf('/');
        return index > 0 ? folderPath[..index] : string.Empty;
    }

    /// <summary>Sums a folder's counts from its children (post-order).</summary>
    private static (int Files, int Additions, int Deletions) Aggregate(CommitFileTreeNode folder)
    {
        var files = 0;
        var additions = 0;
        var deletions = 0;
        foreach (var child in folder.Children)
        {
            if (child.IsFolder)
            {
                var totals = Aggregate(child);
                files += totals.Files;
                additions += totals.Additions;
                deletions += totals.Deletions;
            }
            else
            {
                files += child.FileCount;
                additions += child.Additions;
                deletions += child.Deletions;
            }
        }

        folder.FileCount = files;
        folder.Additions = additions;
        folder.Deletions = deletions;
        return (files, additions, deletions);
    }

    private static void Sort(List<CommitFileTreeNode> nodes)
    {
        nodes.Sort(static (a, b) =>
        {
            if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        foreach (var node in nodes)
        {
            if (node.Children.Count > 1)
            {
                var children = node.Children.ToList();
                Sort(children);
                node.Children.Clear();
                foreach (var child in children)
                {
                    node.Children.Add(child);
                }
            }
        }
    }
}
