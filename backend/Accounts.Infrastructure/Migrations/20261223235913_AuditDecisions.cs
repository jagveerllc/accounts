using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AuditDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX market_resolved_refunds ON market_audit(reference) WHERE action='resolve-refund';
                """);

            migrationBuilder.AddColumn<long>(
                name: "ReviewCents",
                table: "ProcessedStripeEvents",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewChargeId",
                table: "ProcessedStripeEvents",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReviewedAt",
                table: "ProcessedStripeEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccessScope",
                table: "ConnectorGrants",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProfileClearances",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProfileId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ModeratorAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Parts = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    HandlesRemoved = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ClearedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProfileClearances", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProfileClearances_Profiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "Profiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProfileClearances_ModeratorAccountId",
                table: "ProfileClearances",
                column: "ModeratorAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_ProfileClearances_ProfileId",
                table: "ProfileClearances",
                column: "ProfileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX market_resolved_refunds;");

            migrationBuilder.DropTable(
                name: "ProfileClearances");

            migrationBuilder.DropColumn(
                name: "ReviewCents",
                table: "ProcessedStripeEvents");

            migrationBuilder.DropColumn(
                name: "ReviewChargeId",
                table: "ProcessedStripeEvents");

            migrationBuilder.DropColumn(
                name: "ReviewedAt",
                table: "ProcessedStripeEvents");

            migrationBuilder.DropColumn(
                name: "AccessScope",
                table: "ConnectorGrants");
        }
    }
}
