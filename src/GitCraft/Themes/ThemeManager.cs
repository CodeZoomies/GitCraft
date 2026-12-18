using System.Collections;
using System.Windows;
using System.Windows.Media;
using GitCraft.Controls;

namespace GitCraft.Themes;

/// <summary>
/// A selectable application palette. The colours themselves live in the matching
/// <c>Themes/Theme.*.xaml</c> dictionary; this type adds the metadata shown in Settings and a
/// lazily-loaded preview used by the theme picker.
/// </summary>
public sealed class ThemeDefinition
{
    private bool _previewLoaded;
    private Brush _previewBackground = Brushes.Transparent;
    private Brush _previewSurface = Brushes.Transparent;
    private Brush _previewAccent = Brushes.Transparent;
    private Brush _previewText = Brushes.Transparent;
    private Brush _previewGradient = Brushes.Transparent;
    private Brush _previewLane0 = Brushes.Transparent;
    private Brush _previewLane1 = Brushes.Transparent;
    private Brush _previewLane2 = Brushes.Transparent;

    internal ThemeDefinition(string id, string name, string description, bool isDark, string resourcePath)
    {
        Id = id;
        Name = name;
        Description = description;
        IsDark = isDark;
        ResourcePath = resourcePath;
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    /// <summary>True for dark palettes. Drives the native window title-bar chrome.</summary>
    public bool IsDark { get; }

    /// <summary>"Dark" or "Light" — shown next to the name in the first-run theme picker.</summary>
    public string KindLabel => IsDark ? "Dark" : "Light";

    internal string ResourcePath { get; }

    public Brush PreviewBackground => Preview(ref _previewBackground);

    public Brush PreviewSurface => Preview(ref _previewSurface);

    public Brush PreviewAccent => Preview(ref _previewAccent);

    public Brush PreviewText => Preview(ref _previewText);

    public Brush PreviewGradient => Preview(ref _previewGradient);

    public Brush PreviewLane0 => Preview(ref _previewLane0);

    public Brush PreviewLane1 => Preview(ref _previewLane1);

    public Brush PreviewLane2 => Preview(ref _previewLane2);

    private Brush Preview(ref Brush brush)
    {
        LoadPreview();
        return brush;
    }

    public override string ToString() => Name;

    private bool LoadPreview()
    {
        if (_previewLoaded) return true;
        _previewLoaded = true;

        try
        {
            var dictionary = ThemeManager.LoadDictionary(ResourcePath);
            if (dictionary is null) return false;

            _previewBackground = CloneBrush(dictionary["Brush.Background"]) ?? _previewBackground;
            _previewSurface = CloneBrush(dictionary["Brush.Surface"]) ?? _previewSurface;
            _previewAccent = CloneBrush(dictionary["Brush.Accent"]) ?? _previewAccent;
            _previewText = CloneBrush(dictionary["Brush.TextPrimary"]) ?? _previewText;
            _previewGradient = CloneBrush(dictionary["Brush.AccentGradient"]) ?? _previewGradient;
            _previewLane0 = CloneColorBrush(dictionary["Graph.Lane.0"]) ?? _previewLane0;
            _previewLane1 = CloneColorBrush(dictionary["Graph.Lane.1"]) ?? _previewLane1;
            _previewLane2 = CloneColorBrush(dictionary["Graph.Lane.2"]) ?? _previewLane2;
            return true;
        }
        catch
        {
            // A broken theme file must never stop the settings panel from opening.
            return false;
        }
    }

    private static Brush? CloneBrush(object? resource)
    {
        if (resource is not Brush brush) return null;
        var clone = brush.Clone();
        if (clone.CanFreeze) clone.Freeze();
        return clone;
    }

    private static Brush? CloneColorBrush(object? resource)
    {
        if (resource is not Color color) return null;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Applies and tracks the active <see cref="ThemeDefinition"/>. Palette values are published into
/// <see cref="Application.Resources"/> for <c>DynamicResource</c> consumers, while converters read
/// mutable brushes from an internal cache and the History graph is recoloured through
/// <see cref="GraphPalette"/>, so a switch updates bound visuals without rebuilding views.
/// </summary>
public static class ThemeManager
{
    public const string DefaultThemeId = "kraken";

    // Dark and light palettes alternate so the picker offers an even mix of both.
    private static readonly ThemeDefinition[] Catalog =
    {
        new("kraken", "Kraken", "Graphite surfaces with a teal accent and a vivid graph.", true, "Themes/Theme.Kraken.xaml"),
        new("midnight", "Midnight", "Near-black surfaces with a violet accent.", true, "Themes/Theme.Midnight.xaml"),
        new("daylight", "Daylight", "A bright, paper-calm workspace with a violet accent.", false, "Themes/Theme.Daylight.xaml"),
        new("aurora", "Aurora", "Deep forest night lit by teal and mint.", true, "Themes/Theme.Aurora.xaml"),
        new("porcelain", "Porcelain", "Clean cool white with a trusted blue accent.", false, "Themes/Theme.Porcelain.xaml"),
        new("ember", "Ember", "Warm charcoal and ember light for late sessions.", true, "Themes/Theme.Ember.xaml"),
        new("sandstone", "Sandstone", "Warm cream surfaces with deep amber.", false, "Themes/Theme.Sandstone.xaml"),
        new("glacier", "Glacier", "Cool slate blue with icy cyan highlights.", true, "Themes/Theme.Glacier.xaml"),
        new("sage", "Sage", "Soft green-tinted white with calm emerald.", false, "Themes/Theme.Sage.xaml"),
        new("rosewood", "Rosewood", "Deep plum charcoal lit by rose and violet.", true, "Themes/Theme.Rosewood.xaml"),
        new("blossom", "Blossom", "Soft pink-white surfaces with a rose accent.", false, "Themes/Theme.Blossom.xaml")
    };

    // Brushes handed to value converters. WPF freezes Freezables stored in a ResourceDictionary, so
    // converters read mutable clones kept here; a theme switch recolours them in place, which updates
    // every row/chip that is already bound without re-running the converters.
    private static readonly Dictionary<string, Brush> ConverterBrushes = new(StringComparer.Ordinal);

    public static IReadOnlyList<ThemeDefinition> Themes => Catalog;

    public static ThemeDefinition Default => Catalog[0];

    public static ThemeDefinition Current { get; private set; } = Catalog[0];

    /// <summary>Raised after a palette has been applied, so custom-drawn surfaces can repaint.</summary>
    public static event EventHandler? ThemeChanged;

    public static ThemeDefinition Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Default;

        foreach (var theme in Catalog)
        {
            if (string.Equals(theme.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return theme;
            }
        }

        return Default;
    }

    /// <summary>Applies the theme with the given id, falling back to the default palette.</summary>
    public static ThemeDefinition Apply(string? id) => Apply(Find(id));

    public static ThemeDefinition Apply(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        if (!IsCurrentPalette(theme))
        {
            ApplyResources(theme);
        }

        Current = theme;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
        return theme;
    }

    private static bool IsCurrentPalette(ThemeDefinition theme)
        => ReferenceEquals(Current, theme) && Application.Current is not null && _applied;

    private static bool _applied;

    private static void ApplyResources(ThemeDefinition theme)
    {
        var app = Application.Current;
        if (app is null) return;

        var incoming = LoadDictionary(theme.ResourcePath);
        if (incoming is null) return;

        var resources = app.Resources;

        foreach (DictionaryEntry entry in incoming)
        {
            if (entry.Key is not string key || entry.Value is null) continue;

            var value = entry.Value;

            // Colours (graph lanes, Color.Shadow) are value types, so always take the new value.
            if (value is Color color)
            {
                resources[key] = color;
                continue;
            }

            if (value is not Brush brush)
            {
                resources[key] = value;
                continue;
            }

            UpdateConverterBrush(key, brush);

            var live = app.TryFindResource(key);
            if (TryCopyBrush(live, brush)) continue;

            // The dictionary brush is frozen: publish the new palette value so DynamicResource
            // consumers refresh. Converter consumers use the mutable cache updated above.
            resources[key] = brush;
        }

        UpdateGraphPalette(incoming);
        _applied = true;
    }

    /// <summary>
    /// Returns a mutable palette brush for converters. Converters run once per bound item, so they must
    /// receive a brush that stays alive and is recoloured on later theme switches.
    /// </summary>
    internal static Brush GetBrush(string key)
    {
        if (ConverterBrushes.TryGetValue(key, out var brush)) return brush;

        try
        {
            if (Application.Current?.TryFindResource(key) is Brush resource)
            {
                var clone = resource.Clone();
                ConverterBrushes[key] = clone;
                return clone;
            }
        }
        catch
        {
            // Resource lookup is best effort.
        }

        return Brushes.Transparent;
    }

    private static void UpdateConverterBrush(string key, Brush source)
    {
        if (ConverterBrushes.TryGetValue(key, out var live) && TryCopyBrush(live, source)) return;
        ConverterBrushes[key] = source.Clone();
    }

    /// <summary>Copies a palette brush into the live brush instance, keeping existing bindings alive.</summary>
    private static bool TryCopyBrush(object? live, Brush source)
    {
        try
        {
            switch (live)
            {
                case SolidColorBrush current when source is SolidColorBrush updated:
                    if (current.IsFrozen) return false;
                    current.Color = updated.Color;
                    current.Opacity = updated.Opacity;
                    return true;

                case LinearGradientBrush current when source is LinearGradientBrush updated:
                    if (current.IsFrozen) return false;
                    if (current.GradientStops.Count != updated.GradientStops.Count) return false;

                    current.StartPoint = updated.StartPoint;
                    current.EndPoint = updated.EndPoint;
                    current.MappingMode = updated.MappingMode;
                    current.SpreadMethod = updated.SpreadMethod;
                    current.Opacity = updated.Opacity;
                    for (var i = 0; i < current.GradientStops.Count; i++)
                    {
                        current.GradientStops[i].Color = updated.GradientStops[i].Color;
                        current.GradientStops[i].Offset = updated.GradientStops[i].Offset;
                    }

                    return true;

                default:
                    return Equals(live, source);
            }
        }
        catch
        {
            return false;
        }
    }

    private static void UpdateGraphPalette(ResourceDictionary dictionary)
    {
        var lanes = new List<Color>(10);
        for (var i = 0; i < 10; i++)
        {
            if (dictionary[$"Graph.Lane.{i}"] is Color color)
            {
                lanes.Add(color);
            }
        }

        if (lanes.Count == 0) return;

        var mergeHole = dictionary["Brush.Background"] is SolidColorBrush background
            ? background.Color
            : Colors.Black;

        GraphPalette.SetPalette(lanes, mergeHole);
    }

    internal static ResourceDictionary? LoadDictionary(string resourcePath)
    {
        try
        {
            return new ResourceDictionary { Source = ResolveResourceUri(resourcePath) };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Builds an absolute pack URI for a theme file. Absolute URIs keep theme loading independent
    /// of which assembly happens to be the entry assembly (designers, tests, hosted builds).
    /// </summary>
    private static Uri ResolveResourceUri(string resourcePath)
    {
        var assemblyName = typeof(ThemeManager).Assembly.GetName().Name;
        return new Uri(
            $"pack://application:,,,/{assemblyName};component/{resourcePath}",
            UriKind.Absolute);
    }
}
