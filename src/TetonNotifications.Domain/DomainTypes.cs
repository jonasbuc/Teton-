namespace TetonNotifications.Domain;

public enum NotificationPriority
{
    Normal,
    High
}

public enum DevicePlatform
{
    Ios,
    Android,
    Web
}

public enum NotificationEventStatus
{
    Pending,
    Completed,
    CompletedNoDevices,
    CompletedWithErrors
}

public enum DeliveryStatus
{
    Pending,
    Accepted,
    Confirmed,
    Expired,
    Rejected
}

public enum AttemptOutcome
{
    InProgress,
    Accepted,
    ConfirmedByCallback,
    TokenExpired,
    RateLimited,
    TransientFailure,
    AmbiguousTimeout,
    PermanentRejection,
    LeaseExpired,
    CancelledByTokenExpiry
}

public static class DeliveryState
{
    public static bool IsTerminal(DeliveryStatus status) => status is
        DeliveryStatus.Accepted or
        DeliveryStatus.Confirmed or
        DeliveryStatus.Expired or
        DeliveryStatus.Rejected;

    public static bool CanConfirm(DeliveryStatus status) => status is
        DeliveryStatus.Pending or DeliveryStatus.Accepted;
}
