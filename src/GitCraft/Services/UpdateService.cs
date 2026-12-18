using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace GitCraft.Services;

/// <summary>
/// Checks GitHub for a newer GitCraft release, downloads its zip and swaps the running exe.
///
/// The download is made by this process (not a browser) and extracted in code, so the new
/// files never get the Mark of the Web and SmartScreen does not prompt; the unblock scripts are
/// not needed for in-app updates. A running exe cannot be overwritten on Windows but it can be
/// renamed, so the swap is: rename GitCraft.exe to GitCraft.exe.old, move the new exe in, start
/// it and exit. The new process deletes the .old file (see <see cref="CleanUpAfterUpdate"/>).
/// </summary>
public sealed class UpdateService
{
    public const string Repository = "CodeZoomies/GitCraft";
    public const string ReleasesPageUrl = "https://github.com/" + Repository + "/releases/latest";
    public const string UpdatedFromArgument = "--updated-from";

    private const string LatestReleaseApiUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string ExeName = "GitCraft.exe";
    private const string OldSuffix = ".old";
    private const string StagingFolderName = ".update";

    /// <summary>The version of the running app (three parts, from the assembly version).</summary>
    public static Version CurrentVersion { get; } = UpdateReleaseParser.Normalize(
        typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));

    // Created on first use: static initializers run in file order, and the client's
    // User-Agent needs CurrentVersion, so it must never be built before CurrentVersion is set.
    private static readonly Lazy<HttpClient> LazyHttp = new(CreateHttpClient);

    private static HttpClient Http => LazyHttp.Value;

    public static string CurrentVersionText => UpdateReleaseParser.Format(CurrentVersion);

    /// <summary>
    /// The running exe when it can update itself: a published single-file GitCraft.exe.
    /// Development builds (bin\, dotnet run) return null so they never try to replace themselves.
    /// </summary>
    public static string? UpdatableExecutablePath
    {
        get
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return null;
            if (!string.Equals(Path.GetFileName(exe), ExeName, StringComparison.OrdinalIgnoreCase)) return null;

            // Single-file publishing leaves the assembly location empty.
            return string.IsNullOrEmpty(typeof(UpdateService).Assembly.Location) ? exe : null;
        }
    }

    public static bool IsSupported => UpdatableExecutablePath is not null
                                      && UpdateReleaseParser.RuntimeIdentifierFor(RuntimeInformation.ProcessArchitecture) is not null;

    /// <summary>
    /// Asks GitHub for the latest release. Returns it when it is newer than the running version
    /// and has a zip for this machine, and null when there is nothing newer (or no release at
    /// all). Throws <see cref="UpdateException"/> when GitHub could not be asked: offline, a
    /// timeout, rate limited (403/429) or a server error, so a failed check is never reported
    /// as "up to date".
    /// </summary>
    public async Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var runtime = UpdateReleaseParser.RuntimeIdentifierFor(RuntimeInformation.ProcessArchitecture);
        if (runtime is null) return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null; // no release published yet
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new UpdateException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return UpdateReleaseParser.ParseLatest(json, CurrentVersion, runtime);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Offline, DNS, TLS, or the client's timeout (a cancellation nobody asked for).
            throw new UpdateException($"GitHub could not be reached: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns null when the folder holding GitCraft.exe can be written to (the swap needs it),
    /// otherwise a short reason. A copy under Program Files, for example, cannot update itself
    /// without admin rights.
    /// </summary>
    public static string? CheckInstallFolderWritable()
    {
        var exe = UpdatableExecutablePath;
        if (exe is null) return "This build of GitCraft cannot update itself.";

        var folder = Path.GetDirectoryName(exe)!;
        var probe = Path.Combine(folder, $".gitcraft-write-test-{Environment.ProcessId}");
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return null;
        }
        catch
        {
            return $"GitCraft can't write to its folder ({folder}).";
        }
    }

    /// <summary>
    /// Downloads the release zip next to the exe, checks its SHA-256 against the digest GitHub
    /// publishes, and extracts it into a staging folder. Returns the staging folder. Throws
    /// <see cref="UpdateException"/> with a user-facing message on failure.
    /// </summary>
    public async Task<string> DownloadAsync(
        UpdateRelease release,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var exe = UpdatableExecutablePath ?? throw new UpdateException("This build of GitCraft cannot update itself.");
        if (release.Sha256 is null)
        {
            throw new UpdateException("GitHub did not publish a checksum for this download, so it can't be verified.");
        }

        var staging = Path.Combine(Path.GetDirectoryName(exe)!, StagingFolderName);
        TryDeleteDirectory(staging);
        Directory.CreateDirectory(staging);
        TryHide(staging);

        var zipPath = Path.Combine(staging, release.AssetName);
        try
        {
            using (var response = await Http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new UpdateException($"The download failed ({(int)response.StatusCode} {response.ReasonPhrase}).");
                }

                var total = response.Content.Headers.ContentLength ?? (release.Size > 0 ? release.Size : (long?)null);
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var target = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;
                    if (total is > 0) progress?.Report(Math.Min(1.0, (double)received / total.Value));
                }
            }

            var actual = await ComputeSha256Async(zipPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateException("The downloaded file doesn't match GitHub's checksum. Try again later.");
            }

            var extracted = Path.Combine(staging, "files");
            ZipFile.ExtractToDirectory(zipPath, extracted);
            if (!File.Exists(Path.Combine(extracted, ExeName)))
            {
                throw new UpdateException($"The download doesn't contain {ExeName}.");
            }

            File.Delete(zipPath);
            return extracted;
        }
        catch (UpdateException)
        {
            TryDeleteDirectory(staging);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(staging);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(staging);
            throw new UpdateException($"The download failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Replaces the files next to the running exe with the extracted release and starts the new
    /// exe. The caller shuts the app down afterwards. Every replaced file is renamed to
    /// <c>*.old</c> first; on failure they are all put back. Throws <see cref="UpdateException"/>.
    /// </summary>
    public static void InstallAndRelaunch(string extractedFolder)
    {
        var exe = UpdatableExecutablePath ?? throw new UpdateException("This build of GitCraft cannot update itself.");
        var folder = Path.GetDirectoryName(exe)!;

        // Leftovers from an earlier update that could not be deleted yet would block the renames.
        DeleteOldFiles(folder);

        var moved = new List<(string Target, string? Backup)>();
        try
        {
            foreach (var source in Directory.EnumerateFiles(extractedFolder, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(extractedFolder, source);
                var target = Path.Combine(folder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                string? backup = null;
                if (File.Exists(target))
                {
                    backup = target + OldSuffix;
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Move(target, backup);
                }

                moved.Add((target, backup));
                File.Move(source, target);
            }

            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = folder
            };
            start.ArgumentList.Add(UpdatedFromArgument);
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (Process.Start(start) is null) throw new UpdateException("The new version could not be started.");
        }
        catch (Exception ex)
        {
            Rollback(moved);
            throw ex as UpdateException ?? new UpdateException($"The update could not be installed: {ex.Message}");
        }

        // The files were moved out, so the staging folder is empty: remove it now rather than
        // leave it to the new version's cleanup (an older target version has none).
        TryDeleteDirectory(Path.Combine(folder, StagingFolderName));
    }

    /// <summary>
    /// Runs on startup of every published build: removes the <c>*.old</c> files and the staging
    /// folder an update leaves behind. When started by an update (<see cref="UpdatedFromArgument"/>),
    /// first waits for the previous process to exit so its exe is no longer locked. Best effort
    /// and off the UI thread; anything still locked is retried on the next start.
    /// </summary>
    public static void CleanUpAfterUpdate(string[] args)
    {
        var exe = UpdatableExecutablePath;
        if (exe is null) return;
        var folder = Path.GetDirectoryName(exe)!;

        int? previousProcessId = null;
        var index = Array.IndexOf(args, UpdatedFromArgument);
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var pid))
        {
            previousProcessId = pid;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (previousProcessId is int id)
                {
                    try
                    {
                        using var previous = Process.GetProcessById(id);
                        previous.WaitForExit(15000);
                    }
                    catch
                    {
                        // Already gone.
                    }
                }

                DeleteOldFiles(folder);
                TryDeleteDirectory(Path.Combine(folder, StagingFolderName));
            }
            catch
            {
                // Best effort; retried on the next start.
            }
        });
    }

    private static void DeleteOldFiles(string folder)
    {
        // Only GitCraft's own files: the exe may sit in a shared folder such as Downloads, and
        // another program's *.old file there is not ours to delete.
        var leftovers = Directory.EnumerateFiles(folder, "GitCraft*" + OldSuffix, SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(folder, "Unblock-GitCraft*" + OldSuffix, SearchOption.TopDirectoryOnly));
        foreach (var old in leftovers)
        {
            try
            {
                File.Delete(old);
            }
            catch
            {
                // Still locked (the old process has not exited yet); try again next time.
            }
        }
    }

    private static void Rollback(List<(string Target, string? Backup)> moved)
    {
        for (var i = moved.Count - 1; i >= 0; i--)
        {
            var (target, backup) = moved[i];
            try
            {
                if (backup is null)
                {
                    if (File.Exists(target)) File.Delete(target);
                }
                else if (File.Exists(backup))
                {
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(backup, target);
                }
            }
            catch
            {
                // Keep restoring the rest.
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best effort.
        }
    }

    private static void TryHide(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
        catch
        {
            // Cosmetic only.
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        // GitHub's API rejects requests without a User-Agent. Generic: no user or machine details.
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GitCraft-Updater", CurrentVersionText));
        return client;
    }
}

/// <summary>An update step failed; the message is meant for the user.</summary>
public sealed class UpdateException(string message) : Exception(message);
