using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Input;
using GitCraft.Themes;

namespace GitCraft.Views;

/// <summary>
/// First-run theme picker, shown once before the main window is used. Selecting a card previews
/// the palette across the whole app immediately; Continue confirms it, while Skip (or Esc) closes
/// with <see cref="Window.DialogResult"/> false so the caller can keep the default theme.
/// </summary>
public partial class ThemeWelcomeDialog : Window
{
    public ThemeWelcomeDialog(ThemeDefinition? initialTheme)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;

        ThemeList.ItemsSource = ThemeManager.Themes;
        SelectedTheme = initialTheme ?? ThemeManager.Default;
        ThemeList.SelectedItem = SelectedTheme;

        Loaded += (_, _) => ThemeList.Focus();
    }

    /// <summary>The palette currently previewed/confirmed in the picker.</summary>
    public ThemeDefinition? SelectedTheme { get; private set; }

    // Live preview: recolour the app (and this dialog's native chrome) as the selection moves.
    private void OnThemeChanged(object? sender, EventArgs e) => DialogChrome.Refresh(this);

    private void ThemeList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The list never scrolls itself; hand the wheel to the surrounding ScrollViewer.
        if (e.Handled || sender is not UIElement element) return;
        if (VisualTreeHelper.GetParent(element) is not UIElement parent) return;
        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        });
    }

    private void ThemeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeList.SelectedItem is not ThemeDefinition theme) return;

        SelectedTheme = theme;
        ThemeManager.Apply(theme);
    }

    private void ThemeList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedTheme is not null) DialogChrome.CloseWithResult(this, true);
    }

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, true);

    private void Skip_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, false);

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try
        {
            DragMove();
        }
        catch
        {
            // Ignore early mouse release.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogChrome.CloseWithResult(this, false);
    }
}
