using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261230000100_RefundNotices")]
public sealed class RefundNotices : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- Outbox rows expire. Keep the last notice with the charge through every recheck.
        ALTER TABLE market_payments
            ADD COLUMN refund_notice text CHECK (refund_notice IN ('confirmed','corrected')),
            ADD COLUMN refund_uncertain boolean NOT NULL DEFAULT false;
        -- Existing settled receipts have already reported the outcome. Do not mail them again.
        UPDATE market_payments SET refund_notice='confirmed'
            WHERE refunded=gross AND NOT pending AND disputed=0;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_payments DROP COLUMN refund_notice, DROP COLUMN refund_uncertain;
        """);
}
