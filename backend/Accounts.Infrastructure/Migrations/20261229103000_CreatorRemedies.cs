using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261229103000_CreatorRemedies")]
public sealed class CreatorRemedies : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_payments ADD COLUMN remedy_evidence text, ADD COLUMN remedy_total bigint
            CHECK (remedy_total BETWEEN greatest(refunded,disputed) AND least(gross,refunded+disputed));
        -- Recover requests lost when a previously confirmed refund or chargeback failed.
        WITH restored AS (
          UPDATE market_payments p SET refund_requested_at=a.created_at,review=true,released=false,
            review_since=coalesce(p.review_since,now()),revision=p.revision+1,
            guaranteed_refund=a.created_at<=p.paid_at+make_interval(days=>(o.terms->>'refundDays')::int)
          FROM market_audit a,market_orders o
          WHERE p.order_id=o.id AND o.terms ? 'creator' AND a.action='refund-request' AND a.reference=p.charge
            AND p.refund_requested_at IS NULL AND (p.pending OR greatest(p.disputed,p.refunded)<p.gross)
            AND NOT EXISTS (SELECT FROM market_audit r WHERE r.reference=p.charge
                AND r.action='resolve-refund' AND r.created_at>=a.created_at)
          RETURNING p.charge)
        INSERT INTO market_audit(actor,action,reference,note)
          SELECT 'system','refund-reopened',charge,'Recheck provider outcome' FROM restored;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
            IF EXISTS(SELECT FROM market_payments WHERE remedy_total IS NOT NULL) THEN
                RAISE EXCEPTION 'Retain reviewed marketplace remedies';
            END IF;
        END $$;
        ALTER TABLE market_payments DROP COLUMN remedy_evidence, DROP COLUMN remedy_total;
        """);
}
