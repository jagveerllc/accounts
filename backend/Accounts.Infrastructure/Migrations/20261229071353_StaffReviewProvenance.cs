using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class StaffReviewProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ScopeId",
                table: "StaffDecisions",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReclaimedBy",
                table: "Handles",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Handles_ReclaimedBy",
                table: "Handles",
                column: "ReclaimedBy",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Handles_ReclaimedBy",
                table: "Handles");

            migrationBuilder.DropColumn(
                name: "ScopeId",
                table: "StaffDecisions");

            migrationBuilder.DropColumn(
                name: "ReclaimedBy",
                table: "Handles");
        }
    }
}
