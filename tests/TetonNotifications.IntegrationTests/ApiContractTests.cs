using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.Testing;

namespace TetonNotifications.IntegrationTests;

[Collection(PostgresTestSuite.Name)]
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "xUnit invokes IAsyncLifetime.DisposeAsync after every test.")]
public sealed class ApiContractTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly Dictionary<string, string?> _previousEnvironment = [];
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        // Minimal-hosting evaluates Program before WebApplicationFactory's late
        // configuration callbacks. Environment overrides are applied early and are
        // safe here because every database test belongs to one non-parallel collection.
        SetEnvironment("ConnectionStrings__Notifications", fixture.ConnectionString);
        SetEnvironment("Gateway__BaseUrl", "http://127.0.0.1:1");
        SetEnvironment("Gateway__CallbackBaseUrl", "http://localhost:9090");
        SetEnvironment("Worker__MaxConcurrency", "4");
        SetEnvironment("Worker__ReservedHighPriorityConcurrency", "1");
        SetEnvironment("Worker__BatchSize", "4");
        SetEnvironment("Worker__LeaseDurationSeconds", "15");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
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
    public async Task NotifyContract_ValidatesDeduplicatesConflictsAndDiagnoses()
    {
        var request = NotificationRequest("evt_api", "body");

        var first = await Client.PostAsJsonAsync("/notify", request);
        var duplicate = await Client.PostAsJsonAsync("/notify", request);
        var conflict = await Client.PostAsJsonAsync("/notify", NotificationRequest("evt_api", "changed"));
        var invalid = await Client.PostAsJsonAsync("/notify", request with { Priority = "urgent" });
        var diagnostic = await Client.GetAsync("/events/evt_api");
        var missing = await Client.GetAsync("/events/missing");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal("/events/evt_api", first.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Accepted, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.OK, diagnostic.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var document = JsonDocument.Parse(await diagnostic.Content.ReadAsStringAsync());
        Assert.Equal("completed_no_devices", document.RootElement.GetProperty("status").GetString());
        Assert.Empty(document.RootElement.GetProperty("devices").EnumerateArray());
    }

    [Fact]
    public async Task DeviceAndCallbackContracts_AreValidatedAndIdempotent()
    {
        var device = new { user_id = "user_api", token = "token_api", platform = "ios" };

        Assert.Equal(HttpStatusCode.OK, (await Client.PostAsJsonAsync("/devices", device)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client.PostAsJsonAsync("/devices", device)).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await Client.PostAsJsonAsync(
                "/devices",
                new { user_id = "user_api", token = "bad", platform = "pager" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync("/devices/token_api")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync("/devices/token_api")).StatusCode);

        var unknownCallback = new
        {
            event_id = "missing",
            device_token = "missing",
            status = "delivered",
            delivered_at = DateTimeOffset.UtcNow
        };
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await Client.PostAsJsonAsync("/callbacks/push", unknownCallback)).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await Client.PostAsJsonAsync(
                "/callbacks/push",
                unknownCallback with { status = "failed" })).StatusCode);
    }

    private HttpClient Client => _client ?? throw new InvalidOperationException("Test client is not initialized.");

    private void SetEnvironment(string name, string value)
    {
        _previousEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private static ApiNotifyRequest NotificationRequest(string eventId, string body) => new(
        eventId,
        "user_api",
        "Test title",
        body,
        "normal",
        "2026-05-23T18:53:49Z");

    private sealed record ApiNotifyRequest(
        [property: JsonPropertyName("event_id")] string EventId,
        [property: JsonPropertyName("recipient_user_id")] string RecipientUserId,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("priority")] string Priority,
        [property: JsonPropertyName("occurred_at")] string OccurredAt);
}
