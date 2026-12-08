using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeferredEmailService.Shared.Migrations;

/// <inheritdoc />
public partial class _20261207144720_AddRetryAndLeaseFields : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Emails_Status_AvailableAt",
            table: "Emails");

        migrationBuilder.DropIndex(
            name: "IX_Emails_Status_ScheduledAt",
            table: "Emails");

        migrationBuilder.CreateIndex(
            name: "IX_Emails_Pending_Available",
            table: "Emails",
            column: "AvailableAt",
            filter: "\"Status\" = 'Pending'");

        migrationBuilder.CreateIndex(
            name: "IX_Emails_Sending_LockedUntil",
            table: "Emails",
            column: "LockedUntil",
            filter: "\"Status\" = 'Sending'");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Emails_Pending_Available",
            table: "Emails");

        migrationBuilder.DropIndex(
            name: "IX_Emails_Sending_LockedUntil",
            table: "Emails");

        migrationBuilder.CreateIndex(
            name: "IX_Emails_Status_AvailableAt",
            table: "Emails",
            columns: new[] { "Status", "AvailableAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Emails_Status_ScheduledAt",
            table: "Emails",
            columns: new[] { "Status", "ScheduledAt" });
    }
}
