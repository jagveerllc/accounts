# Billing (Stripe)

Only the control plane talks to Stripe (saas-design.md 12.7). The apps read plans from the
`workspaces` claim and report metered usage to `/v1/usage`. Ayrport asks `/v1/entitlements` for its plans instead. Settings are in
[configuration.md](configuration.md#billing-stripe); endpoints in [api.md](api.md#billing-api).

## How it works

- **Customers and subscriptions.** One Stripe customer per workspace (metadata `workspace_id`), created at the first
  checkout with the Team's name (the person's name for a Personal workspace) and the email of the Owner who checks
  out, where invoices and receipts go. The Billing page shows both to Owners and Admins; Owners change them in the
  customer portal. The billing worker keeps them in step (`BillingCustomerUpdates`, an outbox written with the change,
  retried with backoff): a renamed Team, an Owner's new name or email, and an Owner who stops being one (a transfer,
  a role change, leaving), whose email gives way to the longest-serving Owner's. A value is only replaced while
  Stripe still has the one that changed, so a name or email the customer entered in Checkout or the portal stays.
  At most one live subscription per workspace, with one item per product (quantity = seats on Team, 1 on
  Pro) or the All Apps item, which replaces the product items. Pro is for Personal workspaces, Team for teams.
- **Ayrport publishing.** Games are free to play. Every workspace publishes a few on Free
  ([configuration.md](configuration.md#catalog)); more than that needs the workspace's Ayrport Pro, Team or All Apps plan (`publish_games`) and a period that covers the instant of the check: one a paid invoice
  covers, or the renewed period while Stripe holds its invoice as a draft (about an hour after each renewal, as for the
  other products, so a renewal paid in that hour never takes games offline). Ayrport's backend asks the entitlement API
  (`/v1/entitlements`, [api.md](api.md#entitlement-api-v1entitlements)). The past-due grace period doesn't keep
  Ayrport games online: a renewal whose payment fails ends serving at once. A scheduled cancellation keeps them online
  until the period end and takes them offline at that instant, even if a webhook or the billing worker is late. Every
  loss is recorded in the serving-loss feed, which Ayrport reads to unpublish the games, so they don't come back by
  themselves after a later payment. A renewal that is only late (the subscription is still active and not set to
  cancel) is no loss: serving pauses until Stripe reports it, and nothing is unpublished.
- **Checkout** (`/checkout?product=&tier=&interval=`) creates the first subscription with a Stripe Checkout Session.
  A workspace has at most one open session (it expires after 31 minutes): the same request gets it again, and a
  different one expires it first, so two sessions can't both turn into subscriptions. The session's idempotency key
  is made from the workspace, the session it replaces, the request and its `expires_at`, so a retried request gets
  the same session and never a second one. If two subscriptions still happen (a session created outside the account
  center), the webhook records the second one in the database, refunds its payment, then cancels it, logs an error
  and shows a notice on the Billing page. Refund first, so a failed refund leaves it running and retryable; the
  billing worker retries failed steps with backoff, and the notice says it is pending until both are done. Stripe's
  idempotency keys last 24 hours. Accounts checks the payment's refunds before and after each request.
  It sends only the outstanding balance and waits for successful refunds covering the whole payment.
  Pending refunds or inconsistent records keep the obligation open. If a newer invoice appears while the
  refund is outstanding, reconcile the entire subscription history with Finance before closing the case.
  A subscription ID belongs to one workspace (unique index).
- **Changes** go through the Subscriptions API. The plan and its seats change on the account center's Plans page, and Billing
  cancels and resumes the subscription:
  - increases (add a product, switch to All Apps, Monthly to Yearly, more seats) are prorated and invoiced at once
    (`proration_behavior=always_invoice`, `payment_behavior=error_if_incomplete`, so a declined card changes nothing);
    their extra included usage is granted prorated in the same way (see "Usage pool");
  - decreases (remove a product, leave All Apps, Yearly to Monthly, fewer seats) are stored as a pending change that
    takes effect at the period end recorded when it was requested. `Billing:PendingChangeLead` (1 hour) before then the
    billing worker applies it to Stripe without proration, so the renewal invoice has the lower values; products,
    features and included usage keep the higher values until the period ends, and so does the usage period, even when
    Stripe already started a new one (switching Yearly to Monthly moves Stripe's billing anchor, so the monthly plan
    and its first invoice start that hour early). If the moment has passed (the worker was down, or Stripe's renewal
    webhook came first), the change is applied at once with prorations, which credit the difference;
  - while the current period isn't paid (after a renewal Stripe keeps the invoice as a draft for about an hour), every
    plan change is refused with `409 period-unpaid`, so an interval switch can't start a new, paid period over an
    unpaid one; before refusing, the subscription's latest invoice is read in case `invoice.paid` is late. Credit can
    still be bought;
  - cancel at the period end, and resume. The plan ends at that period end: entitlements are Free from then on and
    the billing worker refreshes the claims at that moment, without waiting for `customer.subscription.deleted`
    (Stripe retries it for up to three days). A cancellation gets no past-due grace period beyond the period end.
    From then on the Plans page says the plan has ended and the workspace is on Free (`ended` in the billing
    state), with no Resume: Stripe can't resume an ended subscription, so resume and plan changes are refused
    (`409 subscription-ended`) and the Owner subscribes again with a new checkout. That checkout first reads the old
    subscription from Stripe in case its deletion event is late (otherwise the new one would look like a duplicate);
    while Stripe still has it open, it is refused (`409 subscription-ending`);
  - Admins only add seats: up to 25 at a time and 100 in all; Owners do everything else.
- **Seats** are always Stripe's current quantity: after a decrease is applied, nobody joins beyond the lower number,
  even while the higher entitlements last. If billable members ever exceed the paid seats (a Dashboard change, a race),
  the billing worker raises the quantity at renewal: just before it without proration, or within a day after it with
  an immediate prorated invoice, and logs a warning.
- **3D Secure.** Upgrades that the bank wants authenticated are refused (`402 payment-authentication-required`) and
  nothing changes; the account center can't run the authentication step yet. Checkout and the customer portal handle
  it.
- **Webhooks** (`POST /api/stripe/webhook`) update the workspace's billing row; every event re-reads the subscription
  from Stripe, so events can arrive late, twice or out of order. Entitlements, the usage period and the claim follow.
- **Payment failure.** At renewal Stripe starts the new period while the subscription is still `active` (the invoice
  is a draft for about an hour), so the new period's included usage is granted then. If the charge fails
  (`past_due`), the period counts as unpaid until `invoice.paid` covers it: the control plane stores how far the
  subscription is paid (the latest service period end of a paid invoice's lines). Only invoices that pay for a
  period count: `billing_reason` `subscription_create` or `subscription_cycle`, a paid Checkout Session, or an
  interval change (`subscription_update` with a full, non-proration line for the period that starts then): one
  made in the account center is charged at once and went through only if paid; one the billing worker applies
  before the boundary counts once its invoice is paid. Proration and manual invoices don't, so a paid seat added
  after renewal doesn't mark the renewal paid. While the period is unpaid, its
  included usage is cut to what's already used (a Personal workspace keeps at least Free's allowance), on-demand
  usage is off, and credit stays usable. The subscription keeps its features and limits for
  `Billing:PastDueGracePeriod` (7 days), with a banner in the account center; after that, or when Stripe marks it
  `unpaid`, the workspace has Free's features. When `invoice.paid` arrives, even after the grace period, the period's
  whole included usage is back (not prorated), and so is on-demand usage. A cancelled subscription means Free, and
  Free's usage period starts when Stripe ended it (`ended_at`; for a cancellation for non-payment that is before the
  period end), so the ledger starts over with Free's included usage: Free's allowance on a Personal workspace,
  nothing on a Team. If it ended in a period it never paid for, that period's grant stays capped until its end, so
  a late payment or anything else can't give it back.
- **Usage pool** (saas-design.md 12.5): included usage, then credit, then on-demand usage up to the spend limit, then `402`.
  Included usage is the sum over the items (per seat × seats, or flat; plus Free's Personal allowance on a Personal
  workspace). The ledger grants it per period: the whole amount at the start; an increase during the period adds the
  difference times the share of the period left (like Stripe's price proration); a decrease takes nothing back, and
  raising the plan again only adds what goes beyond the highest level already granted, so changes can't create usage.
  When a period ends early (Monthly to Yearly), the included usage used beyond the share of the period that passed is
  carried into the new period as used, so switching can't create usage either.
- **Credit** is bought on every plan, Free too, as one-time Checkout payments (credit packs); `checkout.session.completed` (or
  `checkout.session.async_payment_succeeded` for delayed payment methods) adds it once per session. It carries over.
  A refund (`charge.refunded`) or a dispute (`charge.dispute.created`) of a credit-pack payment takes back the credit
  in proportion to the amount refunded or disputed, once; the balance may go negative, which blocks new reservations
  until it is covered. When a dispute closes (`charge.dispute.closed`) as won, or an inquiry closes without a
  chargeback, credit is restored only to the extent that refunds and other open or lost disputes allow. Each event about a
  dispute (`charge.dispute.updated` and `.funds_reinstated` too) reads the charge from Stripe again, so a later one also
  corrects what an earlier one missed.
  For partial refunds alongside partial disputes, the charge total does not identify overlap. Accounts reverses
  the larger of the refund total and the combined dispute total, capped at the original purchase. The warning
  identifies the charge and event. `ReviewCents` is the maximum additional amount that might be due if the
  totals cover separate losses. Check the latest charge in Stripe before adjusting credit. Multiple warnings
  for the same charge describe successive snapshots and must never be added together.
  Find all pending snapshots with
  `SELECT "ReviewChargeId", "ReviewCents", "EventId", "ProcessedAt" FROM "ProcessedStripeEvents" WHERE "ReviewChargeId" IS NOT NULL AND "ReviewedAt" IS NULL ORDER BY "ProcessedAt" DESC`.
  After reconciliation, mark only the reviewed event IDs with `"ReviewedAt" = CURRENT_TIMESTAMP`. Pending snapshots survive event cleanup.
- **On-demand usage.** Owners and Admins turn it on and set a spend limit per period; that attaches the metered price
  to the subscription. Billed on-demand usage is reported to the Stripe meter as meter events of whole cents, with an
  `identifier` per workspace, period and running total (so retries never double-count), from durable reports in the
  database, retried with backoff. Stripe bills it in arrears with the next invoice. After each period ends
  (`Billing:ReconcileDelay`) the meter's total is compared with the ledger; mismatches are logged and counted
  (`accounts_on_demand_mismatched_periods`). Fractions of a cent left at the end of a period aren't billed. On-demand
  usage is on only while the subscription has the metered price: it goes off when the subscription ends, when a new one
  starts, and when someone removes the price in the Stripe Dashboard. The last spend limit stays as the suggestion for
  turning it on again.
- **Deleted workspaces** buy nothing more. Deleting a Team (or an account, with its Personal workspace and solo
  Teams) first expires the workspace's open Checkout Sessions: the one the billing row records and every open one of
  its customer, credit packs included. A session that was paid meanwhile stops the deletion (`409 checkout-completed`),
  so the person sees the new plan or credit first. For a Team this happens under its billing lock together with the
  deletion, and a checkout can't start for a deleted workspace. If something is paid for a deleted workspace all the
  same (a session created in between, or outside the account center), the webhook refunds it: a credit pack's payment
  in full instead of adding credit, a new subscription's latest payment before cancelling it (recorded like a
  duplicate, reason `DeletedWorkspace`, Stripe refund reason `requested_by_customer`, retried by the billing worker).
  For a credit pack, Accounts checks the total paid including tax and leaves the original paid Checkout event
  unacknowledged until Stripe confirms the full refund. Monitor `CorrectByHand` alerts and reconcile any failed
  or unresolved refunds in Stripe. If delivery attempts end, resend the original paid Checkout event after
  reconciliation. A failed refund notification on a deleted workspace is recorded for review.
  A deleted workspace keeps only a subscription that was already set to end at its period end; if it is resumed (a
  customer portal page left open), the webhook, and the billing worker for any it missed, set it to end again.
- **A deleted workspace's customer** is deleted in Stripe (its billing name, email, address and payment methods; Stripe
  keeps its invoices and payments) by the billing worker, once nothing is owed or due on it: 30 days after the
  deletion and after its subscription ended (a subscription past its period end is read again from Stripe in case
  its end was missed), with no unwanted subscription left to refund, no on-demand usage left to report or reconcile,
  and no open invoice. An open invoice holds it a week at a time, until 90 days after the deletion. The billing row
  keeps the customer's ID (`CustomerDeletedAt` records when it went), so late events still find the workspace.
- **Usage periods** follow the subscription's billing period (yearly plans have yearly periods: yearly items include a
  year of usage, and the spend limit is per year). Workspaces without a subscription use calendar months.

## Refunded subscriptions

When someone refunds a subscription payment in Stripe, Accounts takes the paid plan of that period away, but only when the
case is clear: the charge is refunded in full and not disputed, it paid exactly one first or renewal invoice, and the
customer, workspace, currency, total, items, prices, quantities and period all match the current subscription. Several
refunds may add up to the full amount. The previous period's on-demand usage, billed on the same invoice, doesn't matter.

- The current period's grants end, its unused included usage goes, and claims and serving deadlines follow. Free access,
  an operator's grants and bought credit stay.
- Accounts changes nothing in Stripe. The next renewal and scheduled changes stay in place, so cancel the subscription too
  when it should end. A new period or a new subscription counts as usual, and a later event for the refunded one doesn't
  bring it back.
- Anything else leaves the plan as it is and is logged as `refund-review`: a partial refund, another period, prorations, a
  payment for several things. Look at the invoice in Stripe and decide. For an immediate stop, suspend the app's access
  ([instances.md](instances.md#who-gets-in)).
- A dispute (chargeback) of a subscription payment never changes the plan, because it may still be won. It is logged as
  `dispute-review`, and as `dispute-lost` when you have lost it. If the plan should end, cancel the subscription in Stripe.
- A pending refund, or a subscription that isn't synced yet, answers with an error so that Stripe sends the event again.
  When Stripe has given up, resend it from the dashboard. An event that was already handled does nothing.

Refunds of credit packs are described above, those of creator sales in [marketplace.md](marketplace.md).

## Set up a Stripe account

### 1. Run `scripts/stripe-bootstrap`

It reads a catalog and **previews by default**. Use separate management credentials from a protected shell.
For live writes, prepare a [commercial review](administration.md) in the correct installation and mode first.
Set `ACCOUNTS_CATALOG_DATABASE` to a read-only connection with access to the approval journal.
A dry run uses the Stripe API. The offline review commands work without Stripe.
Keep output private, particularly when creating a webhook. CI never writes to Stripe.

```bash
# Test mode first. --dry-run only lists what would change.
STRIPE_API_KEY=sk_test_... scripts/stripe-bootstrap --catalog path/to/catalog.json --dry-run
STRIPE_API_KEY=sk_test_... scripts/stripe-bootstrap --catalog path/to/catalog.json \
  --apply --account acct_example --revision "$reviewed_revision" \
  --portal-return-url https://account.example.com/ \
  --webhook-url https://account.example.com/api/stripe/webhook

# For a separately authorized live release, supply the exact approved file and reviewed revision.
STRIPE_API_KEY=sk_live_... scripts/stripe-bootstrap --catalog path/to/catalog.json --live \
  --apply --account acct_example --revision "$reviewed_revision" --approved proposal.json \
  --portal-return-url https://account.example.com/ --webhook-url https://account.example.com/api/stripe/webhook
```

It creates or updates:

| Object | What |
|---|---|
| Products | `jagveer_arxtic`, `jagveer_biostox`, `jagveer_caxadia`, `jagveer_chaox`, `jagveer_ayrport`, `jagveer_xygnal`, `jagveer_all_apps` (one per catalog product and All Apps), `jagveer_credit`, `jagveer_on_demand`. Fixed IDs, metadata `catalog_product`. |
| Billing meter | `event_name` from `Billing:OnDemand:MeterEventName` (`on_demand_usage`): sum of `value`, customer from `stripe_customer_id`. Values are cents. |
| Prices | One per lookup key, metadata `catalog_item`: every `Billing:Items` key (recurring, licensed, `UnitAmountUsd` per seat or flat, monthly or yearly), every credit pack (one-time, `PriceUsd`), and the on-demand prices (recurring, metered on the meter, 1 cent per unit, one per interval: `on_demand_usage`, `on_demand_usage_yearly`). |
| Customer portal configuration | Invoice history, payment method updates and customer details (name, email, address, phone, tax ID) on; subscription cancellation and plan changes off, because plans change in the account center. Metadata `managed_by=accounts-stripe-bootstrap`. Prints `Stripe:PortalConfigurationId`. |
| Webhook endpoint (with `--webhook-url`) | API version `2026-10-28.endive`, the events below. Prints the signing secret once, at creation. |

An apply first checks `GET /v1/account` and the catalog revision printed in the dry run, then performs a read-only
preflight. An existing price mismatch stops the write. Keep the previous item as retired, use a new lookup key
and renew existing subscriptions against their original price. `--replace-changed` is preview-only.
Only a loopback test server accepts `--api-base`.

The bootstrap key needs write access to Products, Prices, Billing meters, Customer portal and (with
`--webhook-url`) Webhook endpoints; use a secret key from your machine or a separate restricted key, never the
runtime key.

### 2. Restricted key

Create a restricted key (`rk_live_...`) for the control plane and store it as the secret `stripe-api-key`
(`Stripe:ApiKey`). It needs:

| Resource | Permission | Used for |
|---|---|---|
| Customers | Write | One customer per workspace; reading and updating its billing name and email; deleting it after its workspace is deleted |
| Checkout Sessions | Write | Subscription and credit checkouts; expiring a replaced session, or a deleted workspace's open ones; reading completed sessions |
| Subscriptions | Write | Reading subscriptions; plan, seat, interval and on-demand changes; cancel and resume; cancelling duplicates |
| Invoices | Write | Invoice previews (`POST /v1/invoices/create_preview`): the next invoice and prorations; a duplicate's payments |
| Refunds | Write | Refunding a duplicate subscription's payment, or what was paid for a deleted workspace |
| Charges | Read | Refunded and disputed credit-pack payments |
| PaymentIntents | Read | The credit pack behind a charge (its metadata) |
| Disputes | Read | Disputed credit-pack payments |
| Prices | Read | Resolving lookup keys |
| Products | Read | Prices of the products |
| Billing meters | Read | Finding the on-demand meter, and its event summaries for reconciliation |
| Billing meter events | Write | Reporting on-demand usage |
| Customer portal | Write | Portal sessions for payment methods and invoices |

With the [creator marketplace](creator-marketplace.md) it also needs these. The Dashboard finds a permission by the name in brackets.

| Resource | Permission | Used for |
|---|---|---|
| Accounts v2, recipient configuration (`v2_account_recipient_write`) and merchant configuration (`v2_account_merchant_write`) | Write | Creating a creator's Stripe account, its state, and the link to its Express dashboard |
| Connected accounts (`connected_account_write`) | Write | The platform's own account, whether a creator can be paid out to a bank account in the right currency, and asking a creator in the US for their tax details |
| Account Sessions (`account_session_write`) | Write | Stripe's embedded pages in the account center: onboarding, account, payouts and tax forms |
| Transfers (`transfer_write`) | Write | Sending creators their share, and taking back what was refunded |
| Balance settings (`balance_settings_write`) | Write | Keeping creators' shares in your Stripe balance until they are due (`Marketplace:ReserveShares`) |
| Balance (`balance_read`) | Read | The fee and the settled amount of a payment |
| Payouts (`payout_read`), also for connected accounts | Read | A creator's payout history |
| Tax rates (`tax_rate_read`) | Read | Where sales tax was collected |

Everything else: None. Accounts also runs with a full secret key (`sk_live_...`), and then logs a warning at every start: whoever gets hold of
that key can do anything in the Stripe account.

### 3. Webhook endpoint

If you didn't pass `--webhook-url`, create it in the Dashboard (Developers → Webhooks):

- URL: `https://account.example.com/api/stripe/webhook` (it is public through the `/api` route; nothing else of the
  API needs to be).
- API version: `2026-10-28.endive` (`StripeApi.Version`; an event of another version is logged with a warning). Stripe.net 53.3.0
  calls the API as `2026-12-16.endive`, a later monthly version of the same release; the version of an endpoint can't
  be changed later, so moving the endpoint to it means a new endpoint (and signing secret) together with
  `StripeApi.Version`.
- Events (`StripeEvents.HandledTypes`; `scripts/stripe-bootstrap --webhook-url` adds the ones an endpoint is missing):
  - `checkout.session.completed`
  - `checkout.session.expired`
  - `checkout.session.async_payment_failed`
  - `checkout.session.async_payment_succeeded`
  - `customer.subscription.created`
  - `customer.subscription.updated`
  - `customer.subscription.deleted`
  - `customer.subscription.trial_will_end`
  - `invoice.paid`
  - `invoice.payment_failed`
  - `charge.refunded`
  - `refund.updated`
  - `refund.failed`
  - `charge.dispute.created`
  - `charge.dispute.updated`
  - `charge.dispute.funds_reinstated`
  - `charge.dispute.closed`

Store its signing secret (`whsec_...`) as the secret `stripe-webhook-secret` (`Stripe:WebhookSecret`).

### 4. Customer portal

The bootstrap configures the portal. If you set it up in the Dashboard instead (Settings → Billing → Customer
portal), turn on only:

- invoice history;
- payment method updates;
- customer information: name, email, billing address, phone and tax ID;

and turn off subscription cancellation, plan and quantity changes, and pausing. Set the business name, terms and
privacy links and the default return URL `https://account.example.com/`. Put the configuration's `bpc_...` ID in
`Stripe:PortalConfigurationId` (or leave it empty to use the default configuration).

### 5. Dashboard settings

- **Revenue recovery** (Settings → Billing → Subscriptions and emails → Manage failed payments): use Smart Retries
  over at least `Billing:PastDueGracePeriod` (7 days; for example "retry up to 4 times within 2 weeks"), and when all
  retries fail, **mark the subscription as unpaid**. Unpaid keeps the invoice open and the workspace on Free until
  someone pays it in the portal; cancelling instead would end the subscription and need a new checkout.
- **Stripe Tax**: set it up before turning on `Stripe:AutomaticTax`: the head office, one registration for each place that you registered
  with for sales tax, and a preset product tax code that fits your plans (for example software as a service). Every new checkout then
  shows and collects the tax there. A subscription keeps the setting it started with, and so does the preview of its next invoice. To add
  tax to an older one, tell the customer and turn on automatic tax for that subscription in Stripe.
- **Emails**: receipts and failed-payment emails, as you prefer; the account center shows a banner too.

### 6. Configure and deploy

`Billing:Provider=stripe` with the two secrets (chart: `config.billing.provider=stripe`, `stripe-api-key` and
`stripe-webhook-secret` in `secrets.existingSecret`). Readiness fails until every catalog lookup key and the meter
resolve, with the missing keys in the log.

## Development and tests

- **Standalone Compose** points `Stripe:ApiBase` at stripe-mock in Development. The mock
  returns sample prices and Checkout URLs without saving changes or sending webhooks. Cloud Build CI uses
  the same mock. The shared stack adds [a local proxy](../stack/stripe-state.mjs) that remembers sessions
  and subscriptions for end-to-end tests. To test a real payment flow, use a Stripe test account.
- **Tests** never call Stripe. API tests use an in-memory Stripe and signed webhook events
  (`backend/Accounts.Tests/TestSupport/FakeStripe.cs`); `StripeGatewayTests` and `StripeBootstrapTests` run the real
  Stripe.net calls against stripe-mock when `ACCOUNTS_TEST_STRIPE_MOCK` is set (CI runs it as a service; locally
  `ACCOUNTS_TEST_STRIPE_MOCK=http://localhost:12111` with compose's `stripe-mock`).
- **Plan-change verification.** Check the [preview and confirmation contract](api.md) with a discounted
  upgrade, a credit balance and a Monthly to Yearly switch. Compare the preview's immediate amount with
  the finalized invoice. The preview and update use the same proration instant. Change the target from a
  second session before confirming and verify the first quote is rejected.
- **Against a Stripe test account** (by hand, never in CI): run the API without `Stripe:ApiBase` and with a test
  key, bootstrap the test account, and forward webhooks with the Stripe CLI:
  `stripe listen --forward-to http://localhost:8301/api/stripe/webhook`, using the secret it prints as
  `Stripe:WebhookSecret`. Test cards: `4242 4242 4242 4242` (succeeds), `4000 0000 0000 0341` (attaches, then fails
  on renewal).

## Catalog changes

[Product descriptors](configuration.md#product-descriptors) specify the available features, meter units, limit
bounds and upgrade direction. The installation sets the grant amounts and prices. Both the API and Stripe
bootstrap validate the catalog against the same descriptors. A descriptor update by itself creates no Stripe
resources. Review the existing profiles, active grants, scheduled changes and retired prices before switching
contracts. A longer minimum interval counts as a reduction and waits for renewal.

At startup (and every 30 seconds) the billing-independent `catalog-claims` worker compares a fingerprint of the
catalog with the stored one. When it differs, it stores the new one. When something the claim carries changed too
(products, tiers, features, limits), it raises every workspace's claim revision `v` in the same transaction and then
queues a claim sync for every account, in batches. So new limits and features reach the apps within minutes instead
of at each workspace's next change, and an app never sees new claims with an old `v`. A change of names, prices,
included usage or credit packs leaves the claims and their revisions alone.

During a rolling deploy two catalogs run side by side. The process that started last decides: it stores its
fingerprint and keeps a heartbeat beside it, and a process with another catalog stands aside, postponing claim syncs
and billing upkeep. When the newer process goes away (a deploy that was rolled back), its heartbeat stops, and after
2 minutes the remaining process takes over again with its own catalog. The metric `accounts_catalog_stale` is 1 while
a process stands aside. That is normal for the length of a deploy; when it lasts longer, two versions with different
catalogs keep running.

## Known limitations

- Upgrades can't run 3D Secure in the account center (see above): the customer is told to use a card that doesn't
  need it, or the portal.
- How far a subscription is paid comes from the paid invoice's `billing_reason` and line periods; this, `ended_at`
  and the order of renewal events are tested with synthetic events only, not against real Stripe.
- A decrease applied after Stripe already renewed (the catch-up path) is credited by Stripe, but the period's
  included usage was already granted at the higher level.
- Changing the interval also moves the metered on-demand item to the other interval's price; Stripe's handling of
  usage already metered in that period is unverified against real Stripe.
