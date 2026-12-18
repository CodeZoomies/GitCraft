using GitCraft.Models;

namespace GitCraft.ViewModels;

/// <summary>
/// A branch row in the sidebar tree. Extends <see cref="BranchInfo"/> so the existing
/// selection and commands keep working, and adds the layout hints needed to draw the tree.
/// </summary>
public sealed class BranchNode : BranchInfo
{
    public int Depth { get; init; }

    public bool IsLastChild { get; init; }

    public bool HasChildren { get; init; }

    /// <summary>Box-drawing prefix for the indented branch row.</summary>
    public string TreePrefix { get; init; } = string.Empty;

    /// <summary>Name of the branch this one was created from, when known.</summary>
    public string? ParentDisplayName { get; init; }

    public string RowToolTip
    {
        get
        {
            var tooltip = string.IsNullOrEmpty(ParentDisplayName)
                ? DisplayName
                : $"{DisplayName}\nBranched from {ParentDisplayName}";

            if (IsUpstreamGone)
            {
                tooltip += $"\nUpstream {Upstream} no longer exists on the remote.";
            }
            else if (HasAheadBehind && !string.IsNullOrWhiteSpace(Upstream))
            {
                tooltip += $"\n{AheadBehindText} against {Upstream}.";
            }

            if (ShowMergedPill)
            {
                tooltip += "\nAlready merged into the current branch.";
            }

            return tooltip;
        }
    }

    public override string ToString() => Name;
}
