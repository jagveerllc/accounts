using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReviewedStaffActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StaffDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Previous = table.Column<Guid>(type: "uuid", nullable: true),
                    Resource = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Action = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Stage = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    ActorId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Target = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Revision = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Value = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StaffDecisions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StaffDecisions_Previous",
                table: "StaffDecisions",
                column: "Previous",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StaffDecisions_Resource_Stage_RecordedAt",
                table: "StaffDecisions",
                columns: new[] { "Resource", "Stage", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StaffDecisions_Resource_Target_Revision",
                table: "StaffDecisions",
                columns: new[] { "Resource", "Target", "Revision" },
                unique: true,
                filter: "\"Stage\" = 'dispatch'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StaffDecisions");
        }
    }
}
