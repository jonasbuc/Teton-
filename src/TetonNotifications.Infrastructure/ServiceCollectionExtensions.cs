using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using TetonNotifications.Application;
using TetonNotifications.Infrastructure.Dispatch;
using TetonNotifications.Infrastructure.Gateway;
using TetonNotifications.Infrastructure.Persistence;

namespace TetonNotifications.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddNotificationInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddNotificationPersistence(configuration);
        var gatewayTimeoutMs = configuration.GetValue<int?>(
            $"{GatewayOptions.SectionName}:{nameof(GatewayOptions.RequestTimeoutMs)}")
            ?? new GatewayOptions().RequestTimeoutMs;

        services.AddOptions<GatewayOptions>()
            .Bind(configuration.GetSection(GatewayOptions.SectionName))
            .Validate(x => Uri.TryCreate(x.BaseUrl, UriKind.Absolute, out _), "Gateway:BaseUrl must be absolute.")
            .Validate(x => Uri.TryCreate(x.CallbackBaseUrl, UriKind.Absolute, out _), "Gateway:CallbackBaseUrl must be absolute.")
            .Validate(x => x.RequestTimeoutMs is >= 100 and <= 120_000, "Gateway timeout must be between 100ms and 120s.")
            .ValidateOnStart();
        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.SectionName))
            .Validate(x => x.MaxConcurrency is >= 2 and <= 2048, "Worker concurrency must be between 2 and 2048.")
            .Validate(x => x.ReservedHighPriorityConcurrency >= 1 &&
                           x.ReservedHighPriorityConcurrency < x.MaxConcurrency,
                "Reserved high-priority concurrency must be positive and below total concurrency.")
            .Validate(x => x.BatchSize >= 1 && x.BatchSize <= x.MaxConcurrency, "Worker batch size is invalid.")
            .Validate(x => x.PollIntervalMs is >= 10 and <= 10_000, "Worker poll interval is invalid.")
            .Validate(x => x.LeaseDurationSeconds is >= 5 and <= 3600, "Worker lease duration is invalid.")
            .Validate(
                x => TimeSpan.FromSeconds(x.LeaseDurationSeconds) >=
                     TimeSpan.FromMilliseconds(gatewayTimeoutMs).Add(TimeSpan.FromSeconds(5)),
                "Worker lease duration must be at least five seconds longer than the gateway timeout.")
            .ValidateOnStart();
        services.AddOptions<RetryOptions>()
            .Bind(configuration.GetSection(RetryOptions.SectionName))
            .Validate(x => x.BaseDelayMs >= 1 && x.MaxDelayMs >= x.BaseDelayMs, "Retry delay range is invalid.")
            .Validate(x => x.HighPriorityDelayFactor is > 0 and <= 1, "High-priority retry factor must be in (0, 1].")
            .ValidateOnStart();

        services.AddSingleton<IDeliveryStore, DeliveryStore>();
        services.AddHttpClient<IPushGateway, PushGatewayClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<GatewayOptions>>().Value;
            client.BaseAddress = new Uri(EnsureTrailingSlash(options.BaseUrl));
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        services.AddHostedService<DeliveryDispatcher>();
        return services;
    }

    public static IServiceCollection AddNotificationPersistence(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Notifications")
            ?? throw new InvalidOperationException("ConnectionStrings:Notifications is required.");
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<NotificationsDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsAssembly(typeof(NotificationsDbContext).Assembly.FullName)));
        services.AddSingleton<NotificationMetrics>();
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<DatabaseReadiness>();
        return services;
    }

    public static async Task ApplyNotificationMigrationsAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var connectionString = configuration.GetConnectionString("Notifications")
            ?? throw new InvalidOperationException("ConnectionStrings:Notifications is required.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);

        while (true)
        {
            try
            {
                await using var advisoryConnection = new NpgsqlConnection(connectionString);
                await advisoryConnection.OpenAsync(cancellationToken);
                await using var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(7246621901)", advisoryConnection);
                await acquire.ExecuteNonQueryAsync(cancellationToken);
                try
                {
                    await using var scope = services.CreateAsyncScope();
                    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<NotificationsDbContext>>();
                    await using var context = await factory.CreateDbContextAsync(cancellationToken);
                    await context.Database.MigrateAsync(cancellationToken);
                }
                finally
                {
                    await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(7246621901)", advisoryConnection);
                    await release.ExecuteNonQueryAsync(CancellationToken.None);
                }

                return;
            }
            catch (Exception) when (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    private static string EnsureTrailingSlash(string value) => value.EndsWith('/') ? value : value + "/";
}

public sealed class DatabaseReadiness(IDbContextFactory<NotificationsDbContext> dbContextFactory)
{
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            return await context.Database.CanConnectAsync(cancellationToken) &&
                   await context.Database.GetPendingMigrationsAsync(cancellationToken) is { } pending &&
                   !pending.Any();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
