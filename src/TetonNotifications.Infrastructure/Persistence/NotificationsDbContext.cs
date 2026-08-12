using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TetonNotifications.Domain;

namespace TetonNotifications.Infrastructure.Persistence;

public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options) : DbContext(options)
{
    public DbSet<RecipientSequence> UserStreams => Set<RecipientSequence>();
    public DbSet<NotificationEvent> NotificationEvents => Set<NotificationEvent>();
    public DbSet<RegisteredDevice> Devices => Set<RegisteredDevice>();
    public DbSet<NotificationDelivery> Deliveries => Set<NotificationDelivery>();
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var priorityConverter = LowercaseEnumConverter<NotificationPriority>();
        var platformConverter = LowercaseEnumConverter<DevicePlatform>();
        var eventStatusConverter = LowercaseEnumConverter<NotificationEventStatus>();
        var deliveryStatusConverter = LowercaseEnumConverter<DeliveryStatus>();
        var attemptOutcomeConverter = LowercaseEnumConverter<AttemptOutcome>();

        modelBuilder.Entity<RecipientSequence>(entity =>
        {
            entity.ToTable("user_streams");
            entity.HasKey(x => x.UserId).HasName("pk_user_streams");
            entity.Property(x => x.UserId).HasMaxLength(200);
        });

        modelBuilder.Entity<NotificationEvent>(entity =>
        {
            entity.ToTable("notification_events", table =>
            {
                table.HasCheckConstraint("ck_notification_events_priority", "priority IN ('high', 'normal')");
                table.HasCheckConstraint(
                    "ck_notification_events_status",
                    "status IN ('pending', 'completed', 'completednodevices', 'completedwitherrors')");
            });
            entity.HasKey(x => x.EventId).HasName("pk_notification_events");
            entity.Property(x => x.EventId).HasMaxLength(200);
            entity.Property(x => x.RecipientUserId).HasMaxLength(200);
            entity.Property(x => x.Title).HasMaxLength(256);
            entity.Property(x => x.Body).HasMaxLength(4096);
            entity.Property(x => x.PayloadHash).HasMaxLength(64).IsFixedLength();
            entity.Property(x => x.Priority).HasConversion(priorityConverter).HasMaxLength(16);
            entity.Property(x => x.Status).HasConversion(eventStatusConverter).HasMaxLength(32);
            entity.HasIndex(x => new { x.RecipientUserId, x.RecipientSequence })
                .IsUnique()
                .HasDatabaseName("ux_notification_events_recipient_sequence");
            entity.HasIndex(x => new { x.Status, x.Priority, x.AcceptedAt })
                .HasDatabaseName("ix_notification_events_pending_priority");
        });

        modelBuilder.Entity<RegisteredDevice>(entity =>
        {
            entity.ToTable("devices", table =>
                table.HasCheckConstraint("ck_devices_platform", "platform IN ('ios', 'android', 'web')"));
            entity.HasKey(x => x.Token).HasName("pk_devices");
            entity.Property(x => x.Token).HasMaxLength(512);
            entity.Property(x => x.UserId).HasMaxLength(200);
            entity.Property(x => x.Platform).HasConversion(platformConverter).HasMaxLength(16);
            entity.Property(x => x.InvalidationReason).HasMaxLength(128);
            entity.HasIndex(x => new { x.UserId, x.IsActive }).HasDatabaseName("ix_devices_user_active");
        });

        modelBuilder.Entity<NotificationDelivery>(entity =>
        {
            entity.ToTable("deliveries", table =>
                table.HasCheckConstraint(
                    "ck_deliveries_status",
                    "status IN ('pending', 'accepted', 'confirmed', 'expired', 'rejected')"));
            entity.HasKey(x => x.DeliveryId).HasName("pk_deliveries");
            entity.Property(x => x.EventId).HasMaxLength(200);
            entity.Property(x => x.DeviceToken).HasMaxLength(512);
            entity.Property(x => x.PlatformSnapshot).HasConversion(platformConverter).HasMaxLength(16);
            entity.Property(x => x.Status).HasConversion(deliveryStatusConverter).HasMaxLength(24);
            entity.Property(x => x.LeaseOwner).HasMaxLength(128);
            entity.Property(x => x.LastErrorCode).HasMaxLength(128);
            entity.Property(x => x.LastErrorMessage).HasMaxLength(512);
            entity.HasOne(x => x.Event)
                .WithMany(x => x.Deliveries)
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_deliveries_notification_events");
            entity.HasIndex(x => new { x.EventId, x.DeviceToken })
                .IsUnique()
                .HasDatabaseName("ux_deliveries_event_device");
            entity.HasIndex(x => new { x.Status, x.NextAttemptAt, x.LeasedUntil })
                .HasDatabaseName("ix_deliveries_ready");
            entity.HasIndex(x => new { x.DeviceToken, x.DeviceRegistrationVersion, x.Status })
                .HasDatabaseName("ix_deliveries_token_version_status");
        });

        modelBuilder.Entity<DeliveryAttempt>(entity =>
        {
            entity.ToTable("delivery_attempts", table =>
                table.HasCheckConstraint(
                    "ck_delivery_attempts_outcome",
                    "outcome IN ('inprogress', 'accepted', 'confirmedbycallback', 'tokenexpired', 'ratelimited', 'transientfailure', 'ambiguoustimeout', 'permanentrejection', 'leaseexpired', 'cancelledbytokenexpiry')"));
            entity.HasKey(x => x.AttemptId).HasName("pk_delivery_attempts");
            entity.Property(x => x.Outcome).HasConversion(attemptOutcomeConverter).HasMaxLength(32);
            entity.Property(x => x.ErrorCategory).HasMaxLength(128);
            entity.HasOne(x => x.Delivery)
                .WithMany(x => x.Attempts)
                .HasForeignKey(x => x.DeliveryId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_delivery_attempts_deliveries");
            entity.HasIndex(x => new { x.DeliveryId, x.AttemptNumber })
                .IsUnique()
                .HasDatabaseName("ux_delivery_attempts_number");
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }
    }

    private static ValueConverter<T, string> LowercaseEnumConverter<T>() where T : struct, Enum =>
        new(value => value.ToString().ToLowerInvariant(), value => Enum.Parse<T>(value, true));

    private static string ToSnakeCase(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (char.IsUpper(character) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }
}
