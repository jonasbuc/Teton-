using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TetonNotifications.Application;
using TetonNotifications.Domain;

namespace TetonNotifications.IntegrationTests;

[Collection(PostgresTestSuite.Name)]
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "xUnit invokes IAsyncLifetime.DisposeAsync after every test.")]
public sealed class CallbackIngressContractTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly Dictionary<string, string?> _previousEnvironment = [];
    private WebApplicationFactory<CallbackIngressProgram>? _factory;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        SetEnvironment("ConnectionStrings__Notifications", fixture.ConnectionString);
        _factory = new WebApplicationFactory<CallbackIngressProgram>();
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        _factory?.Dispose();
        foreach (var (name, value) in _previousEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task CallbackIngress_ValidatesAndPersistsConfirmationWithoutDispatcher()
    {
        await fixture.Notifications.RegisterDeviceAsync(
            new RegisterDeviceCommand("ingress_user", "ingress_token", DevicePlatform.Ios),
            CancellationToken.None);
        await fixture.Notifications.AcceptAsync(
            new NotifyCommand(
                "ingress_event",
                "ingress_user",
                "Title",
                "Body",
                NotificationPriority.High,
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        var callback = new
        {
            event_id = "ingress_event",
            device_token = "ingress_token",
            status = "delivered",
            delivered_at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d
        };

        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.PostAsJsonAsync("/callbacks/push", callback)).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await Client.PostAsJsonAsync("/callbacks/push", callback with { status = "failed" })).StatusCode);

        var diagnostic = await fixture.Notifications.GetEventAsync("ingress_event", CancellationToken.None);
        Assert.Equal(DeliveryStatus.Confirmed, Assert.Single(diagnostic!.Devices).Status);
    }

    private HttpClient Client => _client ?? throw new InvalidOperationException("Test client is not initialized.");

    private void SetEnvironment(string name, string value)
    {
        _previousEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }
}
