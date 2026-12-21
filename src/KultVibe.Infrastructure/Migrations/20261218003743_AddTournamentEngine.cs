using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KultVibe.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTournamentEngine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "BracketReset",
                table: "Tournaments",
                type: "bit",
                nullable: false,
                // Existing tournaments get the documented default (play a reset). New rows always send a value.
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "BracketSeed",
                table: "Tournaments",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelReason",
                table: "Tournaments",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAt",
                table: "Tournaments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ChampionEntryId",
                table: "Tournaments",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CheckInWindowMinutes",
                table: "Tournaments",
                type: "int",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<DateTime>(
                name: "CompletedAt",
                table: "Tournaments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EntryType",
                table: "Tournaments",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Solo");

            migrationBuilder.AddColumn<int>(
                name: "GroupAdvance",
                table: "Tournaments",
                type: "int",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddColumn<int>(
                name: "GroupSize",
                table: "Tournaments",
                type: "int",
                nullable: false,
                defaultValue: 4);

            migrationBuilder.AddColumn<DateTime>(
                name: "LiveAt",
                table: "Tournaments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NoShowWindowMinutes",
                table: "Tournaments",
                type: "int",
                nullable: false,
                defaultValue: 15);

            migrationBuilder.AddColumn<Guid>(
                name: "OrganisationId",
                table: "Tournaments",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PrizePaidAt",
                table: "Tournaments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PrizePaidByUserId",
                table: "Tournaments",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PublishedAt",
                table: "Tournaments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ResponseWindowMinutes",
                table: "Tournaments",
                type: "int",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<int>(
                name: "TeamSize",
                table: "Tournaments",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "Organisations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    NameNormalized = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Bio = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ContactEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    City = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Website = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    XHandle = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Instagram = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Discord = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    LogoUrl = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    LogoPublicId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    IsPlatform = table.Column<bool>(type: "bit", nullable: false),
                    VerificationRequested = table.Column<bool>(type: "bit", nullable: false),
                    ReviewedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReviewedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ReviewNote = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Organisations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Organisations_Users_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TournamentEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TournamentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TeamId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CaptainUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SeedElo = table.Column<int>(type: "int", nullable: false),
                    Seed = table.Column<int>(type: "int", nullable: true),
                    CheckedInAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CheckedInByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FinalPlace = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TournamentEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TournamentEntries_Teams_TeamId",
                        column: x => x.TeamId,
                        principalTable: "Teams",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TournamentEntries_Tournaments_TournamentId",
                        column: x => x.TournamentId,
                        principalTable: "Tournaments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TournamentEntries_Users_CaptainUserId",
                        column: x => x.CaptainUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TournamentEntries_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TournamentMatches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TournamentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Section = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Round = table.Column<int>(type: "int", nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    GroupNumber = table.Column<int>(type: "int", nullable: true),
                    EntryAId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    EntryBId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SlotA = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    SlotB = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    WinnerEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LoserEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ScoreA = table.Column<int>(type: "int", nullable: true),
                    ScoreB = table.Column<int>(type: "int", nullable: true),
                    Uncontested = table.Column<bool>(type: "bit", nullable: false),
                    NextMatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    NextSlot = table.Column<int>(type: "int", nullable: true),
                    LoserNextMatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LoserNextSlot = table.Column<int>(type: "int", nullable: true),
                    ReadyAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReadyAAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReadyBAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    SubmittedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResponseDeadline = table.Column<DateTime>(type: "datetime2", nullable: true),
                    NoShowAlertedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResultAppliedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReplayCount = table.Column<int>(type: "int", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TournamentMatches", x => x.Id);
                    table.CheckConstraint("CK_TournamentMatches_TwoSides", "[EntryAId] IS NULL OR [EntryBId] IS NULL OR [EntryAId] <> [EntryBId]");
                    table.ForeignKey(
                        name: "FK_TournamentMatches_Tournaments_TournamentId",
                        column: x => x.TournamentId,
                        principalTable: "Tournaments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OrganisationMembers",
                columns: table => new
                {
                    OrganisationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    AddedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganisationMembers", x => new { x.OrganisationId, x.UserId });
                    table.ForeignKey(
                        name: "FK_OrganisationMembers_Organisations_OrganisationId",
                        column: x => x.OrganisationId,
                        principalTable: "Organisations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OrganisationMembers_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RefereeScopes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganisationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    GrantedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    GrantedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefereeScopes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RefereeScopes_Organisations_OrganisationId",
                        column: x => x.OrganisationId,
                        principalTable: "Organisations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RefereeScopes_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TournamentEntryMembers",
                columns: table => new
                {
                    EntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TournamentEntryMembers", x => new { x.EntryId, x.UserId });
                    table.ForeignKey(
                        name: "FK_TournamentEntryMembers_TournamentEntries_EntryId",
                        column: x => x.EntryId,
                        principalTable: "TournamentEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TournamentEntryMembers_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Disputes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TournamentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganisationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OpenedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    OpenedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SlaDeadline = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ClaimedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ClaimedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Ruling = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    WinnerEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ScoreA = table.Column<int>(type: "int", nullable: true),
                    ScoreB = table.Column<int>(type: "int", nullable: true),
                    RuleApplied = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    RulingReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    RuledByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RuledAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    SlaWarningSentAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    EscalatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Disputes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Disputes_TournamentMatches_MatchId",
                        column: x => x.MatchId,
                        principalTable: "TournamentMatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MatchFlags",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    MatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Detail = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MatchFlags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MatchFlags_TournamentMatches_MatchId",
                        column: x => x.MatchId,
                        principalTable: "TournamentMatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MatchSubmissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubmittedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ScoreA = table.Column<int>(type: "int", nullable: false),
                    ScoreB = table.Column<int>(type: "int", nullable: false),
                    ClipUrl = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Ip = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    DeviceFingerprint = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Superseded = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MatchSubmissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MatchSubmissions_TournamentMatches_MatchId",
                        column: x => x.MatchId,
                        principalTable: "TournamentMatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MatchSubmissions_Users_SubmittedByUserId",
                        column: x => x.SubmittedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MatchEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubmissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PublicId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Format = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    PerceptualHash = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MatchEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MatchEvidence_MatchSubmissions_SubmissionId",
                        column: x => x.SubmissionId,
                        principalTable: "MatchSubmissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "Organisations",
                columns: new[] { "Id", "Bio", "City", "ContactEmail", "CreatedAt", "Discord", "Instagram", "IsPlatform", "LogoPublicId", "LogoUrl", "Name", "NameNormalized", "OwnerUserId", "ReviewNote", "ReviewedAt", "ReviewedByUserId", "Slug", "Status", "UpdatedAt", "VerificationRequested", "Website", "XHandle" },
                values: new object[] { new Guid("4b560000-0000-4000-8000-000000000001"), "Official KultVibe tournaments.", "Lagos", null, new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), null, null, true, null, null, "KultVibe", "kultvibe", null, null, new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), null, "kultvibe", "Approved", new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), false, "https://www.kultvibe.com", null });

            migrationBuilder.CreateIndex(
                name: "IX_Tournaments_OrganisationId",
                table: "Tournaments",
                column: "OrganisationId");

            migrationBuilder.CreateIndex(
                name: "IX_Disputes_ClaimedByUserId",
                table: "Disputes",
                column: "ClaimedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Disputes_MatchId",
                table: "Disputes",
                column: "MatchId");

            migrationBuilder.CreateIndex(
                name: "IX_Disputes_OrganisationId",
                table: "Disputes",
                column: "OrganisationId");

            migrationBuilder.CreateIndex(
                name: "IX_Disputes_Status_SlaDeadline",
                table: "Disputes",
                columns: new[] { "Status", "SlaDeadline" });

            migrationBuilder.CreateIndex(
                name: "IX_Disputes_TournamentId",
                table: "Disputes",
                column: "TournamentId");

            migrationBuilder.CreateIndex(
                name: "IX_MatchEvidence_MatchId",
                table: "MatchEvidence",
                column: "MatchId");

            migrationBuilder.CreateIndex(
                name: "IX_MatchEvidence_PerceptualHash",
                table: "MatchEvidence",
                column: "PerceptualHash");

            migrationBuilder.CreateIndex(
                name: "IX_MatchEvidence_PublicId",
                table: "MatchEvidence",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MatchEvidence_SubmissionId",
                table: "MatchEvidence",
                column: "SubmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_MatchFlags_MatchId_Kind",
                table: "MatchFlags",
                columns: new[] { "MatchId", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_MatchSubmissions_Ip",
                table: "MatchSubmissions",
                column: "Ip");

            migrationBuilder.CreateIndex(
                name: "IX_MatchSubmissions_MatchId_CreatedAt",
                table: "MatchSubmissions",
                columns: new[] { "MatchId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MatchSubmissions_SubmittedByUserId",
                table: "MatchSubmissions",
                column: "SubmittedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganisationMembers_UserId",
                table: "OrganisationMembers",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Organisations_NameNormalized",
                table: "Organisations",
                column: "NameNormalized",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Organisations_OwnerUserId",
                table: "Organisations",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Organisations_Slug",
                table: "Organisations",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Organisations_Status",
                table: "Organisations",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_RefereeScopes_OrganisationId",
                table: "RefereeScopes",
                column: "OrganisationId");

            migrationBuilder.CreateIndex(
                name: "IX_RefereeScopes_UserId_OrganisationId",
                table: "RefereeScopes",
                columns: new[] { "UserId", "OrganisationId" },
                unique: true,
                filter: "[OrganisationId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntries_CaptainUserId",
                table: "TournamentEntries",
                column: "CaptainUserId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntries_TeamId",
                table: "TournamentEntries",
                column: "TeamId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntries_TournamentId_Status",
                table: "TournamentEntries",
                columns: new[] { "TournamentId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntries_TournamentId_TeamId",
                table: "TournamentEntries",
                columns: new[] { "TournamentId", "TeamId" },
                unique: true,
                filter: "[TeamId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntries_TournamentId_UserId",
                table: "TournamentEntries",
                columns: new[] { "TournamentId", "UserId" },
                unique: true,
                filter: "[UserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntries_UserId",
                table: "TournamentEntries",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentEntryMembers_UserId",
                table: "TournamentEntryMembers",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentMatches_EntryAId",
                table: "TournamentMatches",
                column: "EntryAId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentMatches_EntryBId",
                table: "TournamentMatches",
                column: "EntryBId");

            migrationBuilder.CreateIndex(
                name: "IX_TournamentMatches_Status_ResponseDeadline",
                table: "TournamentMatches",
                columns: new[] { "Status", "ResponseDeadline" });

            migrationBuilder.CreateIndex(
                name: "IX_TournamentMatches_TournamentId_Section_Round_Position",
                table: "TournamentMatches",
                columns: new[] { "TournamentId", "Section", "Round", "Position" });

            migrationBuilder.AddForeignKey(
                name: "FK_Tournaments_Organisations_OrganisationId",
                table: "Tournaments",
                column: "OrganisationId",
                principalTable: "Organisations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Tournaments created before Prompt 6 were run by KultVibe: they belong to the platform organisation.
            migrationBuilder.Sql("UPDATE [Tournaments] SET [OrganisationId] = '4b560000-0000-4000-8000-000000000001' WHERE [OrganisationId] IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Tournaments_Organisations_OrganisationId",
                table: "Tournaments");

            migrationBuilder.DropTable(
                name: "Disputes");

            migrationBuilder.DropTable(
                name: "MatchEvidence");

            migrationBuilder.DropTable(
                name: "MatchFlags");

            migrationBuilder.DropTable(
                name: "OrganisationMembers");

            migrationBuilder.DropTable(
                name: "RefereeScopes");

            migrationBuilder.DropTable(
                name: "TournamentEntryMembers");

            migrationBuilder.DropTable(
                name: "MatchSubmissions");

            migrationBuilder.DropTable(
                name: "Organisations");

            migrationBuilder.DropTable(
                name: "TournamentEntries");

            migrationBuilder.DropTable(
                name: "TournamentMatches");

            migrationBuilder.DropIndex(
                name: "IX_Tournaments_OrganisationId",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "BracketReset",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "BracketSeed",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "CancelReason",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "CancelledAt",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "ChampionEntryId",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "CheckInWindowMinutes",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "CompletedAt",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "EntryType",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "GroupAdvance",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "GroupSize",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "LiveAt",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "NoShowWindowMinutes",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "OrganisationId",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "PrizePaidAt",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "PrizePaidByUserId",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "PublishedAt",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "ResponseWindowMinutes",
                table: "Tournaments");

            migrationBuilder.DropColumn(
                name: "TeamSize",
                table: "Tournaments");
        }
    }
}
