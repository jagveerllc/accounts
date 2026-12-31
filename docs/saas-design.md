# SaaS design

How the hosted service around Arxtic, Ayrport, Biostox, Caxadia, Chaox and Xygnal fits together: one sign-in, one set of
workspaces, one catalog and one bill for every product. This repository (the control plane, the account center and
the Keycloak realm) implements most of it; the products and the public sites follow it.

This document replaces section 12 of the old `PLAN.md`, which is no longer kept anywhere. Its sections keep their old
numbers, so a citation such as "saas-design.md 12.6" in code, comments or another repository means section 12.6 here. Sections
12.8 to 12.11 and 12.14 aren't reproduced: nothing in the repositories cites them. The reference documents say how
each part works in detail; this one says what the parts are, what they promise each other, and why:

- [api.md](api.md): every endpoint, the `workspaces` claim and the error codes;
- [billing.md](billing.md): Stripe, the usage pool and payment failure;
- [configuration.md](configuration.md): every setting, the catalog file and what the Keycloak realm must provide;
- [agents.md](agents.md): agents as members of a Team; `identity/README.md`: the realm.

## 12.1 Overview

| Part | What | Where |
|---|---|---|
| Products | Arxtic, Ayrport, Biostox, Caxadia, Chaox, Xygnal. Open source and self-hostable; hosted at `app.<product domain>` | their own repositories |
| Control plane | Accounts, workspaces, members and roles, invitations, the catalog and entitlements, the usage ledger, billing | `backend/` here (`accounts-api`) |
| Account center | The control plane's UI: workspaces, members, usage, billing, checkout | `spa/accounts/` here (`account.jagveer.com`) |
| Identity | One Keycloak realm, `jagveer`, for every product and the account center | `identity/` here (`login.jagveer.com`) |
| Sites | jagveer.com and one site per product: pricing, docs, legal | a repository of their own, not open source |
| Deployment | Terraform, Helm values and pipelines of the hosted service | a repository of its own, not open source |

The rules everything else follows:

1. **The control plane is the source of truth** for who a person is, which workspaces they belong to, in which role,
   and what each workspace may do in each product. A product keeps its own content and never decides those things
   itself in hosted mode.
2. **The products stay generic.** Every deployment of a product, hosted or not, has the control plane beside it and finds
   it through the same few settings (`Accounts:*`). Nothing hosted (prices, plans, Stripe, Jagveer names or domains)
   goes into a product's repository.
3. **Billing has one client.** Only the control plane talks to Stripe. Products see entitlements (tier, features,
   limits). Products with metered features report usage. Stripe prices, customers and invoices stay in Accounts.
4. **Every workspace is the same object in every product.** One ID (`ws_…`), one handle, one name, one membership
   list and one role per person, whichever product shows it.
5. **Fail closed.** A product that can't confirm an entitlement refuses the action (Ayrport answers
   `account-not-ready`; the usage API answers `402` or `503`, never an implicit grant).

## 12.2 Terminology

The same words in code, UI copy, docs and the sites:

| Term | Meaning |
|---|---|
| **Account** | A person who has signed in at least once (one Keycloak user, one `acc_…`). |
| **Workspace** | Where work and billing live: a Personal workspace or a Team. Everything in a product belongs to one. |
| **Personal workspace** | Created with the account for its Owner alone. It is deleted with the account and cannot be left or shared. |
| **Team** | A workspace people create and invite others to. |
| **Member** | Someone in a workspace (any role). Also the role below Admin; say "member" for the first and "Member" for the role. |
| **Handle** | The one public name of a person, Team or agent in every product, such as `ada`. It is also the workspace's address (12.19). |
| **Profile** | What everyone may know about a person, Team or agent (12.19). |
| **Role** | Owner, Admin, Member or Viewer (12.4), the same in every product. |
| **Seat** | A paid place in a Team. Owners, Admins and Members take one; Viewers don't. A product's Member agent takes one too. |
| **Tier** | Free, Pro, Team or Enterprise. Pro is for Personal workspaces, Team for Teams, Enterprise by contact. |
| **Plan** | What a workspace pays for: a tier per product, or All Apps, with an interval. Shown as "Team · Chaox · Monthly". |
| **All Apps** | One plan that includes every product at its tier, replacing the per-product items. |
| **Interval** | Monthly or Yearly. |
| **Usage** | Metered work (AI tokens, cloud CPU seconds), priced per unit by the catalog's rate card. |
| **Included usage** | The usage a plan includes each period, per seat or flat. |
| **Credit** | Prepaid money for usage, bought in packs; it carries over. |
| **On-demand usage** | Usage beyond included usage and credit, billed in arrears up to the spend limit. |
| **Spend limit** | The most on-demand usage a workspace allows per period. |
| **Usage pool** | Included usage, then credit, then on-demand usage (12.5). |

