using System.Diagnostics;
using System.IO;
using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Opens a file in the configured external editor, or through the OS file association when no
/// (usable) editor is configured. The configured command is treated strictly as an executable
/// path — it is never shell-parsed, so embedded arguments or shell metacharacters in the setting
/// cannot inject anything; the file path travels as a single <c>ArgumentList</c> entry instead.
/// </summary>
public static class ExternalEditorLauncher
{
    /// <summary>Normalizes the setting: blank becomes null, surrounding quotes/whitespace are stripped.</summary>
    public static string? NormalizeEditorCommand(string? command) =>
        AppSettings.NormalizeOptionalPath(command);

    /// <summary>
    /// Builds the <see cref="ProcessStartInfo"/> for opening <paramref name="filePath"/>: the
    /// configured editor (no shell) when it was given and exists, otherwise the file itself
    /// through the shell association. Existence is injected so the choice is testable.
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(
        string? configuredEditor,
        string filePath,
        Func<string, bool> fileExists,
        out bool usesConfiguredEditor)
    {
        ArgumentNullException.ThrowIfNull(fileExists);

        var editor = NormalizeEditorCommand(configuredEditor);
        if (editor is not null && fileExists(editor))
        {
            usesConfiguredEditor = true;
            var startInfo = new ProcessStartInfo
            {
                FileName = editor,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(filePath);
            return startInfo;
        }

        usesConfiguredEditor = false;
        return new ProcessStartInfo
        {
            FileName = filePath,
            UseShellExecute = true
        };
    }

    /// <summary>
    /// Opens <paramref name="filePath"/>. When the configured editor exists but fails to start,
    /// falls back to the OS association instead of failing outright.
    /// <paramref name="usesConfiguredEditor"/> reports which path actually opened the file.
    /// </summary>
    public static bool TryOpen(string? configuredEditor, string filePath, out bool usesConfiguredEditor)
    {
        var startInfo = CreateStartInfo(configuredEditor, filePath, File.Exists, out usesConfiguredEditor);

        try
        {
            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                       or InvalidOperationException
                                       or IOException)
        {
            if (!usesConfiguredEditor) return false;

            try
            {
                using var fallback = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
                if (fallback is not null)
                {
                    usesConfiguredEditor = false;
                    return true;
                }
            }
            catch (Exception fallbackEx) when (fallbackEx is System.ComponentModel.Win32Exception
                                                   or InvalidOperationException
                                                   or IOException)
            {
                // Reported by returning false below.
            }

            usesConfiguredEditor = false;
            return false;
        }
    }

    /// <summary>Opens <paramref name="filePath"/>; see <see cref="TryOpen(string?, string, out bool)"/>.</summary>
    public static bool TryOpen(string? configuredEditor, string filePath) =>
        TryOpen(configuredEditor, filePath, out _);
}
