using System.Windows;
using System.Windows.Input;
using DriveCopy.App.Services;
using DriveCopy.Core.Diagnostics;

namespace DriveCopy.App.Commands;

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task>? _executeAsync;
    private readonly Func<bool>? _canExecute;
    private readonly Func<object?, Task>? _executeWithParamAsync;
    private readonly Func<object?, bool>? _canExecuteWithParam;
    private readonly CrashLogService? _crashLogger;
    private int _executingCount;

    public static CrashLogService? DefaultCrashLogger { get; set; }
    public bool AllowConcurrentExecution { get; init; }

    public AsyncRelayCommand(
        Func<Task> executeAsync,
        Func<bool>? canExecute = null,
        CrashLogService? crashLogger = null)
    {
        _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _canExecute = canExecute;
        _crashLogger = crashLogger;
    }

    public AsyncRelayCommand(
        Func<object?, Task> executeAsync,
        Func<object?, bool>? canExecute = null,
        CrashLogService? crashLogger = null)
    {
        _executeWithParamAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _canExecuteWithParam = canExecute;
        _crashLogger = crashLogger;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) =>
        (AllowConcurrentExecution || Volatile.Read(ref _executingCount) == 0) &&
        (_canExecuteWithParam?.Invoke(parameter) ?? _canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        try
        {
            await ExecuteAsync(parameter).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            var logger = _crashLogger ?? DefaultCrashLogger;
            logger?.WriteCrashLog("AsyncRelayCommand.Execute", ex, isTerminating: false);
            throw;
        }
    }

    public Task ExecuteAsync() => ExecuteAsync(null);

    public async Task ExecuteAsync(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        Interlocked.Increment(ref _executingCount);
        RaiseCanExecuteChanged();
        try
        {
            if (_executeWithParamAsync is not null)
            {
                await _executeWithParamAsync(parameter).ConfigureAwait(true);
            }
            else if (_executeAsync is not null)
            {
                await _executeAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _executingCount);
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() =>
        UiDispatcherHelper.InvokeOnUi(
            Application.Current?.Dispatcher,
            () => CanExecuteChanged?.Invoke(this, EventArgs.Empty));
}
