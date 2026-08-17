namespace TetonNotifications.Infrastructure;

public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";
    public string BaseUrl { get; set; } = "http://localhost:9000";
    public string CallbackBaseUrl { get; set; } = "http://localhost:9090";
    public int RequestTimeoutMs { get; set; } = 8000;
}

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";
    public int MaxConcurrency { get; set; } = 256;
    public int ReservedHighPriorityConcurrency { get; set; } = 32;
    public int PollIntervalMs { get; set; } = 100;
    public int LeaseDurationSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 64;
}

public sealed class RetryOptions
{
    public const string SectionName = "Retry";
    public int BaseDelayMs { get; set; } = 100;
    public int MaxDelayMs { get; set; } = 10_000;
    public double HighPriorityDelayFactor { get; set; } = 0.5;
}
