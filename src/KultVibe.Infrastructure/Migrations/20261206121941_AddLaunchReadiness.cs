using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace KultVibe.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLaunchReadiness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AcceptedTermsAt",
                table: "Users",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MarketingConsent",
                table: "Users",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "MarketingConsentAt",
                table: "Users",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TermsVersion",
                table: "Users",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CheckInAt",
                table: "Tournaments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommunityLink",
                table: "Tournaments",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsFeatured",
                table: "Tournaments",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Platform",
                table: "Tournaments",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PrizeBreakdown",
                table: "Tournaments",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SponsorLogoPublicId",
                table: "Tournaments",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SponsorLogoUrl",
                table: "Tournaments",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TournamentPlacements",
                columns: table => new
                {
                    TournamentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Place = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AwardedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TournamentPlacements", x => new { x.TournamentId, x.Place });
                    table.CheckConstraint("CK_TournamentPlacements_Place", "[Place] BETWEEN 1 AND 3");
                    table.ForeignKey(
                        name: "FK_TournamentPlacements_Tournaments_TournamentId",
                        column: x => x.TournamentId,
                        principalTable: "Tournaments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TournamentPlacements_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "AchievementDefinitions",
                columns: new[] { "Key", "Description", "Metric", "Name", "RewardDescription", "SortOrder", "Target" },
                values: new object[,]
                {
                    { "founders-cup-champion", "Win the KultVibe Founders Cup.", "FoundersCupWins", "Founders Cup Champion", "Profile badge", 10, 1 },
                    { "tournament-champion", "Win a tournament.", "TournamentWins", "Champion", "Profile badge", 9, 1 },
                    { "tournament-podium", "Finish 1st, 2nd or 3rd in a tournament.", "TournamentPodiums", "Podium Finish", "Profile badge", 8, 1 }
                });

            migrationBuilder.CreateIndex(
                name: "UX_Tournaments_Featured",
                table: "Tournaments",
                column: "IsFeatured",
                unique: true,
                filter: "[IsFeatured] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentPlacements_UserId",
                table: "TournamentPlacements",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TournamentPlacements");

            migrationBuilder.DropIndex(
                name: "UX_Tournaments_Featured",
                table: "Tournaments");

            migrationBuilder.DeleteData(
                table: "AchievementDefinitions",
                keyColumn: "Key",
                keyValue: "founders-cup-champion");

            migrationBuilder.DeleteData(
                table: "AchievementDefinitions",
                keyColumn: "Key",
                keyValue: "tournament-champion");

            migrationBuilder.DeleteData(
                table: "AchievementDefinitions",
                keyColumn: "Key",
                keyValue: "tournament-podium");

            migrationBuilder.DropColumn(
                name: "AcceptedTermsAt",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "MarketingConsent",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "MarketingConsentAt",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "TermsVersion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "CheckInAt",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "CommunityLink",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "IsFeatured",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "Platform",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "PrizeBreakdown",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "SponsorLogoPublicId",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "SponsorLogoUrl",
                table: "Tournaments");
        }
    }
}