Not used: "subscriber", "Pro user", "organization", "credits" as a currency, "seat" for a Viewer.

## 12.3 Catalog and pricing

The catalog defines products, tiers, features, limits, meter rates and Stripe lookup keys. The control plane
reads it as one JSON file (`Catalog:Path`) without merging other configuration. Use the deployment's catalog
for hosted plan terms. `deploy/catalog.example.json` is for development, Compose and tests.

- **Products** each list, per tier, the features (`ai`, `cloud`, `publish_games`, `agent_members`, …) and limits
  (`members`, `projects`, `simulations`, …) their own `docs/workspaces.md` defines; `CatalogKeysTests` checks the
  names. Every tier names every limit; `null` is unlimited, and the claim lists it under `unlimited`.
- **Meters** are per product (`chaox.cloud_cpu_seconds`) with a unit price in USD (the rate card).
- **Included usage** comes from the tier (`IncludedUsagePersonalUsd` for a Personal workspace,
  `IncludedUsagePerSeatUsd` per seat) and from each billing item. Free gives a Personal workspace one allowance
  shared by every app ($5 a month in the example catalog). A Team on Free has none, so creating many can't multiply it:
  each member uses their own there (12.5).
- **Every tier has every feature.** Tiers differ in usage and limits. Only what says that somebody pays, Caxadia's badge,
  is for paid tiers. One person can own a few Teams on Free (`TeamsPerOwner`, three in the example), because storage and
  downloads are per workspace.
- **Billing items** name Stripe prices by lookup key only (`chaox_team_monthly`, `all_apps_pro_yearly`), never by
  Stripe ID. `scripts/stripe-bootstrap` creates the products, prices, meter and portal configuration from the
  catalog; readiness fails while a lookup key has no active price.
- **Credit packs** are one-time payments; the bought amount becomes credit.
- **Whoever runs an installation needs no plan** (`Operator:Unlimited`). A workspace that such a person created and still
  owns has the Enterprise tier in every app, included usage without an end and no members limit. They can create as
  many Teams as fit into 50 workspaces. A plan bought there stays with its seats and its bill, and its end takes nothing
  offline. An operator's suspension, or a grant with `override`, still comes first. What isn't part of a plan stays for
  everybody: request rates, file sizes and what Enterprise caps. The claim lists `usage` under `unlimited` for such a workspace,
  and then an app's own caps on AI in an hour or a day don't stop it either.

The sites maintain a separate price list. Check it against the deployed catalog and active Stripe prices when
an offer changes. Checkout links go to the account center (12.6), where Stripe supplies each item's current price.

## 12.4 Roles and permissions

| Role | In the products | In the account center | Seat |
|---|---|---|---|
| Owner | everything | everything: billing, deleting the Team, transferring ownership, inviting Owners | yes |
| Admin | everything a Member does, plus the product's own admin settings | members, invitations and roles below Owner, workspace settings; billing: add seats (never remove), buy credit, set the spend limit | yes |
| Member | uses the product and its metered features, creates and edits content | reads the plan and their own usage | yes |
| Viewer | reads | reads the plan and their own usage | no |

- A workspace always has an Owner. The last one can't leave or be demoted.
- Deleting a Team, transferring it and making or inviting an Owner need a sign-in within the last 15 minutes, so that a
  browser somebody left open can't give a Team away.
- Someone who isn't a member gets `404 workspace-not-found`, never a hint that the workspace exists.
- Role checks live in the domain (`Workspace`), not in endpoints; products apply the role from the claim or the
  service APIs and keep their own finer rules within it. Viewers cannot use metered features or edit shared
  content. Personal preferences and private follows in Biostox are available to Viewers.
- Agents (a product's automated members, Caxadia's today) belong to Teams, are Members or Viewers, never Owners or
  Admins, never sign in to the account center and never control billing.
- Owners and Admins see the Team's activity log: who changed members, invitations, agents, the plan and settings,
  recorded with each change and kept for a year (docs/api.md, "Activity").

### Joining a Team

