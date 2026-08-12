using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TetonNotifications.Application;
using TetonNotifications.Domain;
using TetonNotifications.Infrastructure.Persistence;

namespace TetonNotifications.Infrastructure;

public sealed class NotificationMetrics : IDisposable
{
    private readonly IDbContextFactory<NotificationsDbContext> _dbContextFactory;
    private readonly Meter _meter;
    private readonly Counter<long> _received;
    private readonly Counter<long> _deduplicated;
    private readonly Counter<long> _conflicted;
    private readonly Counter<long> _claimed;
    private readonly Counter<long> _accepted;
    private readonly Counter<long> _confirmed;
    private readonly Counter<long> _expired;
    private readonly Counter<long> _rejected;
    private readonly Counter<long> _retried;
    private readonly Counter<long> _recovered;
    private readonly Counter<long> _gatewayAttempts;
    private readonly Histogram<double> _gatewayDuration;
    private readonly Histogram<double> _acceptanceToFirstAttempt;
    private readonly Histogram<double> _claimToGatewayStart;
    private readonly Histogram<double> _retryWait;
    private readonly Histogram<double> _acceptanceToGatewayAcceptance;
    private readonly Histogram<double> _gatewayAcceptanceToCallback;
    private readonly Histogram<double> _endToEndDuration;
    private readonly Histogram<long> _deliveryAttempts;
    private readonly ConcurrentDictionary<GatewayOutcome, long> _outcomes = new();
    private long _receivedValue;
    private long _deduplicatedValue;
    private long _conflictedValue;
    private long _claimedValue;
    private long _acceptedValue;
    private long _confirmedValue;
    private long _expiredValue;
    private long _rejectedValue;
    private long _retriedValue;
    private long _recoveredValue;
    private long _gatewayAttemptValue;
    private long _gatewayDurationTicks;
    private long _acceptanceToFirstAttemptCount;
    private long _acceptanceToFirstAttemptTicks;
    private long _claimToGatewayStartCount;
    private long _claimToGatewayStartTicks;
    private long _retryWaitCount;
    private long _retryWaitTicks;
    private long _acceptanceToGatewayAcceptanceCount;
    private long _acceptanceToGatewayAcceptanceTicks;
    private long _gatewayAcceptanceToCallbackCount;
    private long _gatewayAcceptanceToCallbackTicks;
    private long _endToEndCount;
    private long _endToEndDurationTicks;
    private long _deliveryAttemptCount;
    private long _deliveryAttemptSum;

    public NotificationMetrics(IDbContextFactory<NotificationsDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
        _meter = new Meter("TetonNotifications", "1.0.0");
        _received = _meter.CreateCounter<long>("notifications_received_total");
        _deduplicated = _meter.CreateCounter<long>("notifications_deduplicated_total");
        _conflicted = _meter.CreateCounter<long>("notifications_conflicted_total");
        _claimed = _meter.CreateCounter<long>("deliveries_claimed_total");
        _accepted = _meter.CreateCounter<long>("deliveries_accepted_total");
        _confirmed = _meter.CreateCounter<long>("deliveries_confirmed_total");
        _expired = _meter.CreateCounter<long>("deliveries_expired_total");
        _rejected = _meter.CreateCounter<long>("deliveries_rejected_total");
        _retried = _meter.CreateCounter<long>("deliveries_retried_total");
        _recovered = _meter.CreateCounter<long>("expired_leases_recovered_total");
        _gatewayAttempts = _meter.CreateCounter<long>("gateway_attempts_total");
        _gatewayDuration = _meter.CreateHistogram<double>("gateway_request_duration_seconds", "s");
        _acceptanceToFirstAttempt = _meter.CreateHistogram<double>("acceptance_to_first_attempt_seconds", "s");
        _claimToGatewayStart = _meter.CreateHistogram<double>("claim_to_gateway_start_seconds", "s");
        _retryWait = _meter.CreateHistogram<double>("retry_wait_seconds", "s");
        _acceptanceToGatewayAcceptance = _meter.CreateHistogram<double>(
            "acceptance_to_gateway_acceptance_seconds",
            "s");
        _gatewayAcceptanceToCallback = _meter.CreateHistogram<double>(
            "gateway_acceptance_to_callback_seconds",
            "s");
        _endToEndDuration = _meter.CreateHistogram<double>("delivery_end_to_end_seconds", "s");
        _deliveryAttempts = _meter.CreateHistogram<long>("delivery_attempts", "attempts");
    }

