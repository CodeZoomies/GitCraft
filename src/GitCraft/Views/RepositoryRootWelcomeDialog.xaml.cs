using System.IO;
using System.Windows;
using System.Windows.Input;
using GitCraft.Models;
using GitCraft.Services;
using Microsoft.Win32;

namespace GitCraft.Views;

/// <summary>
/// First-run picker for the local repositories root folder, shown once at startup before the
/// main window is used. "Use this folder" creates the folder when needed and confirms it;
/// Skip (or Esc) closes with <see cref="Window.DialogResult"/> false so the caller can record
/// that the question was asked without storing a root.
/// </summary>
public partial class RepositoryRootWelcomeDialog : Window
{
    public RepositoryRootWelcomeDialog(string? suggestedRoot = null)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        RootBox.Text = AppSettings.NormalizeOptionalPath(suggestedRoot)
            ?? RepositoryFolderBrowser.SuggestRootFolder();

        Loaded += (_, _) =>
        {
            RootBox.Focus();
            RootBox.SelectAll();
        };

        UpdateValidation();
    }

    /// <summary>The root folder confirmed by the user; null when skipped.</summary>
    public string? SelectedRoot { get; private set; }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose your repositories root folder",
            Multiselect = false
        };

        var current = RootBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(this) == true)
        {
            RootBox.Text = dialog.FolderName;
        }
    }

    private void RootBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => UpdateValidation();

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetFolder(out var folder))
        {
            UpdateValidation();
            return;
        }

        try
        {
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or PathTooLongException)
        {
            ValidationText.Text = $"Could not create that folder: {ex.Message}";
            return;
        }

        SelectedRoot = folder;
        DialogChrome.CloseWithResult(this, true);
    }

    private bool TryGetFolder(out string folder)
    {
        folder = string.Empty;
        var text = RootBox?.Text?.Trim() ?? string.Empty;
        if (text.Length == 0) return false;
        if (!Path.IsPathRooted(text) || text.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;

        try
        {
            folder = RepositoryFolderBrowser.NormalizeFolder(text);
            return folder.Length > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void UpdateValidation()
    {
        if (ValidationText is null || ContinueButton is null) return;

        var text = RootBox?.Text?.Trim() ?? string.Empty;
        string? error = null;

        if (text.Length == 0)
        {
            error = "Choose the folder that contains your repositories.";
        }
        else if (!TryGetFolder(out var folder))
        {
            error = "That folder path is not valid.";
        }
        else if (File.Exists(folder))
        {
            error = "That path is a file. Choose a folder.";
        }

        ValidationText.Text = error ?? string.Empty;
        ContinueButton.IsEnabled = error is null;
    }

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
            // DragMove can throw when the mouse button is released early.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogChrome.CloseWithResult(this, false);
    }
}
