using System.IO;
using System.Text.Json;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Persists the recent repository list in %AppData%\GitCraft\settings.json.
/// All failures are silent: a missing or corrupt settings file must never break startup.
/// </summary>
public sealed class RecentRepositoriesStore
{
    private const int MaxEntries = 8;
    private const int MaxOpenRepositories = 16;
    private static readonly object Gate = new();
    private readonly string _settingsPath;

    public RecentRepositoriesStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GitCraft",
            "settings.json"))
    {
    }

    public RecentRepositoriesStore(string settingsPath)
    {
        _settingsPath = settingsPath;
    }

    /// <summary>Returns the stored recent paths, newest first. Never throws.</summary>
    public IReadOnlyList<string> Load()
    {
        lock (Gate)
        {
            try
            {
                var settings = ReadSettings();
                return Normalize(settings.RecentRepositories);
            }
            catch
            {
                return Array.Empty<string>();
            }
        }
    }

    /// <summary>Adds (or moves) a path at the top of the list and persists it. Never throws.</summary>
    public IReadOnlyList<string> Add(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Load();

        lock (Gate)
        {
            try
            {
                var normalized = NormalizePath(path);
                var settings = ReadSettings();
                var list = Normalize(settings.RecentRepositories);

                list.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
                list.Insert(0, normalized);
                if (list.Count > MaxEntries) list.RemoveRange(MaxEntries, list.Count - MaxEntries);

                settings.RecentRepositories = list;
                WriteSettings(settings);
                return list;
            }
            catch
            {
                return Load();
            }
        }
    }

    /// <summary>Returns the repositories that were open in the last session, or null if none were saved.</summary>
    public WorkspaceState? LoadWorkspace()
    {
        lock (Gate)
        {
            try
            {
                var settings = ReadSettings();
                if (settings.OpenRepositories is null) return null;

                var open = Normalize(settings.OpenRepositories, MaxOpenRepositories);
                var active = settings.ActiveRepository is null
                    ? null
                    : open.FirstOrDefault(p => string.Equals(
                        p,
                        NormalizePath(settings.ActiveRepository),
                        StringComparison.OrdinalIgnoreCase));

                return new WorkspaceState(open, active);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>Persists the open tabs and the active repository. Never throws.</summary>
    public void SaveWorkspace(IReadOnlyList<string> openRepositories, string? activeRepository)
    {
        lock (Gate)
        {
            try
            {
                var settings = ReadSettings();
                var open = Normalize(openRepositories, MaxOpenRepositories);
                settings.OpenRepositories = open;

                var normalizedActive = activeRepository is null ? null : NormalizePath(activeRepository);
                settings.ActiveRepository = normalizedActive is not null
                                           && open.Any(p => string.Equals(p, normalizedActive, StringComparison.OrdinalIgnoreCase))
                    ? normalizedActive
                    : open.FirstOrDefault();

                WriteSettings(settings);
            }
            catch
            {
                // Never let workspace persistence break the app.
            }
        }
    }

    /// <summary>Loads user preferences, falling back to defaults for missing values. Never throws.</summary>
    public AppSettings LoadAppSettings()
    {
        lock (Gate)
        {
            try
            {
                // A settings file written before the first-run picker existed has no
                // HasChosenTheme flag; its mere existence means this is not a first run.
                var hadSettingsFile = File.Exists(_settingsPath);
                var settings = ReadSettings();
                var seconds = settings.AutoRefreshIntervalSeconds is int stored
                    ? Math.Clamp(stored, AppSettings.MinAutoRefreshSeconds, AppSettings.MaxAutoRefreshSeconds)
                    : AppSettings.DefaultAutoRefreshSeconds;
                var fetchSeconds = settings.AutoFetchIntervalSeconds is int storedFetch
                    ? Math.Clamp(storedFetch, AppSettings.MinAutoFetchSeconds, AppSettings.MaxAutoFetchSeconds)
                    : AppSettings.DefaultAutoFetchSeconds;

                // A settings file written before the repository root folder existed has no root
                // field: migrate the legacy default clone folder (if any) into the root so the
                // first-run root picker only asks users who never picked a folder at all.
                var effectiveRoot = AppSettings.NormalizeOptionalPath(settings.RepositoryRootPath)
                    ?? AppSettings.NormalizeOptionalPath(settings.DefaultCloneDirectory);

                return new AppSettings
                {
                    AutoRefreshEnabled = settings.AutoRefreshEnabled ?? true,
                    AutoRefreshIntervalSeconds = seconds,
                    AutoFetchEnabled = settings.AutoFetchEnabled ?? true,
                    AutoFetchIntervalSeconds = fetchSeconds,
                    ThemeId = string.IsNullOrWhiteSpace(settings.Theme)
                        ? AppSettings.DefaultThemeId
                        : settings.Theme.Trim(),
                    HasChosenTheme = settings.HasChosenTheme ?? hadSettingsFile,
                    ShowRemoteBranches = settings.ShowRemoteBranches ?? true,
                    DiffIgnoreWhitespace = settings.DiffIgnoreWhitespace ?? false,
                    GitExecutablePath = AppSettings.NormalizeOptionalPath(settings.GitExecutablePath),
                    RepositoryRootPath = effectiveRoot,
                    HasChosenRepositoryRoot = (settings.HasChosenRepositoryRoot ?? false)
                        || effectiveRoot is not null,
                    DefaultCloneDirectory = AppSettings.NormalizeOptionalPath(settings.DefaultCloneDirectory),
                    CommitTemplatePath = AppSettings.NormalizeOptionalPath(settings.CommitTemplatePath),
                    SignCommits = settings.SignCommits ?? false,
                    ExternalEditorCommand = AppSettings.NormalizeOptionalPath(settings.ExternalEditorCommand),
                    DiffWordWrap = settings.DiffWordWrap ?? false,
                    CommitFilesTreeView = settings.CommitFilesTreeView ?? false,
                    HasAnsweredStartMenuShortcut = settings.HasAnsweredStartMenuShortcut ?? false,
                    CheckForUpdates = settings.CheckForUpdates ?? true,
                    SkippedUpdateVersion = AppSettings.NormalizeOptionalPath(settings.SkippedUpdateVersion)
                };
            }
            catch
            {
                return new AppSettings();
            }
        }
    }

    /// <summary>Persists user preferences while keeping the recent list and workspace intact. Never throws.</summary>
    public void SaveAppSettings(AppSettings appSettings)
    {
        if (appSettings is null) return;

        lock (Gate)
        {
            try
            {
                var settings = ReadSettings();
                settings.AutoRefreshEnabled = appSettings.AutoRefreshEnabled;
                settings.AutoRefreshIntervalSeconds = appSettings.NormalizedAutoRefreshSeconds;
                settings.AutoFetchEnabled = appSettings.AutoFetchEnabled;
                settings.AutoFetchIntervalSeconds = appSettings.NormalizedAutoFetchSeconds;
                settings.Theme = appSettings.NormalizedThemeId;
                settings.HasChosenTheme = appSettings.HasChosenTheme;
                settings.ShowRemoteBranches = appSettings.ShowRemoteBranches;
                settings.DiffIgnoreWhitespace = appSettings.DiffIgnoreWhitespace;
                settings.GitExecutablePath = appSettings.NormalizedGitExecutablePath;
                settings.RepositoryRootPath = appSettings.NormalizedRepositoryRootPath;
                settings.HasChosenRepositoryRoot = appSettings.HasChosenRepositoryRoot
                    || appSettings.EffectiveRepositoryRootPath is not null;
                settings.DefaultCloneDirectory = appSettings.NormalizedDefaultCloneDirectory;
                settings.CommitTemplatePath = appSettings.NormalizedCommitTemplatePath;
                settings.SignCommits = appSettings.SignCommits;
                settings.ExternalEditorCommand = appSettings.NormalizedExternalEditorCommand;
                settings.DiffWordWrap = appSettings.DiffWordWrap;
                settings.CommitFilesTreeView = appSettings.CommitFilesTreeView;
                settings.HasAnsweredStartMenuShortcut = appSettings.HasAnsweredStartMenuShortcut;
                settings.CheckForUpdates = appSettings.CheckForUpdates;
                settings.SkippedUpdateVersion = AppSettings.NormalizeOptionalPath(appSettings.SkippedUpdateVersion);
                WriteSettings(settings);
            }
            catch
            {
                // Never let preferences break the app.
            }
        }
    }

    /// <summary>Removes a path from the list. Never throws.</summary>
    public IReadOnlyList<string> Remove(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Load();

        lock (Gate)
        {
            try
            {
                var settings = ReadSettings();
                var list = Normalize(settings.RecentRepositories);
                list.RemoveAll(p => string.Equals(p, path.Trim(), StringComparison.OrdinalIgnoreCase));
                settings.RecentRepositories = list;
                WriteSettings(settings);
                return list;
            }
            catch
            {
                return Load();
            }
        }
    }

    private Settings ReadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return new Settings();
            var json = File.ReadAllText(_settingsPath);
            if (string.IsNullOrWhiteSpace(json)) return new Settings();
            return JsonSerializer.Deserialize<Settings>(json, JsonOptions) ?? new Settings();
        }
        catch
        {
            return new Settings();
        }
    }

    private void WriteSettings(Settings settings)
    {
        try
        {
            var directory = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Silent by design.
        }
    }

    private static List<string> Normalize(IEnumerable<string>? paths, int maxEntries = MaxEntries)
    {
        var result = new List<string>();
        if (paths is null) return result;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var normalized = NormalizePath(path);
            if (normalized.Length == 0) continue;
            if (result.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(normalized);
            if (result.Count >= maxEntries) break;
        }

        return result;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length == 0 ? full : trimmed;
        }
        catch
        {
            return path.Trim();
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class Settings
    {
        public List<string> RecentRepositories { get; set; } = new();

        public List<string>? OpenRepositories { get; set; }

        public string? ActiveRepository { get; set; }

        public bool? AutoRefreshEnabled { get; set; }

        public int? AutoRefreshIntervalSeconds { get; set; }

        public bool? AutoFetchEnabled { get; set; }

        public int? AutoFetchIntervalSeconds { get; set; }

        public string? Theme { get; set; }

        public bool? HasChosenTheme { get; set; }

        public bool? ShowRemoteBranches { get; set; }

        public bool? DiffIgnoreWhitespace { get; set; }

        public string? GitExecutablePath { get; set; }

        public string? RepositoryRootPath { get; set; }

        public bool? HasChosenRepositoryRoot { get; set; }

        public string? DefaultCloneDirectory { get; set; }

        public string? CommitTemplatePath { get; set; }

        public bool? SignCommits { get; set; }

        public string? ExternalEditorCommand { get; set; }

        public bool? DiffWordWrap { get; set; }

        public bool? CommitFilesTreeView { get; set; }

        public bool? HasAnsweredStartMenuShortcut { get; set; }

        public bool? CheckForUpdates { get; set; }

        public string? SkippedUpdateVersion { get; set; }
    }
}

/// <summary>The tabs that were open in the last session.</summary>
public sealed record WorkspaceState(IReadOnlyList<string> OpenRepositories, string? ActiveRepository);
