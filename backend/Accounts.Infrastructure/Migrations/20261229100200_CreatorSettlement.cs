using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261229100200_CreatorSettlement")]
public sealed class CreatorSettlement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_payments
            ADD COLUMN refund_requested_at timestamptz,
            ADD COLUMN guaranteed_refund boolean NOT NULL DEFAULT false,
            ADD COLUMN payout_qualified_at timestamptz;
        ALTER TABLE market_journal DROP CONSTRAINT market_journal_check,
            ADD COLUMN processor_recovery bigint NOT NULL DEFAULT 0,
            ADD CONSTRAINT market_journal_balanced CHECK (cash+seller+operator_fee+taxes+processor_recovery=0);
        CREATE INDEX market_maturing ON market_payments(release_at,order_id)
            WHERE payout_qualified_at IS NULL AND NOT pending AND NOT review AND payable>transferred+written_off;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
            IF EXISTS(SELECT FROM market_orders WHERE terms ? 'creator') THEN
                RAISE EXCEPTION 'Retain creator settlement records while creator orders exist';
            END IF;
        END $$;
        DROP INDEX market_maturing;
        ALTER TABLE market_payments DROP COLUMN refund_requested_at, DROP COLUMN guaranteed_refund, DROP COLUMN payout_qualified_at;
        ALTER TABLE market_journal DROP CONSTRAINT market_journal_balanced, DROP COLUMN processor_recovery,
            ADD CONSTRAINT market_journal_check CHECK(cash+seller+operator_fee+taxes=0);
        """);
}
