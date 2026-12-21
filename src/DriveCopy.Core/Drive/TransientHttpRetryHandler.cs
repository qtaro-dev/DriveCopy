using System.Net;
using System.Text.Json;

namespace DriveCopy.Core.Drive;

public sealed record RetryPolicyOptions
{
    public int MaxRetries { get; init; } = 5;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Allows HttpContent implementations (such as <see cref="StreamSliceHttpContent"/>) to recreate
/// themselves cleanly on HTTP retries without buffering large payloads in memory.
/// </summary>
public interface IRetriableHttpContent
{
    HttpContent CreateRetryContent();
}

/// <summary>
/// Coordinates a shared rate-limit backoff window across concurrent workers when HTTP 429 or
/// Drive rate-limit 403 responses are received.
/// </summary>
public sealed class SharedRateLimitCoordinator
{
    private readonly TimeProvider _timeProvider;
    private long _blockedUntilUtcTicks;
    private int _totalRetryCount;
    private int _throttleEventCount;

    public SharedRateLimitCoordinator(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event Action<bool, HttpStatusCode?, TimeSpan>? RetryObserved;

    public long BlockedUntilUtcTicks => Interlocked.Read(ref _blockedUntilUtcTicks);
    public int TotalRetryCount => Volatile.Read(ref _totalRetryCount);
    public int ThrottleEventCount => Volatile.Read(ref _throttleEventCount);

    public bool IsActivelyBlocked => Interlocked.Read(ref _blockedUntilUtcTicks) > _timeProvider.GetUtcNow().UtcTicks;

    public void RecordRetry(bool isRateLimit, HttpStatusCode? statusCode, TimeSpan delay)
    {
        Interlocked.Increment(ref _totalRetryCount);
        if (isRateLimit)
        {
            Interlocked.Increment(ref _throttleEventCount);
        }

        RetryObserved?.Invoke(isRateLimit, statusCode, delay);
    }

    public long ReportBackoff(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return 0;
        }

        var targetTicks = _timeProvider.GetUtcNow().Add(delay).UtcTicks;
        long current;
        do
        {
            current = Interlocked.Read(ref _blockedUntilUtcTicks);
            if (targetTicks <= current)
            {
                return current;
            }
        }
        while (Interlocked.CompareExchange(ref _blockedUntilUtcTicks, targetTicks, current) != current);

        return targetTicks;
    }

    public async Task<long> WaitIfBlockedAsync(
        long alreadyWaitedUntilUtcTicks,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        CancellationToken cancellationToken)
    {
        var blockedUntilTicks = Interlocked.Read(ref _blockedUntilUtcTicks);
        if (blockedUntilTicks <= 0 || blockedUntilTicks <= alreadyWaitedUntilUtcTicks)
        {
            return alreadyWaitedUntilUtcTicks;
        }

        var baselineTicks = Math.Max(_timeProvider.GetUtcNow().UtcTicks, alreadyWaitedUntilUtcTicks);
        var remainingTicks = blockedUntilTicks - baselineTicks;
        if (remainingTicks > 0)
        {
            await delayAsync(TimeSpan.FromTicks(remainingTicks), cancellationToken).ConfigureAwait(false);
        }

        return blockedUntilTicks;
    }
}

/// <summary>
/// Retries transient Google Drive HTTP failures (429, 403 rateLimitExceeded/userRateLimitExceeded, 5xx,
/// network failures, and HTTP timeouts) while respecting Retry-After headers, coordinating backoff across
/// parallel workers, avoiding unnecessary buffer copies on retriable stream content, and failing immediately
/// on permanent errors (insufficientPermissions, storageQuotaExceeded, 400, 401, 404).
/// </summary>
public sealed class TransientHttpRetryHandler : DelegatingHandler
{
    private readonly RetryPolicyOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<double> _jitterRandom;
    private readonly Action<int, TimeSpan, HttpStatusCode?>? _onRetry;
    private readonly SharedRateLimitCoordinator _rateLimitCoordinator;

