using System.Windows;
using System.Windows.Threading;
using DriveCopy.Core.Diagnostics;

namespace DriveCopy.App.Services;

public static class UiDispatcherHelper
{
    public static Dispatcher? ResolveUiDispatcher(Dispatcher? explicitDispatcher = null)
    {
        if (explicitDispatcher is not null)
        {
            return explicitDispatcher;
        }

        if (Application.Current?.Dispatcher is { } appDispatcher &&
            !appDispatcher.HasShutdownStarted &&
            !appDispatcher.HasShutdownFinished &&
            appDispatcher.CheckAccess())
        {
            return appDispatcher;
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return Dispatcher.FromThread(Thread.CurrentThread);
        }

        return null;
    }

    public static void InvokeOnUi(
        Dispatcher? dispatcher,
        Action action,
        CrashLogService? crashLogger = null,
        string sourceName = "UiDispatcherHelper.InvokeOnUi")
    {
        ArgumentNullException.ThrowIfNull(action);

        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        var op = dispatcher.InvokeAsync(() =>
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            action();
        }, DispatcherPriority.Normal);

        _ = op.Task.ContinueWith(
            t =>
            {
                if (t.IsFaulted && t.Exception is not null)
                {
                    crashLogger?.WriteCrashLog(
                        sourceName,
                        t.Exception.GetBaseException(),
                        isTerminating: false,
                        faultingThread: dispatcher.Thread,
                        isUiThread: true);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public static async Task InvokeOnUiAsync(
        Dispatcher? dispatcher,
        Action action,
        CrashLogService? crashLogger = null,
        string sourceName = "UiDispatcherHelper.InvokeOnUiAsync")
    {
        ArgumentNullException.ThrowIfNull(action);

        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                {
                    return;
                }

                action();
            }, DispatcherPriority.Normal).Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || ex is TaskCanceledException or OperationCanceledException)
        {
            // Ignore shutdown cancellation
        }
        catch (Exception ex)
        {
            crashLogger?.WriteCrashLog(
                sourceName,
                ex,
                isTerminating: false,
                faultingThread: dispatcher.Thread,
                isUiThread: true);
            throw;
        }
    }
}

public sealed class CoalescingUiProgress<T> : IProgress<T>
{
    private readonly Dispatcher? _uiDispatcher;
    private readonly Action<T, long> _handler;
    private readonly CrashLogService? _crashLogger;
    private readonly Lock _sync = new();
    private readonly Lock _headlessSync = new();

    private T? _pendingValue;
    private long _pendingSequence;
    private bool _hasPending;
    private bool _isDrainScheduled;
    private bool _isCancelled;

    public CoalescingUiProgress(
        Dispatcher? uiDispatcher,
        Action<T, long> handler,
        CrashLogService? crashLogger = null)
    {
        _uiDispatcher = uiDispatcher;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _crashLogger = crashLogger;
    }

    public void Report(T value)
    {
        if (_uiDispatcher is null)
        {
            lock (_headlessSync)
            {
                long seq;
                lock (_sync)
                {
                    if (_isCancelled)
                    {
                        return;
                    }

                    seq = ++_pendingSequence;
                }

                _handler(value, seq);
            }

            return;
        }

        if (_uiDispatcher.HasShutdownStarted || _uiDispatcher.HasShutdownFinished)
        {
            return;
        }

        var shouldSchedule = false;
        lock (_sync)
        {
            if (_isCancelled)
            {
                return;
            }

            _pendingSequence++;
            _pendingValue = value;
            _hasPending = true;

            if (!_isDrainScheduled)
            {
                _isDrainScheduled = true;
                shouldSchedule = true;
            }
        }

        if (!shouldSchedule)
        {
            return;
        }

        var op = _uiDispatcher.InvokeAsync(DrainOnUi, DispatcherPriority.Background);
        _ = op.Task.ContinueWith(
            t =>
            {
                lock (_sync)
                {
                    _isDrainScheduled = false;
                }

                if (t.IsFaulted && t.Exception is not null)
                {
                    _crashLogger?.WriteCrashLog(
                        "CoalescingUiProgress.DrainOnUi",
                        t.Exception.GetBaseException(),
                        isTerminating: false,
                        faultingThread: _uiDispatcher.Thread,
                        isUiThread: true);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void CancelPending()
    {
        lock (_sync)
        {
            _isCancelled = true;
            _hasPending = false;
            _pendingValue = default;
        }
    }

    private void DrainOnUi()
    {
        T value;
        long seq;

        lock (_sync)
        {
            _isDrainScheduled = false;
            if (_isCancelled || !_hasPending ||
                _uiDispatcher is null ||
                _uiDispatcher.HasShutdownStarted ||
                _uiDispatcher.HasShutdownFinished)
            {
                _hasPending = false;
                return;
            }

            value = _pendingValue!;
            seq = _pendingSequence;
            _hasPending = false;
            _pendingValue = default;
        }

        _handler(value, seq);
    }
}
