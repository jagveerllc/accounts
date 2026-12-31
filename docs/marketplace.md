# Creator sales and payouts

This is an opt-in feature for an Accounts installation of your own. Keep live sales and transfers disabled until the release and payment checks below have passed. Existing Jagveer subscriptions, free installations and operator grants do not require creator commerce.

This page covers operator-configured offers. For self-service applications, creator-set prices and reviewed listings, follow the [creator marketplace guide](creator-marketplace.md).

## Choose a deployment

Each operator sells to buyers in its own Stripe account. The operator handles pricing, support, refunds, disputes, fraud, tax, negative balances and recovery. Creator shares use separate transfers to connected accounts. Stripe pays connected balances out to banks on their own schedules. A successful transfer does not mean the creator has been paid by their bank.

Use separate test and live databases, issuers, credentials and webhook destinations. On first access the marketplace binds the database to the installation identifier, platform account and mode. Changing any of these in place stops marketplace operations. Keep signed event processing and the worker running during a pause.

1. Prepare an [installation of your own](self-hosting.md) with Stripe billing and a private set of operator subjects. Review the [existing billing setup](billing.md), including the operator's own workspace subscription prices.
2. Copy [marketplace.example.json](../deploy/marketplace.example.json) into the operator directory. Use the same installation ID. The people who review payments are the installation's operators (`Operator:Subjects`). Supply the platform account, operator country and matching publishable key. The example switches are off, its routes unapproved and its offers disabled.
3. Keep the restricted API key and webhook signing secret in the existing runtime secret store. Its permissions are in [billing.md](billing.md#2-restricted-key). Never paste a secret into the marketplace JSON, rendered files or source checkout.
4. Register the platform webhook events listed in `HandleStripeEventCommandHandler.HandledTypes` in [StripeEvents.cs](../backend/Accounts.Application/Billing/StripeEvents.cs). Include expiration, asynchronous payment success and failure, refunds and dispute updates. The existing verifier checks Stripe signatures. Connected-account events cannot drive workspace subscriptions. The worker periodically reads payout history separately.
5. Configure an approved test route, creator subject and product resource. For static offers, enrollment requires an operator-configured offer for that exact subject and a compatible payout currency. Keep the offer disabled while vetting the creator. Existing creators retain access to their payout dashboard when their last offer is retired. Enable `Enabled` first. Complete embedded onboarding before opening orders. Separate `AcceptOrders` and `ReleaseTransfers` so sales can be paused independently from settlement. Turning off transfers also pauses automatic recoveries. Existing paid access, webhook intake, charge reconciliation and support remain active during a pause.
6. Use the same settings for Compose and Helm. These commands validate and render files locally.

```sh
node scripts/installation.mjs check ../operator/installation.json --marketplace ../operator/marketplace.json
node scripts/installation.mjs render ../operator/installation.json ../operator/release-2 --marketplace ../operator/marketplace.json
```

The generated Accounts chart values and mounted application settings carry the same policy. The Connect browser policy is enabled only for a configured marketplace. Supply your own support and legal links. Include pricing, refund windows, payout restrictions, tax treatment, data retention and procedures for loss of access. Set up Stripe fraud controls and operator review of creators before listing any offer.

## Publish one benefit

A resource is a permanent, opaque ID scoped to a product. Configure it at both ends. A single offer maps to exactly one creator's issuer subject. The operator curates these mappings in private configuration. An end user cannot supply a creator, amount, fee or resource to Checkout. Never reassign an ID to different content. Preserve sold IDs while buyers retain rights. Review the application's own permissions, license and moderation decisions before listing the resource.

| Application | Optional additional check |
| --- | --- |
| Arxtic, Biostox, Chaox | Access to the configured assistant |
| Caxadia | Access to Chat, with existing human-only authorization and chat isolation |
| Xygnal | Research access, retaining the workspace usage and scheduling controls |
| Ayrport | Access to the selected title, retaining publishing and moderation checks. Its page and its price are for everyone who may see the title |

Workspace capabilities, product roles, plan usage and reservations still apply. For metered benefits disclose both the purchase and any usage charges. To configure the application end, see its `deploy/product.json` and the `config.commerce.resources` section of its chart. The product calls `POST /v1/commerce/access` with a product-bound service token and its own product, resource and authenticated subject. The first eligible check creates a 15-minute checkout opportunity. A denied purchase check returns a link into Accounts. To show a price before anyone buys, the product reads its open offers from `GET /v1/commerce/offers`. Existing access is evaluated from current payments on every check. The product must still authorize the operation after payment.

Select `sale`, `monthly`, `yearly` or `tip`. Tips need no prior product check and never unlock anything. Use Stripe integer minor units, set a positive purchase minimum, and increment the offer revision for a new quote. Retire offers by disabling new purchases. Existing orders snapshot the price, fee, tax setting, recipient, currency, bank currency, refund window and installation. The same customer may have a workspace subscription and a separate creator membership.

## Check product delivery

Before enabling `AcceptOrders`, configure a delivery check for each product instance whose catalog descriptor declares `marketplace.items` and has an enabled operator offer of kind `sale`, `monthly` or `yearly`. This includes Ayrport titles and passes even when creator listings are off. If you supply custom product descriptors, retain the product’s `marketplace.items` declaration so Accounts can enforce delivery checks. Accounts rejects missing or invalid settings at startup. Keep the key outside the marketplace JSON and rendered files.

For example, set `Marketplace__DeliveryChecks__ayrport__Url` to the protected Ayrport endpoint such as `https://ayrport.internal/api/commerce/delivery-check`. Supply the same random secret through `Marketplace__DeliveryChecks__ayrport__Secret` in Accounts and `Commerce__DeliveryCheckKey` in Ayrport. Replace `ayrport` with your instance key. Follow the [private endpoint and secret setup](creator-marketplace.md#recheck-delivery-before-a-checkout) and verify connectivity before accepting orders.

Accounts requires a recent product permit for that buyer and resource before contacting the product. It rechecks delivery before opening or resuming checkout, including direct requests using an offer ID. Operator checks carry the buyer's subject, the exact configured resource key, kind `sale` and version `operator-v1`. The product checks the current contents of that resource. A rejection, an eight-second timeout or a mismatched receipt stops checkout. The offer's billing interval remains unchanged. Creator listings use their reviewed version. Operator tips, automatic renewals and workspace subscriptions are unaffected.

Accounts 0.47.0 and Ayrport 0.60.0 belong together. Upgrade an installation that sells in Ayrport in this order:

1. Turn `AcceptOrders` off.
2. Upgrade Accounts, with the delivery check configured.
3. Upgrade Ayrport.
4. Open a purchase from Accounts, then turn `AcceptOrders` on again.

An older Ayrport refuses the check for operator offers and doesn't have the pages that Accounts links to. What people have bought keeps its access in between.

A check cannot cancel an already open Stripe session. If the product becomes unavailable afterward, pause the offer, reconcile in-flight orders and restore access or refund the buyer.

## Money and geography

The sale and tip schedules have separate percentage rates in basis points and optional minimum fees per currency. Round half units away from zero. For a USD 20 pre-tax sale with 1,000 basis points and a USD 0.50 fee floor, the creator receives USD 18 and the operator retains USD 2 before expenses. A zero-fee USD 5 tip gives the creator USD 5. The operator absorbs Stripe costs even if that makes its net negative. Check small transactions against the actual provider fee schedule.

Use reviewed routes only. Restrict operator and creator countries, bank country, purchase currency, bank currency, maximum permitted delay, full service agreement and route evidence. Bank and creator countries match in this version. Keep a private reference to the provider approval and test results in `Evidence`. The application limits cross-border routes to [Stripe's standard list](https://docs.stripe.com/connect/connect-cross-border-payouts) and requires a full agreement. Verify the actual pair and agreement with Stripe before onboarding. Availability for one platform cannot establish availability for another.

Require a verified email, embedded onboarding, active recipient transfer capability, enabled payouts and a suitable default bank account. Recheck eligibility at sale and transfer. The transfer uses the original charge as its source and the actual settlement currency and amount from Stripe. Conversion prorates the buyer-currency share against the provider balance amount, which handles currencies with different minor units. A zero-value recovery or an uncertain replacement goes to operator review. The connected bank amount may differ again. Never promise a bank amount from the sale quote.

## Reconcile and recover

A monthly or yearly order blocks deletion of either the buyer or the creator account from checkout initiation until Accounts confirms checkout expiration, subscription cancellation, or terminal failure. Scheduling cancellation at period end keeps this protection until the membership ends. Buyers can schedule cancellation in Marketplace. Creators should contact support to close outstanding memberships before leaving. Investigate unresolved checkouts through the operator queue and reconcile the original provider session. Keep the worker running during a sales pause. One-time purchases and tips do not block account deletion. Financial records are retained.

The buyer can see receipts, request a refund for each payment and schedule membership cancellation. The operator queue lists refund requests by charge and identifies enrollments still waiting for a Stripe account after 20 hours. Check those enrollments in Stripe before attempting recovery. Operators act on refund requests through the platform's Stripe Dashboard, or from the review queue when the payment is held there. After checking the outcome in Stripe, choose **Close request** and record the decision. This removes the request from the queue and keeps the reason in the audit log. It does not move money or release a payment hold. Older requests identify the order, so check the requested charge with the buyer first. The webhook and daily refresh apply the resulting Stripe amounts. If delivery fails, stop sales, reconcile affected charges and issue replacements or refunds under the stated policy. Preserve history during content withdrawal.

- Use the [read-only statement](../deploy/marketplace-statement.sql) to compare amounts and references. Review the operator queue at `/marketplace/review` using a recent sign-in. It answers with the queue, recent orders and the audit log. Examine `market_orders`, `market_payments`, `market_journal` (purchase currency), `market_balances` (actual settlement currencies), `market_moves`, `market_payouts` and `market_audit`. Join by order and charge. Never aggregate currency codes together. Payout history is by seller, and a payout can cover multiple sales.
- An exhausted event can be requeued. A checkout with an unknown result requires its existing Checkout Session ID. Accounts looks up the object and verifies correlation before linking it.
- Never create a transfer in Stripe by hand to fix a lost response. **Look it up in Stripe** searches for the transfer of an unconfirmed attempt. If Stripe has it, Accounts confirms it. If it doesn't, the attempt is forgotten and its payment held for a decision. Wait five minutes after the last attempt. You can also match a transfer or reversal by its ID. Bank payout failure is separate from transfer recovery.
- Reconcile provider balances including failed refund credits, dispute debits and returns. Handle unrecoverable losses as operator exposure.
- Daily charge refresh supplements webhook delivery. Payout polling starts every six hours and follows the provider cursor in pages of 100 entries. The creator screen shows the latest 100. Daily subscription scans also fetch paid invoices missing from the webhook history. Use the provider's full statement for high-volume accounts and independent reconciliation. A discrepancy requires pausing release and reviewing the original provider records.

## Decide held payments

Accounts stops settling a payment when it can't tell what is right, and shows it in the operator queue with the reason. A pending payment or dispute can suspend access. No transfer or reversal runs on the held payment until the issue is resolved.

| Reason (API) | What happened |
| --- | --- |
| `pending` | A refund or dispute is still open at Stripe. It leaves the queue or gets another reason when it ends. There is nothing to decide yet. |
| `partial-refund`, `partial-dispute` | Part of a taxed payment went back to the buyer. The creator's share assumes that the operator keeps all of the tax. |
| `refund-and-dispute` | Both happened. Accounts uses the larger amount until finance verifies how much the credits overlap. |
| `overlap` | The same buyer holds two paid orders for one resource, for example after a refund failed. |
| `country` | The buyer of a creator's work, or who left a tip, gave Stripe a billing address in another country than the one they confirmed. |
| `recovery` | The creator's share was taken back and is due again, for example after a won dispute. Stripe doesn't allow a second transfer from the original charge, so this one comes from your own balance. |
| `rounding` | What is left is less than the smallest unit of the settlement currency. |
| `refused` | Stripe refused the transfer or a recovery, or an unconfirmed one turned out not to exist. The audit log has Stripe's reason. A share that your own Stripe balance didn't cover isn't held: it is tried again every three hours. |

For a creator charge with a partial dispute, compare the final credits in Stripe with what the buyer wrote.
Keep the payment on hold if evidence is incomplete. Never assume that two credits cover distinct amounts.

1. In Administration, choose **Count a refund and a dispute once**. Enter the total distinct credit in cents and the
   dispute's case ID or another private reference, separated by a space. For a $20 sale with a $15 refund and $5 chargeback,
   use `2000 case_42` only if the two credits are separate, or `1500 case_42` if the $5 is included in
   the $15. Keep buyer information and evidence documents outside of it.
2. With several operators, a second one checks the evidence and approves. Accounts checks the provider records
   again before updating the journal. This action sends no money. A guaranteed request stays on hold
   until all of the gross amount is covered. If any amount is still due, arrange the remaining remedy
   through the provider, inform the buyer and reconcile the updated amounts.
3. Review changes to a previously reconciled payment. A new or changed refund or dispute invalidates
   the prior decision, and the payment waits under **To decide** again.

For other eligible held payments compare the totals with Stripe and use the appropriate action.

- **Let the payment continue** settles the payment at its current amounts. The next round sends the creator what is still due once the refund window has passed, or takes back what was sent too much. A remainder too small for Stripe is written off to the operator. If the amounts change later, the payment can be held again.
- **Refund the buyer** asks Stripe to return the remaining amount. If the answer is lost, check the charge in Stripe and retain the same payment revision for any retry. Once a refund clears, the buyer loses access and the next settlement reclaims the creator’s share. Cancel a membership separately in Stripe to stop renewals.

The receipt shows a pending refund while confirmation is outstanding. Accounts emails the buyer once when Stripe verifies the full cash refund, including tax. Partial refunds, open disputes and combined credits do not qualify. If Stripe later reverses the refund, Accounts reopens review and queues a correction. Check the original filing date and the latest Stripe evidence before deciding again. Mail delivery retries independently. Never submit another refund to fix an email failure.

A reason, if you give one, goes into the payment's history with your account. A decision applies to the amounts you saw. If the payment changed in the meantime, Accounts refuses it and you load the queue again.

Watch the outbox gauges `marketplace_events`, `marketplace_transfers` and `marketplace_reviews` and the worker `marketplace` in the [metrics](configuration.md#metrics). An alert on the age of the oldest review tells you that a decision is waiting.

## Qualification

Run the gateway, settlement and PostgreSQL marketplace tests with the normal Accounts suite. Exercise the separate Stripe sandbox with a domestic sale, one approved international FX sale, a second operator country and a rejected route. Verify onboarding restrictions, delayed checkout, refunds before and after transfer, dispute win and loss, insufficient balance, worker restart, bank failure and reversal rounding. Compare the statement for each currency to the exported totals. Require operator review and recorded provider approval before enabling each live route. Repository tests and sample values are insufficient evidence of live eligibility.
