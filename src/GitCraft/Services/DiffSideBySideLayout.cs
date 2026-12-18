using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Turns a parsed unified diff into aligned side-by-side rows. Runs of deletions and additions are
/// paired so a changed line shows its old and new version on the same row; everything else keeps the
/// hunk order. Pure C#, no UI dependencies.
/// </summary>
public static class DiffSideBySideLayout
{
    public static IReadOnlyList<DiffSideBySideRow> Build(IReadOnlyList<DiffLine> lines)
    {
        var rows = new List<DiffSideBySideRow>(lines.Count);
        var deletions = new List<DiffLine>();
        var additions = new List<DiffLine>();

        void Flush()
        {
            var count = Math.Max(deletions.Count, additions.Count);
            for (var index = 0; index < count; index++)
            {
                rows.Add(new DiffSideBySideRow
                {
                    Left = index < deletions.Count ? deletions[index] : null,
                    Right = index < additions.Count ? additions[index] : null
                });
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
                    continue;
                case DiffLineKind.Addition:
                    additions.Add(line);
                    continue;
            }

            // Context and header lines end the current change run.
            Flush();

            rows.Add(line.Kind == DiffLineKind.Context
                ? new DiffSideBySideRow { Left = line, Right = line }
                : new DiffSideBySideRow { Spanning = line });
        }

        Flush();
        return rows;
    }
}
