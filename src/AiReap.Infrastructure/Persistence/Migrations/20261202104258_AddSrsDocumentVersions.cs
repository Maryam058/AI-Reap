using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiReap.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSrsDocumentVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DocumentGroupId",
                table: "RequirementSources",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProcessingError",
                table: "RequirementSources",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProcessingStatus",
                table: "RequirementSources",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProcessingStatusChangedAt",
                table: "RequirementSources",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProcessingStatusChangedByUserId",
                table: "RequirementSources",
                type: "nvarchar(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VersionNumber",
                table: "RequirementSources",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RequirementSources_DocumentGroupId_Pending",
                table: "RequirementSources",
                column: "DocumentGroupId",
                unique: true,
                filter: "[DocumentGroupId] IS NOT NULL AND [ProcessingStatus] IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_RequirementSources_DocumentGroupId_VersionNumber",
                table: "RequirementSources",
                columns: new[] { "DocumentGroupId", "VersionNumber" },
                unique: true,
                filter: "[DocumentGroupId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_RequirementSources_Version",
                table: "RequirementSources",
                sql: "([DocumentGroupId] IS NULL AND [VersionNumber] IS NULL AND [ProcessingStatus] IS NULL) OR ([DocumentGroupId] IS NOT NULL AND [VersionNumber] >= 2 AND [ProcessingStatus] IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_RequirementSources_RequirementSources_DocumentGroupId",
                table: "RequirementSources",
                column: "DocumentGroupId",
                principalTable: "RequirementSources",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_RequirementSources_RequirementSources_DocumentGroupId",
                table: "RequirementSources");

            migrationBuilder.DropIndex(
                name: "IX_RequirementSources_DocumentGroupId_Pending",
                table: "RequirementSources");

            migrationBuilder.DropIndex(
                name: "IX_RequirementSources_DocumentGroupId_VersionNumber",
                table: "RequirementSources");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RequirementSources_Version",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "DocumentGroupId",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "ProcessingError",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "ProcessingStatus",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "ProcessingStatusChangedAt",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "ProcessingStatusChangedByUserId",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "VersionNumber",
                table: "RequirementSources");
        }
    }
}
