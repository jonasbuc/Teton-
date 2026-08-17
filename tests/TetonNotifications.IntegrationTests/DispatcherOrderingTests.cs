using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TetonNotifications.Application;
using TetonNotifications.Domain;
using TetonNotifications.Infrastructure;
using TetonNotifications.Infrastructure.Dispatch;

namespace TetonNotifications.IntegrationTests;

[Collection(PostgresTestSuite.Name)]
public sealed class DispatcherOrderingTests(PostgresFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SameRecipientSingleDevice_CompletesInSequenceDespiteDifferentGatewayDelays()
    {
        await RegisterAsync("user_1", "token_1");
        await AcceptAsync("order_a", "user_1", NotificationPriority.Normal);
        await AcceptAsync("order_b", "user_1", NotificationPriority.Normal);
        await AcceptAsync("order_c", "user_1", NotificationPriority.Normal);
        var delays = new Dictionary<string, TimeSpan>
        {
            ["order_a"] = TimeSpan.FromMilliseconds(120),
            ["order_b"] = TimeSpan.FromMilliseconds(20),
            ["order_c"] = TimeSpan.Zero
        };
        var gateway = new ControlledGateway(async (message, cancellationToken) =>
        {
            await Task.Delay(delays[message.EventId], cancellationToken);
            return Accepted();
        });
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.Successful.Count == 3);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }

        Assert.Equal(["order_a", "order_b", "order_c"], gateway.Started.Select(x => x.EventId));
        Assert.Equal(["order_a", "order_b", "order_c"], gateway.Successful.Select(x => x.EventId));
    }

    [Fact]
    public async Task SlowDevice_DoesNotBlockLaterEventForFastDevice()
    {
        await RegisterAsync("user_1", "slow_token");
        await RegisterAsync("user_1", "fast_token");
        await AcceptAsync("multi_a", "user_1", NotificationPriority.Normal);
        await AcceptAsync("multi_b", "user_1", NotificationPriority.Normal);
        var releaseSlowDevice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new ControlledGateway(async (message, cancellationToken) =>
        {
            if (message.EventId == "multi_a" && message.DeviceToken == "slow_token")
            {
                await releaseSlowDevice.Task.WaitAsync(cancellationToken);
            }

            return Accepted();
        });
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.Started.Count(x => x.EventId == "multi_a") == 2);
            await WaitUntilAsync(() => gateway.Successful.Any(
                x => x.EventId == "multi_b" && x.DeviceToken == "fast_token"));
            Assert.DoesNotContain(
                gateway.Started,
                x => x.EventId == "multi_b" && x.DeviceToken == "slow_token");

            releaseSlowDevice.SetResult();
            await WaitUntilAsync(() => gateway.Successful.Count(x => x.EventId == "multi_b") == 2);
        }
        finally
        {
            releaseSlowDevice.TrySetResult();
            await dispatcher.StopAsync(CancellationToken.None);
        }

        AssertDeviceOrder(gateway.Successful, "fast_token", "multi_a", "multi_b");
        AssertDeviceOrder(gateway.Successful, "slow_token", "multi_a", "multi_b");
    }

    [Fact]
    public async Task MultipleDevices_EachPreserveTheirOwnEventOrder()
    {
        foreach (var token in new[] { "phone", "tablet", "web" })
        {
            await RegisterAsync("user_1", token);
        }

        await AcceptAsync("devices_a", "user_1", NotificationPriority.Normal);
        await AcceptAsync("devices_b", "user_1", NotificationPriority.Normal);
        var delays = new Dictionary<string, TimeSpan>
        {
            ["phone"] = TimeSpan.FromMilliseconds(20),
            ["tablet"] = TimeSpan.FromMilliseconds(120),
            ["web"] = TimeSpan.FromMilliseconds(60)
        };
        var gateway = new ControlledGateway(async (message, cancellationToken) =>
        {
            if (message.EventId == "devices_a")
            {
                await Task.Delay(delays[message.DeviceToken], cancellationToken);
            }

            return Accepted();
        });
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.Successful.Count == 6);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }

        foreach (var token in delays.Keys)
        {
            AssertDeviceOrder(gateway.Successful, token, "devices_a", "devices_b");
        }
    }

    [Fact]
    public async Task SameRecipientHighPriority_DoesNotOvertakeEarlierNormalEvent()
    {
        await RegisterAsync("user_1", "token_1");
        await AcceptAsync("priority_normal", "user_1", NotificationPriority.Normal);
        await AcceptAsync("priority_high", "user_1", NotificationPriority.High);
        var releaseNormal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new ControlledGateway(async (message, cancellationToken) =>
        {
            if (message.EventId == "priority_normal")
            {
                await releaseNormal.Task.WaitAsync(cancellationToken);
            }

            return Accepted();
        });
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.Started.Any(x => x.EventId == "priority_normal"));
            await Task.Delay(100);
            Assert.DoesNotContain(gateway.Started, x => x.EventId == "priority_high");
            releaseNormal.SetResult();
            await WaitUntilAsync(() => gateway.Successful.Any(x => x.EventId == "priority_high"));
        }
        finally
        {
            releaseNormal.TrySetResult();
            await dispatcher.StopAsync(CancellationToken.None);
        }

        Assert.Equal(["priority_normal", "priority_high"], gateway.Successful.Select(x => x.EventId));
    }

    [Fact]
    public async Task SameDevice_TransientRetrySucceedsBeforeLaterEventStarts()
    {
        await RegisterAsync("user_1", "phone");
        await AcceptAsync("retry_a", "user_1", NotificationPriority.Normal);
        await AcceptAsync("retry_b", "user_1", NotificationPriority.Normal);
        var firstAttempt = true;
        var gateway = new ControlledGateway((message, _) =>
        {
            if (message.EventId == "retry_a" && firstAttempt)
            {
                firstAttempt = false;
                return Task.FromResult(new GatewayResult(
                    GatewayOutcome.TransientFailure,
                    503,
                    null,
                    "scripted_503",
                    "retry",
                    TimeSpan.FromMilliseconds(1)));
            }

            return Task.FromResult(Accepted());
        });
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.Successful.Count == 2);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }

        Assert.Equal(["retry_a", "retry_a", "retry_b"], gateway.Started.Select(x => x.EventId));
        Assert.Equal(["retry_a", "retry_b"], gateway.Successful.Select(x => x.EventId));
    }

    [Fact]
    public async Task DifferentRecipientHighPriority_UsesReservedCapacityDuringNormalBacklog()
    {
        await RegisterAsync("user_normal", "normal_token");
        await RegisterAsync("user_high", "high_token");
        await AcceptAsync("normal_backlog", "user_normal", NotificationPriority.Normal);
        await AcceptAsync("eligible_high", "user_high", NotificationPriority.High);
        var releaseNormal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new ControlledGateway(async (message, cancellationToken) =>
        {
            if (message.EventId == "normal_backlog")
            {
                await releaseNormal.Task.WaitAsync(cancellationToken);
            }

            return Accepted();
        });
        using var dispatcher = CreateDispatcher(gateway);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => gateway.Started.Any(x => x.EventId == "normal_backlog"));
            await WaitUntilAsync(() => gateway.Successful.Any(x => x.EventId == "eligible_high"));
            Assert.DoesNotContain(gateway.Successful, x => x.EventId == "normal_backlog");
        }
        finally
        {
            releaseNormal.TrySetResult();
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private Task RegisterAsync(string userId, string token) => fixture.Notifications.RegisterDeviceAsync(
        new RegisterDeviceCommand(userId, token, DevicePlatform.Ios),
        CancellationToken.None);

    private Task<NotifyResult> AcceptAsync(string eventId, string userId, NotificationPriority priority) =>
        fixture.Notifications.AcceptAsync(
            new NotifyCommand(eventId, userId, "Test title", "Test body", priority, DateTimeOffset.UtcNow),
            CancellationToken.None);

    private DeliveryDispatcher CreateDispatcher(IPushGateway gateway) => new(
        fixture.Deliveries,
        gateway,
        Options.Create(new WorkerOptions
        {
            MaxConcurrency = 4,
            ReservedHighPriorityConcurrency = 1,
            BatchSize = 4,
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
        fixture.Metrics,
        NullLogger<DeliveryDispatcher>.Instance);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Condition was not met within five seconds.");
    }

    private static GatewayResult Accepted() => new(
        GatewayOutcome.Accepted,
        202,
        null,
        null,
        null,
        TimeSpan.FromMilliseconds(1));

    private static void AssertDeviceOrder(
        IReadOnlyList<ObservedCall> calls,
        string token,
        params string[] expectedEvents) =>
        Assert.Equal(expectedEvents, calls.Where(x => x.DeviceToken == token).Select(x => x.EventId));

    private sealed class ControlledGateway(
        Func<PushMessage, CancellationToken, Task<GatewayResult>> handler) : IPushGateway
    {
        private readonly object _sync = new();
        private readonly List<ObservedCall> _started = [];
        private readonly List<ObservedCall> _successful = [];

        public IReadOnlyList<ObservedCall> Started
        {
            get
            {
                lock (_sync)
                {
                    return _started.ToArray();
                }
            }
        }

        public IReadOnlyList<ObservedCall> Successful
        {
            get
            {
                lock (_sync)
                {
                    return _successful.ToArray();
                }
            }
        }

        public async Task<GatewayResult> SendAsync(PushMessage message, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                _started.Add(new ObservedCall(message.EventId, message.DeviceToken, DateTimeOffset.UtcNow));
            }

            var result = await handler(message, cancellationToken);
            if (result.Outcome == GatewayOutcome.Accepted)
            {
                lock (_sync)
                {
                    _successful.Add(new ObservedCall(message.EventId, message.DeviceToken, DateTimeOffset.UtcNow));
                }
            }

            return result;
        }
    }

    private sealed record ObservedCall(string EventId, string DeviceToken, DateTimeOffset At);
}
