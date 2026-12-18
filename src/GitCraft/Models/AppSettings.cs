namespace GitCraft.Models;

/// <summary>
/// User preferences persisted in %AppData%\GitCraft\settings.json. Missing values fall back to
/// the defaults defined here so a fresh install and an upgraded settings file behave the same.
/// </summary>
public sealed record AppSettings
{
    public const int DefaultAutoRefreshSeconds = 5;
    public const int MinAutoRefreshSeconds = 2;
    public const int MaxAutoRefreshSeconds = 3600;
    public const int DefaultAutoFetchSeconds = 300;
    public const int MinAutoFetchSeconds = 30;
    public const int MaxAutoFetchSeconds = 3600;
    public const string DefaultThemeId = "kraken";

    /// <summary>Intervals offered by the Settings view, in seconds.</summary>
    public static IReadOnlyList<int> AutoRefreshIntervalOptions { get; } = new[] { 5, 10, 15, 30, 60 };

    /// <summary>Background fetch intervals offered by the Settings view, in seconds.</summary>
    public static IReadOnlyList<int> AutoFetchIntervalOptions { get; } = new[] { 60, 120, 300, 600, 900 };

    public bool AutoRefreshEnabled { get; init; } = true;

    public int AutoRefreshIntervalSeconds { get; init; } = DefaultAutoRefreshSeconds;

    /// <summary>Fetches the active repository in the background on an interval. Off by default.</summary>
    public bool AutoFetchEnabled { get; init; } = true;

    public int AutoFetchIntervalSeconds { get; init; } = DefaultAutoFetchSeconds;

    /// <summary>Id of the palette chosen in Settings. Unknown ids fall back to the default theme.</summary>
    public string ThemeId { get; init; } = DefaultThemeId;

    /// <summary>
    /// True once the user has picked a theme (the first-run picker or Settings), even if that pick
    /// was the default. False only on a brand-new install that has not been through the picker yet;
    /// installs that predate the picker are reported as true by the store so they are not re-asked.
    /// </summary>
    public bool HasChosenTheme { get; init; }

    /// <summary>
    /// When true the History graph also logs remote-tracking branches, so work that only exists
    /// on a remote still shows its lanes and merge points.
    /// </summary>
    public bool ShowRemoteBranches { get; init; } = true;

    /// <summary>When true diffs omit whitespace-only edits. Off by default so all changes are reviewed.</summary>
    public bool DiffIgnoreWhitespace { get; init; }

    /// <summary>
    /// Explicit path to <c>git.exe</c>. Null (the default) means the usual resolution: PATH
    /// first, then the standard Git for Windows install locations. A configured path that does
    /// not exist is skipped in favour of those fallbacks (and reported once in the UI).
    /// </summary>
    public string? GitExecutablePath { get; init; }

    /// <summary>
    /// Local root folder that contains the user's repositories (for example <c>C:\Repos</c>).
    /// New clones are suggested inside it and the repository browser starts there. Null means
    /// no root has been chosen yet. This supersedes <see cref="DefaultCloneDirectory"/>, which
    /// is kept as a legacy fallback for settings files written before the root folder existed.
    /// </summary>
    public string? RepositoryRootPath { get; init; }

    /// <summary>
    /// True once the user has been asked for a repository root folder (the first-run picker),
    /// even if they skipped it and left <see cref="RepositoryRootPath"/> empty. False only until
    /// that first ask; a stored root folder counts as chosen too.
    /// </summary>
    public bool HasChosenRepositoryRoot { get; init; }

    /// <summary>
    /// Folder suggested as the parent of a new clone in the Clone dialog. Null keeps the
    /// built-in suggestion (<c>~/source/repos</c> when it exists, otherwise <c>~/GitCraft</c>).
    /// Legacy: superseded by <see cref="RepositoryRootPath"/> (see
    /// <see cref="EffectiveRepositoryRootPath"/>), kept so older settings files still work.
    /// </summary>
    public string? DefaultCloneDirectory { get; init; }

