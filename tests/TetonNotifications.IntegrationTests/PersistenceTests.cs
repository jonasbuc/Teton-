using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TetonNotifications.Application;
using TetonNotifications.Domain;
using TetonNotifications.Infrastructure;
using TetonNotifications.Infrastructure.Dispatch;
using TetonNotifications.Infrastructure.Persistence;

namespace TetonNotifications.IntegrationTests;

[Collection(PostgresTestSuite.Name)]
public sealed class PersistenceTests(PostgresFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ConcurrentDuplicateRequests_CreateOneEventAndOneDelivery()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios),
            CancellationToken.None);
        var command = Notification("evt_duplicate", "user_1", NotificationPriority.Normal);

        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ =>
            fixture.Notifications.AcceptAsync(command, CancellationToken.None)));

        Assert.Single(results.Where(x => !x.IsDuplicate));
        await using var context = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None);
        Assert.Equal(1, await context.NotificationEvents.CountAsync(CancellationToken.None));
        Assert.Equal(1, await context.Deliveries.CountAsync(CancellationToken.None));
        var stream = await context.UserStreams.SingleAsync(CancellationToken.None);
        Assert.Equal(1, stream.LastAssignedSequence);
    }

    [Fact]
    public async Task ReusedEventIdWithDifferentPayload_Conflicts()
    {
        var first = Notification("evt_conflict", "user_1", NotificationPriority.Normal);
        await fixture.Notifications.AcceptAsync(first, CancellationToken.None);
        var conflicting = first with { Body = "different" };

        await Assert.ThrowsAsync<EventIdConflictException>(() =>
            fixture.Notifications.AcceptAsync(conflicting, CancellationToken.None));
    }

    [Fact]
    public async Task EventWithoutDevices_CompletesImmediately()
    {
        await fixture.Notifications.AcceptAsync(
            Notification("evt_no_devices", "user_1", NotificationPriority.Normal),
            CancellationToken.None);

        var diagnostics = await fixture.Notifications.GetEventAsync(
            "evt_no_devices", CancellationToken.None);

        Assert.Equal(NotificationEventStatus.CompletedNoDevices, diagnostics!.Status);
        Assert.Empty(diagnostics.Devices);
        Assert.NotNull(diagnostics.CompletedAt);
    }

    [Fact]
    public async Task RepeatedDeviceRegistrationAndRemoval_AreIdempotent()
    {
        var registration = new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios);
        await fixture.Notifications.RegisterDeviceAsync(registration, CancellationToken.None);
        await fixture.Notifications.RegisterDeviceAsync(registration, CancellationToken.None);
        await using (var context = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            Assert.Equal(1, (await context.Devices.SingleAsync(CancellationToken.None)).RegistrationVersion);
        }

        await fixture.Notifications.RemoveDeviceAsync("token_1", CancellationToken.None);
        await fixture.Notifications.RemoveDeviceAsync("token_1", CancellationToken.None);
        await using var verification = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None);
        var device = await verification.Devices.SingleAsync(CancellationToken.None);
        Assert.False(device.IsActive);
        Assert.Equal(2, device.RegistrationVersion);
    }

    [Fact]
    public async Task AcceptanceSnapshot_SerializesWithDeviceInvalidation()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios),
            CancellationToken.None);
        await using var blocker = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None);
        await using var transaction = await blocker.Database.BeginTransactionAsync(CancellationToken.None);
        var device = await blocker.Devices
            .FromSqlInterpolated($"SELECT * FROM devices WHERE token = {"token_1"} FOR UPDATE")
            .SingleAsync(CancellationToken.None);

        var acceptance = fixture.Notifications.AcceptAsync(
            Notification("evt_snapshot_race", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        Assert.NotSame(acceptance, await Task.WhenAny(acceptance, Task.Delay(150)));

        device.IsActive = false;
        device.RegistrationVersion++;
        device.InvalidatedAt = DateTimeOffset.UtcNow;
        device.InvalidationReason = "test_invalidation";
        device.UpdatedAt = DateTimeOffset.UtcNow;
        await blocker.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        await acceptance;

        var diagnostic = await fixture.Notifications.GetEventAsync(
            "evt_snapshot_race", CancellationToken.None);
        Assert.Equal(NotificationEventStatus.CompletedNoDevices, diagnostic!.Status);
        Assert.Empty(diagnostic.Devices);
    }

    [Fact]
    public async Task EligibleHighPriorityEvent_BypassesOtherRecipientNormalBacklog()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_normal", "normal_token", DevicePlatform.Android),
            CancellationToken.None);
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_high", "high_token", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_normal", "user_normal", NotificationPriority.Normal),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_high", "user_high", NotificationPriority.High),
            CancellationToken.None);

        var high = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.HighOnly, 10, "worker:high", TimeSpan.FromSeconds(15), CancellationToken.None));

        Assert.Equal("evt_high", high.EventId);
    }

    [Fact]
    public async Task DifferentRecipients_AreClaimableTogether()
    {
        foreach (var user in new[] { "user_a", "user_b" })
        {
            await fixture.Notifications.RegisterDeviceAsync(
                new RegisterDeviceCommand(user, $"token_{user}", DevicePlatform.Web),
                CancellationToken.None);
            await fixture.Notifications.AcceptAsync(
                Notification($"evt_{user}", user, NotificationPriority.Normal),
                CancellationToken.None);
        }

        var claimed = await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 10, "worker:parallel", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Equal(2, claimed.Count);
        Assert.Equal(2, claimed.Select(x => x.RecipientUserId).Distinct().Count());
    }

    [Fact]
    public async Task HighPriorityEvent_CannotOvertakeEarlierNormalEventForSameRecipient()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Android),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_normal", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_high", "user_1", NotificationPriority.High),
            CancellationToken.None);

        Assert.Empty(await fixture.Deliveries.ClaimAsync(
            ClaimMode.HighOnly, 10, "worker:high", TimeSpan.FromSeconds(15), CancellationToken.None));
        var normal = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 10, "worker:normal", TimeSpan.FromSeconds(15), CancellationToken.None));
        Assert.Equal("evt_normal", normal.EventId);
        await fixture.Deliveries.PersistResultAsync(
            normal,
            Accepted(),
            null,
            CancellationToken.None);

        var high = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.HighOnly, 10, "worker:high2", TimeSpan.FromSeconds(15), CancellationToken.None));
        Assert.Equal("evt_high", high.EventId);
    }

    [Fact]
    public async Task TokenExpiry_InvalidatesVersionAndFutureEventsExcludeToken()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "expired_token", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "healthy_token", DevicePlatform.Web),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_first", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var claimed = await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 10, "worker:first", TimeSpan.FromSeconds(15), CancellationToken.None);

        var expired = Assert.Single(claimed, x => x.DeviceToken == "expired_token");
        var healthy = Assert.Single(claimed, x => x.DeviceToken == "healthy_token");
        await fixture.Deliveries.PersistResultAsync(
            expired,
            new GatewayResult(
                GatewayOutcome.TokenExpired,
                410,
                null,
                "token_expired",
                "expired",
                TimeSpan.FromMilliseconds(5)),
            null,
            CancellationToken.None);
        await fixture.Deliveries.PersistResultAsync(healthy, Accepted(), null, CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_second", "user_1", NotificationPriority.Normal),
            CancellationToken.None);

        await using var context = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None);
        Assert.False((await context.Devices.SingleAsync(
            x => x.Token == "expired_token",
            CancellationToken.None)).IsActive);
        var secondTokens = await context.Deliveries
            .Where(x => x.EventId == "evt_second")
            .Select(x => x.DeviceToken)
            .ToListAsync(CancellationToken.None);
        Assert.Equal(["healthy_token"], secondTokens);

        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "expired_token", DevicePlatform.Android),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_third", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var thirdTokens = await context.Deliveries
            .Where(x => x.EventId == "evt_third")
            .Select(x => x.DeviceToken)
            .OrderBy(x => x)
            .ToListAsync(CancellationToken.None);
        Assert.Equal(["expired_token", "healthy_token"], thirdTokens);
    }

    [Fact]
    public async Task TokenExpiry_ExpiresAllQueuedDeliveriesForTheSameRegistrationVersion()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "expired_token", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_first", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_second", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var expiredBefore = MetricValue(
            await fixture.Metrics.RenderPrometheusAsync(CancellationToken.None),
            "deliveries_expired_total");
        var first = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 10, "worker:expiry", TimeSpan.FromSeconds(15), CancellationToken.None));

        await fixture.Deliveries.PersistResultAsync(
            first,
            new GatewayResult(
                GatewayOutcome.TokenExpired,
                410,
                null,
                "token_expired",
                "expired",
                TimeSpan.FromMilliseconds(5)),
            null,
            CancellationToken.None);

        await using var context = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None);
        Assert.Equal(2, await context.Deliveries.CountAsync(
            x => x.Status == DeliveryStatus.Expired,
            CancellationToken.None));
        Assert.Equal(2, await context.NotificationEvents.CountAsync(
            x => x.Status == NotificationEventStatus.Completed,
            CancellationToken.None));
        var expiredAfter = MetricValue(
            await fixture.Metrics.RenderPrometheusAsync(CancellationToken.None),
            "deliveries_expired_total");
        Assert.Equal(2, expiredAfter - expiredBefore);
    }

    [Fact]
    public async Task TransientFailure_RemainsDurableUntilRetryIsDue()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_retry", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var first = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 1, "worker:first", TimeSpan.FromSeconds(15), CancellationToken.None));
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(1);
        await fixture.Deliveries.PersistResultAsync(
            first,
            new GatewayResult(
                GatewayOutcome.TransientFailure,
                503,
                null,
                "gateway_transient",
                "temporary",
                TimeSpan.FromMilliseconds(10)),
            retryAt,
            CancellationToken.None);

        Assert.Empty(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 1, "worker:early", TimeSpan.FromSeconds(15), CancellationToken.None));
        await using (var context = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            await context.Deliveries.Where(x => x.DeliveryId == first.DeliveryId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    x => x.NextAttemptAt,
                    DateTimeOffset.UtcNow.AddSeconds(-1)), CancellationToken.None);
        }

        var second = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 1, "worker:retry", TimeSpan.FromSeconds(15), CancellationToken.None));
        Assert.Equal(2, second.AttemptNumber);
    }

    [Fact]
    public async Task Dispatcher_HonorsRateLimitBeforeEventuallyAccepting()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_rate_limit", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var retryAfter = DateTimeOffset.UtcNow.AddMilliseconds(500);
        var gateway = new ScriptedGateway(
            GatewayFailure(GatewayOutcome.RateLimited, 429, retryAfter),
            Accepted());
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.CallCount >= 1, TimeSpan.FromSeconds(5));
            await Task.Delay(150);
            Assert.Equal(1, gateway.CallCount);
            await WaitUntilAsync(() => gateway.CallCount >= 2, TimeSpan.FromSeconds(5));
            Assert.True(gateway.CallTimes[1] >= retryAfter);
            await WaitForDeliveryStatusAsync("evt_rate_limit", DeliveryStatus.Accepted);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Dispatcher_RetriesTransientFailureUntilAccepted()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Android),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_transient", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var gateway = new ScriptedGateway(
            GatewayFailure(GatewayOutcome.TransientFailure, 503),
            Accepted());
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitForDeliveryStatusAsync("evt_transient", DeliveryStatus.Accepted);
            Assert.Equal(2, gateway.CallCount);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExpiredLease_IsReclaimedAndAudited()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_lease", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var first = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 1, "worker:dead", TimeSpan.FromSeconds(15), CancellationToken.None));
        await using (var context = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            await context.Deliveries.Where(x => x.DeliveryId == first.DeliveryId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    x => x.LeasedUntil,
                    DateTimeOffset.UtcNow.AddSeconds(-1)), CancellationToken.None);
        }

        var second = Assert.Single(await fixture.Deliveries.ClaimAsync(
            ClaimMode.NormalOnly, 1, "worker:new", TimeSpan.FromSeconds(15), CancellationToken.None));

        Assert.Equal(2, second.AttemptNumber);
        await using var verification = await fixture.DbFactory.CreateDbContextAsync(CancellationToken.None);
        Assert.Equal(
            AttemptOutcome.LeaseExpired,
            (await verification.DeliveryAttempts.SingleAsync(
                x => x.AttemptId == first.AttemptId,
                CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Callback_IsIdempotentAndNeverRegressesConfirmation()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("user_1", "token_1", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            Notification("evt_callback", "user_1", NotificationPriority.Normal),
            CancellationToken.None);
        var deliveredAt = DateTimeOffset.UtcNow;
        var callback = new PushCallbackCommand("evt_callback", "token_1", deliveredAt);

        Assert.Equal(CallbackResult.Confirmed, await fixture.Notifications.ConfirmAsync(
            callback, CancellationToken.None));
        Assert.Equal(CallbackResult.Confirmed, await fixture.Notifications.ConfirmAsync(
            callback, CancellationToken.None));

        var diagnostics = await fixture.Notifications.GetEventAsync(
            "evt_callback", CancellationToken.None);
        Assert.Equal(DeliveryStatus.Confirmed, Assert.Single(diagnostics!.Devices).Status);
    }

    private static NotifyCommand Notification(
        string eventId,
        string userId,
        NotificationPriority priority) => new(
        eventId,
        userId,
        "Test title",
        "Test body",
        priority,
        DateTimeOffset.UtcNow);

    private static GatewayResult Accepted() => new(
        GatewayOutcome.Accepted,
        202,
        null,
        null,
        null,
        TimeSpan.FromMilliseconds(10));

    private static GatewayResult GatewayFailure(
        GatewayOutcome outcome,
        int status,
        DateTimeOffset? retryAfter = null) => new(
        outcome,
        status,
        retryAfter,
        "scripted_failure",
        "scripted gateway failure",
        TimeSpan.FromMilliseconds(10));

    private DeliveryDispatcher CreateDispatcher(IPushGateway gateway) => new(
        fixture.Deliveries,
        gateway,
        Options.Create(new WorkerOptions
        {
            MaxConcurrency = 2,
            ReservedHighPriorityConcurrency = 1,
            BatchSize = 1,
            PollIntervalMs = 10,
            LeaseDurationSeconds = 15
        }),
        Options.Create(new RetryOptions
        {
            BaseDelayMs = 50,
            MaxDelayMs = 50,
            HighPriorityDelayFactor = 0.5
        }),
        Options.Create(new GatewayOptions
        {
            BaseUrl = "http://gateway.test",
            CallbackBaseUrl = "http://service.test",
            RequestTimeoutMs = 1_000
        }),
        TimeProvider.System,
        NullLogger<DeliveryDispatcher>.Instance);

    private async Task WaitForDeliveryStatusAsync(string eventId, DeliveryStatus expected)
    {
        await WaitUntilAsync(async () =>
        {
            var diagnostic = await fixture.Notifications.GetEventAsync(eventId, CancellationToken.None);
            return diagnostic?.Devices.Single().Status == expected;
        }, TimeSpan.FromSeconds(5));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Condition was not met within {timeout}.");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Condition was not met within {timeout}.");
    }

    private static long MetricValue(string metrics, string name)
    {
        var line = metrics.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(value => value.StartsWith(name + " ", StringComparison.Ordinal));
        return long.Parse(line[(name.Length + 1)..], CultureInfo.InvariantCulture);
    }

    private sealed class ScriptedGateway(params GatewayResult[] results) : IPushGateway
    {
        private readonly object _sync = new();
        private readonly Queue<GatewayResult> _results = new(results);
        private readonly List<DateTimeOffset> _callTimes = [];

        public int CallCount
        {
            get
            {
                lock (_sync)
                {
                    return _callTimes.Count;
                }
            }
        }

        public IReadOnlyList<DateTimeOffset> CallTimes
        {
            get
            {
                lock (_sync)
                {
                    return _callTimes.ToArray();
                }
            }
        }

        public Task<GatewayResult> SendAsync(PushMessage message, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                _callTimes.Add(DateTimeOffset.UtcNow);
                if (!_results.TryDequeue(out var result))
                {
                    throw new InvalidOperationException("The scripted gateway received an unexpected call.");
                }

                return Task.FromResult(result);
            }
        }
    }
}
