using System.Windows.Input;

namespace FleetConsole.ViewModels;

/// <summary>Plain synchronous command.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _run;
    private readonly Func<object?, bool>? _can;

    public RelayCommand(Action<object?> run, Func<object?, bool>? can = null) { _run = run; _can = can; }
    public RelayCommand(Action run, Func<bool>? can = null)
        : this(_ => run(), can is null ? null : _ => can()) { }

    public bool CanExecute(object? p) => _can?.Invoke(p) ?? true;
    public void Execute(object? p) => _run(p);

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

/// <summary>Typed-parameter command, for menu items that carry a preset name.</summary>
public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _run;
    private readonly Func<T?, bool>? _can;

    public RelayCommand(Action<T?> run, Func<T?, bool>? can = null) { _run = run; _can = can; }

    public bool CanExecute(object? p) => _can?.Invoke(Cast(p)) ?? true;
    public void Execute(object? p) => _run(Cast(p));

    private static T? Cast(object? p) => p is T t ? t : default;

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

/// <summary>
/// Async command that will not re-enter while its task is in flight. The script version had
/// to police this by hand; here the button simply disables itself. Commands that start jobs
/// pass concurrent: true instead - their task lasts as long as the job, and jobs are allowed to
/// overlap (the job engine queues them per machine), so the button must stay usable.
/// </summary>
public sealed class AsyncCommand : ICommand
{
    private readonly Func<object?, Task> _run;
    private readonly Func<object?, bool>? _can;
    private readonly bool _concurrent;
    private bool _running;

    public AsyncCommand(Func<object?, Task> run, Func<object?, bool>? can = null, bool concurrent = false)
    { _run = run; _can = can; _concurrent = concurrent; }
    public AsyncCommand(Func<Task> run, Func<bool>? can = null, bool concurrent = false)
        : this(_ => run(), can is null ? null : _ => can(), concurrent) { }

    public bool CanExecute(object? p) => (_concurrent || !_running) && (_can?.Invoke(p) ?? true);

    public async void Execute(object? p)
    {
        if (!CanExecute(p)) return;
        _running = true;
        CommandManager.InvalidateRequerySuggested();
        try { await _run(p); }
        catch (OperationCanceledException) { /* cancelling is a normal outcome, not an error */ }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Mad Mooney's Magic Management Console TM",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            _running = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}
