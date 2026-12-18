using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>Result of a single git CLI invocation.</summary>
public sealed class GitCommandResult
{
    public int ExitCode { get; init; }
    public string StdOut { get; init; } = string.Empty;
    public string StdErr { get; init; } = string.Empty;
    public bool TimedOut { get; init; }
    public bool Canceled { get; init; }
    public string CommandLine { get; init; } = string.Empty;

    public bool Succeeded => !TimedOut && !Canceled && ExitCode == 0;

    /// <summary>Trimmed stdout + stderr, useful for diagnostics or error surfacing.</summary>
    public string CombinedOutput
    {
        get
        {
            var stdout = StdOut.Trim();
            var stderr = StdErr.Trim();
            if (stdout.Length == 0) return stderr;
            if (stderr.Length == 0) return stdout;
            return stdout + Environment.NewLine + stderr;
        }
    }
}

/// <summary>Result of a git CLI invocation whose stdout was captured as raw bytes.</summary>
public sealed class GitBinaryCommandResult
{
    public int ExitCode { get; init; }
    public byte[] StdOut { get; init; } = Array.Empty<byte>();
    public string StdErr { get; init; } = string.Empty;
    public bool TimedOut { get; init; }
    public bool Canceled { get; init; }

    /// <summary>True when stdout exceeded the caller's byte cap and only the prefix was kept.</summary>
    public bool OutputTruncated { get; init; }

    public string CommandLine { get; init; } = string.Empty;

    public bool Succeeded => !TimedOut && !Canceled && ExitCode == 0 && !OutputTruncated;
}

