using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace GitCraft.Services;

/// <summary>
/// One high-level operation GitCraft ran: what it was called, the git command(s) behind it,
/// whether it succeeded, and how it ended. Command lines and messages are stored with URL
/// credentials redacted (see <see cref="OperationLog.Redact"/>); nothing here is persisted.
/// </summary>
public sealed record OperationLogEntry
{
    public DateTimeOffset Timestamp { get; init; }

    /// <summary>Repository the operation ran in (the clone destination for a clone), if any.</summary>
    public string? RepoRoot { get; init; }

    /// <summary>Friendly operation name ("Commit", "Push", "Stage files", …).</summary>
    public string Operation { get; init; } = string.Empty;

    /// <summary>Git command line(s) the operation ran, one per line, credentials redacted.</summary>
    public string CommandLine { get; init; } = string.Empty;

    public bool Success { get; init; }

    /// <summary>
    /// Exit code of the command that decided the outcome, or null when no command ran
    /// (validation refused) or GitCraft stopped after successful probes.
    /// </summary>
    public int? ExitCode { get; init; }

    public TimeSpan Duration { get; init; }

    /// <summary>The operation's result message (git's error text on failure), redacted.</summary>
    public string Message { get; init; } = string.Empty;

    public string TimeDisplay => Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public string DateTimeDisplay => Timestamp.ToLocalTime().ToString("MMM d, yyyy · HH:mm:ss", CultureInfo.InvariantCulture);

    public string DurationDisplay
    {
        get
        {
            if (Duration.TotalMilliseconds < 1000)
            {
                return $"{(long)Math.Round(Duration.TotalMilliseconds)} ms";
            }

            if (Duration.TotalSeconds < 60)
            {
                return $"{Duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)} s";
            }

            return $"{(int)Duration.TotalMinutes} min {Duration.Seconds:00} s";
        }
    }

    public string ResultDisplay => Success ? "OK" : "Failed";

    public string ExitCodeDisplay => ExitCode is { } code
        ? $"exit {code.ToString(CultureInfo.InvariantCulture)}"
        : "no command failed";

    /// <summary>Short repository label for list rows: the root folder's name.</summary>
    public string RepoName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(RepoRoot)) return "—";

            var trimmed = RepoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var index = trimmed.LastIndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            return index >= 0 && index < trimmed.Length - 1 ? trimmed[(index + 1)..] : trimmed;
        }
    }

    public string ToolTip
    {
        get
        {
            var lines = new List<string>
            {
                $"{Operation} — {ResultDisplay} · {DateTimeDisplay}"
            };

            if (!string.IsNullOrWhiteSpace(RepoRoot))
            {
                lines.Add(RepoRoot);
            }

            var command = FirstLine(CommandLine);
            if (command.Length > 0)
            {
                lines.Add(command);
            }

            var message = FirstLine(Message);
            if (message.Length > 0)
            {
                lines.Add(message);
            }

            return string.Join("\n", lines);
        }
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var index = text.IndexOf('\n');
        return (index >= 0 ? text[..index] : text).Trim();
    }
}

/// <summary>
/// Thread-safe, bounded, session-only log of the operations <see cref="GitService"/>
/// ran. Nothing is written to disk: a remote URL may carry credentials, and the log exists
/// to diagnose failures in this session (and to copy into a bug report), not as history.
/// Redaction happens here, on the way in, so no producer can store a secret by accident:
/// command lines never carry environment values (the runner keeps them out of its display
/// string) or stdin (hunk patches), and URL userinfo is masked before anything is kept.
/// </summary>
public sealed class OperationLog
{
    public const int MaxEntries = 500;

    private const int MaxStoredTextChars = 4000;

    // A password in URL userinfo (scheme://user:password@host) and, second, bare userinfo
    // (scheme://token@host). Git echoes remote URLs in errors and clone/remote commands
    // carry them verbatim, so both forms are masked before text is stored or shown. The
    // bare-token pass excludes ':' so it cannot re-match the "user:***" the first pass
    // just produced (which would eat the username the documented form keeps).
    private static readonly Regex UrlPasswordPattern = new(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+.\-]*://)(?<user>[^/@:\s]+):[^/@\s]*@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UrlUserInfoPattern = new(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+.\-]*://)[^/@:\s]+@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _syncRoot = new();
    private readonly List<OperationLogEntry> _entries = new();

    public int Count
    {
        get
        {
            lock (_syncRoot)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Stores an entry with credentials redacted and oversized text truncated, evicting the
    /// oldest entries beyond <see cref="MaxEntries"/>. Internal: <see cref="GitService"/>
    /// is the producer; the linked-source smoke harness sees it too.
    /// </summary>
    internal void Add(OperationLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var stored = entry with
        {
            CommandLine = Truncate(Redact(entry.CommandLine)),
            Message = Truncate(Redact(entry.Message))
        };

        lock (_syncRoot)
        {
            _entries.Add(stored);
            while (_entries.Count > MaxEntries)
            {
                _entries.RemoveAt(0);
            }
        }
    }

    /// <summary>A copy of the current entries, newest first.</summary>
    public IReadOnlyList<OperationLogEntry> Snapshot()
    {
        lock (_syncRoot)
        {
            var copy = _entries.ToArray();
            Array.Reverse(copy);
            return copy;
        }
    }

    public void Clear()
    {
        lock (_syncRoot)
        {
            _entries.Clear();
        }
    }

    /// <summary>
    /// Masks passwords (and bare userinfo tokens) in URLs, e.g.
    /// <c>https://user:***@host/repo.git</c>. Pure function; also used for remote-operation
    /// messages so the pattern lives in exactly one place.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var masked = UrlPasswordPattern.Replace(text, "${scheme}${user}:***@");
        return UrlUserInfoPattern.Replace(masked, "${scheme}***@");
    }

    private static string Truncate(string text)
    {
        if (text.Length <= MaxStoredTextChars)
        {
            return text;
        }

        return text[..MaxStoredTextChars].TrimEnd() + "\n…";
    }
}
