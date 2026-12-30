using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261230000200_DeliveryReview")]
public sealed class DeliveryReview : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE INDEX market_creator_orders ON market_orders(product,resource,created_at,id)
            WHERE kind='sale' AND terms ? 'creator';
        CREATE UNIQUE INDEX market_loss_evidence ON market_audit(reference,note) WHERE action='delivery-review';
        ALTER TABLE market_payments DROP CONSTRAINT market_payments_hold_check,
            ADD CONSTRAINT market_payments_hold_check CHECK (hold IN ('recovery','rounding','overlap','refused','country','delivery'));
        -- A finance review is not a buyer request. Keep existing cases and their appeal
        -- histories, but don't manufacture correspondence for every affected payment.
        DROP TRIGGER market_payment_case ON market_payments;
        CREATE TRIGGER market_payment_case AFTER INSERT OR UPDATE OF refund_requested_at,disputed,hold
            ON market_payments FOR EACH ROW
            WHEN (NEW.hold IS DISTINCT FROM 'delivery' OR NEW.refund_requested_at IS NOT NULL OR NEW.disputed>0)
            EXECUTE FUNCTION market_payment_support();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
            IF EXISTS (SELECT FROM market_payments WHERE hold='delivery') THEN
                RAISE EXCEPTION 'Decide outstanding delivery holds before rollback';
            END IF;
        END $$;
        DROP TRIGGER market_payment_case ON market_payments;
        CREATE TRIGGER market_payment_case AFTER INSERT OR UPDATE OF refund_requested_at,disputed,hold
            ON market_payments FOR EACH ROW EXECUTE FUNCTION market_payment_support();
        ALTER TABLE market_payments DROP CONSTRAINT market_payments_hold_check,
            ADD CONSTRAINT market_payments_hold_check CHECK (hold IN ('recovery','rounding','overlap','refused','country'));
        DROP INDEX market_loss_evidence, market_creator_orders;
        """);
}
