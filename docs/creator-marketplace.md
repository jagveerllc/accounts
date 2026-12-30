# Self-service creator marketplace

This optional extension lets creators apply, list work and set prices on an installation that supports [product listings](creator-listings.md). Try it in Stripe test mode first, then [go live](#go-live) with a database and keys of its own. A self-host runs its own platform account, agreement, review process and fee policy. The installation operator receives its commission. Hosting this software does not set up a payment to Jagveer.

## Set up a test

Use the [pilot acceptance runbook](creator-marketplace-pilot.md) to qualify each release, check open orders and rehearse recovery.

1. Configure the [marketplace](marketplace.md) on an isolated test database and apply Accounts migrations. Use a test platform account and test Connect credentials. Keep order acceptance and transfers off initially. Check the webhook endpoint, worker, installation binding and restricted key permissions.
2. In the [example configuration](../deploy/marketplace.example.json) set `Enabled` and `CreatorMarketplace` to true. Leave `Live` false for the test. Use a US operator and an approved, documented US creator and bank route with USD pricing and settlement. Its maximum delay must permit at least 14 days. Replace the example keys, use your installation ID and set `Offers` to an empty object if you only use creator listings. Static offers and their fees retain their own configuration.
3. Set `CreatorProducts` to the exact product instance IDs that implement the listing and delivery checks. For example, use `["ayrport"]` for a single instance registered under that ID. The descriptor of the product has to say [what people can sell in it](creator-listings.md#give-an-app-a-marketplace). Configure the product's service identity and enable its own marketplace integration. Avoid using a resource assigned to a static offer.
4. Publish the installation's seller agreement at a durable HTTPS address. Set `CreatorTermsUrl` and a unique lowercase `CreatorTerms` version for each change. Changing either requires a new application under the current terms. Keep the historical text available. Configure support, a refund contact and an appeals procedure.
5. Enable [delegated review](administration.md#creator-applications-listings-and-policy) and refresh the pinned manifest and permissions in both services before starting Accounts. Configure at least two different reviewers, or [one operator](administration.md#one-operator) who takes both steps. With the marketplace enabled, anyone who qualifies can apply from the account center. No invitation or per-creator configuration is required.
6. Test the whole workflow below with separate creator, buyer and staff accounts. Enable `AcceptOrders` for test checkout, then `ReleaseTransfers` for simulated settlement. Never connect the test database or its identities to a live installation. The account center and the product say that no real money moves while `Live` is false.

## From application to delivery

A recently authenticated creator with a verified email declares US residence, adulthood, rights to the work and agreement to the current seller terms. Accounts records the version, address and consent. A returned application can be corrected and resubmitted. An approved applicant completes Stripe Connect onboarding. Approval alone cannot make a work purchasable.

The product verifies the creator and workspace, binds a stable resource to the work, and requests a listing for a specific release. A second staff member confirms the first review. The release goes on sale as soon as it is approved. The seller can change its price within policy or pause sales. A change in title or release requires another review. A withdrawal stops new sales. A buyer retains their personal, nontransferable hosted license through ordinary delisting, subject to refunds, safety restrictions and availability. Tips never unlock a work.

The product controls free previews and discovery. A signed-in buyer obtains a short-lived quote from that product. Accounts displays price and license before Checkout. The buyer confirms, apart from every other term, that they buy a license and when it can end. A verified payment creates the receipt and access grant. The product checks access server-side before delivering protected material. The buyer can revisit the purchase in the account center and request a refund. See the [listing and delivery protocol](creator-listings.md) for routes and retry behavior.

## Settlement and refunds

| New installation default | Behavior |
| --- | --- |
| $0.99 to $199.99 | USD per offer. The operator can change the price bounds for future sales. |
| 10% commission | The seller also covers actual USD processing costs up to the remaining share. For example, a $20 sale without tax and a $0.88 processing fee leaves $17.12. |
| 14-day refund window | A timely buyer request holds the payment for a full refund. Finance must confirm the refund through the reviewed workflow. A late request goes to the exception queue. Mandatory remedies still apply. |
| 14-day hold | The hold must cover the refund window and fit the approved route. Pending, disputed and held payments can require a longer review. |
| $25 transfer threshold | Qualifying mature shares are grouped by seller. Each payment retains its own transfer record. The bank payout follows the connected account's schedule. |

All policy changes, including fee, hold and threshold updates, pause new quotes until affected sellers have explicitly accepted the new policy and their applications have been approved again. Reviewers should give sellers notice before scheduling a change. The agreement history preserves every accepted policy. Existing licenses and paid orders retain their original terms. Check the pending enrollment status in Administration for a submission made before the seller started payout onboarding.

Accounts locks the displayed agreement address and policy revision when recording seller acceptance. A stale form requires a fresh review. The checkout snapshot protects a buyer's original terms when a reviewer changes future policy. A buyer request alone does not confirm a refund. Review provider outcomes and journal postings before you answer. A confirmed full refund revokes the paid grant and reverses the seller share, commission and processing cost recovery. The operator bears unrecovered costs. Reconcile against [the statement](../deploy/marketplace-statement.sql), provider balances and payouts. If a seller requests closure with less than the threshold, stop new sales and wait for holds to mature. Then each remaining share waits in Administration, where **Pay out the last share** waives the minimum balance only. Account deletion waits for open orders and unresolved seller balances. Bank payment still follows Stripe's schedule.

For creator purchases the guarantee and hold start when Accounts first verifies a successful payment. A provider reversal reopens an outstanding request at its original filing time. The receipt shows the restored guarantee. Check provider evidence before proposing another payment. Unsettled requests remain on hold.

For overlapping remedies use **Payments and refunds** to record the verified total in cents and a restricted case reference. If a guaranteed request still has a shortfall, escalate it with the provider and retain the hold. The statement shows an upper bound for the remaining buyer payment until overlap is resolved. A write-off of a creator recovery does not satisfy a buyer request.

A confirmed full chargeback satisfies a buyer's refund request and must not prompt another refund. A pending dispute keeps the payment on hold. Reconcile partial chargebacks and overlapping refunds with Stripe and document the buyer's remaining remedy. The service blocks additional automatic refunds on disputed creator payments.

To pause new purchases, disable `AcceptOrders` while keeping the service, signed events, recovery and support operational. Keep approvals available for existing orders. Removing the feature or stopping workers is not a settlement procedure.

## Help with an order

Buyers ask for help with a paid creator order under **Purchases** in Accounts, and read the answer there and in an email. A refund has
its own button, which keeps the time of the request. A refund request, a dispute or a hold opens nothing by itself: it is a fact about
the payment, and only a question of the buyer is a question. When an order is refunded in full, an open question about it ends with
the refund. Sellers see only whether there is an open question. The buyer's data export has their messages and the answers, without
private notes.

[Operators](administration.md#payments-and-what-buyers-ask) have 48 hours to answer. A buyer can disagree with an answer once. With
several operators, others then decide. For something new after the final answer they write to the installation's Support. Keep the
creator extension enabled while buyers can still disagree. The startup guard blocks retirement or shutdown with an open question.
Pausing orders keeps questions and payment review going.

## Interrupted checkout

If the product check or quote expires, use **Back to the app** and request a fresh quote on the original page. The same step applies to creator tips. The link uses a configured product origin, a page of the product's descriptor and a validated identifier. Review any changed terms before continuing.

The worker queues an immediate check for unpaid orders under an older policy. It verifies the session and installation, expires an open session and releases the reservation only after Stripe confirms an unpaid expiry. A captured payment retains its original terms. If verification is incomplete, check **Purchases** before retrying. A provider timeout or conflicting status must not result in a second payment.

For an unmapped creator reservation the worker can replay the original checkout with the same idempotency key between five minutes and 20 hours after reservation. It rechecks the current listing and admission and expires an open session if it is no longer valid. An order with no known session by the end of the retry window is held for operator recovery. Verify the Checkout Session in Stripe before attaching its ID. If the platform has no matching session, keep the reservation blocked and escalate for reconciliation. Creating a new payment with a different key risks a double charge.

## Recheck delivery before a checkout

For each key in `Marketplace:CreatorProducts`, set `Marketplace:DeliveryChecks:<product>:Url` to its HTTPS verification endpoint. In every app with the shared packages the path is `/api/commerce/delivery-check`. An `http` address needs `AllowPrivateHttp: true` next to it, and is only for an independently protected private network. Supply a different random 32-byte or stronger key per product as a hex string through a secret reference. For Ayrport, set `Marketplace__DeliveryChecks__ayrport__Secret` in Accounts and `Commerce__DeliveryCheckKey` in Ayrport to the same value. Substitute the key of your product. Use the workloads’ `extraEnv` and `valueFrom.secretKeyRef` or a mounted secret. Do not put the key into the public catalog, logs, client bundles or checked-in values. Restrict ingress to Accounts and redact the `X-Delivery-Key` header at the proxy.

Immediately before opening or resuming checkout, Accounts posts JSON with a new `id`, the buyer `subject`, `product`, `resource`, `kind` and `version`, with the configured key in `X-Delivery-Key`. The product verifies the live binding, permissions, sample and available delivery. Only HTTP 204 with `X-Delivery-Check` equal to the request ID allows checkout. A timeout, redirect, missing configuration or negative result blocks checkout. The check neither grants access nor consumes a download. The earlier browser notice and the delivery check complement each other. If delivery fails after a Stripe session has opened, pause the work and handle access restoration or refund through the order.

## Sales tax

With `Stripe:AutomaticTax` on, Stripe adds sales tax to the price wherever the operator is registered to collect it, and the buyer sees it before paying. A marketplace collects this tax itself in most states of the US, also for its creators' sales: the tax goes neither into the commission nor into the creator's share.

- Accounts sends Stripe the tax code that the product's descriptor gives for the type of work, so the rate fits it. A tip buys nothing and isn't taxed.
- Set the head office and a registration for each state in Stripe Tax before turning the setting on. Without a registration Stripe calculates nothing. Register with the state first.
- Accounts keeps the state where tax was collected with the payment. Creators see their sales by month and state under **Sales**, as some states require of a marketplace.
- Stripe sends each buyer a receipt with the tax on it.

Stripe's reports have the amounts for each return. Filing stays with the operator, or with a filing service that Stripe offers. List what has to be filed under `Marketplace:TaxTasks`:

```json
"TaxTasks": [
  { "Id": "wa-sales-tax", "Label": "Washington sales tax", "Region": "US-WA", "From": "2027-01-01", "Months": 1, "DueDays": 25 },
  { "Id": "1099", "Label": "1099 forms for creators", "From": "2027-01-01", "Months": 12, "DueDays": 22 }
]
```

[Taxes to file](administration.md#taxes-to-file) in Administration then lists each period with its due date and the creators' sales in it, and the operator records there what was filed. Take the dates from your own registration.

## Creators' tax forms

Stripe prepares the 1099 forms from what each creator was paid and the tax details they gave Stripe. Accounts requests them for each creator in the US (`tax_reporting_us_1099_misc`), and Stripe pauses the payouts of a creator who passes its limit without a name, address and verified tax number. Turn on delivery to the creators in Stripe's Dashboard (Connect, Tax forms). The operator reviews and files them there in January. Creators open and download theirs with **Tax forms** in the account center, which also asks for a missing tax number.

## Emails

Accounts emails creators when their application, a listing or their account is decided, and buyers when Stripe confirms a full refund or a question about an order is answered. If Stripe later reverses the refund, Accounts reopens review and queues one correction. Operators get one email a day while something waits in Administration, and another within the hour after a new question or a payment that needs a decision. It goes to everyone in `Administration:Grants` who may read that queue, with a link to `ProfileSupport:ConsoleOrigin`.

## Go live

1. Pass the [acceptance runbook](creator-marketplace-pilot.md) in test mode with the release you deploy.
2. Have the seller agreement, the license, refunds, taxes, privacy and retention reviewed for the places you sell in. What creators and buyers declare about age and residence isn't verified beyond Stripe's own checks.
3. Turn on Connect in live mode in Stripe's Dashboard, and set up Stripe Tax and the tax forms there. Preferably use a restricted live key with these [permissions](billing.md#2-restricted-key).
4. Deploy with `Live: true`, live keys, a database that never had a test marketplace, and [the live approval](administration.md#live-marketplace) of Administration. The first start binds the database to the installation, the Stripe account and live mode.
5. Turn on `AcceptOrders`, buy one work yourself and refund it. Turn on `ReleaseTransfers` when the first payout is due. Turn on `ReserveShares` with the first sale: a share is sent from your own Stripe balance after the hold, and Stripe would have paid that money out to your bank by then. A share that the balance doesn't cover is tried again every three hours, and the operators get an email.
