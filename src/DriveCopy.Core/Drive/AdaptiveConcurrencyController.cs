using System.Net;
using DriveCopy.Core.Transfer;

namespace DriveCopy.Core.Drive;

public enum PipelineStage
{
    Download = 0,
    Upload = 1,
    Verify = 2
}

/// <summary>
/// Dynamically manages per-stage concurrency (1..10) for Download, Upload, and Verify stages,
/// throttling down on 429 / rate-limit 403 / burst 503 responses and gradually recovering back
/// to the user's configured limits once transient errors subside.
/// </summary>
public sealed class AdaptiveConcurrencyController : IDisposable
{
    private const int SuccessStreakToRecover = 5;
    private const int Consecutive503Threshold = 2;

    private sealed class StageState
    {
        public int ConfiguredLimit { get; }
        public int EffectiveLimit { get; set; }
        public int ActiveCount { get; set; }
        public int SuccessStreak { get; set; }
        public LinkedList<TaskCompletionSource<bool>> Waiters { get; } = new();

        public StageState(int configuredLimit)
        {
            ConfiguredLimit = configuredLimit;
            EffectiveLimit = configuredLimit;
        }
    }

    private sealed class Lease(AdaptiveConcurrencyController owner, PipelineStage stage) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(stage);
            }
        }
    }

    private readonly Lock _sync = new();
    private readonly StageState[] _stages;
    private readonly List<SharedRateLimitCoordinator> _coordinators = [];
    private readonly TimeProvider _timeProvider;

    private int _throttleEventCount;
    private int _retryCount;
    private int _consecutive503Count;
    private bool _isThrottlingActive;
    private bool _disposed;

    public AdaptiveConcurrencyController(
        int configuredDownload,
        int configuredUpload,
        int configuredVerify,
        SharedRateLimitCoordinator? rateLimitCoordinator = null,
        TimeProvider? timeProvider = null)
    {
        _stages =
        [
            new StageState(Math.Clamp(configuredDownload, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism)),
            new StageState(Math.Clamp(configuredUpload, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism)),
            new StageState(Math.Clamp(configuredVerify, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism))
        ];
        _timeProvider = timeProvider ?? TimeProvider.System;

        AttachCoordinator(rateLimitCoordinator);
    }

    public void AttachCoordinator(SharedRateLimitCoordinator? coordinator)
    {
        if (coordinator is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _coordinators.Contains(coordinator))
            {
                return;
            }

            _coordinators.Add(coordinator);
            coordinator.RetryObserved += OnCoordinatorRetryObserved;
        }
    }

    public int ConfiguredDownloadLimit => _stages[0].ConfiguredLimit;
    public int ConfiguredUploadLimit => _stages[1].ConfiguredLimit;
    public int ConfiguredVerifyLimit => _stages[2].ConfiguredLimit;

    public int EffectiveDownloadLimit { get { lock (_sync) { return _stages[0].EffectiveLimit; } } }
    public int EffectiveUploadLimit { get { lock (_sync) { return _stages[1].EffectiveLimit; } } }
    public int EffectiveVerifyLimit { get { lock (_sync) { return _stages[2].EffectiveLimit; } } }

    public int DownloadActiveCount { get { lock (_sync) { return _stages[0].ActiveCount; } } }
    public int DownloadWaitingCount { get { lock (_sync) { return _stages[0].Waiters.Count; } } }
    public int UploadActiveCount { get { lock (_sync) { return _stages[1].ActiveCount; } } }
    public int UploadWaitingCount { get { lock (_sync) { return _stages[1].Waiters.Count; } } }
    public int VerifyActiveCount { get { lock (_sync) { return _stages[2].ActiveCount; } } }
    public int VerifyWaitingCount { get { lock (_sync) { return _stages[2].Waiters.Count; } } }

    public bool IsThrottlingActive { get { lock (_sync) { return _isThrottlingActive || _coordinators.Any(c => c.IsActivelyBlocked); } } }
    public int ThrottleEventCount { get { lock (_sync) { return Math.Max(_throttleEventCount, _coordinators.Sum(c => c.ThrottleEventCount)); } } }
    public int TotalRetryCount { get { lock (_sync) { return Math.Max(_retryCount, _coordinators.Sum(c => c.TotalRetryCount)); } } }

    public async Task<IDisposable> AcquireAsync(PipelineStage stage, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource<bool>? waiter = null;
            lock (_sync)
            {
                var st = _stages[(int)stage];
                if (st.ActiveCount < st.EffectiveLimit)
                {
                    st.ActiveCount++;
                    return new Lease(this, stage);
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                st.Waiters.AddLast(waiter);
            }

            try
            {
                await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_sync)
                {
                    _stages[(int)stage].Waiters.Remove(waiter);
                }

                throw;
            }
        }
    }

    public void ReportSuccess(PipelineStage stage)
    {
        lock (_sync)
        {
            _consecutive503Count = 0;

            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            var coordinatorBlocked = _coordinators.Any(c => c.BlockedUntilUtcTicks > nowTicks);
            if (coordinatorBlocked)
            {
                return;
            }

            var st = _stages[(int)stage];
            if (st.EffectiveLimit < st.ConfiguredLimit)
            {
                st.SuccessStreak++;
                if (st.SuccessStreak >= SuccessStreakToRecover)
                {
                    st.SuccessStreak = 0;
                    st.EffectiveLimit++;
                    WakeWaitersLocked(st);
                }
            }

            if (_stages[0].EffectiveLimit >= _stages[0].ConfiguredLimit &&
                _stages[1].EffectiveLimit >= _stages[1].ConfiguredLimit &&
                _stages[2].EffectiveLimit >= _stages[2].ConfiguredLimit)
            {
                _isThrottlingActive = false;
            }
        }
    }

    public void ReportThrottle(bool isRateLimit = true, HttpStatusCode? statusCode = null)
    {
        lock (_sync)
        {
            _retryCount++;
            if (isRateLimit)
            {
                _consecutive503Count = 0;
                ApplyThrottleLocked();
                return;
            }

            if (statusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.InternalServerError)
            {
                _consecutive503Count++;
                if (_consecutive503Count >= Consecutive503Threshold)
                {
                    ApplyThrottleLocked();
                }
            }
        }
    }

    public AdaptiveSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var isThrottling = _isThrottlingActive || _coordinators.Any(c => c.IsActivelyBlocked);
            return new AdaptiveSnapshot(
                DownloadActiveCount: _stages[0].ActiveCount,
                DownloadWaitingCount: _stages[0].Waiters.Count,
                ConfiguredDownloadLimit: _stages[0].ConfiguredLimit,
                EffectiveDownloadLimit: _stages[0].EffectiveLimit,
                UploadActiveCount: _stages[1].ActiveCount,
                UploadWaitingCount: _stages[1].Waiters.Count,
                ConfiguredUploadLimit: _stages[1].ConfiguredLimit,
                EffectiveUploadLimit: _stages[1].EffectiveLimit,
                VerifyActiveCount: _stages[2].ActiveCount,
                VerifyWaitingCount: _stages[2].Waiters.Count,
                ConfiguredVerifyLimit: _stages[2].ConfiguredLimit,
                EffectiveVerifyLimit: _stages[2].EffectiveLimit,
                IsRateLimitThrottling: isThrottling,
                ThrottleEventCount: Math.Max(_throttleEventCount, _coordinators.Sum(c => c.ThrottleEventCount)),
                ApiRetryCount: Math.Max(_retryCount, _coordinators.Sum(c => c.TotalRetryCount)));
        }
    }

    private void OnCoordinatorRetryObserved(bool isRateLimit, HttpStatusCode? statusCode, TimeSpan delay)
    {
        if (_disposed)
        {
            return;
        }

        ReportThrottle(isRateLimit, statusCode);
    }

    private void ApplyThrottleLocked()
    {
        _throttleEventCount++;
        _isThrottlingActive = true;

        foreach (var st in _stages)
        {
            st.SuccessStreak = 0;
            if (st.EffectiveLimit > 1)
            {
                st.EffectiveLimit = Math.Max(1, st.EffectiveLimit / 2);
            }
        }
    }

    private void Release(PipelineStage stage)
    {
        lock (_sync)
        {
            var st = _stages[(int)stage];
            if (st.ActiveCount > 0)
            {
                st.ActiveCount--;
            }

            WakeWaitersLocked(st);
        }
    }

    private static void WakeWaitersLocked(StageState st)
    {
        while (st.Waiters.First is { } node)
        {
            st.Waiters.RemoveFirst();
            if (node.Value.TrySetResult(true))
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var coordinator in _coordinators)
            {
                coordinator.RetryObserved -= OnCoordinatorRetryObserved;
            }
            _coordinators.Clear();
        }
    }
}

public sealed record AdaptiveSnapshot(
    int DownloadActiveCount,
    int DownloadWaitingCount,
    int ConfiguredDownloadLimit,
    int EffectiveDownloadLimit,
    int UploadActiveCount,
    int UploadWaitingCount,
    int ConfiguredUploadLimit,
    int EffectiveUploadLimit,
    int VerifyActiveCount,
    int VerifyWaitingCount,
    int ConfiguredVerifyLimit,
    int EffectiveVerifyLimit,
    bool IsRateLimitThrottling,
    int ThrottleEventCount,
    int ApiRetryCount);
