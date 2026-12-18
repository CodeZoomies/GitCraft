using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Assigns graph lanes to a newest-first, parent-after-child commit list.
/// Pure C#: it only looks at <see cref="CommitInfo.Sha"/> and <see cref="CommitInfo.Parents"/>.
/// </summary>
public static class CommitGraphLayout
{
    private const int PaletteSize = 10;

    public static void Apply(IReadOnlyList<CommitInfo> commits)
    {
        if (commits.Count == 0)
        {
            return;
        }

        var visible = new HashSet<string>(
            commits.Select(commit => commit.Sha),
            StringComparer.Ordinal);

        // Lane state is the sha the lane is currently travelling toward. Null means free.
        var lanes = new List<Lane?>();
        var builders = new List<RowBuilder>(commits.Count);
        var colorCursor = 0;

        foreach (var commit in commits)
        {
            var incomingIndices = new List<int>();
            for (var lane = 0; lane < lanes.Count; lane++)
            {
                if (lanes[lane] is { } state
                    && string.Equals(state.Target, commit.Sha, StringComparison.Ordinal))
                {
                    incomingIndices.Add(lane);
                }
            }

            int dotLane;
            int dotColor;
            if (incomingIndices.Count > 0)
            {
                dotLane = incomingIndices[0];
                dotColor = lanes[dotLane]!.ColorIndex;
            }
            else
            {
                // A branch tip: start a new lane, then make it jump to the first parent below.
                dotLane = AllocateLane(lanes);
                dotColor = colorCursor++ % PaletteSize;
            }

            var incoming = new List<GraphLine>(incomingIndices.Count);
            foreach (var lane in incomingIndices)
            {
                incoming.Add(new GraphLine(lane, lanes[lane]!.ColorIndex));
            }

            // Lanes unrelated to this commit travel straight through the row.
            var passThrough = new List<GraphLine>();
            for (var lane = 0; lane < lanes.Count; lane++)
            {
                if (lanes[lane] is { } state && !incomingIndices.Contains(lane))
                {
                    passThrough.Add(new GraphLine(lane, state.ColorIndex));
                }
            }

            // Converging lanes end at this dot; the dot lane is reused for the first parent.
            foreach (var lane in incomingIndices)
            {
                lanes[lane] = null;
            }

            var outgoing = new List<GraphLine>();
            var firstVisibleParent = true;
            foreach (var parent in commit.Parents.Distinct(StringComparer.Ordinal))
            {
                if (!visible.Contains(parent))
                {
                    continue;
                }

                if (firstVisibleParent)
                {
                    firstVisibleParent = false;
                    lanes[dotLane] = new Lane(parent, dotColor);
                    outgoing.Add(new GraphLine(dotLane, dotColor));
                    continue;
                }

                // A lane from an earlier child may already be waiting for this parent; join it.
                var existing = FindLane(lanes, parent);
                if (existing >= 0)
                {
                    outgoing.Add(new GraphLine(existing, lanes[existing]!.ColorIndex));
                    continue;
                }

                var lane = AllocateLane(lanes);
                var color = colorCursor++ % PaletteSize;
                lanes[lane] = new Lane(parent, color);
                outgoing.Add(new GraphLine(lane, color));
            }

            var laneCount = dotLane + 1;
            foreach (var line in incoming)
            {
                laneCount = Math.Max(laneCount, line.Lane + 1);
            }

            foreach (var line in passThrough)
            {
                laneCount = Math.Max(laneCount, line.Lane + 1);
            }

            foreach (var line in outgoing)
            {
                laneCount = Math.Max(laneCount, line.Lane + 1);
            }

            builders.Add(new RowBuilder
            {
                Lane = dotLane,
                LaneCount = laneCount,
                ColorIndex = dotColor,
                IsMerge = commit.IsMerge,
                Incoming = incoming,
                Outgoing = outgoing,
                PassThrough = passThrough
            });
        }

        // One width for every row keeps the columns aligned across the whole list.
        var totalLanes = builders.Max(row => row.LaneCount);
        totalLanes = Math.Max(totalLanes, 1);

        for (var index = 0; index < commits.Count; index++)
        {
            var builder = builders[index];
            commits[index].Graph = new CommitGraphRow
            {
                Lane = builder.Lane,
                LaneCount = totalLanes,
                ColorIndex = builder.ColorIndex,
                IsMerge = builder.IsMerge,
                Incoming = builder.Incoming,
                Outgoing = builder.Outgoing,
                PassThrough = builder.PassThrough
            };
        }
    }

    private static int AllocateLane(List<Lane?> lanes)
    {
        for (var lane = 0; lane < lanes.Count; lane++)
        {
            if (lanes[lane] is null)
            {
                return lane;
            }
        }

        lanes.Add(null);
        return lanes.Count - 1;
    }

    private static int FindLane(List<Lane?> lanes, string target)
    {
        for (var lane = 0; lane < lanes.Count; lane++)
        {
            if (lanes[lane] is { } state
                && string.Equals(state.Target, target, StringComparison.Ordinal))
            {
                return lane;
            }
        }

        return -1;
    }

    private sealed class Lane
    {
        public Lane(string target, int colorIndex)
        {
            Target = target;
            ColorIndex = colorIndex;
        }

        public string Target { get; }
        public int ColorIndex { get; }
    }

    private sealed class RowBuilder
    {
        public int Lane { get; init; }
        public int LaneCount { get; init; }
        public int ColorIndex { get; init; }
        public bool IsMerge { get; init; }
        public required IReadOnlyList<GraphLine> Incoming { get; init; }
        public required IReadOnlyList<GraphLine> Outgoing { get; init; }
        public required IReadOnlyList<GraphLine> PassThrough { get; init; }
    }
}
