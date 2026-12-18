using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using GitCraft.Models;
using GitCraft.Themes;

namespace GitCraft.Controls;

/// <summary>
/// A <see cref="TextBlock"/> that renders intra-line diff segments. Unchanged runs keep the row's
/// normal look; changed runs get a slightly stronger background from the active theme.
/// </summary>
/// <remarks>
/// Content flows through <see cref="LineText"/> instead of <see cref="TextBlock.Text"/> so the
/// control can rebuild the inlines itself without fighting TextBlock's own Text/inlines sync.
/// </remarks>
public sealed class DiffTextBlock : TextBlock
{
    public static readonly DependencyProperty LineTextProperty = DependencyProperty.Register(
        nameof(LineText),
        typeof(string),
        typeof(DiffTextBlock),
        new FrameworkPropertyMetadata(
            string.Empty,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender,
            OnContentChanged));

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments),
        typeof(IReadOnlyList<DiffSegment>),
        typeof(DiffTextBlock),
        new FrameworkPropertyMetadata(null, OnContentChanged));

    public static readonly DependencyProperty LineKindProperty = DependencyProperty.Register(
        nameof(LineKind),
        typeof(DiffLineKind),
        typeof(DiffTextBlock),
        new FrameworkPropertyMetadata(DiffLineKind.Context, OnContentChanged));

    /// <summary>The plain line text, used when there are no highlight segments.</summary>
    public string LineText
    {
        get => (string)GetValue(LineTextProperty);
        set => SetValue(LineTextProperty, value);
    }

    /// <summary>Highlight runs for this line. Empty means the line has no intra-line emphasis.</summary>
    public IReadOnlyList<DiffSegment>? Segments
    {
        get => (IReadOnlyList<DiffSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    /// <summary>The diff line kind, used to pick the addition/deletion highlight brush.</summary>
    public DiffLineKind LineKind
    {
        get => (DiffLineKind)GetValue(LineKindProperty);
        set => SetValue(LineKindProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((DiffTextBlock)d).Rebuild();

    private void Rebuild()
    {
        Inlines.Clear();

        var segments = Segments;
        if (segments is null || segments.Count == 0)
        {
            var text = LineText;
            if (!string.IsNullOrEmpty(text))
            {
                Inlines.Add(new Run(text));
            }

            return;
        }

        var highlight = HighlightBrush(LineKind);
        foreach (var segment in segments)
        {
            var run = new Run(segment.Text);
            if (segment.Changed)
            {
                run.Background = highlight;
            }

            Inlines.Add(run);
        }
    }

    private static Brush HighlightBrush(DiffLineKind kind) => kind switch
    {
        DiffLineKind.Addition => ThemeManager.GetBrush("Brush.DiffAddHighlight"),
        DiffLineKind.Deletion => ThemeManager.GetBrush("Brush.DiffDeleteHighlight"),
        _ => Brushes.Transparent
    };

    protected override AutomationPeer OnCreateAutomationPeer() => new LineAutomationPeer(this);

    /// <summary>Exposes the line text to accessibility tools, which read more reliably than inlines.</summary>
    private sealed class LineAutomationPeer : TextBlockAutomationPeer
    {
        public LineAutomationPeer(DiffTextBlock owner)
            : base(owner)
        {
        }

        protected override string GetNameCore() => ((DiffTextBlock)Owner).LineText;
    }
}
