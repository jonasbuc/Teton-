using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using TetonNotifications.Application;
using TetonNotifications.Domain;

namespace TetonNotifications.Infrastructure.Persistence;

public sealed class DeliveryStore(
    IDbContextFactory<NotificationsDbContext> dbContextFactory,
    TimeProvider timeProvider,
    NotificationMetrics metrics) : IDeliveryStore
{
    public async Task<IReadOnlyList<DeliveryWorkItem>> ClaimAsync(
        ClaimMode mode,
        int count,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return [];
        }

        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var claimedAt = timeProvider.GetUtcNow();
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        command.CommandText = """
            WITH stream_heads AS MATERIALIZED (
                SELECT e.recipient_user_id,
                       d.device_token,
                       min(recipient_sequence) AS recipient_sequence
                FROM deliveries d
                JOIN notification_events e ON e.event_id = d.event_id
                WHERE d.status = 'pending'
                GROUP BY e.recipient_user_id, d.device_token
            ),
            candidates AS (
                SELECT d.delivery_id,
                       d.updated_at AS previous_updated_at,
                       e.event_id,
                       e.recipient_user_id,
                       e.recipient_sequence,
                       e.accepted_at,
                       e.title,
                       e.body,
                       e.priority
                FROM deliveries d
                JOIN notification_events e ON e.event_id = d.event_id
                JOIN stream_heads head
                  ON head.recipient_user_id = e.recipient_user_id
                 AND head.device_token = d.device_token
                 AND head.recipient_sequence = e.recipient_sequence
                WHERE d.status = 'pending'
                  -- Retry timestamps originate from the application TimeProvider. Comparing them
                  -- with the same clock avoids delaying fresh work when the database host is behind.
                  AND d.next_attempt_at <= @claim_now
                  AND (d.leased_until IS NULL OR d.leased_until <= now())
                  AND e.priority = @priority
                  -- One head per recipient/device stream preserves device-observed order
                  -- without letting another device's slow delivery block this stream.
                ORDER BY e.accepted_at, e.recipient_sequence, d.created_at
                FOR UPDATE OF d SKIP LOCKED
                LIMIT @count
            )
            UPDATE deliveries d
            SET lease_owner = @lease_owner,
                leased_until = now() + @lease_duration,
                attempt_count = d.attempt_count + 1,
                first_attempt_at = COALESCE(d.first_attempt_at, @claim_now),
                last_attempt_at = @claim_now,
                updated_at = @claim_now
            FROM candidates c
            WHERE d.delivery_id = c.delivery_id
            RETURNING d.delivery_id,
                      d.attempt_count,
                      d.event_id,
                      c.recipient_user_id,
                      c.recipient_sequence,
                      d.device_token,
                      d.platform_snapshot,
                      c.title,
                      c.body,
                      c.priority,
                      c.accepted_at,
                      c.previous_updated_at;
            """;
        command.Parameters.AddWithValue("priority", mode == ClaimMode.HighOnly ? "high" : "normal");
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("lease_owner", leaseOwner);
        command.Parameters.AddWithValue("lease_duration", leaseDuration);
        command.Parameters.AddWithValue("claim_now", claimedAt);

        var claimed = new List<DeliveryWorkItem>(count);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(new DeliveryWorkItem(
                    reader.GetGuid(0),
                    Guid.NewGuid(),
                    reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetString(5),
                    Enum.Parse<DevicePlatform>(reader.GetString(6), ignoreCase: true),
                    reader.GetString(7),
                    reader.GetString(8),
                    Enum.Parse<NotificationPriority>(reader.GetString(9), ignoreCase: true),
                    leaseOwner,
                    reader.GetFieldValue<DateTimeOffset>(10),
                    claimedAt,
                    reader.GetInt32(1) > 1 ? reader.GetFieldValue<DateTimeOffset>(11) : null));
            }
        }

        if (claimed.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return claimed;
        }

        var deliveryIds = claimed.Select(x => x.DeliveryId).ToArray();
        var now = timeProvider.GetUtcNow();
        var recoveredAttempts = await context.DeliveryAttempts
            .Where(x => deliveryIds.Contains(x.DeliveryId) && x.Outcome == AttemptOutcome.InProgress)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Outcome, AttemptOutcome.LeaseExpired)
                .SetProperty(x => x.CompletedAt, now)
                .SetProperty(x => x.ErrorCategory, "lease_expired"), cancellationToken);
        context.DeliveryAttempts.AddRange(claimed.Select(item => new DeliveryAttempt
        {
            AttemptId = item.AttemptId,
            DeliveryId = item.DeliveryId,
            AttemptNumber = item.AttemptNumber,
            StartedAt = now,
            Outcome = AttemptOutcome.InProgress
        }));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (recoveredAttempts > 0)
        {
            metrics.LeasesRecovered(recoveredAttempts);
        }

        metrics.DeliveriesClaimed(claimed);
        return claimed;
    }

    public async Task PersistResultAsync(
        DeliveryWorkItem workItem,
        GatewayResult result,
        DateTimeOffset? nextAttemptAt,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var notification = await context.NotificationEvents
            .FromSqlInterpolated($"SELECT * FROM notification_events WHERE event_id = {workItem.EventId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        var delivery = await context.Deliveries
            .FromSqlInterpolated($"SELECT * FROM deliveries WHERE delivery_id = {workItem.DeliveryId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        var attempt = await context.DeliveryAttempts.SingleAsync(x => x.AttemptId == workItem.AttemptId, cancellationToken);

        if (attempt.Outcome != AttemptOutcome.InProgress ||
            delivery.LeaseOwner != workItem.LeaseOwner ||
            delivery.AttemptCount != workItem.AttemptNumber)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        var now = timeProvider.GetUtcNow();
        attempt.CompletedAt = now;
        attempt.Outcome = ToAttemptOutcome(result.Outcome);
        attempt.HttpStatus = result.HttpStatus;
        attempt.RetryAfter = result.RetryAfter;
        attempt.DurationMs = (long)Math.Round(result.Duration.TotalMilliseconds);
        attempt.ErrorCategory = result.ErrorCode;

        delivery.LastGatewayStatus = result.HttpStatus;
        delivery.LastErrorCode = result.ErrorCode;
        delivery.LastErrorMessage = Sanitize(result.ErrorMessage);
        delivery.UpdatedAt = now;
        IReadOnlyCollection<int>? expiredAttemptCounts = null;

        switch (result.Outcome)
        {
            case GatewayOutcome.Accepted:
                delivery.Status = DeliveryStatus.Accepted;
                delivery.AcceptedByGatewayAt = now;
                ReleaseLease(delivery);
                break;

            case GatewayOutcome.TokenExpired:
                expiredAttemptCounts = await ExpireTokenVersionAsync(
                    context,
                    delivery,
                    workItem.AttemptId,
                    result,
                    now,
                    cancellationToken);
                break;

            case GatewayOutcome.PermanentRejection:
                delivery.Status = DeliveryStatus.Rejected;
                ReleaseLease(delivery);
                break;

            case GatewayOutcome.RateLimited:
            case GatewayOutcome.TransientFailure:
            case GatewayOutcome.AmbiguousTimeout:
                delivery.Status = DeliveryStatus.Pending;
                delivery.NextAttemptAt = nextAttemptAt ?? now;
                ReleaseLease(delivery);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(result));
        }

        await context.SaveChangesAsync(cancellationToken);
        await NotificationService.CompleteEventIfTerminalAsync(context, notification, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        switch (result.Outcome)
        {
            case GatewayOutcome.Accepted:
                metrics.DeliveryAccepted(workItem.AttemptNumber);
                break;
            case GatewayOutcome.TokenExpired:
                metrics.DeliveriesExpired(expiredAttemptCounts!);
                break;
            case GatewayOutcome.PermanentRejection:
                metrics.DeliveryRejected(workItem.AttemptNumber);
                break;
            case GatewayOutcome.RateLimited:
            case GatewayOutcome.TransientFailure:
            case GatewayOutcome.AmbiguousTimeout:
                metrics.DeliveryRetried(result.Outcome);
                break;
        }
    }

    private static async Task<IReadOnlyCollection<int>> ExpireTokenVersionAsync(
        NotificationsDbContext context,
        NotificationDelivery current,
        Guid currentAttemptId,
        GatewayResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var device = await context.Devices
            .FromSqlInterpolated($"SELECT * FROM devices WHERE token = {current.DeviceToken} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (device is not null && device.RegistrationVersion == current.DeviceRegistrationVersion)
        {
            device.IsActive = false;
            device.InvalidatedAt = now;
            device.InvalidationReason = "gateway_410";
            device.UpdatedAt = now;
        }

        var affectedEventIds = await context.Deliveries
            .Where(x => x.DeviceToken == current.DeviceToken &&
                        x.DeviceRegistrationVersion == current.DeviceRegistrationVersion &&
                        x.Status == DeliveryStatus.Pending)
            .Select(x => x.EventId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (affectedEventIds.Count > 0)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT event_id
                FROM notification_events
                WHERE event_id = ANY ({affectedEventIds.ToArray()})
                ORDER BY recipient_user_id, recipient_sequence
                FOR UPDATE
                """, cancellationToken);
        }

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var expire = connection.CreateCommand();
        expire.Transaction = (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        expire.CommandText = """
            UPDATE deliveries
            SET status = 'expired',
                last_gateway_status = @gateway_status,
                last_error_code = @error_code,
                last_error_message = @error_message,
                lease_owner = NULL,
                leased_until = NULL,
                updated_at = @updated_at
            WHERE device_token = @device_token
              AND device_registration_version = @registration_version
              AND status = 'pending'
            RETURNING delivery_id, attempt_count;
            """;
        expire.Parameters.Add("gateway_status", NpgsqlDbType.Integer).Value =
            (object?)result.HttpStatus ?? DBNull.Value;
        expire.Parameters.Add("error_code", NpgsqlDbType.Text).Value =
            (object?)result.ErrorCode ?? DBNull.Value;
        expire.Parameters.Add("error_message", NpgsqlDbType.Text).Value =
            (object?)Sanitize(result.ErrorMessage) ?? DBNull.Value;
        expire.Parameters.AddWithValue("updated_at", now);
        expire.Parameters.AddWithValue("device_token", current.DeviceToken);
        expire.Parameters.AddWithValue("registration_version", current.DeviceRegistrationVersion);
        var expiredDeliveries = new List<ExpiredDelivery>();
        await using (var reader = await expire.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                expiredDeliveries.Add(new ExpiredDelivery(reader.GetGuid(0), reader.GetInt32(1)));
            }
        }

        var expiredDeliveryIds = expiredDeliveries.Select(x => x.DeliveryId).ToArray();
        if (expiredDeliveryIds.Length > 0)
        {
            await context.DeliveryAttempts
                .Where(x => expiredDeliveryIds.Contains(x.DeliveryId) &&
                            x.AttemptId != currentAttemptId &&
                            x.Outcome == AttemptOutcome.InProgress)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.Outcome, AttemptOutcome.CancelledByTokenExpiry)
                    .SetProperty(x => x.CompletedAt, now)
                    .SetProperty(x => x.ErrorCategory, "cancelled_by_token_expiry"), cancellationToken);
        }

        current.Status = DeliveryStatus.Expired;
        current.UpdatedAt = now;
        ReleaseLease(current);

        foreach (var eventId in affectedEventIds.Where(id => id != current.EventId))
        {
            var notification = await context.NotificationEvents.SingleAsync(x => x.EventId == eventId, cancellationToken);
            await NotificationService.CompleteEventIfTerminalAsync(context, notification, now, cancellationToken);
        }

        return expiredDeliveries.Select(x => x.AttemptCount).ToArray();
    }

    private static void ReleaseLease(NotificationDelivery delivery)
    {
        delivery.LeaseOwner = null;
        delivery.LeasedUntil = null;
    }

    private static AttemptOutcome ToAttemptOutcome(GatewayOutcome outcome) => outcome switch
    {
        GatewayOutcome.Accepted => AttemptOutcome.Accepted,
        GatewayOutcome.TokenExpired => AttemptOutcome.TokenExpired,
        GatewayOutcome.RateLimited => AttemptOutcome.RateLimited,
        GatewayOutcome.TransientFailure => AttemptOutcome.TransientFailure,
        GatewayOutcome.AmbiguousTimeout => AttemptOutcome.AmbiguousTimeout,
        GatewayOutcome.PermanentRejection => AttemptOutcome.PermanentRejection,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    private static string? Sanitize(string? message) =>
        string.IsNullOrWhiteSpace(message) ? null : message[..Math.Min(message.Length, 512)];

    private sealed record ExpiredDelivery(Guid DeliveryId, int AttemptCount);
}