People join a Team in three ways. Every way adds them within the Team's member and seat limits (agents count, 12.5),
refuses with `409 member-limit` or `seat-limit` when it is full, records the join in the activity log and queues the
claim syncs, like any membership change. Personal workspaces have none of them.

| Way | Who sets it up | Who can use it | Role |
|---|---|---|---|
| **Invitation** by email | Owners and Admins (only Owners create, resend or revoke Owner invitations) | the invited address, verified, before the configured expiry; once | the invitation's |
| **Invite link** | Owners and Admins | anyone signed in with a verified email, until the link expires (1 to 30 days) or has been used as often as it allows (1 to 400 people) | Member or Viewer, chosen per link |
| **Allowed email domain** | Owners, for a domain their own verified email is on; public email providers (gmail.com, outlook.com, yahoo.com, icloud.com, proton.me and the like) are refused | anyone signed in with a verified email on the domain, from "Teams you can join" in the account center | Member |

- Tokens (invitations and links) are 32 random bytes; only their SHA-256 is stored, so a link is shown once, when it
  is created or renewed. Renewing a link gives it a new address (the old one stops working), a new expiry and a fresh
  use count; revoking it is final. A Team has at most 20 active links and 10 allowed domains.
- The invitation and link pages preview the Team before sign-in (anonymous, rate-limited: the token is the secret).
  "Teams you can join" lists only Teams that allow the domain of the person's verified email, and joining any other
  Team that way answers `404 workspace-not-found`, so nobody learns about other Teams. A domain matches exactly:
  `acme.com` doesn't admit `eu.acme.com`.
- An allowed domain stays when the Owner who added it leaves or changes address; removing it stops new joins, and the
  people who joined by it stay members.
- Ended invitations and links (accepted, revoked, expired or used up) are deleted 90 days after they ended. The Team's
  activity log names the invited address for a year. Deleting a Team revokes its pending invitations and its links and drops
  its allowed domains.
- One person owns at most `TeamsPerOwner` Teams on Free (12.3), creates at most 10 Teams in 30 days, deleted ones included,
  and is in at most 50 workspaces (12.6).
- Every invitation by email has a link that turns invitations to that address off (12.17). Inviting such an address still
  works, but the link has to be shared by hand.

## 12.5 Usage pool, metering and plan changes

Paying for usage, in this order:

1. **Included usage** of the current period (granted at the period start; increases during the period are granted
   prorated, decreases take nothing back, so changing plans can't create usage);
2. **Credit**;
3. **On-demand usage**, if an Owner or Admin turned it on, up to the spend limit, billed in arrears through a
   Stripe meter;
4. otherwise the reservation is refused with `402 usage-limit` and links to the workspace's Usage and Plans pages.

A Team on Free has no included usage. When its credit can't cover an action, the member who starts it uses the included
usage of their own Personal workspace, never their credit or on-demand usage. The charge is recorded there.

A product reserves before a metered action and commits the actual quantity afterwards, or records usage it only
learns afterwards (AI tokens); 12.13 has the API. Each charge is recorded against the workspace, product, member
and meter, so Owners and Admins see who used what. Usage periods follow the billing period, or calendar months on
Free. The same transaction adds each charge to a daily rollup (workspace, period, UTC day, product, meter, member), so
the Usage page's totals, its chart by day and its breakdown by meter cost the same for a busy team as for a quiet one;
only the list of recent charges reads the records themselves.

**Usage alerts.** Owners and Admins with a verified email are emailed when a period's usage passes 50%, 80% or 100%
of the included usage, and the same for the on-demand spend limit when one is set. Each person chooses the thresholds
they get for each, or none, on the Account page (12.17); the default is 80% and 100%. Each threshold is recorded at most
once per workspace and period; a charge that passes several records only the highest, and it reaches everyone who
wanted any threshold it passed (a jump from 40% to 100% emails someone who only wanted 50%). An alert that couldn't be
sent within two days (or before its period ended) is dropped rather than sent late. While a renewal is unpaid, included
usage is capped at what's used and no included usage alert is sent.

Plan changes require a [fresh preview](api.md) before confirmation.

- **Increases** (a product, All Apps, Monthly to Yearly, more seats) take effect at once, prorated and invoiced
  immediately; a declined card changes nothing.
- **Decreases** (removing a product, leaving All Apps, Yearly to Monthly, fewer seats) wait for the period end; the
  higher entitlements last until then.
- **Cancelling** keeps the plan until the period end; then the workspace is on Free.
- Admins only add seats ("Add a seat" after a `seat-limit` refusal); Owners do everything else.
- An unpaid renewal keeps features and limits for a grace period (7 days) but caps included usage at what's used;
  Ayrport's publishing has no grace (12.13).

## 12.6 The `workspaces` claim and the account center entry points

**The claim.** Every access token for a product carries the claim `workspaces`: the person's workspaces (Personal
first, then by name, at most 50, deleted ones left out), each with its ID, slug, name, kind, the person's role, the
revision `v`, and that product's tier, features and limits. The control plane writes one Keycloak user attribute
per product (`workspaces_<product>`) and each product's client maps only its own into tokens, so a token never
carries another product's entitlements. The format is pinned by golden files and changes only together with the
products (api.md, "The `workspaces` claim").