    /// <summary>
    /// Path to a commit-message template file. When it points at an existing file, a new empty
    /// commit draft is prefilled with its contents; a missing file is silently ignored.
    /// </summary>
    public string? CommitTemplatePath { get; init; }

    /// <summary>When true every commit is signed (<c>git commit -S</c>) with the user's configured key. Off by default.</summary>
    public bool SignCommits { get; init; }

    /// <summary>
    /// Executable used to open files externally ("open at commit", the conflict-editor fallback
    /// and other open-file actions). Treated as an executable path only — never shell-parsed —
    /// so arguments cannot be injected through it. Null (the default) uses the OS file association.
    /// </summary>
    public string? ExternalEditorCommand { get; init; }

    /// <summary>When true long diff lines wrap onto the next visual line instead of scrolling sideways. Off by default.</summary>
    public bool DiffWordWrap { get; init; }

    /// <summary>
    /// When true a commit's changed files are shown as a folder tree instead of a flat list.
    /// Off by default; the flat list stays the primary presentation.
    /// </summary>
    public bool CommitFilesTreeView { get; init; }

    /// <summary>
    /// True once the user has answered the first-run "add GitCraft to the Start menu" prompt
    /// (yes or no), so it is asked only once. Settings files that predate the prompt load as
    /// false: existing installs are asked once too, since a portable copy never had a shortcut.
    /// </summary>
    public bool HasAnsweredStartMenuShortcut { get; init; }

    /// <summary>
    /// When true GitCraft asks GitHub for a newer release at startup and once a day, and offers
    /// to install it. On by default; published builds only.
    /// </summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>
    /// A release version (for example <c>1.8.0</c>) the user chose to skip: it is not offered
    /// again, but any later version is. Null when nothing was skipped.
    /// </summary>
    public string? SkippedUpdateVersion { get; init; }

    public int NormalizedAutoRefreshSeconds =>
        Math.Clamp(AutoRefreshIntervalSeconds, MinAutoRefreshSeconds, MaxAutoRefreshSeconds);

    public int NormalizedAutoFetchSeconds =>
        Math.Clamp(AutoFetchIntervalSeconds, MinAutoFetchSeconds, MaxAutoFetchSeconds);

    public string NormalizedThemeId =>
        string.IsNullOrWhiteSpace(ThemeId) ? DefaultThemeId : ThemeId.Trim();

    public string? NormalizedGitExecutablePath => NormalizeOptionalPath(GitExecutablePath);

    public string? NormalizedDefaultCloneDirectory => NormalizeOptionalPath(DefaultCloneDirectory);

    public string? NormalizedRepositoryRootPath => NormalizeOptionalPath(RepositoryRootPath);

    /// <summary>
    /// The root folder actually used for clones and browsing: the chosen repository root when
    /// set, otherwise the legacy default clone folder from older settings files.
    /// </summary>
    public string? EffectiveRepositoryRootPath =>
        NormalizedRepositoryRootPath ?? NormalizedDefaultCloneDirectory;

    /// <summary>True while no root folder is set and the user has not been asked for one yet.</summary>
    public bool NeedsRepositoryRootSelection =>
        !HasChosenRepositoryRoot && EffectiveRepositoryRootPath is null;

    public string? NormalizedCommitTemplatePath => NormalizeOptionalPath(CommitTemplatePath);

    public string? NormalizedExternalEditorCommand => NormalizeOptionalPath(ExternalEditorCommand);

    /// <summary>
    /// Normalizes an optional path setting: blank or whitespace-only input becomes null, surrounding
    /// whitespace is trimmed, and one pair of surrounding double quotes (as pasted from Explorer) is
    /// removed. The path itself is never canonicalized — a not-yet-existing clone folder stays valid.
    /// </summary>
    public static string? NormalizeOptionalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var trimmed = path.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        return trimmed.Length == 0 ? null : trimmed;
    }
}
