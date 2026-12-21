using System.Net;
using System.Text;
using DriveCopy.Core.Drive;
using Xunit;

namespace DriveCopy.Tests;

public sealed class RetryHandlerTests
{
    [Fact]
    public async Task TransientErrors_429WithRetryAfter_403RateLimit_503_AreRetriedAndRespectRetryAfter()
    {
        var recordedDelays = new List<TimeSpan>();
        var attempts = 0;

        var stub = new SequenceMessageHandler(_ =>
        {
            attempts++;
            return attempts switch
            {
                1 => CreateResponse(HttpStatusCode.TooManyRequests, retryAfterSeconds: 7),
                2 => CreateGoogleErrorResponse(HttpStatusCode.Forbidden, "rateLimitExceeded"),
                3 => CreateGoogleErrorResponse(HttpStatusCode.Forbidden, "userRateLimitExceeded"),
                4 => CreateResponse(HttpStatusCode.ServiceUnavailable),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") }
            };
        });

        var retryHandler = new TransientHttpRetryHandler(
            stub,
            new RetryPolicyOptions { MaxRetries = 5, BaseDelay = TimeSpan.FromMilliseconds(100) },
            delayAsync: (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
            jitterRandom: () => 0.0);

        using var client = new HttpClient(retryHandler);
        using var response = await client.GetAsync("http://localhost/drive/v3/files");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(5, attempts);
        Assert.Equal(4, recordedDelays.Count);
        Assert.Equal(TimeSpan.FromSeconds(7), recordedDelays[0]); // Exact Retry-After honored
        Assert.Equal(TimeSpan.FromMilliseconds(200), recordedDelays[1]); // 100 * 2^1
        Assert.Equal(TimeSpan.FromMilliseconds(400), recordedDelays[2]); // 100 * 2^2
        Assert.Equal(TimeSpan.FromMilliseconds(800), recordedDelays[3]); // 100 * 2^3
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "insufficientPermissions")]
    [InlineData(HttpStatusCode.Forbidden, "storageQuotaExceeded")]
    [InlineData(HttpStatusCode.NotFound, "notFound")]
    [InlineData(HttpStatusCode.BadRequest, "invalid")]
    [InlineData(HttpStatusCode.Unauthorized, "authError")]
    public async Task PermanentErrors_FailImmediatelyWithoutRetry(HttpStatusCode statusCode, string reason)
    {
        var attempts = 0;
        var stub = new SequenceMessageHandler(_ =>
        {
            attempts++;
            return CreateGoogleErrorResponse(statusCode, reason);
        });

        var retryHandler = new TransientHttpRetryHandler(
            stub,
            new RetryPolicyOptions { MaxRetries = 5 },
            delayAsync: (_, _) => Task.CompletedTask);

        using var client = new HttpClient(retryHandler);
        using var response = await client.GetAsync("http://localhost/drive/v3/files");

        Assert.Equal(statusCode, response.StatusCode);
        Assert.Equal(1, attempts);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(reason, body);
    }

    private static HttpResponseMessage CreateResponse(HttpStatusCode code, int? retryAfterSeconds = null)
    {
        var msg = new HttpResponseMessage(code);
        if (retryAfterSeconds.HasValue)
        {
            msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                TimeSpan.FromSeconds(retryAfterSeconds.Value));
        }

        return msg;
    }

    private static HttpResponseMessage CreateGoogleErrorResponse(HttpStatusCode code, string reason)
    {
        var json = $$"""
            {
              "error": {
                "code": {{(int)code}},
                "message": "{{reason}}",
                "errors": [{ "reason": "{{reason}}", "message": "{{reason}}" }]
              }
            }
            """;
        return new HttpResponseMessage(code)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class SequenceMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
