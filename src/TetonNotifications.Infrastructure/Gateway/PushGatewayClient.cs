using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TetonNotifications.Application;

namespace TetonNotifications.Infrastructure.Gateway;

public sealed class PushGatewayClient(
    HttpClient httpClient,
    IOptions<GatewayOptions> options,
    TimeProvider timeProvider,
    ILogger<PushGatewayClient> logger) : IPushGateway
{
    private readonly GatewayOptions _options = options.Value;

    public async Task<GatewayResult> SendAsync(PushMessage message, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(_options.RequestTimeoutMs));
        try
        {
            var request = new GatewayRequest(
                message.DeviceToken,
                message.Platform.ToString().ToLowerInvariant(),
                message.EventId,
                message.Title,
                message.Body,
                message.Priority.ToString().ToLowerInvariant(),
                message.CallbackUrl.ToString());
            var payload = JsonSerializer.SerializeToUtf8Bytes(request);
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await httpClient.PostAsync("push", content, timeout.Token);
            var duration = Stopwatch.GetElapsedTime(started);
            var status = (int)response.StatusCode;
            var error = response.IsSuccessStatusCode
                ? null
                : Sanitize(await response.Content.ReadAsStringAsync(cancellationToken));

            if (response.IsSuccessStatusCode)
            {
                return new GatewayResult(GatewayOutcome.Accepted, status, null, null, null, duration);
            }

            if (response.StatusCode == HttpStatusCode.Gone)
            {
                return new GatewayResult(
                    GatewayOutcome.TokenExpired,
                    status,
                    null,
                    "token_expired",
                    error,
                    duration);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var rawRetryAfter = response.Headers.TryGetValues("Retry-After", out var values)
                    ? values.FirstOrDefault()
                    : null;
                var retryAfter = RetryPolicy.ParseRetryAfter(rawRetryAfter, timeProvider.GetUtcNow());
                return new GatewayResult(
                    GatewayOutcome.RateLimited,
                    status,
                    retryAfter,
                    "rate_limited",
                    error,
                    duration);
            }

            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
            {
                return new GatewayResult(
                    GatewayOutcome.TransientFailure,
                    status,
                    null,
                    "gateway_transient",
                    error,
                    duration);
            }

            return new GatewayResult(
                GatewayOutcome.PermanentRejection,
                status,
                null,
                "gateway_rejected",
                error,
                duration);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new GatewayResult(
                GatewayOutcome.AmbiguousTimeout,
                null,
                null,
                "gateway_timeout",
                "The gateway did not respond before the configured timeout.",
                Stopwatch.GetElapsedTime(started));
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(
                exception,
                "Gateway connection failed for EventId {EventId} TokenRef {TokenRef}",
                message.EventId,
                TokenReference.Create(message.DeviceToken));
            return new GatewayResult(
                GatewayOutcome.TransientFailure,
                null,
                null,
                "gateway_connection",
                Sanitize(exception.Message),
                Stopwatch.GetElapsedTime(started));
        }
    }

    private static string? Sanitize(string? message) =>
        string.IsNullOrWhiteSpace(message) ? null : message[..Math.Min(message.Length, 512)];

    private sealed record GatewayRequest(
        [property: JsonPropertyName("device_token")] string DeviceToken,
        [property: JsonPropertyName("platform")] string Platform,
        [property: JsonPropertyName("event_id")] string EventId,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("priority")] string Priority,
        [property: JsonPropertyName("callback_url")] string CallbackUrl);
}
