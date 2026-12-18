using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using GitCraft.Themes;

namespace GitCraft.Views;

/// <summary>
/// Small shared helper for the custom borderless dialogs: theme-matched DWM title bar,
/// rounded corners and Escape-to-cancel. Every native call is best effort.
/// </summary>
internal static class DialogChrome
{
    public static void Apply(Window window)
    {
        if (window is null) return;
        window.SourceInitialized += (_, _) => ApplyNativeChrome(window);
    }

    /// <summary>Re-applies the native title-bar colours; used when a live theme preview flips dark/light.</summary>
    public static void Refresh(Window window)
    {
        if (window is null) return;
        ApplyNativeChrome(window);
    }

    public static void EnableEscapeToClose(Window window)
    {
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            CloseWithResult(window, false);
        };
    }

    public static void CloseWithResult(Window window, bool? result)
    {
        try
        {
            window.DialogResult = result;
        }
        catch
        {
            window.Close();
        }
    }

    private static void ApplyNativeChrome(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var dark = ThemeManager.Current.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
            }

            var rounded = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
        }
        catch
        {
            // The dialogs still work without native chrome.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
