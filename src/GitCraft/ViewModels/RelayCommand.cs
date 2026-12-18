using System.Diagnostics;
using System.Windows.Input;

namespace GitCraft.ViewModels;

/// <summary>Shared base for the small command implementations used by the shell.</summary>
public abstract class RelayCommandBase : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public abstract bool CanExecute(object? parameter);

    public abstract void Execute(object? parameter);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Synchronous command with an optional guard. Exceptions are never allowed to escape.</summary>
public sealed class RelayCommand : RelayCommandBase
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public override bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public override void Execute(object? parameter)
    {
        try
        {
            _execute(parameter);
        }
        catch (Exception exception)
        {
            // Commands are invoked from XAML; never let an exception crash the dispatcher.
            Debug.WriteLine($"Command failed: {exception}");
        }
    }
}

/// <summary>Awaitable command. Fire-and-forget at the ICommand surface, guarded against faults.</summary>
public sealed class AsyncRelayCommand : RelayCommandBase
{
    private readonly Func<object?, Task> _execute;
    private readonly Predicate<object?>? _canExecute;
    private bool _isRunning;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public AsyncRelayCommand(Func<object?, Task> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public override bool CanExecute(object? parameter)
    {
        if (_isRunning) return false;
        return _canExecute?.Invoke(parameter) ?? true;
    }

    public override void Execute(object? parameter)
    {
        _ = ExecuteAsync(parameter);
    }

    private async Task ExecuteAsync(object? parameter)
    {
        if (_isRunning) return;
        _isRunning = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute(parameter);
        }
        catch (OperationCanceledException)
        {
            // Expected when a superseding operation starts.
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Async command failed: {exception}");
        }
        finally
        {
            _isRunning = false;
            RaiseCanExecuteChanged();
        }
    }
}
