using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

/// <summary>One more reason to hold a payment: the billing address is outside the country that creators' titles are sold in.</summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261229221000_BuyerCountryHold")]
public sealed class BuyerCountryHold : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_payments DROP CONSTRAINT market_payments_hold_check,
            ADD CONSTRAINT market_payments_hold_check CHECK (hold IN ('recovery','rounding','overlap','refused','country'));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE market_payments SET hold='overlap' WHERE hold='country';
        ALTER TABLE market_payments DROP CONSTRAINT market_payments_hold_check,
            ADD CONSTRAINT market_payments_hold_check CHECK (hold IN ('recovery','rounding','overlap','refused'));
        """);
}
