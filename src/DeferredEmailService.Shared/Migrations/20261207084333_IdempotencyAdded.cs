using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeferredEmailService.Shared.Migrations;

/// <inheritdoc />
public partial class _20261207084333_IdempotencyAdded : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "AttemptCount",
            table: "Emails",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "AvailableAt",
            table: "Emails",
            type: "timestamp with time zone",
            nullable: false,
            defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

        migrationBuilder.AddColumn<Guid>(
            name: "IdempotencyKey",
            table: "Emails",
            type: "uuid",
            nullable: false,
            defaultValueSql: "gen_random_uuid()");

        migrationBuilder.AddColumn<DateTime>(
            name: "LockedUntil",
            table: "Emails",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Emails_IdempotencyKey",
            table: "Emails",
            column: "IdempotencyKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Emails_Status_AvailableAt",
            table: "Emails",
            columns: new[] { "Status", "AvailableAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Emails_IdempotencyKey",
            table: "Emails");

        migrationBuilder.DropIndex(
            name: "IX_Emails_Status_AvailableAt",
            table: "Emails");

        migrationBuilder.DropColumn(
            name: "AttemptCount",
            table: "Emails");

        migrationBuilder.DropColumn(
            name: "AvailableAt",
            table: "Emails");

        migrationBuilder.DropColumn(
            name: "IdempotencyKey",
            table: "Emails");

        migrationBuilder.DropColumn(
            name: "LockedUntil",
            table: "Emails");
    }
}
