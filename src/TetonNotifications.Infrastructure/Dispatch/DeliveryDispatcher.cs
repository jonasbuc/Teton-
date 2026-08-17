using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TetonNotifications.Application;
using TetonNotifications.Domain;

namespace TetonNotifications.Infrastructure.Dispatch;

public sealed class DeliveryDispatcher : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("TetonNotifications.Dispatch");
    private readonly IDeliveryStore _store;
    private readonly IPushGateway _gateway;
    private readonly WorkerOptions _worker;
    private readonly RetryOptions _retry;
    private readonly GatewayOptions _gatewayOptions;
    private readonly TimeProvider _timeProvider;
    private readonly NotificationMetrics _metrics;
    private readonly ILogger<DeliveryDispatcher> _logger;
    private readonly Channel<DeliveryWorkItem> _high;
    private readonly Channel<DeliveryWorkItem> _normal;
    private readonly SemaphoreSlim _globalSlots;
    private readonly SemaphoreSlim _normalSlots;
    private readonly string _instanceId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public DeliveryDispatcher(
        IDeliveryStore store,
        IPushGateway gateway,
        IOptions<WorkerOptions> worker,
        IOptions<RetryOptions> retry,
        IOptions<GatewayOptions> gatewayOptions,
        TimeProvider timeProvider,
        NotificationMetrics metrics,
        ILogger<DeliveryDispatcher> logger)
    {
        _store = store;
        _gateway = gateway;
        _worker = worker.Value;
        _retry = retry.Value;
        _gatewayOptions = gatewayOptions.Value;
        _timeProvider = timeProvider;
        _metrics = metrics;
        _logger = logger;

        // Normal work receives only shared permits; reserved consumers and permits remain available to high priority.
        var sharedConcurrency = _worker.MaxConcurrency - _worker.ReservedHighPriorityConcurrency;
        _high = Channel.CreateBounded<DeliveryWorkItem>(new BoundedChannelOptions(_worker.MaxConcurrency)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = false
        });
        _normal = Channel.CreateBounded<DeliveryWorkItem>(new BoundedChannelOptions(sharedConcurrency)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = false
        });
        _globalSlots = new SemaphoreSlim(_worker.MaxConcurrency, _worker.MaxConcurrency);
        _normalSlots = new SemaphoreSlim(sharedConcurrency, sharedConcurrency);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = new List<Task>(_worker.MaxConcurrency);
        for (var index = 0; index < _worker.ReservedHighPriorityConcurrency; index++)
        {
            consumers.Add(ConsumeHighAsync(index, stoppingToken));
        }

        var sharedCount = _worker.MaxConcurrency - _worker.ReservedHighPriorityConcurrency;
        for (var index = 0; index < sharedCount; index++)
        {
            consumers.Add(ConsumeSharedAsync(index, stoppingToken));
        }

        try
        {
            await ScheduleAsync(stoppingToken);
        }
        finally
        {
            _high.Writer.TryComplete();
            _normal.Writer.TryComplete();
        }

        try
        {
            await Task.WhenAll(consumers);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Claims not completed during shutdown remain recoverable through their durable leases.
        }
    }

    private async Task ScheduleAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                claimed += await ClaimAndQueueHighAsync(cancellationToken);
                claimed += await ClaimAndQueueNormalAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to claim notification deliveries; polling will continue");
            }

            if (claimed == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_worker.PollIntervalMs), _timeProvider, cancellationToken);
            }
        }
    }

    private async Task<int> ClaimAndQueueHighAsync(CancellationToken cancellationToken)
    {
        var permits = TakeAvailable(_globalSlots, _worker.BatchSize);
        if (permits == 0)
        {
            return 0;
        }

        IReadOnlyList<DeliveryWorkItem> work;
        try
        {
            work = await _store.ClaimAsync(
                ClaimMode.HighOnly,
                permits,
                NewLeaseOwner(),
                TimeSpan.FromSeconds(_worker.LeaseDurationSeconds),
                cancellationToken);
        }
        catch
        {
            _globalSlots.Release(permits);
            throw;
        }

        ReleaseUnused(_globalSlots, permits - work.Count);
        foreach (var item in work)
        {
            await _high.Writer.WriteAsync(item, cancellationToken);
        }

        return work.Count;
    }

    private async Task<int> ClaimAndQueueNormalAsync(CancellationToken cancellationToken)
    {
        var permits = TakePairedPermits(_worker.BatchSize);
        if (permits == 0)
        {
            return 0;
        }

        IReadOnlyList<DeliveryWorkItem> work;
        try
        {
            work = await _store.ClaimAsync(
                ClaimMode.NormalOnly,
                permits,
                NewLeaseOwner(),
                TimeSpan.FromSeconds(_worker.LeaseDurationSeconds),
                cancellationToken);
        }
        catch
        {
            _globalSlots.Release(permits);
            _normalSlots.Release(permits);
            throw;
        }

        ReleaseUnused(_globalSlots, permits - work.Count);
        ReleaseUnused(_normalSlots, permits - work.Count);
        foreach (var item in work)
        {
            await _normal.Writer.WriteAsync(item, cancellationToken);
        }

        return work.Count;
    }

    private async Task ConsumeHighAsync(int workerNumber, CancellationToken cancellationToken)
    {
        await foreach (var workItem in _high.Reader.ReadAllAsync(cancellationToken))
        {
            await ProcessSafelyAsync(workItem, workerNumber, isNormal: false, cancellationToken);
        }
    }

    private async Task ConsumeSharedAsync(int workerNumber, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_high.Reader.TryRead(out var highItem))
            {
                await ProcessSafelyAsync(highItem, workerNumber, isNormal: false, cancellationToken);
                continue;
            }

            if (_normal.Reader.TryRead(out var normalItem))
            {
                await ProcessSafelyAsync(normalItem, workerNumber, isNormal: true, cancellationToken);
                continue;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), _timeProvider, cancellationToken);
        }
    }

    private async Task ProcessSafelyAsync(
        DeliveryWorkItem workItem,
        int workerNumber,
        bool isNormal,
        CancellationToken cancellationToken)
    {
        try
        {
            await ProcessAsync(workItem, workerNumber, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The durable lease makes interrupted work discoverable after restart.
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Delivery processing failed EventId {EventId} DeliveryId {DeliveryId} TokenRef {TokenRef}",
                workItem.EventId,
                workItem.DeliveryId,
                TokenReference.Create(workItem.DeviceToken));
        }
        finally
        {
            _globalSlots.Release();
            if (isNormal)
            {
                _normalSlots.Release();
            }
        }
    }

    private async Task ProcessAsync(
        DeliveryWorkItem workItem,
        int workerNumber,
        CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("gateway.send", ActivityKind.Client);
        activity?.SetTag("notification.event_id", workItem.EventId);
        activity?.SetTag("notification.delivery_id", workItem.DeliveryId);
        activity?.SetTag("notification.priority", workItem.Priority.ToString().ToLowerInvariant());

        var callbackUrl = new Uri(new Uri(EnsureTrailingSlash(_gatewayOptions.CallbackBaseUrl)), "callbacks/push");
        var message = new PushMessage(
            workItem.DeviceToken,
            workItem.Platform,
            workItem.EventId,
            workItem.Title,
            workItem.Body,
            workItem.Priority,
            callbackUrl);
        var gatewayStartedAt = _timeProvider.GetUtcNow();
        _metrics.GatewayStarted(workItem, gatewayStartedAt);
        var result = await _gateway.SendAsync(message, cancellationToken);
        var gatewayCompletedAt = _timeProvider.GetUtcNow();
        // Gateway-call telemetry counts the external request even if a callback
        // already won the durable state transition before this response arrived.
        _metrics.GatewayAttempt(workItem, result, gatewayCompletedAt);
        var nextAttemptAt = CalculateNextAttempt(workItem, result);
        var retryDelayMs = nextAttemptAt is { } retryAt
            ? Math.Max(0, (retryAt - _timeProvider.GetUtcNow()).TotalMilliseconds)
            : (double?)null;
        activity?.SetTag("http.response.status_code", result.HttpStatus);
        activity?.SetTag("notification.gateway_outcome", result.Outcome.ToString().ToLowerInvariant());
        activity?.SetTag("notification.gateway_duration_ms", result.Duration.TotalMilliseconds);

        _logger.Log(
            result.Outcome == GatewayOutcome.Accepted ? LogLevel.Debug : LogLevel.Information,
            "Gateway attempt completed EventId {EventId} RecipientUserId {RecipientUserId} RecipientSequence {RecipientSequence} DeliveryId {DeliveryId} TokenRef {TokenRef} Priority {Priority} Attempt {Attempt} GatewayStatus {GatewayStatus} Outcome {Outcome} RetryAt {RetryAt} RetryDelayMs {RetryDelayMs} LeaseOwner {LeaseOwner} DurationMs {DurationMs} Worker {Worker}",
            workItem.EventId,
            workItem.RecipientUserId,
            workItem.RecipientSequence,
            workItem.DeliveryId,
            TokenReference.Create(workItem.DeviceToken),
            workItem.Priority.ToString().ToLowerInvariant(),
            workItem.AttemptNumber,
            result.HttpStatus,
            result.Outcome.ToString().ToLowerInvariant(),
            nextAttemptAt,
            retryDelayMs,
            workItem.LeaseOwner,
            result.Duration.TotalMilliseconds,
            workerNumber);
        await _store.PersistResultAsync(workItem, result, nextAttemptAt, cancellationToken);
    }

    private DateTimeOffset? CalculateNextAttempt(DeliveryWorkItem workItem, GatewayResult result)
    {
        if (result.Outcome is not (
                GatewayOutcome.RateLimited or
                GatewayOutcome.TransientFailure or
                GatewayOutcome.AmbiguousTimeout))
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        if (result.Outcome == GatewayOutcome.RateLimited && result.RetryAfter is { } retryAfter)
        {
            return retryAfter < now ? now : retryAfter;
        }

        var delay = RetryPolicy.CalculateDelay(
            workItem.AttemptNumber,
            workItem.Priority,
            new RetrySettings(
                TimeSpan.FromMilliseconds(_retry.BaseDelayMs),
                TimeSpan.FromMilliseconds(_retry.MaxDelayMs),
                _retry.HighPriorityDelayFactor),
            Random.Shared.NextDouble());
        if (result.Outcome == GatewayOutcome.AmbiguousTimeout)
        {
            // Under load, an already-issued request can spend part of the local timeout queued
            // outside this process before the gateway observes it. Three timeout windows give its
            // acceptance callback time to settle durably before a potentially duplicate resend.
            var ambiguityWindow = TimeSpan.FromMilliseconds(_gatewayOptions.RequestTimeoutMs * 3L);
            if (delay < ambiguityWindow)
            {
                delay = ambiguityWindow;
            }
        }

        return now.Add(delay);
    }

    private int TakePairedPermits(int maximum)
    {
        var count = 0;
        while (count < maximum && _normalSlots.Wait(0))
        {
            if (!_globalSlots.Wait(0))
            {
                _normalSlots.Release();
                break;
            }

            count++;
        }

        return count;
    }

    private static int TakeAvailable(SemaphoreSlim semaphore, int maximum)
    {
        var count = 0;
        while (count < maximum && semaphore.Wait(0))
        {
            count++;
        }

        return count;
    }

    private static void ReleaseUnused(SemaphoreSlim semaphore, int count)
    {
        if (count > 0)
        {
            semaphore.Release(count);
        }
    }

    private string NewLeaseOwner() => $"{_instanceId}:{Guid.NewGuid():N}";

    private static string EnsureTrailingSlash(string value) => value.EndsWith('/') ? value : value + "/";
}