- Changes reach the claim within seconds (an outbox in the same transaction as the change, synced by a worker) and
  reach products at the next token refresh: access tokens live 5 minutes.
- `v` grows with every change of a workspace's shared fields (name, slug, kind, entitlements), so products order
  updates by it rather than by token time.
- People only: agents are never in a claim.

**Entry points.** The products link people to the account center rather than building their own billing or member
pages (from one setting in every product, `Accounts:Url`): `/`, `/plans`, `/billing`, `/usage`, `/members`,
`/account`, `/email`, `/teams/new`, `/welcome`, `/profiles/{id}` and `/invitations/accept`, with
`?product=&workspace=&return=`. The account center opens that workspace and shows "Back to {Product}" when `return`'s
origin is allowed. The browser's tab remembers the way back, so every page has it until another link brings a new one or
the person signs out. The sites' pricing pages link to
`/checkout?product=&tier=&interval=` (`all-apps` for the bundle). Paths stay stable: the sites, the products and
the deployment's values depend on them.

## 12.7 Billing

Stripe, through the control plane only (billing.md has the details):

- one Stripe customer per workspace, at most one live subscription, one item per product or one All Apps item;
  Team items have one unit per seat;
- a workspace has two pages. **Plans** shows its plan beside the others and changes it. **Billing** says what is paid, when and
  how: the next payment, credit, on-demand usage, invoices, and ending the subscription. Nothing is on both;
- the first subscription starts with Stripe Checkout from the account center; later changes use the Subscriptions
  API from the Plans page (12.5), with Stripe's customer portal for payment methods and billing details;
- webhooks are verified, idempotent by event ID, and always re-read the subscription, so late, repeated or
  reordered events are harmless;
- seats are always Stripe's current quantity; the billing worker raises seats to the billable members at renewal;
- credit packs are one-time Checkout payments; refunds and disputes take credit back;
- the apps get the result as entitlements (12.6, 12.13), never Stripe data.