/// <summary>
/// Runs the git CLI safely: no shell, no window, UTF-8 streams, concurrent output reads,
/// a per-command timeout and cancellation that kills the whole process tree.
/// </summary>
public sealed class GitCommandRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);

    // Keep output machine-readable regardless of the user's global git configuration.
    private static readonly string[] PrefixArguments =
    {
        "-c", "core.quotepath=false",
        "-c", "color.ui=false",
        "-c", "core.pager=cat"
    };

    private static readonly object ExecutableLock = new();

    private static readonly UTF8Encoding StandardInputUtf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static string? _gitExecutable;

    private readonly object _configuredLock = new();
    private string? _configuredExecutable;

    /// <summary>
    /// The git executable configured in Settings, or null for the usual PATH/Program Files
    /// resolution. Blank input normalizes to null; a configured path that does not exist is
    /// skipped at run time in favour of the fallbacks, so a stale setting can never wedge the app.
    /// </summary>
    public string? ConfiguredExecutablePath
    {
        get
        {
            lock (_configuredLock)
            {
                return _configuredExecutable;
            }
        }
        set
        {
            var normalized = AppSettings.NormalizeOptionalPath(value);
            lock (_configuredLock)
            {
                _configuredExecutable = normalized;
            }
        }
    }

    /// <summary>
    /// Runs git with the given arguments. Never throws for a non-zero exit code; only throws when
    /// git itself cannot be started (not installed).
    /// </summary>
    public async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default,
        string? standardInput = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var suppliedArguments = arguments as IReadOnlyList<string> ?? arguments.ToList();
        var allArguments = new List<string>(PrefixArguments.Length + suppliedArguments.Count);
        allArguments.AddRange(PrefixArguments);
        allArguments.AddRange(suppliedArguments);

        var commandLine = BuildCommandLine("git", allArguments);
        var effectiveTimeout = timeout ?? DefaultTimeout;

        if (cancellationToken.IsCancellationRequested)
        {
            return new GitCommandResult
            {
                ExitCode = -1,
                Canceled = true,
                CommandLine = commandLine
            };
        }

        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitCommandResult
            {
                ExitCode = -1,
                StdErr = "The git working directory does not exist.",
                CommandLine = commandLine
            };
        }

        Process? process = null;
        string? executable = null;

        foreach (var candidate in GetExecutableCandidatesOrdered())
        {
            var startInfo = CreateStartInfo(candidate, workingDirectory, allArguments, environment);
            var candidateProcess = new Process { StartInfo = startInfo };
            try
            {
                if (!candidateProcess.Start())
                {
                    candidateProcess.Dispose();
                    continue;
                }

                process = candidateProcess;
                executable = candidate;
                break;
            }
            catch (Win32Exception)
            {
                candidateProcess.Dispose();
                // The cached path may be stale (uninstalled/moved); try the remaining candidates.
                lock (ExecutableLock)
                {
                    if (string.Equals(_gitExecutable, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        _gitExecutable = null;
                    }
                }
            }
            catch
            {
                candidateProcess.Dispose();
                throw;
            }
        }

        if (process is null)
        {
            throw new InvalidOperationException(
                "Git could not be started. Install Git for Windows and make sure git.exe is available on PATH.");
        }

        if (!string.IsNullOrEmpty(executable))
        {
            lock (ExecutableLock)
            {
                _gitExecutable = executable;
            }

            commandLine = BuildCommandLine(executable, allArguments);
        }

        using (process)
        {
            try
            {
                // No interactive stdin; credentials must come from Git Credential Manager, not the console.
                // Patch input (for git apply) is written when supplied; otherwise stdin is closed.
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                var stdinTask = WriteInputAsync(process, standardInput);
                await stdinTask.ConfigureAwait(false);

                var timedOut = false;
                var canceled = false;

                using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, timeoutCts.Token);

                try
                {
                    await process.WaitForExitAsync()
                        .WaitAsync(linkedCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    canceled = cancellationToken.IsCancellationRequested;
                    timedOut = !canceled && timeoutCts.IsCancellationRequested;

                    TryKillProcessTree(process);

                    try
                    {
                        await process.WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds(5))
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best effort only; we still report the timeout/cancellation below.
                    }
                }

                var stdout = await ReadSafelyAsync(stdoutTask).ConfigureAwait(false);
                var stderr = await ReadSafelyAsync(stderrTask).ConfigureAwait(false);

                var exitCode = -1;
                try
                {
                    if (process.HasExited)
                    {
                        exitCode = process.ExitCode;
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process was never associated with the OS process.
                }

                if (timedOut && stderr.Length == 0)
                {
                    stderr = "The git command timed out after "
                        + effectiveTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)
                        + " seconds.";
                }
                else if (canceled && stderr.Length == 0)
                {
                    stderr = "The git command was cancelled.";
                }

                return new GitCommandResult
                {
                    ExitCode = exitCode,
                    StdOut = stdout,
                    StdErr = stderr,
                    TimedOut = timedOut,
                    Canceled = canceled,
                    CommandLine = commandLine
                };
            }
            finally
            {
                // Make sure a wedged child cannot outlive the call.
                TryKillProcessTree(process);
            }
        }
    }

    /// <summary>
    /// Runs git and captures stdout as raw bytes (image/blob previews must never round-trip
    /// through a UTF-8 <see cref="Process.StandardOutput"/> reader, which would corrupt them).
    /// At most <paramref name="maxOutputBytes"/> bytes are kept; output beyond the cap is drained
    /// and discarded so the child never blocks on a full pipe, and
    /// <see cref="GitBinaryCommandResult.OutputTruncated"/> reports that it happened.
    /// Same executable resolution, timeout and cancellation behaviour as <see cref="RunAsync"/>.
    /// </summary>
    public async Task<GitBinaryCommandResult> RunBytesAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default,
        int maxOutputBytes = 20 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (maxOutputBytes < 0) maxOutputBytes = 0;

        var suppliedArguments = arguments as IReadOnlyList<string> ?? arguments.ToList();
        var allArguments = new List<string>(PrefixArguments.Length + suppliedArguments.Count);
        allArguments.AddRange(PrefixArguments);
        allArguments.AddRange(suppliedArguments);

        var commandLine = BuildCommandLine("git", allArguments);
        var effectiveTimeout = timeout ?? DefaultTimeout;

        if (cancellationToken.IsCancellationRequested)
        {
            return new GitBinaryCommandResult { ExitCode = -1, Canceled = true, CommandLine = commandLine };
        }

        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitBinaryCommandResult
            {
                ExitCode = -1,
                StdErr = "The git working directory does not exist.",
                CommandLine = commandLine
            };
        }

        Process? process = null;
        string? executable = null;

        foreach (var candidate in GetExecutableCandidatesOrdered())
        {
            var startInfo = CreateStartInfo(candidate, workingDirectory, allArguments, environment);
            var candidateProcess = new Process { StartInfo = startInfo };
            try
            {
                if (!candidateProcess.Start())
                {
                    candidateProcess.Dispose();
                    continue;
                }

                process = candidateProcess;
                executable = candidate;
                break;
            }
            catch (Win32Exception)
            {
                candidateProcess.Dispose();
                lock (ExecutableLock)
                {
                    if (string.Equals(_gitExecutable, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        _gitExecutable = null;
                    }
                }
            }
            catch
            {
                candidateProcess.Dispose();
                throw;
            }
        }

        if (process is null)
        {
            throw new InvalidOperationException(
                "Git could not be started. Install Git for Windows and make sure git.exe is available on PATH.");
        }

        if (!string.IsNullOrEmpty(executable))
        {
            lock (ExecutableLock)
            {
                _gitExecutable = executable;
            }

            commandLine = BuildCommandLine(executable, allArguments);
        }

        using (process)
        {
            try
            {
                var stderrTask = process.StandardError.ReadToEndAsync();
                var stdinTask = WriteInputAsync(process, standardInput: null);
                var stdoutTask = ReadBytesCappedAsync(process.StandardOutput.BaseStream, maxOutputBytes);
                await stdinTask.ConfigureAwait(false);

                var timedOut = false;
                var canceled = false;

                using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, timeoutCts.Token);

                try
                {
                    await process.WaitForExitAsync()
                        .WaitAsync(linkedCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    canceled = cancellationToken.IsCancellationRequested;
                    timedOut = !canceled && timeoutCts.IsCancellationRequested;
                    TryKillProcessTree(process);

                    try
                    {
                        await process.WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds(5))
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best effort only; reported below.
                    }
                }

                var (stdout, truncated) = await ReadSafelyBinaryAsync(stdoutTask).ConfigureAwait(false);
                var stderr = await ReadSafelyAsync(stderrTask).ConfigureAwait(false);

                var exitCode = -1;
                try
                {
                    if (process.HasExited)
                    {
                        exitCode = process.ExitCode;
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process was never associated with the OS process.
                }

                if (timedOut && stderr.Length == 0)
                {
                    stderr = "The git command timed out after "
                        + effectiveTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)
                        + " seconds.";
                }
                else if (canceled && stderr.Length == 0)
                {
                    stderr = "The git command was cancelled.";
                }

                return new GitBinaryCommandResult
                {
                    ExitCode = exitCode,
                    StdOut = stdout,
                    StdErr = stderr,
                    TimedOut = timedOut,
                    Canceled = canceled,
                    OutputTruncated = truncated,
                    CommandLine = commandLine
                };
            }
            finally
            {
                TryKillProcessTree(process);
            }
        }
    }

    /// <summary>Reads a stream to the end, keeping at most <paramref name="maxBytes"/> bytes.</summary>
    private static async Task<(byte[] Bytes, bool Truncated)> ReadBytesCappedAsync(Stream stream, int maxBytes)
    {
        using var buffer = new MemoryStream(Math.Min(maxBytes, 81920));
        var chunk = new byte[81920];
        var kept = 0;
        var truncated = false;

        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length)).ConfigureAwait(false)) > 0)
        {
            var room = maxBytes - kept;
            if (room > 0)
            {
                var take = Math.Min(room, read);
                buffer.Write(chunk, 0, take);
                kept += take;
            }

            if (read > room)
            {
                truncated = true;
            }
        }

        return (buffer.ToArray(), truncated);
    }

    private static async Task<(byte[] Bytes, bool Truncated)> ReadSafelyBinaryAsync(
        Task<(byte[] Bytes, bool Truncated)> readTask)
    {
        try
        {
            return await readTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch
        {
            return readTask.Status == TaskStatus.RanToCompletion
                ? readTask.Result
                : (Array.Empty<byte>(), false);
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string executable,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // Without a BOM: Encoding.UTF8 makes the stdin writer send EF BB BF first, which
            // git apply tolerates (it skips text before the patch) but line-oriented readers
            // such as rev-list --stdin reject as part of the first revision.
            StandardInputEncoding = StandardInputUtf8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GCM_INTERACTIVE"] = "auto";
        // Never let merge/pull open an editor, even if invoked without --no-edit.
        startInfo.Environment["GIT_MERGE_AUTOEDIT"] = "no";

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        return startInfo;
    }

    /// <summary>
    /// Orders the executables to try: the configured path first when it exists, then the
    /// fallback candidates that exist, and finally a bare <c>git</c> (which CreateProcess
    /// resolves from PATH) when one was supplied. A configured path that does not exist is
    /// skipped entirely, so the fallbacks take over transparently. Pure: existence is injected,
    /// so the choice can be unit-tested without touching PATH or the file system.
    /// </summary>
    public static IReadOnlyList<string> OrderExecutableCandidates(
        string? configuredPath,
        IEnumerable<string> candidates,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(fileExists);

        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var configured = AppSettings.NormalizeOptionalPath(configuredPath);
        if (configured is not null && fileExists(configured) && seen.Add(configured))
        {
            ordered.Add(configured);
        }

        string? bareGit = null;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;

            if (string.Equals(candidate, "git", StringComparison.OrdinalIgnoreCase))
            {
                bareGit ??= candidate;
                continue;
            }

            if (seen.Add(candidate) && fileExists(candidate))
            {
                ordered.Add(candidate);
            }
        }

        // Last resort: let CreateProcess resolve a bare "git" from PATH.
        if (bareGit is not null && seen.Add(bareGit))
        {
            ordered.Add(bareGit);
        }

        return ordered;
    }

    /// <summary>The single best executable per <see cref="OrderExecutableCandidates"/>, or null when none applies.</summary>
    public static string? ChooseExecutable(
        string? configuredPath,
        IEnumerable<string> candidates,
        Func<string, bool> fileExists)
    {
        var ordered = OrderExecutableCandidates(configuredPath, candidates, fileExists);
        return ordered.Count > 0 ? ordered[0] : null;
    }

    private IReadOnlyList<string> GetExecutableCandidatesOrdered()
    {
        var candidates = new List<string>();

        string? cached;
        lock (ExecutableLock)
        {
            cached = _gitExecutable;
        }

        if (!string.IsNullOrWhiteSpace(cached))
        {
            candidates.Add(cached);
        }

        // Resolve git.exe explicitly from PATH first so we do not depend on the process
        // current directory when CreateProcess searches for a bare "git".
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (var entry in pathVariable.Split(
                         Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var directory = entry.Trim().Trim('"');
                if (directory.Length == 0)
                {
                    continue;
                }

                try
                {
                    candidates.Add(Path.Combine(
                        Environment.ExpandEnvironmentVariables(directory),
                        "git.exe"));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                               or PathTooLongException)
                {
                    // Skip PATH entries that cannot form a valid path.
                }
            }
        }

        void AddStandardLocation(string? root, params string[] parts)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            var segments = new List<string> { root };
            segments.AddRange(parts);
            candidates.Add(Path.Combine(segments.ToArray()));
        }

        AddStandardLocation(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe");
        AddStandardLocation(Environment.GetEnvironmentVariable("ProgramW6432"), "Git", "cmd", "git.exe");
        AddStandardLocation(Environment.GetEnvironmentVariable("ProgramFiles(x86)"), "Git", "cmd", "git.exe");
        AddStandardLocation(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Git", "cmd", "git.exe");

        candidates.Add("git");

        return OrderExecutableCandidates(ConfiguredExecutablePath, candidates, File.Exists);
    }

    private static async Task WriteInputAsync(Process process, string? standardInput)
    {
        try
        {
            if (!string.IsNullOrEmpty(standardInput))
            {
                await process.StandardInput.WriteAsync(standardInput).ConfigureAwait(false);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Ignore; the child may have exited immediately.
        }
        catch (ObjectDisposedException)
        {
            // The process ended before its stdin pipe was ready.
        }
    }

    private static async Task<string> ReadSafelyAsync(Task<string> readTask)
    {
        try
        {
            // A killed process releases its pipes promptly; the grace period protects against
            // a grandchild that inherited a handle and is keeping the pipe open.
            return await readTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch
        {
            return readTask.Status == TaskStatus.RanToCompletion ? readTask.Result : string.Empty;
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited or never started.
        }
        catch (Win32Exception)
        {
            // Access denied / process already gone.
        }
        catch (NotSupportedException)
        {
            try
            {
                process.Kill();
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private static string BuildCommandLine(string executable, IEnumerable<string> arguments)
    {
        var builder = new StringBuilder();
        builder.Append(Quote(executable));
        foreach (var argument in arguments)
        {
            builder.Append(' ');
            builder.Append(Quote(argument));
        }

        return builder.ToString();
    }

    private static string Quote(string value)
    {
        if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '"' }) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
