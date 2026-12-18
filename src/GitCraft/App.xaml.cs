using System.Windows;
using System.Windows.Threading;
using GitCraft.Services;
using GitCraft.Themes;

namespace GitCraft;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Apply the saved palette before the main window is created so there is no colour flash.
        try
        {
            var settings = new RecentRepositoriesStore().LoadAppSettings();
            ThemeManager.Apply(settings.ThemeId);
        }
        catch
        {
            ThemeManager.Apply(ThemeManager.DefaultThemeId);
        }

        // After an in-app update: remove the previous exe (renamed to GitCraft.exe.old) once
        // the old process has exited. Runs in the background and never blocks startup.
        UpdateService.CleanUpAfterUpdate(e.Args);

        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        ShowFatalError(e.Exception);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            ShowFatalError(exception);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    private static void ShowFatalError(Exception exception)
    {
        try
        {
            MessageBox.Show(
                $"Something went wrong:\n\n{exception.Message}\n\n{exception.GetType().Name}",
                "GitCraft",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Nothing else we can do.
        }
    }
}
