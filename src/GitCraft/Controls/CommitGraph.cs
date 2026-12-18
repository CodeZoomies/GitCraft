using System.Windows;
using System.Windows.Media;
using GitCraft.Models;

namespace GitCraft.Controls;

/// <summary>
/// Draws one row of the History commit graph: pass-through lanes, edges into/out of the commit dot,
/// and the dot itself. Data comes from <see cref="CommitGraphLayout"/> via <see cref="CommitInfo.Graph"/>.
/// </summary>
public sealed class CommitGraph : FrameworkElement
{
    private bool _paletteHooked;

    public CommitGraph()
    {
        Loaded += (_, _) =>
        {
            if (_paletteHooked) return;
            GraphPalette.Changed += OnPaletteChanged;
            _paletteHooked = true;
        };
        Unloaded += (_, _) =>
        {
            if (!_paletteHooked) return;
            GraphPalette.Changed -= OnPaletteChanged;
            _paletteHooked = false;
        };
    }

    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(
        nameof(Row),
        typeof(CommitGraphRow),
        typeof(CommitGraph),
        new FrameworkPropertyMetadata(
            CommitGraphRow.Empty,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public CommitGraphRow Row
    {
        get => (CommitGraphRow)GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var lanes = Math.Max(1, Row?.LaneCount ?? 1);
        var width = Math.Clamp(16 + lanes * 12.0, 34.0, 140.0);
        return new Size(width, 0);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var row = Row;
        if (row is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var lanes = Math.Max(1, row.LaneCount);
        const double padding = 5.0;
        var spacing = Math.Max(3.0, (ActualWidth - (padding * 2)) / lanes);

        double X(int lane) => padding + ((lane + 0.5) * spacing);

        var dotY = Math.Min(15.0, ActualHeight / 2);
        var dotX = X(row.Lane);

        foreach (var line in row.PassThrough)
        {
            DrawSegment(dc, X(line.Lane), 0, X(line.Lane), ActualHeight, line.ColorIndex);
        }

        foreach (var line in row.Incoming)
        {
            DrawSegment(dc, X(line.Lane), 0, dotX, dotY, line.ColorIndex);
        }

        foreach (var line in row.Outgoing)
        {
            DrawSegment(dc, dotX, dotY, X(line.Lane), ActualHeight, line.ColorIndex);
        }

        var radius = row.IsMerge ? 5.0 : 3.6;
        var center = new Point(dotX, dotY);
        dc.DrawEllipse(GraphPalette.Brush(row.ColorIndex), null, center, radius, radius);

        if (row.IsMerge)
        {
            // Hollow center makes merge commits read differently from ordinary commits.
            dc.DrawEllipse(GraphPalette.MergeHole, null, center, radius - 2.2, radius - 2.2);
        }
    }

    private void OnPaletteChanged(object? sender, EventArgs e) => InvalidateVisual();

    private static void DrawSegment(
        DrawingContext dc,
        double x1,
        double y1,
        double x2,
        double y2,
        int colorIndex)
    {
        var pen = GraphPalette.Pen(colorIndex);
        if (Math.Abs(x1 - x2) < 0.4)
        {
            dc.DrawLine(pen, new Point(x1, y1), new Point(x2, y2));
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var midY = (y1 + y2) / 2;
            ctx.BeginFigure(new Point(x1, y1), isFilled: false, isClosed: false);
            ctx.BezierTo(
                new Point(x1, midY),
                new Point(x2, midY),
                new Point(x2, y2),
                isStroked: true,
                isSmoothJoin: false);
        }

        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }
}
