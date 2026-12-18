using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using GitCraft.Controls;
using GitCraft.Models;
using GitCraft.Themes;

namespace GitCraft.ViewModels;

/// <summary>Resolves brushes from the application theme without hard-coding colours in the UI.</summary>
internal static class ThemeBrush
{
    public static Brush Get(string key) => ThemeManager.GetBrush(key);
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

/// <summary>Inverse boolean binding (used by the List/Tree segmented toggles).</summary>
public sealed class BoolInvertConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;
}

public sealed class IntervalSecondsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int seconds || seconds <= 0) return string.Empty;

        if (seconds >= 60 && seconds % 60 == 0)
        {
            var minutes = seconds / 60;
            return $"{minutes} {(minutes == 1 ? "minute" : "minutes")}";
        }

        return $"{seconds} seconds";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Maps the diff word-wrap toggle to <see cref="TextWrapping"/> (on = Wrap, off = NoWrap).</summary>
public sealed class BoolToTextWrappingConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? TextWrapping.Wrap : TextWrapping.NoWrap;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is TextWrapping.Wrap;
}

/// <summary>
/// Maps the diff word-wrap toggle to horizontal scrolling (on = Disabled, because wrapped lines
/// never need it; off = Auto). Keeps the fixed line-number columns put in both modes.
/// </summary>
public sealed class BoolToHorizontalScrollBarVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is ScrollBarVisibility.Disabled;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility.Collapsed;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is null ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class InverseNullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Visible when a numeric value is greater than zero. Pass "inverse" to flip.</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = 0;
        try
        {
            if (value is not null) count = System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            count = 0;
        }

        var inverse = string.Equals(parameter as string, "inverse", StringComparison.OrdinalIgnoreCase);
        var visible = inverse ? count <= 0 : count > 0;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Visible when the string is null or whitespace. Pass "inverse" for non-empty.</summary>
public sealed class StringEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var empty = string.IsNullOrWhiteSpace(value as string);
        var inverse = string.Equals(parameter as string, "inverse", StringComparison.OrdinalIgnoreCase);
        var visible = inverse ? !empty : empty;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Maps a working-tree change kind to a status chip foreground brush.</summary>
public sealed class ChangeKindToForegroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = value is ChangeKind changeKind ? changeKind : ChangeKind.Unknown;
        return kind switch
        {
            ChangeKind.Added or ChangeKind.Untracked => ThemeBrush.Get("Brush.Success"),
            ChangeKind.Deleted or ChangeKind.Conflicted => ThemeBrush.Get("Brush.Danger"),
            ChangeKind.Modified or ChangeKind.TypeChanged => ThemeBrush.Get("Brush.Warning"),
            ChangeKind.Renamed or ChangeKind.Copied => ThemeBrush.Get("Brush.Accent"),
            _ => ThemeBrush.Get("Brush.TextSecondary")
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Maps a working-tree change kind to a status chip background brush.</summary>
public sealed class ChangeKindToBackgroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = value is ChangeKind changeKind ? changeKind : ChangeKind.Unknown;
        return kind switch
        {
            ChangeKind.Added or ChangeKind.Untracked => ThemeBrush.Get("Brush.SuccessSoft"),
            ChangeKind.Deleted or ChangeKind.Conflicted => ThemeBrush.Get("Brush.DangerSoft"),
            ChangeKind.Modified or ChangeKind.TypeChanged => ThemeBrush.Get("Brush.WarningSoft"),
            ChangeKind.Renamed or ChangeKind.Copied => ThemeBrush.Get("Brush.AccentSoft"),
            _ => ThemeBrush.Get("Brush.SurfaceRaised")
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Row background for a parsed diff line.</summary>
public sealed class DiffBackgroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = value is DiffLineKind lineKind ? lineKind : DiffLineKind.Context;
        return kind switch
        {
            DiffLineKind.Addition => ThemeBrush.Get("Brush.DiffAddBackground"),
            DiffLineKind.Deletion => ThemeBrush.Get("Brush.DiffDeleteBackground"),
            DiffLineKind.HunkHeader => ThemeBrush.Get("Brush.DiffHunkBackground"),
            DiffLineKind.FileHeader => ThemeBrush.Get("Brush.DiffFileHeaderBackground"),
            _ => Brushes.Transparent
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Row foreground for a parsed diff line.</summary>
public sealed class DiffForegroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = value is DiffLineKind lineKind ? lineKind : DiffLineKind.Context;
        return kind switch
        {
            DiffLineKind.Addition => ThemeBrush.Get("Brush.DiffAddText"),
            DiffLineKind.Deletion => ThemeBrush.Get("Brush.DiffDeleteText"),
            DiffLineKind.HunkHeader => ThemeBrush.Get("Brush.DiffHunkText"),
            DiffLineKind.FileHeader => ThemeBrush.Get("Brush.Accent"),
            DiffLineKind.Meta => ThemeBrush.Get("Brush.DiffMetaText"),
            DiffLineKind.NoNewline => ThemeBrush.Get("Brush.TextMuted"),
            _ => ThemeBrush.Get("Brush.TextPrimary")
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>File name (last path segment) for a full path.</summary>
public sealed class PathFileNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var path = value as string;
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            var trimmed = path.TrimEnd('\\', '/');
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? trimmed : name;
        }
        catch
        {
            return path;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Turns git decoration text ("HEAD -> main", "tag: v1") into a compact badge label.</summary>
public sealed class RefLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string;
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        text = text.Trim();
        if (text.StartsWith("tag: ", StringComparison.OrdinalIgnoreCase)) text = text[5..];
        if (text.StartsWith("HEAD -> ", StringComparison.Ordinal)) text = text[8..];
        return text;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Maps a swimlane colour index to the shared graph palette (soft or solid).</summary>
public sealed class GraphLaneBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int index) return Brushes.Transparent;

        return string.Equals(parameter as string, "soft", StringComparison.OrdinalIgnoreCase)
            ? GraphPalette.SoftBrush(index)
            : GraphPalette.Brush(index);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>
/// Builds a <see cref="CommitResetRequest"/> for the Reset submenu. The binding value is the
/// commit row; the converter parameter is the reset mode ("soft", "mixed" or "hard").
/// </summary>
public sealed class CommitResetRequestConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not CommitInfo commit) return Binding.DoNothing;
        if (!Enum.TryParse<ResetMode>(parameter as string, ignoreCase: true, out var mode))
        {
            return Binding.DoNothing;
        }

        return new CommitResetRequest(commit, mode);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Sums integer bindings (used for the Changes tab count).</summary>
public sealed class SumCountConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var total = 0;
        foreach (var value in values)
        {
            try
            {
                if (value is not null) total += System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch
            {
                // Ignore values that are not numeric.
            }
        }

        return total;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Compact ahead/behind text for a branch row. Only the current branch shows counts and
/// only when it is actually ahead or behind. Values: IsCurrent, Ahead, Behind.
/// </summary>
public sealed class BranchSyncConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var isCurrent = values.Length > 0 && values[0] is true;
        if (!isCurrent) return string.Empty;

        var ahead = ToInt(values.Length > 1 ? values[1] : null);
        var behind = ToInt(values.Length > 2 ? values[2] : null);
        if (ahead <= 0 && behind <= 0) return string.Empty;

        var parts = new List<string>(2);
        if (ahead > 0) parts.Add($"↑{ahead}");
        if (behind > 0) parts.Add($"↓{behind}");
        return string.Join(" ", parts);
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static int ToInt(object? value)
    {
        try
        {
            return value is null ? 0 : System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }
}
