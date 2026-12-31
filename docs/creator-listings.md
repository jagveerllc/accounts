# Creator listings and purchase authorization

Use this guide when connecting a product backend to an Accounts marketplace. Start with [creator enrollment and policy](creator-marketplace.md) and [marketplace operation](marketplace.md). All examples use synthetic identifiers. No production checkout is authorized by this feature.

## Give an app a marketplace

Accounts has the seller's application and review, prices, checkout, tax, receipts, refunds, payouts and their pages. It knows no app and no type of work by itself: the app describes what people make in it. Nothing in Accounts' code changes for a new one.

1. Add `marketplace` to the [descriptor](configuration.md#product-descriptors) of the product, which the app publishes in its `deploy/product.json`.

   ```json
   "marketplace": {
     "sellAt": "/studio",
     "items": [
       { "type": "story", "name": "Story", "page": "/works/{id}", "taxCode": "txcd_10302000" },
       { "type": "template", "name": "Template" }
     ]
   }
   ```

   | Field | Meaning |
   | --- | --- |
   | `sellAt` | The app's page where people publish their work and set its price. The page of a seller in Accounts links to it. |
   | `items[].type` | The app's own word for a type of work: a lowercase identifier. Listings, receipts and links keep it, so never rename or remove one that was sold: what is on sale would lose its page and its tax code. |
   | `items[].name` | What people call it, on receipts and in the review: "Story". |
   | `items[].page` | The app's page of one, with `{id}` for its ID. Purchases, emails and the review link to it. It shows the active page. To review a replacement, verify the exact pending resource and version using the app’s authenticated review procedure. Keep it unapproved if that version cannot be inspected safely. Leave this field out for something without a page. |
   | `items[].taxCode` | [Stripe's product tax code](https://docs.stripe.com/tax/tax-codes). Without it Stripe uses the general one for digital goods (`txcd_10000000`), which can be wrong for your state. |

2. In the app, use the shared packages: `AddCreatorSales` and `MapCreatorSales` for the delivery check and `CommerceClient` for the calls below. Their guide has the whole list. An app without them can follow this page.
3. On the installation, name the product instance in `Marketplace:CreatorProducts` and give it a [delivery check](creator-marketplace.md#recheck-delivery-before-a-checkout). Accounts doesn't start with an instance whose descriptor has no `marketplace`.

## Product responsibilities

Only a private product service can write a listing or issue a quote. Use the existing `accounts-api` service token for the named product instance, as for `POST /v1/commerce/access`. Configure that exact instance in `Marketplace:CreatorProducts`. Keep `/v1` behind the internal gateway. A browser must never receive the service credential or choose the seller, workspace, type of work, release or product. Resolve all of them on the server from the authenticated owner and an authorized lookup of the work.

The product must verify distribution rights, audience, moderation, release eligibility, publication rights and availability. Establish the paid binding durably before making the offer active. A paid work stays protected even when the store is unavailable or the offer disappears. Keep a public preview separate from the full content. A free sample and an optional tip each confer no paid rights. Enforce the license on every delivery path, including file and asset retrieval.

A resource is a permanent opaque key scoped to the product instance. Use up to 63 lowercase ASCII letters, digits, underscores and hyphens, starting with a letter or digit. End it with `-` and the 32 hexadecimal digits of the work's ID, such as `title-6f650196fd384410bbde0a277a426dc6`, so that receipts can link to its page. Never reuse a sold key, including a legacy offer or pass. The work's first submission pins its beneficiary, workspace and type for both kinds of offer. A change of owner closes eligibility. It does not reassign money. Release identifiers are case-sensitive ASCII letters, digits, underscores, periods or hyphens, up to 128 characters. Use the same canonical form on every request.

## Listing protocol

Send this JSON to `POST /v1/commerce/listings`. A successful request returns HTTP 200 with a fresh listing view.

```json
{
  "product": "example-studio",
  "resource": "title-6f650196fd384410bbde0a277a426dc6",
  "kind": "sale",
  "accountSub": "example-owner",
  "workspaceId": "ws_example",
  "artifactType": "story",
  "version": "cd9a4969-4aa1-4c9a-a0f5-9fab36b883d9",
  "label": "A winter tale",
  "rating": "general",
  "action": "offer",
  "amount": 499,
  "policyRevision": 1,
  "revision": 0
}
```

Send the displayed `policy.revision` as `policyRevision` on offer and price. Refresh and show the new proceeds after a conflict. Pause remains available if the policy has changed. Check `seller` in the status before free work gets a price. It says what the seller still has to do in the account center: `apply`, wait for the `review`, give their settings `attention`, set up `payouts`, or nothing (`ready`). Only `payouts` can wait until after the work is offered: nobody can buy it before.

`artifactType` is one of the `items` in the product's descriptor. Another one is refused with `400`. A `pause` may leave it out: the listing keeps its type. Choose `sale` for a one-time personal license or `tip` for a separate optional payment. Amounts are integer USD cents. Send the work's title as `label`, trimmed to 1–120 characters, and its content `rating` if it has one, which the reviewer sees. Use the operator's current price bounds, fee and refund policy. The application must show the seller any processor fee separately from the percentage commission.

Use `POST /v1/commerce/listings/status` with `product`, `resource`, `kind`, `accountSub`, `workspaceId` and `version` to inspect an offer. Both routes return `id`, `product`, `resource`, `kind`, `state`, `label`, `amount`, `currency`, `revision`, `version`, `reason`, `fee`, `policy`, `shared`, `seller` and `approved`. A new listing has state `new`, an empty ID and revision 0. `approved` is the release that a review last approved, which people may have bought. For existing listings compare the returned label and version to the current product record. A fresh title, rating or release needs another review.

| Action | Precondition | Outcome |
| --- | --- | --- |
| `offer` | Any state but suspended | Puts the work on sale at this amount. If a review has approved exactly this title, rating and release, the listing is `active` at once. If not, it is `pending`, and becomes `active` by itself when Administration approves it. |
| `price` | Pending, active, paused or returned, matching title and release | Changes the amount and keeps the state. |
| `pause` | Active | Stops new purchases. `offer` starts them again. |

The first offer also decides who is paid. If the workspace has another owner, `shared` is true in their answers. They can pause the sale and offer the work at the same price. Only the seller changes the price: `403 invalid-seller` for anybody else.

Pause keeps the stored amount. Each successful creator change advances the revision and records the exact price and evidence. Administration may approve, reject or suspend independently. The creator cannot self-reinstate a suspended offer. On a 409 response or an uncertain write, fetch status before retrying. A 403 response indicates an authorization or eligibility problem. A 400 response indicates invalid input.

When an active release becomes unavailable, send `POST /v1/commerce/listings/withdraw` with its `product`, `resource`, old `version` and a unique `receipt` UUID. Reuse the same receipt on retries. This operation pauses listings for that exact release, also one that waits for its review, and advances paused revisions to invalidate a concurrent offer. The product must also stop issuing new quotes. Reconcile a failed withdrawal promptly. Existing access and customer remedies remain separate from sales controls.

## What a work sold

`POST /v1/commerce/sales` with `product`, `resource`, `accountSub`, `workspaceId` and `days` answers the seller's own totals for the work, for the period and altogether ([API](api.md)). Show them to nobody else.

## Purchase and delivery

1. After checking the product's own audience and delivery requirements, call `POST /v1/commerce/quote` with `product`, `resource`, `version` and optionally the signed-in buyer's `accountSub`. Omit the subject on a public preview. The response contains `granted` and an array named `offers`. Each price includes `id`, `product`, `resource`, `kind`, `label`, `amount`, `currency`, `fee`, `revision`, `license` and `termsVersion`. The seller of the work gets `own: true` with the public price, because nobody buys their own.
2. A signed quote creates a purchase opportunity for that subject, listing revision and policy for up to 15 minutes. A public quote, a raw URL and a delivery check create none. After guest sign-in, return to the product for a signed quote. The legacy offers feed is unchanged.
3. Link to the Accounts page at `/marketplace?product=…&resource=…&offer=…&artifact=…` with the URL-encoded values from the quote. `artifact` is the type of the work, for the way back to it. The page shows this offer alone, and Stripe's own back link leads to it again. The account center reads `GET /api/marketplace`, displays the current price, tax treatment and license, and obtains consent. After the buyer confirms adult US payment authority, submit `offer`, `revision`, `termsVersion`, `adult: true`, `country: "US"` and a fresh UUID `attempt` to `POST /api/marketplace/checkout`. Keep the same attempt on retries. These declarations record self-attestation only. Live sales need separate age and location controls. A stale or missing quote or agreement produces `409 offer-changed`. Refresh from the product.
4. Accounts revalidates the parties, seller agreement, workspace, route and current Stripe payout eligibility. It locks the listing and policy during order reservation, freezes the seller, release, terms and amounts, then opens Checkout. The redirect is no proof of payment. Only a verified payment grants access. Reconciliation closes stale sessions and honors valid captures that won a race with withdrawal.
5. Check delivery via `POST /v1/commerce/access` with `product`, `resource` and authenticated `accountSub`. Existing grants follow paid orders by resource through repricing, withdrawal and approved updates. A tip never grants access. A denial or transport failure cannot turn a paid work into free content.
6. The signed buyer can retrieve receipts from `GET /api/marketplace/purchases`, newest first, 50 payments per page. Pass the last one's `receipt` as `?after=` for the next page. Use the existing order refund route with the receipt reference. A request does not itself confirm the provider outcome.

Personal exports include the seller's current application, consent history and listing revisions, and the requesting buyer's purchase opportunities and order history. They omit the other party's identity. The database remains scoped to one installation, provider account and mode.

## Checkout interruptions

Accounts verifies the seller's effective Owner role in the work's workspace and the signed buyer's current instance admission before quoting, while reserving the order, and before returning a provider URL. Both accounts must remain active with verified email. A public preview verifies only the seller. These checks apply to new sales. Existing licenses continue to use the ordinary product delivery checks.

Keep the marketplace worker running. It rechecks open creator sessions locally in batches of five, with at least one minute between completed checks for a session. A busy queue can delay checks. If eligibility changes, the worker asks Stripe to expire an open session and honors an already captured payment against its original terms.

When an order has no saved session ID after five minutes, the worker can retry the exact frozen Checkout request under the original idempotency key. It verifies the platform, mode, session identity, installation and order metadata before recording a recovered session. The existing inbox limits attempts. At 20 hours, automatic creation retries stop. Use the operator recovery queue to verify and link the original session, even if the listing changed. Never create a replacement manually while the original outcome is unknown.

## Local verification

Run the PostgreSQL marketplace tests with the project's isolated `ACCOUNTS_TEST_POSTGRES` configuration. They use a closed provider stub. No Stripe credentials are needed.

```sh
dotnet test backend/Accounts.Tests -c Release --filter 'FullyQualifiedName~PostgresMarketplaceTests|FullyQualifiedName~CreatorApplicationTests'
```
