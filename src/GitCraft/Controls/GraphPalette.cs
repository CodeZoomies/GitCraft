using System.Windows.Media;

namespace GitCraft.Controls;

/// <summary>
/// The swimlane palette shared by the History graph and the branch labels, so a lane and the
/// refs drawn on it always use the same colour. The palette follows the active theme: brushes are
/// kept alive and recoloured in place so existing bindings update, while the pens are rebuilt by
/// <see cref="SetPalette"/> and custom-drawn surfaces listen to <see cref="Changed"/>.
/// </summary>
public static class GraphPalette
{
    private static readonly Color[] DefaultColors =
    {
        Color.FromRgb(0x8B, 0x5C, 0xF6),
        Color.FromRgb(0x38, 0xBD, 0xF8),
        Color.FromRgb(0x34, 0xD3, 0x99),
        Color.FromRgb(0xFB, 0xBF, 0x24),
        Color.FromRgb(0xF4, 0x72, 0xB6),
        Color.FromRgb(0x22, 0xD3, 0xEE),
        Color.FromRgb(0xFB, 0x92, 0x3C),
        Color.FromRgb(0xA3, 0xE6, 0x35),
        Color.FromRgb(0xE8, 0x79, 0xF9),
        Color.FromRgb(0x60, 0xA5, 0xFA)
    };

    private static readonly Color[] Palette = (Color[])DefaultColors.Clone();
    private static readonly SolidColorBrush[] SolidBrushes = new SolidColorBrush[DefaultColors.Length];
    private static readonly SolidColorBrush[] SoftBrushes = new SolidColorBrush[DefaultColors.Length];
    private static readonly Pen[] Pens = new Pen[DefaultColors.Length];
    private static readonly SolidColorBrush MergeHoleBrush = new(Color.FromArgb(0xE6, 0x0E, 0x10, 0x14));

    static GraphPalette()
    {
        for (var i = 0; i < DefaultColors.Length; i++)
        {
            SolidBrushes[i] = new SolidColorBrush(DefaultColors[i]);
            SoftBrushes[i] = CreateSoftBrush(DefaultColors[i]);
            Pens[i] = CreatePen(SolidBrushes[i]);
        }
    }

    /// <summary>Raised after the palette has been recoloured so custom drawing can repaint.</summary>
    public static event EventHandler? Changed;

    /// <summary>Fully saturated lane colour, used for dots, lines and label text.</summary>
    public static SolidColorBrush Brush(int index) => SolidBrushes[Normalize(index)];

    /// <summary>Low-alpha lane colour, used as a label background.</summary>
    public static SolidColorBrush SoftBrush(int index) => SoftBrushes[Normalize(index)];

    public static Pen Pen(int index) => Pens[Normalize(index)];

    /// <summary>Brush matching the surface behind the graph, used for hollow merge dots.</summary>
    public static SolidColorBrush MergeHole => MergeHoleBrush;

    /// <summary>
    /// Recolours every lane in place. Passing fewer than ten colours cycles them; extra colours are
    /// ignored so the number of cached brushes (and surviving bindings) never changes.
    /// </summary>
    public static void SetPalette(IReadOnlyList<Color> colors, Color mergeHole)
    {
        if (colors is null || colors.Count == 0) return;

        for (var i = 0; i < Palette.Length; i++)
        {
            var color = colors[i % colors.Count];
            Palette[i] = color;
            SolidBrushes[i].Color = color;
            SoftBrushes[i].Color = Color.FromArgb(0x2E, color.R, color.G, color.B);
            Pens[i].Brush = SolidBrushes[i];
        }

        MergeHoleBrush.Color = Color.FromArgb(0xE6, mergeHole.R, mergeHole.G, mergeHole.B);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static int Normalize(int index)
    {
        var length = Palette.Length;
        return ((index % length) + length) % length;
    }

    private static SolidColorBrush CreateSoftBrush(Color color)
        => new(Color.FromArgb(0x2E, color.R, color.G, color.B));

    private static Pen CreatePen(Brush brush)
        => new(brush, 2.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
}
