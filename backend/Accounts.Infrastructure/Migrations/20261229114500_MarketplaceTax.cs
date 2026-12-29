using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

/// <summary>Where the tax of a sale was due (<c>US-WA</c>), for creators' statements and the operator's returns.</summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261229114500_MarketplaceTax")]
public sealed class MarketplaceTax : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE market_payments ADD COLUMN tax_region text CHECK (length(tax_region) BETWEEN 2 AND 11);");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE market_payments DROP COLUMN tax_region;");
}
