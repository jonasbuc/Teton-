using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TetonNotifications.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CloseAttemptsCancelledByTokenExpiry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_delivery_attempts_outcome",
                table: "delivery_attempts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_delivery_attempts_outcome",
                table: "delivery_attempts",
                sql: "outcome IN ('inprogress', 'accepted', 'confirmedbycallback', 'tokenexpired', 'ratelimited', 'transientfailure', 'ambiguoustimeout', 'permanentrejection', 'leaseexpired', 'cancelledbytokenexpiry')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_delivery_attempts_outcome",
                table: "delivery_attempts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_delivery_attempts_outcome",
                table: "delivery_attempts",
                sql: "outcome IN ('inprogress', 'accepted', 'confirmedbycallback', 'tokenexpired', 'ratelimited', 'transientfailure', 'ambiguoustimeout', 'permanentrejection', 'leaseexpired')");
        }
    }
}
