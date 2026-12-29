-- Run in the operator's Accounts database. Keep reports private.
-- psql -X -v ON_ERROR_STOP=1 -f deploy/marketplace-statement.sql
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL TIME ZONE 'UTC';
-- A journal entry is balanced in exactly one currency. Zero rows expected.
SELECT reference, currency, 'purchase' AS ledger FROM market_journal
WHERE cash + seller + operator_fee + taxes + processor_recovery <> 0
UNION ALL
SELECT reference, currency, 'settlement' FROM market_balances
WHERE cash + creator + fees + proceeds <> 0;

-- Use the source charge and seller account to investigate. Never add currencies together.
WITH journal AS (
  SELECT charge,currency,sum(cash) AS cash,-sum(seller) AS owed,
         -sum(operator_fee) AS operator_share,-sum(processor_recovery) AS processing_recovered,-sum(taxes) AS tax
  FROM market_journal GROUP BY charge,currency
), moves AS (
  SELECT charge,sum(amount) FILTER (WHERE provider_id IS NOT NULL) AS sent,
         count(*) FILTER (WHERE provider_id IS NULL) AS unconfirmed
  FROM market_moves GROUP BY charge
)
SELECT o.id AS order_id, o.terms->>'creatorAccount' AS connected_account, o.product,
       o.resource, o.kind,p.charge,p.paid_at,p.currency,p.gross,p.refunded,p.disputed,p.remedy_total,
       p.gross-greatest(p.refunded,p.disputed,p.remedy_total) AS remaining_upper_bound,
       p.refunded>0 AND p.disputed>0 AND p.remedy_total IS NULL AS verify_overlap,
       j.cash,j.owed,j.operator_share,j.processing_recovered,j.tax,p.payable,p.transferred,p.written_off,p.release_at,
       p.pending,p.review,p.refund_requested_at,p.guaranteed_refund,p.payout_qualified_at,p.hold,p.released,coalesce(m.unconfirmed,0) AS unconfirmed,
       CASE WHEN j.charge IS NULL OR j.owed<>p.payable-p.transferred-p.written_off
              OR p.transferred<>coalesce(m.sent,0) THEN 'mismatch'
            WHEN p.review OR p.pending OR coalesce(m.unconfirmed,0)>0 THEN 'investigate'
            WHEN p.transferred+p.written_off>p.payable THEN 'recovery due'
            WHEN o.terms ? 'creator' AND p.payout_qualified_at IS NULL AND p.payable>p.transferred+p.written_off
              THEN 'awaiting release or balance threshold'
            WHEN p.release_at<=now() AND p.payable>p.transferred+p.written_off THEN 'transfer due'
            WHEN p.payable=p.transferred+p.written_off THEN 'balanced' ELSE 'holding' END AS state
FROM market_orders o JOIN market_payments p ON p.order_id=o.id
LEFT JOIN journal j ON j.charge=p.charge AND j.currency=p.currency
LEFT JOIN moves m ON m.charge=p.charge ORDER BY p.paid_at,p.charge;

-- Compare to the platform balance statement using each transaction or move reference.
SELECT o.id AS order_id,b.charge,b.reference,b.currency,b.cash,b.fees,
       b.creator,b.proceeds,CASE WHEN b.reference=p.balance_id THEN p.exchange_rate
                                ELSE b.exchange_rate END AS fx,b.recorded_at
FROM market_balances b JOIN market_payments p ON p.charge=b.charge
JOIN market_orders o ON o.id=p.order_id ORDER BY b.currency,b.recorded_at,b.reference;

-- Bank payouts are separate and can cover multiple transfers.
SELECT seller,provider_id,currency,amount,status,arrival,failure,checked_at
FROM market_payouts ORDER BY seller,currency,arrival;
COMMIT;
