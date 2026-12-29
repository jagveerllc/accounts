using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class VerifiedInvitationConsent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "Reinstatement",
                table: "InvitedAddresses",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_InvitedAddresses_Reinstatement",
                table: "InvitedAddresses",
                column: "Reinstatement",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvitedAddresses_Reinstatement",
                table: "InvitedAddresses");

            migrationBuilder.DropColumn(
                name: "Reinstatement",
                table: "InvitedAddresses");
        }
    }
}