    public TransientHttpRetryHandler(
        HttpMessageHandler innerHandler,
        RetryPolicyOptions? options = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<double>? jitterRandom = null,
        Action<int, TimeSpan, HttpStatusCode?>? onRetry = null,
        SharedRateLimitCoordinator? rateLimitCoordinator = null)
        : base(innerHandler)
    {
        _options = options ?? new RetryPolicyOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, _timeProvider, ct));
        _jitterRandom = jitterRandom ?? (() => Random.Shared.NextDouble());
        _onRetry = onRetry;
        _rateLimitCoordinator = rateLimitCoordinator ?? new SharedRateLimitCoordinator(_timeProvider);
    }

    public SharedRateLimitCoordinator RateLimitCoordinator => _rateLimitCoordinator;
    public int TotalRetryCount => _rateLimitCoordinator.TotalRetryCount;
    public int ThrottleEventCount => _rateLimitCoordinator.ThrottleEventCount;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        byte[]? cachedSmallBody = null;
        KeyValuePair<string, IEnumerable<string>>[]? cachedContentHeaders = null;
        long selfWaitedUntilUtcTicks = 0;

        for (var attempt = 0; ; attempt++)
        {
            selfWaitedUntilUtcTicks = await _rateLimitCoordinator
                .WaitIfBlockedAsync(selfWaitedUntilUtcTicks, _delayAsync, cancellationToken)
                .ConfigureAwait(false);

            HttpRequestMessage attemptRequest;
            var disposeAttemptRequest = false;

            if (attempt == 0)
            {
                if (request.Content is not null && request.Content is not IRetriableHttpContent && _options.MaxRetries > 0)
                {
                    cachedSmallBody = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    cachedContentHeaders = request.Content.Headers.ToArray();
                    attemptRequest = BuildRequestFromCachedBytes(request, cachedSmallBody, cachedContentHeaders);
                    disposeAttemptRequest = true;
                }
                else
                {
                    attemptRequest = request;
                }
            }
            else
            {
                attemptRequest = BuildRetryRequest(request, cachedSmallBody, cachedContentHeaders);
                disposeAttemptRequest = true;
            }

            HttpResponseMessage? response = null;

            try
            {
                response = await base.SendAsync(attemptRequest, cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode || (int)response.StatusCode == 308)
                {
                    return response;
                }

                var (isTransient, isRateLimit) = await EvaluateTransientResponseAsync(response, cancellationToken).ConfigureAwait(false);
                if (!isTransient || attempt >= _options.MaxRetries)
                {
                    return response;
                }

                var delay = ComputeDelay(response, attempt);
                var status = response.StatusCode;
                response.Dispose();
                response = null;

                if (isRateLimit)
                {
                    _rateLimitCoordinator.ReportBackoff(delay);
                    selfWaitedUntilUtcTicks = Math.Max(selfWaitedUntilUtcTicks, _timeProvider.GetUtcNow().Add(delay).UtcTicks);
                }

                _rateLimitCoordinator.RecordRetry(isRateLimit, status, delay);
                _onRetry?.Invoke(attempt + 1, delay, status);
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < _options.MaxRetries)
            {
                response?.Dispose();
                var delay = ComputeExponentialBackoff(attempt);
                _rateLimitCoordinator.RecordRetry(isRateLimit: false, statusCode: null, delay);
                _onRetry?.Invoke(attempt + 1, delay, null);
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < _options.MaxRetries)
            {
                // HttpClient request timeout (not caller cancellation)
                response?.Dispose();
                var delay = ComputeExponentialBackoff(attempt);
                _rateLimitCoordinator.RecordRetry(isRateLimit: false, statusCode: null, delay);
                _onRetry?.Invoke(attempt + 1, delay, null);
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (disposeAttemptRequest)
                {
                    attemptRequest.Dispose();
                }
            }
        }
    }

    internal static async Task<bool> IsTransientResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var (isTransient, _) = await EvaluateTransientResponseAsync(response, cancellationToken).ConfigureAwait(false);
        return isTransient;
    }

    private static async Task<(bool IsTransient, bool IsRateLimit)> EvaluateTransientResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var code = (int)response.StatusCode;

        if (code == 429)
        {
            return (true, true);
        }

        if (code is 500 or 502 or 503 or 504)
        {
            return (true, false);
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var reason = await ExtractGoogleErrorReasonAndPreserveBodyAsync(response, cancellationToken).ConfigureAwait(false);
            if (string.Equals(reason, "rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                || string.Equals(reason, "userRateLimitExceeded", StringComparison.OrdinalIgnoreCase))
            {
                return (true, true);
            }
        }

        return (false, false);
    }

    internal static async Task<string?> ExtractGoogleErrorReasonAndPreserveBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return null;
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var preservedContent = new ByteArrayContent(bytes);
        foreach (var header in response.Content.Headers)
        {
            preservedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content.Dispose();
        response.Content = preservedContent;

        return ParseGoogleErrorReason(bytes);
    }

    internal static string? ParseGoogleErrorReason(ReadOnlySpan<byte> jsonBytes)
    {
        if (jsonBytes.IsEmpty)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes.ToArray());
            if (doc.RootElement.TryGetProperty("error", out var errorEl) &&
                errorEl.TryGetProperty("errors", out var errorsEl) &&
                errorsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errorsEl.EnumerateArray())
                {
                    if (item.TryGetProperty("reason", out var reasonEl) &&
                        reasonEl.ValueKind == JsonValueKind.String)
                    {
                        return reasonEl.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body
        }

        return null;
    }

    private TimeSpan ComputeDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            TimeSpan? explicitDelay = null;
            if (retryAfter.Delta.HasValue)
            {
                explicitDelay = retryAfter.Delta.Value;
            }
            else if (retryAfter.Date.HasValue)
            {
                explicitDelay = retryAfter.Date.Value - _timeProvider.GetUtcNow();
            }

            if (explicitDelay.HasValue)
            {
                if (explicitDelay.Value <= TimeSpan.Zero)
                {
                    return TimeSpan.Zero;
                }

                return explicitDelay.Value <= _options.MaxRetryAfter
                    ? explicitDelay.Value
                    : _options.MaxRetryAfter;
            }
        }

        return ComputeExponentialBackoff(attempt);
    }

    private TimeSpan ComputeExponentialBackoff(int attempt)
    {
        var baseMs = _options.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt);
        var cappedMs = Math.Min(baseMs, _options.MaxDelay.TotalMilliseconds);
        var jitterFactor = Math.Clamp(_jitterRandom(), 0.0, 1.0);
        var jitterMs = cappedMs * 0.25 * jitterFactor;
        var totalMs = Math.Min(cappedMs + jitterMs, _options.MaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(totalMs);
    }

    private static HttpRequestMessage BuildRetryRequest(
        HttpRequestMessage original,
        byte[]? cachedSmallBody,
        KeyValuePair<string, IEnumerable<string>>[]? cachedContentHeaders)
    {
        if (original.Content is IRetriableHttpContent retriable)
        {
            var clone = CloneRequestHead(original);
            clone.Content = retriable.CreateRetryContent();
            return clone;
        }

        return BuildRequestFromCachedBytes(original, cachedSmallBody, cachedContentHeaders);
    }

    private static HttpRequestMessage BuildRequestFromCachedBytes(
        HttpRequestMessage original,
        byte[]? cachedBody,
        KeyValuePair<string, IEnumerable<string>>[]? cachedContentHeaders)
    {
        var clone = CloneRequestHead(original);
        if (cachedBody is not null)
        {
            var contentClone = new ByteArrayContent(cachedBody);
            if (cachedContentHeaders is not null)
            {
                foreach (var header in cachedContentHeaders)
                {
                    contentClone.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            clone.Content = contentClone;
        }

        return clone;
    }

    private static HttpRequestMessage CloneRequestHead(HttpRequestMessage original)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };

        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }
}
