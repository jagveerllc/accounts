using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261229104500_MarketplaceSupport")]
public sealed class MarketplaceSupport : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE market_support_cases (
            order_id uuid PRIMARY KEY REFERENCES market_orders(id),
            reason text NOT NULL CHECK (reason IN ('delivery','purchase','refund','dispute','recovery')),
            message text NOT NULL CHECK (length(message) BETWEEN 1 AND 500),
            status text NOT NULL DEFAULT 'open' CHECK (status IN ('open','escalated','resolved','appealed','final')),
            revision int NOT NULL DEFAULT 1 CHECK (revision>0),
            due_at timestamptz DEFAULT now()+interval '48 hours', response text,
            opened_at timestamptz NOT NULL DEFAULT now(),updated_at timestamptz NOT NULL DEFAULT now(),
            buyer_details boolean NOT NULL DEFAULT false,
            appealed_at timestamptz, owner_id text, responder text, approver text,
            CHECK ((status IN ('resolved','final'))=(due_at IS NULL)),
            CHECK ((responder IS NULL)=(approver IS NULL))
        );
        CREATE INDEX market_support_due ON market_support_cases(due_at) WHERE due_at IS NOT NULL;
        CREATE TABLE market_support_history (LIKE market_support_cases, PRIMARY KEY(order_id,revision));
        CREATE FUNCTION market_support_snapshot() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          INSERT INTO market_support_history SELECT NEW.*;
          RETURN NEW;
        END $$;
        CREATE TRIGGER market_support_changed AFTER INSERT OR UPDATE ON market_support_cases
            FOR EACH ROW EXECUTE FUNCTION market_support_snapshot();

        -- An operator response can never initiate a payment. Financial changes may open or
        -- escalate a support case, atomically with the hold, even during an inbox replay.
        CREATE FUNCTION market_payment_support() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE cause text;
        BEGIN
          IF NOT EXISTS (SELECT FROM market_orders WHERE id=NEW.order_id AND terms ? 'creator') THEN
            RETURN NEW;
          END IF;
          IF NEW.refund_requested_at IS NOT NULL AND (TG_OP='INSERT' OR OLD.refund_requested_at IS NULL) THEN
            cause := 'refund';
          ELSIF NEW.disputed>0 AND (TG_OP='INSERT' OR OLD.disputed IS DISTINCT FROM NEW.disputed) THEN
            cause := 'dispute';
          ELSIF NEW.hold IS NOT NULL AND (TG_OP='INSERT' OR OLD.hold IS DISTINCT FROM NEW.hold) THEN
            cause := 'recovery';
          ELSE
            RETURN NEW;
          END IF;
          INSERT INTO market_support_cases AS s(order_id,reason,message)
            VALUES(NEW.order_id,cause,'Review the payment and the buyer’s remaining remedy.')
          ON CONFLICT(order_id) DO UPDATE SET
            status=CASE WHEN s.status='appealed' THEN 'appealed' ELSE 'escalated' END,
            due_at=least(s.due_at,excluded.due_at),updated_at=now(),revision=s.revision+1,
            response=CASE WHEN s.due_at IS NOT NULL THEN s.response END,
            owner_id=CASE WHEN s.due_at IS NOT NULL THEN s.owner_id END;
          RETURN NEW;
        END $$;
        CREATE TRIGGER market_payment_case AFTER INSERT OR UPDATE OF refund_requested_at,disputed,hold
            ON market_payments FOR EACH ROW EXECUTE FUNCTION market_payment_support();
        -- The refund itself answers a request that nobody has written about. The buyer can still appeal.
        CREATE FUNCTION market_refund_answered() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          UPDATE market_support_cases SET status='resolved',due_at=NULL,updated_at=now(),revision=revision+1,
              response='Your payment was refunded in full.'
            WHERE order_id=NEW.order_id AND reason='refund' AND status='open' AND NOT buyer_details AND owner_id IS NULL
              AND NOT EXISTS (SELECT FROM market_payments p WHERE p.order_id=NEW.order_id
                AND (p.pending OR p.review OR p.hold IS NOT NULL));
          RETURN NEW;
        END $$;
        CREATE TRIGGER market_payment_refunded AFTER UPDATE ON market_payments FOR EACH ROW
            WHEN (NEW.refunded>=NEW.gross AND NOT NEW.pending AND NOT NEW.review AND NEW.hold IS NULL)
            EXECUTE FUNCTION market_refund_answered();
        INSERT INTO market_support_cases(order_id,reason,message,opened_at,due_at)
          SELECT DISTINCT ON (o.id) o.id,
            CASE WHEN p.refund_requested_at IS NOT NULL THEN 'refund' WHEN p.disputed>0 THEN 'dispute' ELSE 'recovery' END,
            'Review the payment and the buyer’s remaining remedy.',coalesce(p.refund_requested_at,p.review_since,now()),
            coalesce(p.refund_requested_at,p.review_since,now())+interval '48 hours'
          FROM market_orders o JOIN market_payments p ON p.order_id=o.id
          WHERE o.terms ? 'creator' AND (p.refund_requested_at IS NOT NULL OR p.hold IS NOT NULL OR p.disputed>0 AND p.review)
          ORDER BY o.id,p.review_since,p.charge;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
            IF EXISTS (SELECT FROM market_support_history) THEN
                RAISE EXCEPTION 'Retain support history while order cases exist';
            END IF;
        END $$;
        DROP TRIGGER market_payment_case ON market_payments;
        DROP FUNCTION market_payment_support();
        DROP TRIGGER market_payment_refunded ON market_payments;
        DROP FUNCTION market_refund_answered();
        DROP TABLE market_support_cases,market_support_history;
        DROP FUNCTION market_support_snapshot();
        """);
}
