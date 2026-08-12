using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TetonNotifications.Application;
using TetonNotifications.Domain;
using TetonNotifications.Infrastructure;
using TetonNotifications.Infrastructure.Gateway;

namespace TetonNotifications.UnitTests;

public sealed class PushGatewayClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.Accepted, GatewayOutcome.Accepted)]
    [InlineData(HttpStatusCode.Gone, GatewayOutcome.TokenExpired)]
    [InlineData(HttpStatusCode.ServiceUnavailable, GatewayOutcome.TransientFailure)]
    [InlineData(HttpStatusCode.BadRequest, GatewayOutcome.PermanentRejection)]
    public async Task HttpResponses_AreClassifiedByDeliverySemantics(
        HttpStatusCode statusCode,
        GatewayOutcome expected)
    {
        using var client = CreateClient((_, _) => Task.FromResult(Response(statusCode)));

        var result = await client.Gateway.SendAsync(Message(), CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal((int)statusCode, result.HttpStatus);
    }

    [Fact]
    public async Task RateLimit_HonorsRetryAfter()
    {
        var now = new DateTimeOffset(2026, 5, 23, 18, 53, 49, TimeSpan.Zero);
        using var client = CreateClient((_, _) =>
        {
            var response = Response(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "2");
            return Task.FromResult(response);
        }, new FixedTimeProvider(now));

        var result = await client.Gateway.SendAsync(Message(), CancellationToken.None);

        Assert.Equal(GatewayOutcome.RateLimited, result.Outcome);
        Assert.Equal(now.AddSeconds(2), result.RetryAfter);
    }

    [Fact]
    public async Task ConnectionFailure_RemainsRetryable()
    {
        using var client = CreateClient((_, _) => throw new HttpRequestException("gateway unavailable"));

        var result = await client.Gateway.SendAsync(Message(), CancellationToken.None);

        Assert.Equal(GatewayOutcome.TransientFailure, result.Outcome);
        Assert.Equal("gateway_connection", result.ErrorCode);
    }

    [Fact]
    public async Task ClientTimeout_IsReportedAsAmbiguous()
    {
        using var client = CreateClient(
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return Response(HttpStatusCode.Accepted);
            },
            requestTimeoutMs: 25);

        var result = await client.Gateway.SendAsync(Message(), CancellationToken.None);

        Assert.Equal(GatewayOutcome.AmbiguousTimeout, result.Outcome);
        Assert.Equal("gateway_timeout", result.ErrorCode);
    }

    private static GatewayClientOwner CreateClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        TimeProvider? timeProvider = null,
        int requestTimeoutMs = 1_000)
    {
        var httpClient = new HttpClient(new StubHandler(send))
        {
            BaseAddress = new Uri("http://gateway.test/")
        };
        return new GatewayClientOwner(
            httpClient,
            new PushGatewayClient(
                httpClient,
                Options.Create(new GatewayOptions { RequestTimeoutMs = requestTimeoutMs }),
                timeProvider ?? TimeProvider.System,
                NullLogger<PushGatewayClient>.Instance));
    }

    private static HttpResponseMessage Response(HttpStatusCode statusCode) => new(statusCode)
    {
        Content = new StringContent("{}")
    };

    private static PushMessage Message() => new(
        "token_1",
        DevicePlatform.Ios,
        "evt_1",
        "Title",
        "Body",
        NotificationPriority.High,
        new Uri("http://service.test/callbacks/push"));

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class GatewayClientOwner(HttpClient httpClient, PushGatewayClient gateway) : IDisposable
    {
        public PushGatewayClient Gateway { get; } = gateway;

        public void Dispose() => httpClient.Dispose();
    }
}
