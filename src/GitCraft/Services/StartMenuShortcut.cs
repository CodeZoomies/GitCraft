using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace GitCraft.Services;

/// <summary>
/// Manages the per-user Start menu shortcut
/// (<c>%AppData%\Microsoft\Windows\Start Menu\Programs\GitCraft.lnk</c>). GitCraft ships as a
/// portable exe with no installer, and Windows Search only lists apps that have a Start menu
/// entry, so this shortcut is what makes typing "GitCraft" in Search find the app.
/// No admin rights are needed. Nothing here throws; failures are reported as false or null.
/// </summary>
public static class StartMenuShortcut
{
    public const string ShortcutFileName = "GitCraft.lnk";

    /// <summary>Full path of the shortcut file in the user's Start menu Programs folder.</summary>
    public static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        ShortcutFileName);

    /// <summary>The running GitCraft.exe, or null when it cannot be determined.</summary>
    public static string? CurrentExecutablePath => Environment.ProcessPath;

    /// <summary>
    /// True for a published single-file build (what users run). Development builds started from
    /// <c>bin\</c> or through <c>dotnet run</c> are excluded so they never plant a shortcut that
    /// points into a build folder.
    /// </summary>
    public static bool IsSupported
    {
        get
        {
            var exe = CurrentExecutablePath;
            if (string.IsNullOrEmpty(exe)) return false;
            if (!string.Equals(Path.GetFileName(exe), "GitCraft.exe", StringComparison.OrdinalIgnoreCase)) return false;

            // Single-file publishing leaves the assembly location empty.
            return string.IsNullOrEmpty(typeof(StartMenuShortcut).Assembly.Location);
        }
    }

    public static bool Exists() => File.Exists(ShortcutPath);

    /// <summary>True when the shortcut exists and already launches the running exe.</summary>
    public static bool PointsToCurrentExecutable()
    {
        var exe = CurrentExecutablePath;
        if (exe is null) return false;
        var target = ReadTarget(ShortcutPath);
        return target is not null && PathsEqual(target, exe);
    }

    /// <summary>
    /// Creates or overwrites the shortcut so it launches the running exe. Returns null on
    /// success, otherwise a short error message.
    /// </summary>
    public static string? CreateOrUpdate()
    {
        var exe = CurrentExecutablePath;
        if (string.IsNullOrEmpty(exe)) return "The location of GitCraft.exe could not be determined.";

        try
        {
            var shortcutPath = ShortcutPath;
            Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);

            var link = (IShellLinkW)new ShellLink();
            try
            {
                link.SetPath(exe);
                link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? string.Empty);
                link.SetDescription("GitCraft — a modern Git desktop client");
                link.SetIconLocation(exe, 0);
                ((IPersistFile)link).Save(shortcutPath, true);
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }

            return null;
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
    }

    /// <summary>Removes the shortcut if present. Returns null on success, otherwise an error message.</summary>
    public static string? Remove()
    {
        try
        {
            if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
            return null;
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
    }

    private static string? ReadTarget(string shortcutPath)
    {
        if (!File.Exists(shortcutPath)) return null;

        try
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                ((IPersistFile)link).Load(shortcutPath, 0);
                var buffer = new StringBuilder(1024);
                link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
                return buffer.Length == 0 ? null : buffer.ToString();
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // ── Shell link COM interop ─────────────────────────────────────────────────────────────

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
