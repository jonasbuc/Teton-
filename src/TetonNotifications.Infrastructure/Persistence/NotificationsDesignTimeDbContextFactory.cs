using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TetonNotifications.Infrastructure.Persistence;

public sealed class NotificationsDesignTimeDbContextFactory : IDesignTimeDbContextFactory<NotificationsDbContext>
{
    public NotificationsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Notifications")
            ?? "Host=localhost;Port=5433;Database=teton_notifications;Username=teton;Password=teton";
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsAssembly(typeof(NotificationsDbContext).Assembly.FullName))
            .Options;
        return new NotificationsDbContext(options);
    }
}
