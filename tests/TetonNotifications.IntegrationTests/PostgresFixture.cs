using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using TetonNotifications.Application;
using TetonNotifications.Infrastructure;
using TetonNotifications.Infrastructure.Persistence;

namespace TetonNotifications.IntegrationTests;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("notifications_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    public ServiceProvider Services { get; private set; } = null!;
    public string ConnectionString => _postgres.GetConnectionString();
    public INotificationService Notifications => Services.GetRequiredService<INotificationService>();
    public IDeliveryStore Deliveries => Services.GetRequiredService<IDeliveryStore>();
    public NotificationMetrics Metrics => Services.GetRequiredService<NotificationMetrics>();
    public IDbContextFactory<NotificationsDbContext> DbFactory =>
        Services.GetRequiredService<IDbContextFactory<NotificationsDbContext>>();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Notifications"] = ConnectionString,
            ["Gateway:BaseUrl"] = "http://localhost:9000",
            ["Gateway:CallbackBaseUrl"] = "http://localhost:9090",
            ["Worker:MaxConcurrency"] = "4",
            ["Worker:ReservedHighPriorityConcurrency"] = "1",
            ["Worker:BatchSize"] = "4"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddNotificationInfrastructure(configuration);
        Services = services.BuildServiceProvider(validateScopes: true);
        await Services.ApplyNotificationMigrationsAsync();
    }

    public async Task ResetAsync()
    {
        await using var context = await DbFactory.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE delivery_attempts, deliveries, notification_events, devices, user_streams RESTART IDENTITY CASCADE");
    }

    public async Task DisposeAsync()
    {
        await Services.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgresTestSuite : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
