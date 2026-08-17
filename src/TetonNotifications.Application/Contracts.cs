using TetonNotifications.Domain;

namespace TetonNotifications.Application;

public sealed record NotifyCommand(
    string EventId,
    string RecipientUserId,
    string Title,
    string Body,
    NotificationPriority Priority,
    DateTimeOffset OccurredAt);

public sealed record NotifyResult(string EventId, bool IsDuplicate);

public sealed record RegisterDeviceCommand(
    string UserId,
    string Token,
    DevicePlatform Platform);

public sealed record PushCallbackCommand(
    string EventId,
    string DeviceToken,
    DateTimeOffset DeliveredAt);

public sealed record EventDiagnostics(
    string EventId,
    string RecipientUserId,
    NotificationPriority Priority,
    DateTimeOffset OccurredAt,
    DateTimeOffset AcceptedAt,
    long Sequence,
    NotificationEventStatus Status,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<DeliveryDiagnostics> Devices);

public sealed record DeliveryDiagnostics(
    string Token,
    DevicePlatform Platform,
    DeliveryStatus Status,
    int AttemptCount,
    int? LastGatewayStatus,
    string? LastErrorCode,
    string? LastError,
    DateTimeOffset? AcceptedByGatewayAt,
    DateTimeOffset? ConfirmedAt,
    IReadOnlyList<AttemptDiagnostics> Attempts);

public sealed record AttemptDiagnostics(
    int AttemptNumber,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    AttemptOutcome Outcome,
    int? HttpStatus,
    DateTimeOffset? RetryAfter,
    long? DurationMs,
    string? ErrorCategory);

public enum CallbackResult
{
    Confirmed,
    AlreadyTerminal,
    UnknownDelivery
}

public sealed class EventIdConflictException(string eventId)
    : Exception($"Event id '{eventId}' is already associated with a different notification.")
{
    public string EventId { get; } = eventId;
}

public interface INotificationService
{
    Task<NotifyResult> AcceptAsync(NotifyCommand command, CancellationToken cancellationToken);
    Task RegisterDeviceAsync(RegisterDeviceCommand command, CancellationToken cancellationToken);
    Task RemoveDeviceAsync(string token, CancellationToken cancellationToken);
    Task<EventDiagnostics?> GetEventAsync(string eventId, CancellationToken cancellationToken);
    Task<CallbackResult> ConfirmAsync(PushCallbackCommand command, CancellationToken cancellationToken);
}
