using System.IO;
using System.Windows;
using System.Windows.Input;
using GitCraft.Models;
using GitCraft.Services;
using Microsoft.Win32;

namespace GitCraft.Views;

public partial class CloneDialog : Window
{
    private readonly string _suggestedRoot;
    private bool _destinationEdited;
    private bool _updatingDestination;

    public CloneDialog(string? suggestedRoot = null)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _suggestedRoot = AppSettings.NormalizeOptionalPath(suggestedRoot) ?? GetSuggestedRoot();
        Loaded += OnLoaded;
        UpdateValidation();
    }

    /// <summary>The request built when the user confirms; null when cancelled.</summary>
    public CloneRequest? Request { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UrlBox.Focus();
        UrlBox.SelectAll();
    }

    private void UrlBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_destinationEdited)
        {
            UpdateSuggestedDestination();
        }

        UpdateValidation();
    }

    private void DestinationBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_updatingDestination)
        {
            _destinationEdited = true;
        }

        UpdateValidation();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a folder for the cloned repository",
            Multiselect = false
        };
        if (Directory.Exists(_suggestedRoot))
        {
            dialog.InitialDirectory = _suggestedRoot;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _destinationEdited = true;
        SetDestination(Path.Combine(dialog.FolderName, SuggestFolderName(UrlBox.Text)));
    }

    private void UpdateSuggestedDestination()
    {
        var url = UrlBox.Text?.Trim() ?? string.Empty;
        if (url.Length == 0)
        {
            return;
        }

        SetDestination(Path.Combine(_suggestedRoot, SuggestFolderName(url)));
    }

    private void SetDestination(string path)
    {
        _updatingDestination = true;
        try
        {
            DestinationBox.Text = path;
        }
        finally
        {
            _updatingDestination = false;
        }
    }

    private void UpdateValidation()
    {
        if (ValidationText is null || CloneButton is null) return;

        var url = UrlBox?.Text?.Trim() ?? string.Empty;
        var destination = DestinationBox?.Text?.Trim() ?? string.Empty;

        string? error = null;
        var valid = true;

        if (url.Length == 0)
        {
            error = "Enter the remote repository URL.";
            valid = false;
        }
        else if (destination.Length == 0)
        {
            error = "Choose where to clone the repository.";
            valid = false;
        }
        else
        {
            try
            {
                var fullPath = Path.GetFullPath(destination);
                if (File.Exists(fullPath))
                {
                    error = "That path is a file. Choose a folder.";
                    valid = false;
                }
                else if (Directory.Exists(fullPath) && HasEntries(fullPath))
                {
                    error = "That folder already exists and is not empty. Choose a new folder.";
                    valid = false;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException
                                           or NotSupportedException or PathTooLongException)
            {
                error = "That local folder is not valid.";
                valid = false;
            }
        }

        CloneButton.IsEnabled = valid;
        ValidationText.Text = error ?? string.Empty;
    }

    private static bool HasEntries(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            return true;
        }
    }

    private void Clone_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        var destination = DestinationBox.Text.Trim();
        if (url.Length == 0 || destination.Length == 0)
        {
            UpdateValidation();
            return;
        }

        try
        {
            destination = Path.GetFullPath(destination);
        }
        catch
        {
            UpdateValidation();
            return;
        }

        Request = new CloneRequest
        {
            Url = url,
            Destination = destination
        };

        DialogChrome.CloseWithResult(this, true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, false);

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

    private static string GetSuggestedRoot() => RepositoryFolderBrowser.SuggestRootFolder();

    private static string SuggestFolderName(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "repository";
        }

        var trimmed = url.Trim().TrimEnd('/', '\\');
        var query = trimmed.IndexOfAny(new[] { '?', '#' });
        if (query >= 0)
        {
            trimmed = trimmed[..query];
        }

        var slash = trimmed.LastIndexOfAny(new[] { '/', '\\', ':' });
        var name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;

        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '-');
        }

        name = name.Trim().Trim('.');
        return name.Length == 0 ? "repository" : name;
    }
}
