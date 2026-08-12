namespace TetonNotifications.Domain;

public sealed class RecipientSequence
{
    public required string UserId { get; set; }
    public long LastAssignedSequence { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class NotificationEvent
{
    public required string EventId { get; set; }
    public required string RecipientUserId { get; set; }
    public long RecipientSequence { get; set; }
    public required string Title { get; set; }
    public required string Body { get; set; }
    public NotificationPriority Priority { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
    public required string PayloadHash { get; set; }
    public NotificationEventStatus Status { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public List<NotificationDelivery> Deliveries { get; set; } = [];
}

public sealed class RegisteredDevice
{
    public required string Token { get; set; }
    public required string UserId { get; set; }
    public DevicePlatform Platform { get; set; }
    public bool IsActive { get; set; }
    public long RegistrationVersion { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? InvalidatedAt { get; set; }
    public string? InvalidationReason { get; set; }
}

public sealed class NotificationDelivery
{
    public Guid DeliveryId { get; set; }
    public required string EventId { get; set; }
    public NotificationEvent Event { get; set; } = null!;
    public required string DeviceToken { get; set; }
    public DevicePlatform PlatformSnapshot { get; set; }
    public long DeviceRegistrationVersion { get; set; }
    public DeliveryStatus Status { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeasedUntil { get; set; }
    public DateTimeOffset? FirstAttemptAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? AcceptedByGatewayAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public int? LastGatewayStatus { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastErrorMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<DeliveryAttempt> Attempts { get; set; } = [];
}

public sealed class DeliveryAttempt
{
    public Guid AttemptId { get; set; }
    public Guid DeliveryId { get; set; }
    public NotificationDelivery Delivery { get; set; } = null!;
    public int AttemptNumber { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public AttemptOutcome Outcome { get; set; }
    public int? HttpStatus { get; set; }
    public DateTimeOffset? RetryAfter { get; set; }
    public long? DurationMs { get; set; }
    public string? ErrorCategory { get; set; }
}
