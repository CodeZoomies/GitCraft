using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using GitCraft.Services;

namespace GitCraft.Views;

/// <summary>What the user chose in the update dialog.</summary>
public enum UpdateDialogResult
{
    /// <summary>Closed, or "Later": ask again at the next check.</summary>
    Later,

    /// <summary>"Skip this version": don't offer this release again.</summary>
    Skip,

    /// <summary>The new version is installed and running; the app must shut down now.</summary>
    Installed
}

/// <summary>
/// Offers a newer release: version, release notes, and Update now / Later / Skip. "Update now"
/// downloads with progress (cancellable), verifies, swaps the exe and starts the new version.
/// <paramref name="confirmRestart"/> runs first and can cancel (for example to warn about an
/// unfinished commit message); <paramref name="beforeRelaunch"/> runs just before the swap.
/// </summary>
public partial class UpdateDialog : Window
{
    private readonly UpdateRelease _release;
    private readonly UpdateService _service;
    private readonly Func<bool>? _confirmRestart;
    private readonly Action? _beforeRelaunch;
    private CancellationTokenSource? _download;

    public UpdateDialog(
        UpdateRelease release,
        UpdateService service,
        Func<bool>? confirmRestart = null,
        Action? beforeRelaunch = null)
    {
        InitializeComponent();
        DialogChrome.Apply(this);

        _release = release;
        _service = service;
        _confirmRestart = confirmRestart;
        _beforeRelaunch = beforeRelaunch;

        TitleText.Text = $"GitCraft {release.DisplayVersion} is available";
        SummaryText.Text =
            $"You have version {UpdateService.CurrentVersionText}. Update now to download the new version "
            + "and restart GitCraft. Your open repositories reopen after the restart.";
        NotesText.Text = FormatNotes(release.Notes);

        Loaded += (_, _) => UpdateButton.Focus();
        Closing += (_, e) =>
        {
            // Closing mid-download cancels it (the partial download is removed).
            _download?.Cancel();
        };
    }

    public UpdateDialogResult Result { get; private set; } = UpdateDialogResult.Later;

    /// <summary>Turns GitHub's generated Markdown notes into readable plain text.</summary>
    internal static string FormatNotes(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "No release notes.";

        var builder = new StringBuilder();
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#'))
            {
                line = trimmed.TrimStart('#').Trim();
            }
            else if (trimmed.StartsWith("* ") || trimmed.StartsWith("- "))
            {
                line = "•  " + trimmed[2..];
            }

            line = line.Replace("**", string.Empty);
            builder.AppendLine(line);
        }

        return builder.ToString().Trim();
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_download is not null) return;

        var notWritable = UpdateService.CheckInstallFolderWritable();
        if (notWritable is not null)
        {
            ShowError(notWritable + " Download the new version from the release page instead.");
            return;
        }

        if (_confirmRestart is not null && !_confirmRestart()) return;

        _download = new CancellationTokenSource();
        SetDownloading(true);
        try
        {
            var progress = new Progress<double>(value =>
            {
                DownloadProgress.Value = value;
                ProgressText.Text = $"Downloading {_release.AssetName}… {value:P0}";
            });

            var extracted = await _service.DownloadAsync(_release, progress, _download.Token);

            ProgressText.Text = "Installing…";
            _beforeRelaunch?.Invoke();
            UpdateService.InstallAndRelaunch(extracted);

            Result = UpdateDialogResult.Installed;
            DialogChrome.CloseWithResult(this, true);
        }
        catch (OperationCanceledException)
        {
            SetDownloading(false);
        }
        catch (UpdateException ex)
        {
            SetDownloading(false);
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            SetDownloading(false);
            ShowError($"The update failed: {ex.Message}");
        }
        finally
        {
            _download?.Dispose();
            _download = null;
        }
    }

    private void SetDownloading(bool downloading)
    {
        ProgressPanel.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Value = 0;
        ProgressText.Text = $"Downloading {_release.AssetName}…";
        ErrorText.Visibility = Visibility.Collapsed;
        UpdateButton.IsEnabled = !downloading;
        SkipButton.IsEnabled = !downloading;
        LaterButton.Content = downloading ? "Cancel" : "Later";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        SkipButton.Visibility = Visibility.Collapsed;
        ReleasePageButton.Visibility = Visibility.Visible;
        UpdateButton.Content = "Try again";
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_download is not null)
        {
            _download.Cancel();
            return;
        }

        Result = UpdateDialogResult.Later;
        DialogChrome.CloseWithResult(this, false);
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_download is not null) return;
        Result = UpdateDialogResult.Skip;
        DialogChrome.CloseWithResult(this, false);
    }

    private void ReleasePage_Click(object sender, RoutedEventArgs e)
    {
        var url = string.IsNullOrWhiteSpace(_release.PageUrl) ? UpdateService.ReleasesPageUrl : _release.PageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No browser registered; nothing else to do.
        }
    }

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
        Later_Click(sender, e);
    }
}
