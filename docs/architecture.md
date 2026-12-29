# Architecture

How the control plane is built, for people changing it. What it does and why is in [saas-design.md](saas-design.md); the
routes are in [api.md](api.md), the settings in [configuration.md](configuration.md).

## Processes and callers

One API process serves three kinds of caller and runs the background workers (`Worker:Enabled`).

| Prefix | Caller | Token |
|---|---|---|
| `/api` | The account center SPA | A person's token with `aud` `account-center` |
| `/api/oauth`, `/.well-known/oauth-authorization-server` | Assistants connecting to an app ([connectors.md](connectors.md)) | None; PKCE and opaque grants, one per membership |
| `/v1` | The apps' backends, inside the cluster only | A service token with `aud` `accounts-api`. The client `<app>-service` is that app (`AppClients`), and can use every service API for its own product only |

`/v1` answers only requests whose raw target is under `/v1` itself, not `/api/../v1` (`ServiceApiPathGuard`). TestServer has
no raw target, so `AccountsApiFactory` sets it.

A worker takes a PostgreSQL advisory lock so that replicas usually don't do the same round (`PostgresWorkerLease`). The
locks share one connection per process outside the pool, so closing it always releases them. The lock saves work; it is not
a fence, because a dropped connection loses it while its holder keeps going. Every worker therefore stays safe to run twice:
row locks, idempotency keys, recomputing instead of adding up.

## Database

One PostgreSQL database and one `AccountsDbContext`, split into a file per concern. API tests run on SQLite, so SQL that
only PostgreSQL has stays in `Infrastructure`.

`SaveChangesAsync` does the bookkeeping that must never be forgotten, in the same transaction as the change:

- **Claim syncs.** It queues `ClaimSyncRequests` for everyone whose memberships, roles, workspace names, addresses or
  deletions changed, and raises the workspace's `ClaimRevision` (`v` in the claim) with one SQL update.
- **Profiles.** It gives every new workspace and agent its profile, and writes down which profiles, follows and blocks changed
  (`AccountsDbContext.Profiles.cs`).
- **Feeds the apps read** (serving losses, deleted accounts, report decisions, profile changes). IDs are in commit order,
  because the table is locked until the commit, so a reader's cursor never skips one.
- **Emails and Stripe customer updates**, as outboxes.

Every outbox is counted in the metrics (`GetOutboxBacklogQuery`). A new table with something about a person also goes into
"Download your data" (a test fails otherwise) and into account deletion.

`WithLockedBillingAsync` and `WithLockedLedgerAsync` take a row lock per workspace. A command that waits for one checks the role
again once it has it (`RequireManageAsync`, `RequireSpendAsync`). What one person may have in total (workspaces, Teams on Free)
is counted in a transaction that locks their account before it reads anything (`LockAccountAsync` in `RetryTransactionAsync`).
`AccountsExecutionStrategy` retries transient errors, never a lock timeout (55P03), which becomes `503 busy`.

## Accounts and the claim

New people are provisioned from Keycloak's REGISTER and LOGIN events, and on their first account-center request
(`ProvisionAccountFilter`). The worker keeps its place in `IdentityEventCursors`.

The claim sync worker computes one claim per app from the database, reads the Keycloak user, merges the
`workspaces_<app>` attributes and writes back only the profile fields and attributes. Failures back off. The claim's format is
pinned by golden files.

Entitlements are a pure function: `EntitlementCalculator.Compute(catalog, kind, billableMembers, plan)`. A change of the
catalog (its fingerprint is in `SystemStates`) raises every `v` it affects and queues everyone's sync. A process that still has
the old catalog stands aside until it is replaced.

**A recent sign-in**, within the last 15 minutes, is needed to delete an account or a Team, to transfer a Team or make someone its
Owner, and for what creators, operators and moderators do (`HttpContext.RequireRecent`).

**Deleting an account** needs that and the typed confirmation. It deletes the Personal
workspace and the Teams nobody else is in, and keeps the account's row as a tombstone (`DeletedAt`) so that later usage
reports still match and the person isn't provisioned again. The `AccountDeletions` row is both the apps' feed and the outbox for
deleting the Keycloak user.

## Billing

`IBillingGateway` is the only way to Stripe for plans, credit and usage; `StripeBillingGateway` implements it. The marketplace
([marketplace.md](marketplace.md)) has its own client and tables. Calls use the library's API version and webhook endpoints stay on
`StripeApi.Version`, of the same release. `PriceBook` resolves the catalog's lookup keys, and readiness fails when one is missing.

- **Webhooks** are verified, idempotent by event ID, and always read the subscription again under the billing lock.
- **Plan changes** split into increases now and decreases at renewal (`PlanChanges`). The billing worker applies what is
  pending, raises seats at renewal, refreshes claims when time changes them, reports on-demand usage and reconciles it.
- **One open checkout per workspace.** A second subscription is recorded, refunded and cancelled; failed steps are retried.
- **Seats** in entitlements are always Stripe's current quantity.
- **Past due.** `WorkspaceBilling.PaidThrough`, from paid period invoices and never from prorations, says whether the
  current period is paid. While it isn't, the ledger caps the grant at what is already used.
- An ended subscription's Free period starts at Stripe's `ended_at`.

**Serving rights** follow the `servingFeature` in the app's [descriptor](configuration.md#product-descriptors).
`ServingSchedule` covers a paid period or the renewed period while its invoice is still a Stripe draft.
A failed payment has no grace period. A pending renewal delays recording a loss until its outcome is known.
`SaveChangesAsync` records deadlines and losses per instance. Reading the feed materializes expired deadlines.

## The usage ledger

`WorkspaceLedger` holds a workspace's credit, holds and this period's included usage. An increase is granted prorated, a
decrease takes nothing back (`ApplyGrant`). Every operation runs under the ledger lock and reads the time, the period and the
entitlements there. If the billing revision changed meanwhile, the transaction starts again. Money is in micro-dollars.

## Agents

A `WorkspaceAgent` is an app's agent in a Team. It is part of the `Workspace` aggregate and always loaded with it, so
`BillableMemberCount` and `MemberCount` include agents; SQL counts add them explicitly (`BillableSeats.CountAsync`). Agent
changes go through `Workspace.Version`, never through the claim's revision, and agents are in nobody's claim.

## Reports

One queue for every app (`Application/Moderation`). `ReportCase` has the rules: three different people hide an item until a
moderator looks, and there is one appeal. `ReportDecisions` is the feed the apps read. Reported text is shown as text only,
and an author never learns who reported them. An installation can move all this to Administration's Support site
([administration.md](administration.md#retire-local-moderation-and-bug-reports)). Then Accounts only passes on reports about people,
Teams and agents, and hides or shows those (`ProfileSupport`).

## Profiles

`Domain/Profiles` and `Application/Profiles`. `Workspace.Slug` and `WorkspaceAgent.Handle` are the handle of now. `Handles` has every
handle that anyone chose, with whose it is, so a slug that isn't in it is a random address and not public. `ProfileReaders` says
which app knows whom. `ProfileChanges` says where an app has to look, never what happened: `GetProfileChangesQuery` puts in the
state of that moment. A newer change of the same thing replaces the one before. Locks are taken in this order: accounts,
`ProfileChanges`, workspaces.
