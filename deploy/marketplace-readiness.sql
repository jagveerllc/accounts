-- Run against one migrated Accounts installation. Treat order and listing IDs as private.
-- psql -X -v ON_ERROR_STOP=1 -f deploy/marketplace-readiness.sql
-- Investigate nonempty sets using docs/creator-marketplace-pilot.md. No repair actions.
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL TIME ZONE 'UTC';

-- 1. Changed quotes can remain until expiry. A cleanup delay over five minutes
-- is a pilot alert threshold, not an extension of the 15-minute purchase window.
SELECT q.listing,
       count(*) FILTER (WHERE q.expires_at > now()) AS invalidated_unexpired,
       count(*) FILTER (WHERE q.expires_at <= now() - interval '5 minutes') AS cleanup_overdue,
       min(q.expires_at) AS earliest_expiry
FROM market_quotes q JOIN market_listings l ON l.id = q.listing
LEFT JOIN market_creator_policy c ON c.singleton
WHERE q.expires_at <= now() - interval '5 minutes'
   OR (q.expires_at > now() AND (l.state <> 'active' OR l.revision <> q.revision
       OR q.policy_revision IS DISTINCT FROM c.revision))
GROUP BY q.listing ORDER BY earliest_expiry, q.listing;

-- 2. A missing session after five minutes is eligible for worker recovery.
-- Escalate at 20 hours. A mapped session older than a day needs provider verification.
WITH unpaid AS (
    SELECT o.id, o.created_at, o.session_id IS NULL AS unmapped,
           o.terms->'creator'->'policy'->>'revision' IS DISTINCT FROM c.revision::text AS old_policy,
           l.state IS DISTINCT FROM 'active'
               OR o.terms->'offer'->>'revision' IS DISTINCT FROM l.revision::text AS old_listing
    FROM market_orders o LEFT JOIN market_creator_policy c ON c.singleton
    LEFT JOIN market_listings l ON l.id = (o.terms->'creator'->>'listing')::uuid
    WHERE o.terms ? 'creator' AND NOT o.closed
      AND NOT EXISTS (SELECT FROM market_payments p WHERE p.order_id = o.id)
)
SELECT id AS order_id, created_at, old_policy, old_listing,
       CASE WHEN unmapped AND created_at <= now() - interval '20 hours' THEN 'manual verification'
            WHEN unmapped THEN 'check recovery worker'
            WHEN old_policy OR old_listing THEN 'check session retirement'
            ELSE 'verify aged session' END AS action
FROM unpaid
WHERE (unmapped AND created_at <= now() - interval '5 minutes')
   OR (NOT unmapped AND (old_policy OR old_listing OR created_at <= now() - interval '1 day'))
ORDER BY created_at, id;

-- 3. Buyer remedies. Do not add refunds and disputes or pay this bound.
-- A disputed remainder can need review even without a buyer request.
WITH remedies AS (
    SELECT o.id AS order_id, p.currency, p.gross, p.refunded, p.disputed, p.remedy_total,
           p.pending, p.review, p.refund_requested_at, p.guaranteed_refund,
           greatest(0, p.gross - greatest(p.refunded, p.disputed, p.remedy_total)) AS remaining_upper_bound,
           p.refunded > 0 AND p.disputed > 0 AND greatest(p.refunded, p.disputed) < p.gross
               AND p.remedy_total IS NULL AS verify_overlap
    FROM market_payments p JOIN market_orders o ON o.id = p.order_id
    WHERE o.terms ? 'creator'
)
SELECT * FROM remedies
WHERE refund_requested_at IS NOT NULL OR guaranteed_refund OR pending OR verify_overlap
   OR (disputed > 0 AND remaining_upper_bound > 0 AND review)
ORDER BY refund_requested_at, order_id;

-- 4. Recovery and other settlement holds. Include outstanding movements even
-- if the corresponding payment is no longer in the review queue.
SELECT o.id AS order_id, p.currency, p.review_since, p.hold, p.review, p.pending,
       greatest(0, p.transferred + p.written_off - p.payable) AS recovery_due,
       p.written_off, m.created_at AS move_started, m.review AS move_review
FROM market_payments p JOIN market_orders o ON o.id = p.order_id
LEFT JOIN market_moves m ON m.charge = p.charge AND (m.provider_id IS NULL OR m.review)
WHERE o.terms ? 'creator'
  AND (p.hold IS NOT NULL OR p.review OR p.pending OR p.transferred + p.written_off > p.payable
       OR m.id IS NOT NULL)
ORDER BY p.review_since, m.created_at, o.id;

-- 5. Support. Missing deadlines also need attention. Omit correspondence and identities.
SELECT order_id, reason, status, due_at, now() - due_at AS overdue_by, owner_id IS NULL AS unassigned
FROM market_support_cases
WHERE status IN ('open', 'escalated', 'appealed') AND (due_at IS NULL OR due_at <= now())
ORDER BY due_at NULLS FIRST, order_id;
COMMIT;
