using TetonNotifications.Domain;

namespace TetonNotifications.Application;

public sealed record PushMessage(
    string DeviceToken,
    DevicePlatform Platform,
    string EventId,
    string Title,
    string Body,
    NotificationPriority Priority,
    Uri CallbackUrl);

public enum GatewayOutcome
{
    Accepted,
    TokenExpired,
    RateLimited,
    TransientFailure,
    AmbiguousTimeout,
    PermanentRejection
}

public sealed record GatewayResult(
    GatewayOutcome Outcome,
    int? HttpStatus,
    DateTimeOffset? RetryAfter,
    string? ErrorCode,
    string? ErrorMessage,
    TimeSpan Duration);

public interface IPushGateway
{
    Task<GatewayResult> SendAsync(PushMessage message, CancellationToken cancellationToken);
}

public enum ClaimMode
{
    HighOnly,
    NormalOnly
}

public sealed record DeliveryWorkItem(
    Guid DeliveryId,
    Guid AttemptId,
    int AttemptNumber,
    string EventId,
    string RecipientUserId,
    long RecipientSequence,
    string DeviceToken,
    DevicePlatform Platform,
    string Title,
    string Body,
    NotificationPriority Priority,
    string LeaseOwner,
    DateTimeOffset AcceptedAt,
    DateTimeOffset ClaimedAt,
    DateTimeOffset? RetryScheduledAt);

public interface IDeliveryStore
{
    Task<IReadOnlyList<DeliveryWorkItem>> ClaimAsync(
        ClaimMode mode,
        int count,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task PersistResultAsync(
        DeliveryWorkItem workItem,
        GatewayResult result,
        DateTimeOffset? nextAttemptAt,
        CancellationToken cancellationToken);
}
