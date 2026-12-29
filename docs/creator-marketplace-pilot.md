# Creator marketplace pilot acceptance

**Run this in Stripe test mode.** A pass covers the specific release and installation tested. Use synthetic people, works and
bank details. Never attach a live key, account, webhook destination or database to this exercise.

## Prepare the installation

1. Follow [test setup](creator-marketplace.md#set-up-a-test) and [Stripe permissions and events](marketplace.md#choose-a-deployment).
   Start with `AcceptOrders` and `ReleaseTransfers` off. Record the builds, migrations, product IDs,
   test platform binding, approved US/USD route, agreement and policy revisions. Back up Accounts,
   Administration, product databases and object versions together. Rehearse both clean install and upgrade.
2. Run the [PostgreSQL suite](creator-listings.md#local-verification) and the marketplace options and
   gateway tests. Confirm the database tests actually ran. Run `node --test scripts/marketplace.test.mjs`
   to check the configuration rules. Verify a mismatched platform or installation fails closed.
3. Generate and pin the [review manifest](administration.md#creator-applications-listings-and-policy)
   for the deployed modules. Check creators, balances, marketplace and remedies against the reviewed
   permissions in **both** services. Prepare two independent staff pairs for the appeal test, or one [sole operator](administration.md#one-operator). A mismatched pin, missing
   grant, revoked reviewer, conflicted reviewer and self-approval must each prevent the affected action.
   Check legacy operator routes are disabled. Log approval and rejection references.
4. For each eligible product, use a separate service identity and [private delivery callback](creator-marketplace.md#recheck-delivery-before-a-checkout).
   Verify rotation with orders paused. The retired key must fail. Inspect sanitized proxy and application
   logs for leaks. For Ayrport enable creator sales on a migrated API. Each replica counts a visitor's
   downloads for itself, so use one to test the limits. Read samples and full assets from the actual test storage. A stored inventory alone
   cannot detect a missing bucket object.

## Exercise the buyer and seller paths

Run these checks for each product in Stripe test mode. Use separate orders for incompatible outcomes.
Record **sandbox** and **local simulation** results separately. Use the closed provider stub for timing
boundaries, ambiguous responses and outcomes Stripe cannot simulate. Document which paths still lack
provider confirmation. Never modify the payment ledger to manufacture a pass.

| Exercise | Acceptance evidence |
| --- | --- |
| Apply without an invitation | Return an application, correct and resubmit it, then approve with separate staff. Missing declarations, unverified email, unsupported geography, incomplete Connect onboarding or disabled payouts block the affected step. Verify the consent version, URL, policy and time. |
| Review and sell | Publish an approved seller's draft with a price. Check price bounds and displayed proceeds. Approve it, check that it is on sale, reprice and pause. A different workspace, seller, title or release cannot reuse the approval. |
| Check every public path | For Ayrport test a standalone gamelet, story excerpt, separate music sample, first graphic as cover and optional poem excerpt. Check Explore eligibility and direct asset requests as a visitor, nonbuyer and buyer. Public samples must work independently. Full files, other graphics, game builds and complete text or audio require access. A tip grants none. |
| Enable test orders | Set `AcceptOrders=true`. Try a guest quote, a different buyer, missing consent, an expired quote and stale price. Before opening and resuming Checkout test an invalid callback key, wrong response ID, timeout, unavailable release and exhausted allowance. None should return a payable URL. A valid callback must consume no delivery allowance. |
| Buy and replay | Accept the displayed license, amount and buyer declarations. Exercise cancellation, failed and delayed payment, success, restart, duplicate and out-of-order signed events and an invalid signature. Retry with the original attempt ID. Check one receipt, one matching charge and one license only after verified success. Check the account library and product delivery. |
| Change consent | Hold an unpaid session and a paid order. Change the commission by reviewed proposal. Then independently change the agreement version and URL. Old forms and quotes fail. Confirm fresh acceptance and approval before new quotes. Observe unpaid session retirement and verify any earlier capture retains the original snapshot. |
| Interrupt checkout | Drop the session response and follow [interrupted checkout](creator-marketplace.md#interrupted-checkout). Verify same-key recovery at five minutes and manual review at 20 hours. Check revoked buyer admission and removed seller ownership prevent checkout. Never create a replacement while provider status is unknown. |
| Replace, withdraw and roll back | Test pending, rejected and approved replacements. Only the exact approved replacement may activate. Withdraw the old version twice with the same receipt, then replay it after replacement. Verify new sales stop for the withdrawn version only. Roll back by submitting the known-good build for fresh approval. Existing licenses survive ordinary delisting. Hidden works remain inaccessible. |

## Exercise support and settlement

1. Open a delivery case from a paid receipt. Check another buyer cannot view or change it. In **Creator
   order support** verify the 48-hour response target and send a reviewed update. Confirm a payment hold
   blocks resolution. Verify the seller sees only an open or closed notice. On an automatic case,
   add buyer details once and confirm the deadline stays fixed. Check the export includes the buyer's
   conversation without internal notes. After the hold clears, close the case and check the buyer's
   receipt. Appeal once.
   The original decision makers must be excluded. Have the second pair issue a final decision. Confirm a
   stale revision fails. Compare the ledger and grant before and after support actions. A support reply
   cannot initiate a refund. Check the dedicated refund request separately.
2. Request a refund inside the guarantee and another after it. Check the first verified payment starts
   both windows. Verify the hold, automatic case, reviewed refund, provider confirmation and revocation
   on every delivery path. Simulate a provider reversal and verify reopening at the original filing time.
   Check pending, won, lost and partial disputes. A full chargeback must prevent duplicate reimbursement.
3. For a $20 order test a $15 refund with a $5 dispute both overlapping and separate. Follow
   [finance reconciliation](marketplace.md#decide-held-payments). Verify the $5 shortfall remains held
   in the overlap case and a changed provider outcome invalidates the earlier decision.
4. Enable `ReleaseTransfers` in the sandbox. Verify no early transfer, threshold grouping, settlement,
   failed bank payout, recovery after a late refund and reconciliation after a lost transfer response.
   Test deletion with an open obligation, then [close a mature balance below threshold](administration.md#creator-applications-listings-and-policy).
   After closure confirm reversal against the original transfer only. Exercise first-attempt insufficient
   balance and dual approval of a documented operator loss. An uncertain result must prevent a write-off.
   Confirm a subsequent provider correction reconciles the loss.

## Inspect queues and reconcile

Run from the Accounts checkout with a read-only database role and a private output destination after each
drill, before sign-off and daily during the pilot. Check the database and timestamp before comparing exports.

```sh
psql -X -v ON_ERROR_STOP=1 -f deploy/marketplace-readiness.sql
psql -X -v ON_ERROR_STOP=1 -f deploy/marketplace-statement.sql
```

The [readiness report](../deploy/marketplace-readiness.sql) returns five sets in order.

1. Invalidated quotes may await expiry. Prove they cannot complete checkout. Investigate cleanup more than five minutes late.
2. Match unpaid reservations to Stripe sessions. Escalate unknown sessions at 20 hours and verify expiry before releasing any reservation.
3. Compare buyer requests, pending remedies and overlap with provider evidence. The remaining upper bound is **never** a refund instruction.
4. Match holds and unconfirmed moves to the recovery queue. Verify movement IDs in the private statement before retrying.
5. Assign overdue support to the duty operator immediately. Escalate to finance if payment evidence is missing.

Finance compares the [statement](../deploy/marketplace-statement.sql) with Stripe exports by charge,
movement and currency. Require balanced journals, exact gross, tax, actual processing fees, commission,
creator liability, refunds, reversals, write-offs and net cash. Reconcile bank payouts separately.
Investigate every variance, including a missing provider transaction on either side.

Test [metrics](configuration.md#metrics) by stopping the isolated worker, delaying a signed event and
holding a review. Confirm notifications for missing telemetry, worker success older than 15 minutes,
exhausted events or transfers and reviews older than 24 hours. Schedule the overdue-case check separately.
Record notification, acknowledgement and clearance after restart and queue drain.

## Stop, restore and sign off

Pause orders on any failed safety check. Pause transfers on settlement uncertainty and track recoveries
manually while paused. Keep signed events, reconciliation, access checks and support running. Restore backups
into an isolated network with dispatch and outbound calls blocked. Verify installation binding, order and
case history, resource protections, consent, file versions and journal totals. Reconcile the gap against
provider exports before resuming a single authoritative deployment. Never roll back to code that lacks
paid-access checks or discard historical records to bypass a migration guard.

Test staff offboarding, session revocation, personal exports, account closure and restricted access to
retained financial and support records. Document retention periods, legal holds, authorized readers,
deletion and backup expiry. Exclude secrets, personal messages and raw provider data from shared reports.

**No-go** if any required check is skipped or fails, a stale quote works, protected content leaks,
an unauthorized decision succeeds, a payment is duplicated, a discrepancy or recovery is unexplained,
a guaranteed remedy is outstanding, support is overdue or alert delivery or restore is unproven.
Recheck after draining test work. Keep a restricted record with UTC time, build and manifest digests,
test method, expected and observed outcomes, evidence links, residual limitations and named engineering,
finance, support and privacy sign-offs. Repeat affected checks after changes.

**A pass doesn't replace the review before [going live](creator-marketplace.md#go-live)** of the seller of record, rights, age and location verification beyond declarations, fraud controls,
consumer disclosures, statutory refunds, appeals, tax registration, collection, remittance and reporting,
unclaimed balances and privacy obligations in each jurisdiction.
