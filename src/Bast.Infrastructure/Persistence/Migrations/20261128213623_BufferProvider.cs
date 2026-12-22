using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bast.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BufferProvider : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ErrorCategory",
                table: "publications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastCheckedAtUtc",
                table: "publications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "publications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ProviderPinned",
                table: "publications",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ProviderStatus",
                table: "publications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReconcileChecks",
                table: "publications",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SubmittedAtUtc",
                table: "publications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UncertainSinceUtc",
                table: "publications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "publication_attempts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "provider_health",
                columns: table => new
                {
                    Provider = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Circuit = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ConsecutiveFailures = table.Column<int>(type: "INTEGER", nullable: false),
                    LastFailedPublicationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OpenedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    OpenUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ProbeStartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    LastFailureAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastSuccessAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastValidatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastValidationError = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_health", x => x.Provider);
                });

            migrationBuilder.CreateTable(
                name: "provider_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    TikTokProvider = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    InstagramProvider = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    BufferAutoResendAfterVerifiedAbsence = table.Column<bool>(type: "INTEGER", nullable: false),
                    BackoffBaseSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    BackoffMaxMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    JitterPercent = table.Column<int>(type: "INTEGER", nullable: false),
                    MediaRejectedMaxAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    MediaRejectedBackoffMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    BreakerFailureThreshold = table.Column<int>(type: "INTEGER", nullable: false),
                    BreakerCooldownMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    ReconcileMaxChecks = table.Column<int>(type: "INTEGER", nullable: false),
                    ReconcileMaxHours = table.Column<int>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "publishing_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                    Platform = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    PublicationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_publishing_events", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_publishing_events_Kind_AtUtc",
                table: "publishing_events",
                columns: new[] { "Kind", "AtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_publishing_events_PublicationId",
                table: "publishing_events",
                column: "PublicationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "provider_health");

            migrationBuilder.DropTable(
                name: "provider_settings");

            migrationBuilder.DropTable(
                name: "publishing_events");

            migrationBuilder.DropColumn(
                name: "ErrorCategory",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "LastCheckedAtUtc",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "ProviderPinned",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "ProviderStatus",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "ReconcileChecks",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "SubmittedAtUtc",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "UncertainSinceUtc",
                table: "publications");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "publication_attempts");
        }
    }
}