With `Billing:Provider=none`, the [base Free tier](configuration.md#catalog) uses Enterprise's product limits and
features except `paid_badge`, with unlimited included usage. `Billing:FreeLimits` keeps Free's own allowances instead.

## 12.12 Identity

One Keycloak realm, `jagveer`, at `login.jagveer.com` (`identity/`, its own chart and image):

- **Sign-in**: email and password with verified email, and Google. One account works in every product and the
  account center (single sign-on across them). Login pages are themed per product.
- **Clients.** Each product's public client (`arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox`, `xygnal`) maps only its
  own workspace claim. The `account-center` client has no workspace claim. Each product has a confidential
  `<product>-service` client for the control plane's APIs (client credentials only, restricted to its own app).
  The control plane uses `accounts-admin` to read, update and delete users (12.16) and read events.
- **Events**: the control plane provisions new accounts from the realm's `REGISTER` and `LOGIN` events (and on a
  person's first request), so a new user's claim appears seconds after signing up.
- **Email.** The hosted Keycloak and Accounts deployments both use Resend for SMTP.

The realm is code (`identity/realm/jagveer.yaml`, applied by keycloak-config-cli); configuration.md lists what any
realm must provide for the control plane to work.

## 12.13 The products' APIs

Cluster-internal APIs under `/v1`, each for products' backends with a client-credentials token from the
product's service client (`aud` `accounts-api`, `typ` `Bearer`, `azp` `<app>-service`). A client may call all of them,
always for its own app:

| API | Used by | What |
|---|---|---|
| Usage (`/v1/usage`) | every product | Reserve, extend, commit and release; after-the-fact records; idempotency keys per product |
| Workspaces and people (`/v1/workspaces`, `/v1/accounts`) | every product | Check workspace state, including Team deletions. Caxadia also reads a person's memberships, and Ayrport whether the plan includes its AI |
| Agents (`/v1/workspaces/{id}/agents`) | Caxadia | Create, change and remove the product's own agents, where the plan includes `agent_members`. Member agents count toward seats |
| Entitlement (`/v1/entitlements`) | Ayrport | Per request: a person's workspaces and roles, whether a workspace may serve now and its limits, and the serving-loss feed |
| [MCP grant introspection](connectors.md) (`/v1/oauth/introspect`) | every product with connectors enabled | Validate the grant and read its one current workspace membership |
| Account deletions (`/v1/account-deletions`) | every product | The subjects of deleted accounts, in commit order, to erase their data (12.16) |
| Reports (`/v1/reports`, `/v1/report-decisions`) | every product where people publish | Send what someone reported, and read what to hide or show again (12.18) |
| Bug reports (`/v1/bug-reports`) | every product | Send what someone wrote in "Report a bug" to the installation's address (12.17) |
| Profiles (`/v1/profiles`, `/v1/profile-changes`, `/v1/pictures`) | every product where people publish | Handles, profiles, follows and blocks (12.19) |

How each product follows the control plane:

| Product | Workspaces and roles | Entitlements | Usage |
|---|---|---|---|
| Arxtic, Biostox, Caxadia, Chaox, Xygnal | the claim, and the workspace service API for people who aren't there (API keys, assistants, agents) | the same | the usage API |
| Ayrport | the entitlement API on every check | the entitlement API, and the workspace service API for `ai` | the usage API for the AI in Studio; storage and downloads it counts itself |

Every product finds the control plane with the same settings, `Accounts:*`, from the shared packages.

Ayrport asks on every check because a plan's right to serve games must stop exactly when the paid period
ends: no claim lifetime, no grace period, and every loss is recorded in a feed it reads to unpublish games. Free
publishes a few titles without an end; after a plan ends, its titles go offline and
the person chooses which to publish again on Free.

IDs are a prefix and a lowercase ULID (`ws_`, `acc_`, `agt_`, `rsv_`, `usg_`, `inv_`, `con_`, `cas_`, `rep_`, `pic_`). A
workspace's slug is its handle (12.19).

## 12.15 Security and operating rules

- **`/v1` is cluster-internal.** No Gateway, Ingress or nginx route reaches it, and it answers only requests whose
  raw target is under `/v1` (so `/api/../v1` from a public route is `404`). The hosted deployment's checks refuse a release
  that routes it. `/metrics` (Prometheus: outbox backlogs, worker failures, rate-limit rejections, webhook outcomes;
  configuration.md, "Metrics") follows the same rules.
- **Access tokens only.** The account-center API takes only the account center's own access tokens (`typ` `Bearer`,
  `azp` `account-center`) and the service APIs only access tokens: Keycloak's ID tokens have the same `aud`, and the
  SPA's ID token is in its logout URL.
- **[MCP connections](connectors.md)** authorize one product and one workspace per approval. Each
  request requires the corresponding product service to check the grant and current membership with
  `/v1/oauth/introspect`. Delegated tokens cannot sign in to Accounts or call the service APIs.
- **Each product sees only its own.** Its claim carries only its product; its service client maps to one product,
  and every request names it; its agents are invisible to other products.
- **The claim is written by the control plane only**: user-profile attributes are editable by admins only, and the
  realm declares one attribute per catalog product (Keycloak silently drops undeclared ones, so a new product ships
  its realm change first).
- **Token size**: one product's claim for 50 workspaces is up to about 18 KB and the token about 25 KB, so every proxy in
  front of a product allows large headers.
- **The catalog is its own file**, never merged with configuration (12.3); the Free allowance is one per person.
- **Usage periods** follow the billing period. The service reads the clock, period and entitlements under
  the workspace ledger lock. A concurrent billing change retries the transaction. Prolonged contention
  returns `503 busy`. Money is micro-dollars.
- **Workers are safe to overlap**: claim sync, Keycloak events, reservation expiry and billing run under advisory
  locks for efficiency, but each stays correct if two replicas run it at once.
- **Connection budgets**: every process caps its database pool, so the sum over all releases fits the database
  server's connection limit.
- **Development switches never reach a real environment**: `App:Environment=Development` (the credit grant
  endpoint, `Stripe:ApiBase`) and the development realm's broader admin roles.

## 12.16 Account deletion

A person deletes their own account in the account center (`/account`), at once and for good: there is no grace
period and no undo.

