using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

/// <summary>
/// Where the tax of a sale was due (<c>US-WA</c>), for creators' statements and the operator's returns, whether Stripe was
/// asked for a creator's tax form, and what stays in the operator's Stripe balance for creators.
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261229114500_MarketplaceTax")]
public sealed class MarketplaceTax : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_payments ADD COLUMN tax_region text CHECK (length(tax_region) BETWEEN 2 AND 11),
            ADD COLUMN balance_short boolean NOT NULL DEFAULT false;
        ALTER TABLE market_sellers ADD COLUMN tax_form boolean NOT NULL DEFAULT false;
        CREATE TABLE market_reserve (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton), amounts jsonb, set_at timestamptz,
            retry_at timestamptz NOT NULL DEFAULT now());
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE market_reserve;
        ALTER TABLE market_sellers DROP COLUMN tax_form;
        ALTER TABLE market_payments DROP COLUMN tax_region, DROP COLUMN balance_short;
        """);
}
