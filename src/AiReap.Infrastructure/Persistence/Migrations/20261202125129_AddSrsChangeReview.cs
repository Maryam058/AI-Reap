using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiReap.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSrsChangeReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DecidedAt",
                table: "SrsRequirementChanges",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecidedByUserId",
                table: "SrsRequirementChanges",
                type: "nvarchar(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ExistingArtifactVersion",
                table: "SrsRequirementChanges",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResultArtifactCode",
                table: "SrsRequirementChanges",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ResultArtifactId",
                table: "SrsRequirementChanges",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ResultVersion",
                table: "SrsRequirementChanges",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SrsChangeDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ChangeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionSourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNumber = table.Column<int>(type: "int", nullable: false),
                    Decision = table.Column<int>(type: "int", nullable: false),
                    Resolution = table.Column<int>(type: "int", nullable: false),
                    CandidateArtifactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FromStatus = table.Column<int>(type: "int", nullable: false),
                    ToStatus = table.Column<int>(type: "int", nullable: false),
                    ReviewerUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    ReviewerRole = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Comment = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ResultArtifactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ResultArtifactCode = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    ResultVersion = table.Column<int>(type: "int", nullable: true),
                    RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SrsChangeDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SrsChangeDecisions_SrsRequirementChanges_ChangeId",
                        column: x => x.ChangeId,
                        principalTable: "SrsRequirementChanges",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SrsChangeDecisions_ChangeId",
                table: "SrsChangeDecisions",
                column: "ChangeId");

            migrationBuilder.CreateIndex(
                name: "IX_SrsChangeDecisions_RequestId",
                table: "SrsChangeDecisions",
                column: "RequestId",
                unique: true,
                filter: "[RequestId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SrsChangeDecisions_VersionSourceId",
                table: "SrsChangeDecisions",
                column: "VersionSourceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SrsChangeDecisions");

            migrationBuilder.DropColumn(
                name: "DecidedAt",
                table: "SrsRequirementChanges");

            migrationBuilder.DropColumn(
                name: "DecidedByUserId",
                table: "SrsRequirementChanges");

            migrationBuilder.DropColumn(
                name: "ExistingArtifactVersion",
                table: "SrsRequirementChanges");

            migrationBuilder.DropColumn(
                name: "ResultArtifactCode",
                table: "SrsRequirementChanges");

            migrationBuilder.DropColumn(
                name: "ResultArtifactId",
                table: "SrsRequirementChanges");

            migrationBuilder.DropColumn(
                name: "ResultVersion",
                table: "SrsRequirementChanges");
        }
    }
}
