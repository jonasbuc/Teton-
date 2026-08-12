using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TetonNotifications.Infrastructure.Persistence.Migrations;

[DbContext(typeof(NotificationsDbContext))]
[Migration("20260811223000_InitialNotificationSchema")]
public sealed class InitialNotificationSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "devices",
            columns: table => new
            {
                token = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                user_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                platform = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                is_active = table.Column<bool>(type: "boolean", nullable: false),
                registration_version = table.Column<long>(type: "bigint", nullable: false),
                registered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                invalidated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                invalidation_reason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_devices", x => x.token);
                table.CheckConstraint("ck_devices_platform", "platform IN ('ios', 'android', 'web')");
            });

        migrationBuilder.CreateTable(
            name: "notification_events",
            columns: table => new
            {
                event_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                recipient_user_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                recipient_sequence = table.Column<long>(type: "bigint", nullable: false),
                title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                body = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                priority = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                payload_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_notification_events", x => x.event_id);
                table.CheckConstraint("ck_notification_events_priority", "priority IN ('high', 'normal')");
                table.CheckConstraint("ck_notification_events_status", "status IN ('pending', 'completed', 'completednodevices', 'completedwitherrors')");
            });

        migrationBuilder.CreateTable(
            name: "user_streams",
            columns: table => new
            {
                user_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                last_assigned_sequence = table.Column<long>(type: "bigint", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table => table.PrimaryKey("pk_user_streams", x => x.user_id));

        migrationBuilder.CreateTable(
            name: "deliveries",
            columns: table => new
            {
                delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                event_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                device_token = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                platform_snapshot = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                device_registration_version = table.Column<long>(type: "bigint", nullable: false),
                status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                attempt_count = table.Column<int>(type: "integer", nullable: false),
                next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                lease_owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                leased_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                first_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                accepted_by_gateway_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_gateway_status = table.Column<int>(type: "integer", nullable: true),
                last_error_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                last_error_message = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_deliveries", x => x.delivery_id);
                table.CheckConstraint("ck_deliveries_status", "status IN ('pending', 'accepted', 'confirmed', 'expired', 'rejected')");
                table.ForeignKey(
                    name: "fk_deliveries_notification_events",
                    column: x => x.event_id,
                    principalTable: "notification_events",
                    principalColumn: "event_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "delivery_attempts",
            columns: table => new
            {
                attempt_id = table.Column<Guid>(type: "uuid", nullable: false),
                delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                attempt_number = table.Column<int>(type: "integer", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                http_status = table.Column<int>(type: "integer", nullable: true),
                retry_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                duration_ms = table.Column<long>(type: "bigint", nullable: true),
                error_category = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_delivery_attempts", x => x.attempt_id);
                table.CheckConstraint(
                    "ck_delivery_attempts_outcome",
                    "outcome IN ('inprogress', 'accepted', 'confirmedbycallback', 'tokenexpired', 'ratelimited', 'transientfailure', 'ambiguoustimeout', 'permanentrejection', 'leaseexpired')");
                table.ForeignKey(
                    name: "fk_delivery_attempts_deliveries",
                    column: x => x.delivery_id,
                    principalTable: "deliveries",
                    principalColumn: "delivery_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_devices_user_active",
            table: "devices",
            columns: new[] { "user_id", "is_active" });
        migrationBuilder.CreateIndex(
            name: "ix_notification_events_pending_priority",
            table: "notification_events",
            columns: new[] { "status", "priority", "accepted_at" });
        migrationBuilder.CreateIndex(
            name: "ux_notification_events_recipient_sequence",
            table: "notification_events",
            columns: new[] { "recipient_user_id", "recipient_sequence" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ix_deliveries_ready",
            table: "deliveries",
            columns: new[] { "status", "next_attempt_at", "leased_until" });
        migrationBuilder.CreateIndex(
            name: "ix_deliveries_token_version_status",
            table: "deliveries",
            columns: new[] { "device_token", "device_registration_version", "status" });
        migrationBuilder.CreateIndex(
            name: "ux_deliveries_event_device",
            table: "deliveries",
            columns: new[] { "event_id", "device_token" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ux_delivery_attempts_number",
            table: "delivery_attempts",
            columns: new[] { "delivery_id", "attempt_number" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "delivery_attempts");
        migrationBuilder.DropTable(name: "devices");
        migrationBuilder.DropTable(name: "user_streams");
        migrationBuilder.DropTable(name: "deliveries");
        migrationBuilder.DropTable(name: "notification_events");
    }
}