    public void NotificationReceived(NotificationPriority priority)
    {
        Interlocked.Increment(ref _receivedValue);
        _received.Add(1, new KeyValuePair<string, object?>("priority", Lower(priority)));
    }

    public void NotificationDeduplicated() => Increment(ref _deduplicatedValue, _deduplicated);
    public void NotificationConflicted() => Increment(ref _conflictedValue, _conflicted);

    public void DeliveriesClaimed(IReadOnlyCollection<DeliveryWorkItem> deliveries)
    {
        Interlocked.Add(ref _claimedValue, deliveries.Count);
        _claimed.Add(deliveries.Count);
        foreach (var delivery in deliveries)
        {
            if (delivery.AttemptNumber == 1)
            {
                RecordDuration(
                    delivery.ClaimedAt - delivery.AcceptedAt,
                    ref _acceptanceToFirstAttemptCount,
                    ref _acceptanceToFirstAttemptTicks,
                    _acceptanceToFirstAttempt);
            }
            else if (delivery.RetryScheduledAt is { } retryScheduledAt)
            {
                RecordDuration(
                    delivery.ClaimedAt - retryScheduledAt,
                    ref _retryWaitCount,
                    ref _retryWaitTicks,
                    _retryWait);
            }
        }
    }

    public void GatewayStarted(DeliveryWorkItem delivery, DateTimeOffset startedAt) =>
        RecordDuration(
            startedAt - delivery.ClaimedAt,
            ref _claimToGatewayStartCount,
            ref _claimToGatewayStartTicks,
            _claimToGatewayStart);

    public void DeliveryAccepted(int attemptCount)
    {
        Increment(ref _acceptedValue, _accepted);
        DeliveryBecameTerminal(attemptCount);
    }

    public void DeliveryConfirmed(
        TimeSpan endToEnd,
        TimeSpan? gatewayAcceptanceToCallback,
        int attemptCount,
        bool becameTerminal)
    {
        Increment(ref _confirmedValue, _confirmed);
        var nonNegativeDuration = endToEnd < TimeSpan.Zero ? TimeSpan.Zero : endToEnd;
        Interlocked.Increment(ref _endToEndCount);
        Interlocked.Add(ref _endToEndDurationTicks, nonNegativeDuration.Ticks);
        _endToEndDuration.Record(nonNegativeDuration.TotalSeconds);
        if (gatewayAcceptanceToCallback is { } callbackDuration)
        {
            RecordDuration(
                callbackDuration,
                ref _gatewayAcceptanceToCallbackCount,
                ref _gatewayAcceptanceToCallbackTicks,
                _gatewayAcceptanceToCallback);
        }

        if (becameTerminal)
        {
            // A callback may win the race with the HTTP response and be the first terminal transition.
            DeliveryBecameTerminal(attemptCount);
        }
    }

    public void DeliveriesExpired(IReadOnlyCollection<int> attemptCounts)
    {
        if (attemptCounts.Count == 0)
        {
            return;
        }

        Interlocked.Add(ref _expiredValue, attemptCounts.Count);
        _expired.Add(attemptCounts.Count);
        foreach (var attemptCount in attemptCounts)
        {
            DeliveryBecameTerminal(attemptCount);
        }
    }
    public void DeliveryRejected(int attemptCount)
    {
        Increment(ref _rejectedValue, _rejected);
        DeliveryBecameTerminal(attemptCount);
    }

    public void DeliveryRetried(GatewayOutcome outcome)
    {
        Interlocked.Increment(ref _retriedValue);
        _retried.Add(1, new KeyValuePair<string, object?>("outcome", Lower(outcome)));
    }

