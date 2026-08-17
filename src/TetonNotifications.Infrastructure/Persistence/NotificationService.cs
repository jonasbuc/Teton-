using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TetonNotifications.Application;
using TetonNotifications.Domain;

namespace TetonNotifications.Infrastructure.Persistence;

public sealed class NotificationService(
    IDbContextFactory<NotificationsDbContext> dbContextFactory,
    TimeProvider timeProvider,
    NotificationMetrics metrics) : INotificationService
{
    public async Task<NotifyResult> AcceptAsync(NotifyCommand command, CancellationToken cancellationToken)
    {
        var payloadHash = PayloadFingerprint.Compute(command);
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Same-event requests serialize here; a hash collision only delays an unrelated event.
            await AcquireEventLockAsync(context, transaction, command.EventId, cancellationToken);
            var existingHash = await context.NotificationEvents
                .AsNoTracking()
                .Where(x => x.EventId == command.EventId)
                .Select(x => x.PayloadHash)
                .SingleOrDefaultAsync(cancellationToken);
            if (existingHash is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return ResolveExisting(command.EventId, payloadHash, existingHash);
            }

            var sequence = await AssignSequenceAsync(context, transaction, command.RecipientUserId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            // The share lock makes the device snapshot serialize with registration, removal, and 410 invalidation.
            // Without it, an event could commit an obsolete registration version just after invalidation scanned.
            var devices = await context.Devices
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM devices
                    WHERE user_id = {command.RecipientUserId}
                      AND is_active = TRUE
                    ORDER BY token
                    FOR SHARE
                    """)
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            var notification = new NotificationEvent
            {
                EventId = command.EventId,
                RecipientUserId = command.RecipientUserId,
                RecipientSequence = sequence,
                Title = command.Title,
                Body = command.Body,
                Priority = command.Priority,
                OccurredAt = command.OccurredAt.ToUniversalTime(),
                AcceptedAt = now,
                PayloadHash = payloadHash,
                Status = devices.Count == 0
                    ? NotificationEventStatus.CompletedNoDevices
                    : NotificationEventStatus.Pending,
                CompletedAt = devices.Count == 0 ? now : null
            };

            foreach (var device in devices)
            {
                notification.Deliveries.Add(new NotificationDelivery
                {
                    DeliveryId = Guid.NewGuid(),
                    EventId = command.EventId,
                    DeviceToken = device.Token,
                    PlatformSnapshot = device.Platform,
                    DeviceRegistrationVersion = device.RegistrationVersion,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }

            context.NotificationEvents.Add(notification);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            metrics.NotificationReceived(command.Priority);
            return new NotifyResult(command.EventId, IsDuplicate: false);
        }
        catch (DbUpdateException exception) when (IsEventIdViolation(exception))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await using var conflictContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var winnerHash = await conflictContext.NotificationEvents
                .AsNoTracking()
                .Where(x => x.EventId == command.EventId)
                .Select(x => x.PayloadHash)
                .SingleAsync(cancellationToken);
            return ResolveExisting(command.EventId, payloadHash, winnerHash);
        }
    }

    public async Task RegisterDeviceAsync(RegisterDeviceCommand command, CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO devices
                (token, user_id, platform, is_active, registration_version, registered_at, updated_at, invalidated_at, invalidation_reason)
            VALUES
                ({command.Token}, {command.UserId}, {command.Platform.ToString().ToLowerInvariant()}, TRUE, 1, {now}, {now}, NULL, NULL)
            ON CONFLICT (token) DO UPDATE SET
                user_id = EXCLUDED.user_id,
                platform = EXCLUDED.platform,
                is_active = TRUE,
                registration_version = devices.registration_version + 1,
                registered_at = EXCLUDED.registered_at,
                updated_at = EXCLUDED.updated_at,
                invalidated_at = NULL,
                invalidation_reason = NULL
            WHERE NOT (
                devices.is_active
                AND devices.user_id = EXCLUDED.user_id
                AND devices.platform = EXCLUDED.platform)
            """, cancellationToken);
    }

    public async Task RemoveDeviceAsync(string token, CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        await context.Devices
            .Where(x => x.Token == token && x.IsActive)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.IsActive, false)
                .SetProperty(x => x.RegistrationVersion, x => x.RegistrationVersion + 1)
                .SetProperty(x => x.InvalidatedAt, now)
                .SetProperty(x => x.InvalidationReason, "explicit_removal")
                .SetProperty(x => x.UpdatedAt, now), cancellationToken);
    }

    public async Task<EventDiagnostics?> GetEventAsync(string eventId, CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await context.NotificationEvents
            .AsNoTracking()
            .AsSplitQuery()
            .Where(x => x.EventId == eventId)
            .Select(x => new EventDiagnostics(
                x.EventId,
                x.RecipientUserId,
                x.Priority,
                x.OccurredAt,
                x.AcceptedAt,
                x.RecipientSequence,
                x.Status,
                x.CompletedAt,
                x.Deliveries
                    .OrderBy(d => d.DeviceToken)
                    .Select(d => new DeliveryDiagnostics(
                        d.DeviceToken,
                        d.PlatformSnapshot,
                        d.Status,
                        d.AttemptCount,
                        d.LastGatewayStatus,
                        d.LastErrorCode,
                        d.LastErrorMessage,
                        d.AcceptedByGatewayAt,
                        d.ConfirmedAt,
                        d.Attempts
                            .OrderBy(a => a.AttemptNumber)
                            .Select(a => new AttemptDiagnostics(
                                a.AttemptNumber,
                                a.StartedAt,
                                a.CompletedAt,
                                a.Outcome,
                                a.HttpStatus,
                                a.RetryAfter,
                                a.DurationMs,
                                a.ErrorCategory))
                            .ToList()))
                    .ToList()))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<CallbackResult> ConfirmAsync(
        PushCallbackCommand command,
        CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var notification = await context.NotificationEvents
            .FromSqlInterpolated($"SELECT * FROM notification_events WHERE event_id = {command.EventId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (notification is null)
        {
            return CallbackResult.UnknownDelivery;
        }

        var delivery = await context.Deliveries.SingleOrDefaultAsync(
            x => x.EventId == command.EventId && x.DeviceToken == command.DeviceToken,
            cancellationToken);
        if (delivery is null)
        {
            return CallbackResult.UnknownDelivery;
        }

        if (!DeliveryState.CanConfirm(delivery.Status))
        {
            return delivery.Status == DeliveryStatus.Confirmed
                ? CallbackResult.Confirmed
                : CallbackResult.AlreadyTerminal;
        }

        var now = timeProvider.GetUtcNow();
        var previousStatus = delivery.Status;
        delivery.Status = DeliveryStatus.Confirmed;
        delivery.ConfirmedAt = command.DeliveredAt.ToUniversalTime();
        delivery.UpdatedAt = now;
        delivery.LeaseOwner = null;
        delivery.LeasedUntil = null;
        await context.DeliveryAttempts
            .Where(x => x.DeliveryId == delivery.DeliveryId && x.Outcome == AttemptOutcome.InProgress)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Outcome, AttemptOutcome.ConfirmedByCallback)
                .SetProperty(x => x.CompletedAt, now), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await CompleteEventIfTerminalAsync(context, notification, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        metrics.DeliveryConfirmed(
            command.DeliveredAt.ToUniversalTime() - notification.AcceptedAt,
            delivery.AcceptedByGatewayAt is { } acceptedAt ? now - acceptedAt : null,
            delivery.AttemptCount,
            becameTerminal: previousStatus == DeliveryStatus.Pending);
        return CallbackResult.Confirmed;
    }

    private NotifyResult ResolveExisting(string eventId, string payloadHash, string existingHash)
    {
        if (!CryptographicEquals(payloadHash, existingHash))
        {
            metrics.NotificationConflicted();
            throw new EventIdConflictException(eventId);
        }

        metrics.NotificationDeduplicated();
        return new NotifyResult(eventId, IsDuplicate: true);
    }

    private static bool CryptographicEquals(string left, string right) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(left),
            System.Text.Encoding.ASCII.GetBytes(right));

    private static bool IsEventIdViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "pk_notification_events"
        };

    private static async Task AcquireEventLockAsync(
        NotificationsDbContext context,
        IDbContextTransaction transaction,
        string eventId,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@event_id, 0));";
        command.Parameters.AddWithValue("event_id", eventId);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<long> AssignSequenceAsync(
        NotificationsDbContext context,
        IDbContextTransaction transaction,
        string userId,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        command.CommandText = """
            INSERT INTO user_streams (user_id, last_assigned_sequence, created_at, updated_at)
            VALUES (@user_id, 1, now(), now())
            ON CONFLICT (user_id) DO UPDATE SET
                last_assigned_sequence = user_streams.last_assigned_sequence + 1,
                updated_at = now()
            RETURNING last_assigned_sequence;
            """;
        command.Parameters.AddWithValue("user_id", userId);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static async Task CompleteEventIfTerminalAsync(
        NotificationsDbContext context,
        NotificationEvent notification,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var anyPending = await context.Deliveries
            .AnyAsync(x => x.EventId == notification.EventId && x.Status == DeliveryStatus.Pending, cancellationToken);
        if (anyPending)
        {
            return;
        }

        var anyRejected = await context.Deliveries
            .AnyAsync(x => x.EventId == notification.EventId && x.Status == DeliveryStatus.Rejected, cancellationToken);
        notification.Status = anyRejected
            ? NotificationEventStatus.CompletedWithErrors
            : NotificationEventStatus.Completed;
        notification.CompletedAt ??= now;
        await context.SaveChangesAsync(cancellationToken);
    }
}
