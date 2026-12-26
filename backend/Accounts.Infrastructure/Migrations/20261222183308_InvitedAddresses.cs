using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class InvitedAddresses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InvitedAddresses",
                columns: table => new
                {
                    AddressHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UnsubscribeToken = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    LastInvitedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InvitedThatDay = table.Column<int>(type: "integer", nullable: false),
                    BlockedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvitedAddresses", x => x.AddressHash);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InvitedAddresses_LastInvitedAt",
                table: "InvitedAddresses",
                column: "LastInvitedAt",
                filter: "\"BlockedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_InvitedAddresses_UnsubscribeToken",
                table: "InvitedAddresses",
                column: "UnsubscribeToken",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InvitedAddresses");
        }
    }
}
