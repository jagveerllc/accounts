using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProfileRestrictionProjection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProfileRestrictionCursors",
                columns: table => new
                {
                    Source = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Epoch = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<long>(type: "bigint", nullable: false),
                    Acknowledged = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProfileRestrictionCursors", x => x.Source);
                });

            migrationBuilder.CreateTable(
                name: "ProfileRestrictions",
                columns: table => new
                {
                    Source = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    ProfileId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Position = table.Column<long>(type: "bigint", nullable: false),
                    FeedId = table.Column<long>(type: "bigint", nullable: false),
                    Hidden = table.Column<bool>(type: "boolean", nullable: false),
                    ChangedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProfileRestrictions", x => new { x.Source, x.ProfileId });
                    table.ForeignKey(
                        name: "FK_ProfileRestrictions_Profiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "Profiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProfileRestrictions_FeedId",
                table: "ProfileRestrictions",
                column: "FeedId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProfileRestrictions_ProfileId",
                table: "ProfileRestrictions",
                column: "ProfileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProfileRestrictionCursors");

            migrationBuilder.DropTable(
                name: "ProfileRestrictions");
        }
    }
}
