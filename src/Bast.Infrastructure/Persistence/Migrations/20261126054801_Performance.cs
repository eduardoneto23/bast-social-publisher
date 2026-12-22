using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bast.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Performance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "performance_snapshots",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    VideoId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PublicationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Platform = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    CollectedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    AgeHours = table.Column<double>(type: "REAL", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    Views = table.Column<long>(type: "INTEGER", nullable: true),
                    Likes = table.Column<long>(type: "INTEGER", nullable: true),
                    Comments = table.Column<long>(type: "INTEGER", nullable: true),
                    Shares = table.Column<long>(type: "INTEGER", nullable: true),
                    Saves = table.Column<long>(type: "INTEGER", nullable: true),
                    SubscribersGained = table.Column<long>(type: "INTEGER", nullable: true),
                    Reach = table.Column<long>(type: "INTEGER", nullable: true),
                    Impressions = table.Column<long>(type: "INTEGER", nullable: true),
                    Ctr = table.Column<double>(type: "REAL", nullable: true),
                    AverageViewSeconds = table.Column<double>(type: "REAL", nullable: true),
                    AverageViewPercent = table.Column<double>(type: "REAL", nullable: true),
                    WatchMinutes = table.Column<double>(type: "REAL", nullable: true),
                    Note = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_performance_snapshots", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_performance_snapshots_PublicationId",
                table: "performance_snapshots",
                column: "PublicationId");

            migrationBuilder.CreateIndex(
                name: "IX_performance_snapshots_VideoId_Platform_CollectedAtUtc",
                table: "performance_snapshots",
                columns: new[] { "VideoId", "Platform", "CollectedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "performance_snapshots");
        }
    }
}
