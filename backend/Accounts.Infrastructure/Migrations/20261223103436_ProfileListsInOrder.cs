using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProfileListsInOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ProfileRelations_TargetId_Kind",
                table: "ProfileRelations");

            migrationBuilder.CreateIndex(
                name: "IX_ProfileRelations_SourceId_Kind_CreatedAt_TargetId",
                table: "ProfileRelations",
                columns: new[] { "SourceId", "Kind", "CreatedAt", "TargetId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProfileRelations_TargetId_Kind_CreatedAt_SourceId",
                table: "ProfileRelations",
                columns: new[] { "TargetId", "Kind", "CreatedAt", "SourceId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ProfileRelations_SourceId_Kind_CreatedAt_TargetId",
                table: "ProfileRelations");

            migrationBuilder.DropIndex(
                name: "IX_ProfileRelations_TargetId_Kind_CreatedAt_SourceId",
                table: "ProfileRelations");

            migrationBuilder.CreateIndex(
                name: "IX_ProfileRelations_TargetId_Kind",
                table: "ProfileRelations",
                columns: new[] { "TargetId", "Kind" });
        }
    }
}