- **What goes with it**: the Personal workspace, and every Team where the person is the only person (agents don't
  count). Both are soft-deleted like a Team's deletion: handles stay taken, agents go, Ayrport's serving-loss feed
  records the loss. Credit left on them is forfeited, and the account center says how much first. The person leaves
  every other Team.
- **What stops it** (`409 account-deletion-blocked`): being the only Owner of a Team that has other people (transfer
  ownership or delete the Team first), and a subscription that is still running on a workspace that would be deleted
  (cancel it first; one set to cancel at its period end doesn't block). The open checkouts of the workspaces it deletes
  are expired first, and a checkout paid meanwhile stops it until the person has seen it; anything paid for a deleted
  workspace afterwards is refunded (billing.md, "Deleted workspaces"). As for a deleted Team, the workspace's Stripe
  customer (billing name, email, payment methods) is deleted once nothing is owed or due on it, 30 days after the
  deletion at the earliest; Stripe keeps the invoices.
- **Confirmation** requires a recent sign-in. If the token's `auth_time` is missing, more than 15 minutes old
  or over a minute ahead, sign in again (`prompt=login`). Type the account's email or, for an account with no
  email, `delete my account`.
- **Concurrent changes** are checked under lock. A Team created or joined before deletion must be included in
  the decision. Once the account is deleted it cannot create or join a Team.
- **The account** stays as a tombstone: its ID and Keycloak subject are kept, everything else (email, name,
  username) is cleared, and the subject can never be provisioned again (`403 account-deleted`). Claim sync and the
  products' APIs treat it as unknown for new work. An exact replay of retained usage can still match its ID.
- **The profile** goes with its picture, follows and blocks, both ways. Of the handles a person had, only hashes stay, so that
  nobody else can take them (12.19).
- **The identity provider's user** is deleted by the control plane (`accounts-admin`, `DELETE users/{id}`) right
  after, retried with back-off until Keycloak confirms (a user already gone counts as done). Keycloak's own
  account-console deletion stays off: deletion always goes through the control plane.
- **The products** learn of it from the account-deletion feed (`GET /v1/account-deletions`, 12.13): each entry is
  the deleted subject and when. Each backend reads the feed with its existing service client. It must record
  deletions durably before advancing the cursor and reject stale tokens for deleted subjects. Erasure of the
  user, Personal workspace content, memberships, tokens and saves can finish asynchronously.
- **What it used** of the month's free included usage is kept until the month ends, under a hash of its email address, where
  the operator turned that on (`Usage:RememberDeletedAccounts`): a new account with the address starts with what is left.
- **The email** it had gets one last message saying the account was deleted, when it was verified; the address is
  kept in the outbox only until that email is sent or dropped (12.17).

## 12.17 Notifications and your data

**Emails about you.** Besides invitations and usage alerts (12.5), the control plane emails a person with a verified
email when, in a Team:

- someone else makes them an Owner or an Admin;
- ownership is transferred to them, or by them (both people);
- someone removes them (not when they leave);
- an invitation they sent is accepted (who joined, and as what role).

It also emails the address an account had when the account is deleted (12.16). These come from the activity log
(12.4) and the change itself, through an outbox written in the same transaction (`NotificationEmails`), so no
handler sends mail and nothing is lost when the mail server is down: a worker sends each one with retries and drops it
after two days, or when it no longer holds (the role changed again, the person rejoined, the Team was deleted). They
can't be turned off.

**Email from the apps.** Accounts sends all of it, so a person has one place to choose (the Email page, `/email`) and
no app keeps an address or a mail server. There are two kinds, for every app at once. Messages about the person (a
reply, a mention, a new follower, a finished run) are on. Summaries of what's new are off until they ask for one a day or a week. An
app hands over the content (`POST /v1/emails`) and asks who wants a summary (`GET /v1/digests/recipients`); the same
outbox sends it, in the app's name, with links to the Email page and to turn that kind off without signing in. What an
app wrote is forgotten once it is sent. A third kind, a notice about what a person published (12.18), can't be turned off
and only comes from Accounts itself. Usage alerts are chosen on the same page, per threshold.

**Invitations by email** go to an address that may have no account: to a Team (12.4), or to something a person shares in an
app (`POST /v1/emails/invitations`). Accounts writes them, so an app can't use them to write to strangers: they say who
shares what, with the sender's verified address. An address gets at most five a day from everyone together, and a person
with a verified address sends at most 50 in 24 hours, to Teams and from the apps together. Each has a link that turns off all invitations to the address, without an account.
For that, Accounts keeps a keyed HMAC-SHA256 digest of each invited address (`InvitedAddresses`): for 30 days after the last invitation,
or for as long as the address wants none. The address itself is in the outbox until the email is sent or dropped, two days at
most. With [delegated identity decisions](administration.md#exceptional-identity-decisions), an owner who verifies
the address and signs in recently can request future invitation emails on the account center's Email page. Two independent
reviewers must approve while that request is current. Without a verified, approved request the block remains.

**Bug reports.** "Report a bug" is in the person's menu in every app and in the account center, once the installation has an
address for them (`BugReports:Email`, one for all). A dialog takes what went wrong, with a picture of the page and the browser's
log unless the person leaves them out, and shows both before anything is sent. The app hands it to Accounts
(`POST /v1/bug-reports`), and the same outbox emails it to that address, in the app's name, with an answer going to the person's
verified address. A person sends at most 20 in 24 hours. Accounts forgets what they wrote, the picture and the log once the email is
sent, or after two days, and keeps no list of reports: they are in that mailbox. An app that
[sends its reports to Support](administration.md#retire-local-moderation-and-bug-reports) hands them to Support instead, and the
person reads the answer in their case there.

**Download your data.** The Account page's "Download your data" (`GET /api/account/export`) gives one JSON file of
what the control plane keeps about the person: the account, the profile with every handle they had, whom they follow and block,
notification preferences, their settings in the apps (12.20), memberships and roles,
connection permissions and dates (credentials excluded), invitations received and sent, invite links and email domains
they added, agents they added, their own usage records in every workspace, their requests to join an app instance,
their marketplace orders, creator account and payouts, what they reported, the decisions about what they published and
their appeals (12.18), and the activity entries where they are the actor or the target. Received invitations include
those they accepted and unaccepted invitations addressed to their current verified email. An invitation accepted by
another person stays out of the export even if the email matches. Other members, billing and other people's usage
aren't in it; each product exports its own content. It is streamed, never cached, and limited to 5 in 10 minutes per
account.

## 12.18 Reports and moderation

This section describes the standalone Accounts inbox. [Delegated Support](administration.md#retire-local-moderation-and-bug-reports)
replaces local cases, decisions, appeals and bug mail. After retirement Accounts retains the profile
and agent ownership bridge, the read-only visibility feed for those subjects and frozen migration data.
Applications send other reports and retrieve ordinary item decisions directly from Administration.

People report what they see in an app, and one queue in the control plane handles it for every app. A new app needs no
moderation of its own: it sends a report with a copy of the item, reads the decisions, and hides or shows what they name
(12.13; [api.md](api.md#reports-v1reports-v1report-decisions)).

- **One case per item, for good.** A new report opens it again, and so does an appeal. A moderator decides one thing,
  hidden or shown, with a reason. There is no separate dismissal, restore or answer to an appeal.
- **The author is a workspace**: a person's Personal workspace or a Team. Decisions, emails and appeals go to its Owners
  and Admins. Nobody reports the content of a workspace they are in, and nobody decides about it while another moderator
  could. An installation with one moderator has nobody else, so they decide: otherwise three people could hide what they
  published for good.
- **Three different people** hide an item until a moderator has looked. Reports on a version that a moderator left visible
  don't count, so the same people can't hide it again. Whole people, Teams and agents always wait for a moderator.
- **A decision names the version** the moderator looked at. When somebody reported a newer one meanwhile, they look again.
- **Parts of a profile** can also be taken away: a handle, the name, picture, bio or links (12.19).
- **Suspending** someone is hiding their `profile`, the one kind of item every app hears about. What they published is
  hidden everywhere and they can't publish more. Their private work, what they shared with named people, and their plan stay. To
  stop an app for them completely, an operator suspends it for their workspace on `/operator`, which the case links to. An operator
  can't be suspended.
- **Appeals**: the author can ask once for another look at a moderator's decision, within 30 days. The answer is final.
- **What the author learns**: that their item was hidden or is visible again, and why, by email and on "Decisions about
  your content" (`/decisions`). Never who reported it, how many did or what they wrote. A report that leads to nothing
  isn't mentioned.
- **What the reporter learns**: whether a moderator hid it or left it up, in one short email from the app they reported it in.
  It counts as a message about them, so they can turn it off. It has no reason, no name and nothing of the item. Hiding by
  itself after three reports sends nothing, and neither does the answer to an appeal.
- **Moderators** are the operators (`Operator:Subjects`), on `/moderation`. While something waits that they may decide
  on, each gets one email a day.
- **Urgent** is what someone reported as unsafe, illegal or malware, and what reports have hidden. It is first in the list, and
  moderators get another email when it comes in, at most one an hour. A version that a moderator left visible isn't urgent again.
- **Kept**: the copy, its pictures and the reports, until 90 days after the case closed. The case and its decisions stay
  without them. A deleted account takes its reports and the cases about its content with it, and a deleted Team its cases.

The decisions are a feed like the account deletions: IDs in commit order, never reused, also not after a deletion.
Reported text and pictures are untrusted: pages show them as plain text and as images.

## 12.19 One handle and profile

A person, a Team and an agent have one handle and one profile, the same in every app. People change them in the account
center. An app shows them, and never has a name, bio, follow or block of its own (12.13;
[api.md](api.md#profiles-v1profiles-v1profile-changes-v1pictures)).

- **The handle is the workspace's address**: `ada` is the slug of Ada's Personal workspace, and a Team's slug is its handle. Agents
  take theirs from the same set. It is 3 to 40 of `a-z`, `0-9` and hyphens.
- **People choose it** right after they sign up (`/welcome`). Until then the address is random, and nothing about them is public:
  not their name, not their email, not what they made. Nothing on a profile is ever taken from sign-in.
- **A handle is nobody else's for good.** Whoever changes theirs keeps the old one, and it leads to the new one. The first change
  is free; after that a handle stays for 30 days, so that nobody can use up names, and neither can new Teams (12.4). The handles
  of someone who left stay taken as hashes. Reclamation retires a name. Only an independently reviewed, previously
  unpublished personal handle with documented provenance can qualify for a [separate release](administration.md#exceptional-identity-decisions).
- **Reserved** are words that sound like the people who run the installation (`admin`, `support`, `official`), words in the apps'
  addresses, and the names of the installation and its products, alone or in front of a hyphen. Legacy operators can take them. With
  delegated identity decisions, a specific profile can receive a 24-hour exception for an eligible brand name.
- **A profile** has a name (a person's is optional, a Team's and an agent's are the ones they have), a bio, up to four links and a
  picture. A name is one line in which everything can be seen: nothing invisible, and nothing that turns the text beside it.
  The browser cuts and encodes the picture. The server never decodes it.
- **A removed agent keeps its handle and profile**, because what it published stays. Nobody can edit it, it does nothing any more,
  and it goes when its Team is deleted.
- **Follows and blocks** count in every app. People and agents follow; a Team doesn't. A block ends follows both ways, and in every
  app the two no longer see each other's public work. Blocking a Team blocks its agents, and an agent whose Team is hidden is
  hidden. Nobody is told that they are blocked.
- **An app hears only about those it knows**: people who signed in to it, their Teams, and its agents. It says which profiles did
  something public there, and only those have a page in it, without a word about other apps.
- **A new follower** is a message about the person, at most one email a day.
- **Moderators** hide a whole profile (12.18), or take away its name, picture, bio, links or a handle, the current one or an earlier
  one that still leads there, with a reason that its Owners and Admins get. A handle that was taken back is nobody's, and its
  owner can choose another one.

The changes are a feed like the account deletions, with one difference: it says how each profile, follow and block is now, once.
An app that reads it from the start has everything.

## 12.20 Settings

Every app has the same settings pages: `/settings` with everything about the person, and the workspace's below its own address, in one
frame with one navigation. The account center is in that frame too, and an app's navigation leads to its pages. What a person can
choose there is kept here, so that it is the same on every device and an app needs no table, export or erasure for it.

- **Three are the same in every app**: the theme, the language, and whether single keys are shortcuts. Every other one belongs to the app
  that made it, and no other app sees it.
- **An app defines its own.** Accounts keeps a name and a value for each and doesn't know what they mean. An app has at most 100 for a
  person. Without one, the app's default applies.
- **They are the person's**, not the workspace's: they are in the data export (12.17) and deleted with the account (12.16). What others
  see, or what a decision needs a record of, is the app's data and not a setting.
- **Visitors** have the same page in the apps that are open to them. Their choices stay in the browser until they sign in.

## Hosted plan configuration

The hosted service's prices and limits are in its deployment's values, not in this repository.
The account center resolves subscription prices from Stripe (12.3). Enterprise inquiries go to
[info@jagveer.com](mailto:info@jagveer.com) through `Billing.ContactUrl` in the catalog.
