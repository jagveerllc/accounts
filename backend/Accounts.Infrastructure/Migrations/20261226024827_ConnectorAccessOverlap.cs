using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ConnectorAccessOverlap : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PreviousAccessExpiresAt",
                table: "ConnectorGrants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousAccessHash",
                table: "ConnectorGrants",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousAccessScope",
                table: "ConnectorGrants",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_PreviousAccessHash",
                table: "ConnectorGrants",
                column: "PreviousAccessHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ConnectorGrants_PreviousAccessHash",
                table: "ConnectorGrants");

            migrationBuilder.DropColumn(
                name: "PreviousAccessExpiresAt",
                table: "ConnectorGrants");

            migrationBuilder.DropColumn(
                name: "PreviousAccessHash",
                table: "ConnectorGrants");

            migrationBuilder.DropColumn(
                name: "PreviousAccessScope",
                table: "ConnectorGrants");
        }
    }
}