    public void LeasesRecovered(int count)
    {
        Interlocked.Add(ref _recoveredValue, count);
        _recovered.Add(count);
    }

    public void GatewayAttempt(DeliveryWorkItem delivery, GatewayResult result, DateTimeOffset completedAt)
    {
        Interlocked.Increment(ref _gatewayAttemptValue);
        Interlocked.Add(ref _gatewayDurationTicks, result.Duration.Ticks);
        _outcomes.AddOrUpdate(result.Outcome, 1, static (_, current) => current + 1);
        _gatewayAttempts.Add(1, new KeyValuePair<string, object?>("outcome", Lower(result.Outcome)));
        _gatewayDuration.Record(result.Duration.TotalSeconds, new KeyValuePair<string, object?>("outcome", Lower(result.Outcome)));
        if (result.Outcome == GatewayOutcome.Accepted)
        {
            RecordDuration(
                completedAt - delivery.AcceptedAt,
                ref _acceptanceToGatewayAcceptanceCount,
                ref _acceptanceToGatewayAcceptanceTicks,
                _acceptanceToGatewayAcceptance);
        }
    }

    public async Task<string> RenderPrometheusAsync(CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var pendingEvents = await context.NotificationEvents.CountAsync(
            x => x.Status == NotificationEventStatus.Pending, cancellationToken);
        var completedEvents = await context.NotificationEvents.CountAsync(
            x => x.Status != NotificationEventStatus.Pending, cancellationToken);
        var pendingDeliveries = await context.Deliveries.CountAsync(
            x => x.Status == DeliveryStatus.Pending, cancellationToken);
        var inflightDeliveries = await context.Deliveries.CountAsync(
            x => x.Status == DeliveryStatus.Pending && x.LeasedUntil > now, cancellationToken);
        var highReady = await ReadyEventCountAsync(context, NotificationPriority.High, now, cancellationToken);
        var normalReady = await ReadyEventCountAsync(context, NotificationPriority.Normal, now, cancellationToken);

        var builder = new StringBuilder(2048);
        Append(builder, "notifications_received_total", Volatile.Read(ref _receivedValue));
        Append(builder, "notifications_deduplicated_total", Volatile.Read(ref _deduplicatedValue));
        Append(builder, "notifications_conflicted_total", Volatile.Read(ref _conflictedValue));
        Append(builder, "notification_events_pending", pendingEvents);
        Append(builder, "notification_events_completed_total", completedEvents);
        Append(builder, "deliveries_pending", pendingDeliveries);
        Append(builder, "deliveries_inflight", inflightDeliveries);
        Append(builder, "deliveries_claimed_total", Volatile.Read(ref _claimedValue));
        Append(builder, "deliveries_accepted_total", Volatile.Read(ref _acceptedValue));
        Append(builder, "deliveries_confirmed_total", Volatile.Read(ref _confirmedValue));
        Append(builder, "deliveries_expired_total", Volatile.Read(ref _expiredValue));
        Append(builder, "deliveries_rejected_total", Volatile.Read(ref _rejectedValue));
        Append(builder, "deliveries_retried_total", Volatile.Read(ref _retriedValue));
        Append(builder, "high_priority_ready", highReady);
        Append(builder, "normal_priority_ready", normalReady);
        Append(builder, "expired_leases_recovered_total", Volatile.Read(ref _recoveredValue));
        foreach (var outcome in _outcomes.OrderBy(x => x.Key))
        {
            builder.Append("gateway_attempts_total{outcome=\"")
                .Append(Lower(outcome.Key))
                .Append("\"} ")
                .Append(outcome.Value.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        Append(builder, "gateway_request_duration_seconds_count", Volatile.Read(ref _gatewayAttemptValue));
        var durationSeconds = TimeSpan.FromTicks(Volatile.Read(ref _gatewayDurationTicks)).TotalSeconds;
        builder.Append("gateway_request_duration_seconds_sum ")
            .Append(durationSeconds.ToString("R", CultureInfo.InvariantCulture))
            .Append('\n');
        AppendDuration(
            builder,
            "acceptance_to_first_attempt_seconds",
            ref _acceptanceToFirstAttemptCount,
            ref _acceptanceToFirstAttemptTicks);
        AppendDuration(
            builder,
            "claim_to_gateway_start_seconds",
            ref _claimToGatewayStartCount,
            ref _claimToGatewayStartTicks);
        AppendDuration(builder, "retry_wait_seconds", ref _retryWaitCount, ref _retryWaitTicks);
        AppendDuration(
            builder,
            "acceptance_to_gateway_acceptance_seconds",
            ref _acceptanceToGatewayAcceptanceCount,
            ref _acceptanceToGatewayAcceptanceTicks);
        AppendDuration(
            builder,
            "gateway_acceptance_to_callback_seconds",
            ref _gatewayAcceptanceToCallbackCount,
            ref _gatewayAcceptanceToCallbackTicks);
        Append(builder, "delivery_end_to_end_seconds_count", Volatile.Read(ref _endToEndCount));
        var endToEndSeconds = TimeSpan.FromTicks(Volatile.Read(ref _endToEndDurationTicks)).TotalSeconds;
        builder.Append("delivery_end_to_end_seconds_sum ")
            .Append(endToEndSeconds.ToString("R", CultureInfo.InvariantCulture))
            .Append('\n');
        Append(builder, "delivery_attempts_count", Volatile.Read(ref _deliveryAttemptCount));
        Append(builder, "delivery_attempts_sum", Volatile.Read(ref _deliveryAttemptSum));
        return builder.ToString();
    }

    public void Dispose() => _meter.Dispose();

    private static void Increment(ref long field, Counter<long> counter)
    {
        Interlocked.Increment(ref field);
        counter.Add(1);
    }

    private void DeliveryBecameTerminal(int attemptCount)
    {
        var nonNegativeAttempts = Math.Max(0, attemptCount);
        Interlocked.Increment(ref _deliveryAttemptCount);
        Interlocked.Add(ref _deliveryAttemptSum, nonNegativeAttempts);
        _deliveryAttempts.Record(nonNegativeAttempts);
    }

    private static void RecordDuration(
        TimeSpan duration,
        ref long count,
        ref long ticks,
        Histogram<double> histogram)
    {
        var nonNegativeDuration = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
        Interlocked.Increment(ref count);
        Interlocked.Add(ref ticks, nonNegativeDuration.Ticks);
        histogram.Record(nonNegativeDuration.TotalSeconds);
    }

    private static void AppendDuration(StringBuilder builder, string name, ref long count, ref long ticks)
    {
        Append(builder, name + "_count", Volatile.Read(ref count));
        builder.Append(name)
            .Append("_sum ")
            .Append(TimeSpan.FromTicks(Volatile.Read(ref ticks)).TotalSeconds.ToString("R", CultureInfo.InvariantCulture))
            .Append('\n');
    }

    private static async Task<int> ReadyEventCountAsync(
        NotificationsDbContext context,
        NotificationPriority priority,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        await context.NotificationEvents.CountAsync(current =>
            current.Priority == priority &&
            current.Deliveries.Any(delivery =>
                delivery.Status == DeliveryStatus.Pending &&
                delivery.NextAttemptAt <= now &&
                (delivery.LeasedUntil == null || delivery.LeasedUntil <= now)) &&
            !context.NotificationEvents.Any(earlier =>
                earlier.RecipientUserId == current.RecipientUserId &&
                earlier.RecipientSequence < current.RecipientSequence &&
                earlier.Deliveries.Any(delivery => delivery.Status == DeliveryStatus.Pending)),
            cancellationToken);

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static void Append(StringBuilder builder, string name, long value) =>
        builder.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
}

public static class TokenReference
{
    public static string Create(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    public static string Redact(string token) =>
        token.Length <= 4 ? "****" : $"***{token[^4..]}";
}
