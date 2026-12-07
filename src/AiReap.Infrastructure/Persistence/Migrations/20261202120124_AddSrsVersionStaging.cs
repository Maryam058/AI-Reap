using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiReap.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSrsVersionStaging : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProcessingSummaryJson",
                table: "RequirementSources",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SrsStagedRequirements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionSourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    StagingKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    OriginalId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Title = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    OriginalText = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    OriginalPriority = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    Category = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    SourceSection = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    EvidenceStatus = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ExtrasJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SrsStagedRequirements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SrsStagedRequirements_RequirementSources_VersionSourceId",
                        column: x => x.VersionSourceId,
                        principalTable: "RequirementSources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SrsRequirementChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionSourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    StagedRequirementId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ExistingArtifactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ExistingCode = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    MatchBasis = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Confidence = table.Column<double>(type: "float", nullable: true),
                    IdChanged = table.Column<bool>(type: "bit", nullable: false),
                    Reworded = table.Column<bool>(type: "bit", nullable: false),
                    PreviousOriginalId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    LatestOriginalId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    PreviousText = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LatestText = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Explanation = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    CandidatesJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ReviewStatus = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SrsRequirementChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SrsRequirementChanges_RequirementSources_VersionSourceId",
                        column: x => x.VersionSourceId,
                        principalTable: "RequirementSources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SrsRequirementChanges_SrsStagedRequirements_StagedRequirementId",
                        column: x => x.StagedRequirementId,
                        principalTable: "SrsStagedRequirements",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_SrsRequirementChanges_ProjectId",
                table: "SrsRequirementChanges",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_SrsRequirementChanges_StagedRequirementId",
                table: "SrsRequirementChanges",
                column: "StagedRequirementId");

            migrationBuilder.CreateIndex(
                name: "IX_SrsRequirementChanges_VersionSourceId_ExistingArtifactId",
                table: "SrsRequirementChanges",
                columns: new[] { "VersionSourceId", "ExistingArtifactId" },
                unique: true,
                filter: "[ExistingArtifactId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SrsRequirementChanges_VersionSourceId_StagedRequirementId",
                table: "SrsRequirementChanges",
                columns: new[] { "VersionSourceId", "StagedRequirementId" },
                unique: true,
                filter: "[StagedRequirementId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SrsStagedRequirements_ProjectId",
                table: "SrsStagedRequirements",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_SrsStagedRequirements_VersionSourceId_StagingKey",
                table: "SrsStagedRequirements",
                columns: new[] { "VersionSourceId", "StagingKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SrsRequirementChanges");

            migrationBuilder.DropTable(
                name: "SrsStagedRequirements");

            migrationBuilder.DropColumn(
                name: "ProcessingSummaryJson",
                table: "RequirementSources");
        }
    }
}
