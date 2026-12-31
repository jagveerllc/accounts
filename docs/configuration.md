# Configuration

The API reads ASP.NET Core configuration: `appsettings.json`, then environment variables (`__`
separates levels, for example `Accounts__Issuer`), then the optional `config/appsettings.extra.json`, which the
chart mounts from `config.extraAppSettings`. The catalog is not configuration: it is its own file
(`Catalog:Path`, below).

Settings are validated at startup (`ValidateOnStart`): a provider chosen without its required settings stops the
process with a clear message, and the chart's `values.schema.json` refuses the same combinations.

## App

Kestrel accepts up to 64 KiB of request headers in total. Allow enough space on every proxy in
front of the API for the encoded access token and the other request headers.

| Key | Default | Notes |
|---|---|---|
| `App:PublicUrl` | `http://localhost:8080` | The account center's URL. Used in invitation links and in the `links` of usage-limit problems. |
| `App:Environment` | `Production` | `Production`, `Staging` or `Development`. `Development` maps the credit grant endpoint (`POST /api/workspaces/{workspace}/dev/credit`) and still requires a valid catalog. Startup refuses it unless `App:PublicUrl` is on `localhost` or `127.0.0.1`, and the chart doesn't accept it. |
| `App:ReturnUrlOrigins` | `[]` | Origins the account center may send people back to with `?return=` (for example `https://chaox.example.com`). Other origins are ignored. The way back stays on every page of the same browser tab, also after a visit to Stripe. Returned by `GET /api/config`. |
| `App:ProductLinks:<product>:AppUrl`, `:SiteUrl` | | Each product's app and website in this environment, by catalog product key (for example `App:ProductLinks:chaox:AppUrl` = `https://chaox.example.com`, `:SiteUrl` = `https://www.chaox.example.com`). The Apps menu and the workspace overview link the apps (the menu those the person can use, the overview those the workspace includes), and the overview the websites. A product without them gets no links; keys that aren't catalog products are ignored. Each must be empty or an absolute http(s) URL. Returned by `GET /api/config` (`products[].appUrl`, `siteUrl`). |

### Your installation

These sections are the same in Accounts and every app. In the chart they are `config.instance`, `config.links`,
`config.branding`, `config.navigation` and `config.operator`, with small first letters
([self-hosting.md](self-hosting.md) writes them for you).

| Key | Default | Notes |
|---|---|---|
| `Operator:Subjects` | `[]` | The people (`sub`) who run this installation. They decide on reports and appeals (`/moderation`, saas-design.md 12.18), control access to the apps (`/operator`) and settle held marketplace payments (`/marketplace/review`). Nobody sees reports while it is empty. Leave it empty once [Administration](administration.md) has taken all of this over. |
| `Operator:Unlimited` | `[]` | Only in Accounts: those of them, or of `Administration:Grants`, whose own workspaces no plan limits. Each workspace that they created and still own, new ones included, has the Enterprise tier in every app, included usage without an end and any number of people. Somebody else's Team doesn't get this by making them an Owner. Without a card behind it, what they use is on you. [saas-design.md](saas-design.md#123-catalog-and-pricing) has what still applies. |
| `Instance:Admission` | `open` | Who may create an account: `open` (anyone who can sign in), `invite`, `approval` or `closed`. Anything but `open` needs an operator. [api.md](api.md#who-may-use-the-installation) has the rules. |
| `Instance:InvitedSubjects`, `Instance:ApprovedSubjects` | `[]` | People (`sub`) let in with `invite` and `approval` before any operator decides. |
| `Instance:Name`, `:Description` | `Jagveer account` | What the account center calls itself. Emails have their own sender name (`Email:FromName`). |
| `Instance:DefaultLocale`, `:SupportedLocales`, `:TimeZone` | the browser's | How dates and numbers are written. |
| `Links:{key}` | | Your pages, in the footer: `home`, `about`, `contact`, `support`, `documentation`, `terms`, `privacy`, `communityGuidelines` and `source`. HTTPS or a path on this host. |
| `Links:source` | this project's repository, at the running version | Where people get the source code of what you run. If you changed the code, set it to where yours is, because the license asks for it. `{ref}` in a link becomes the tag of the running release, such as `v1.2.0`, the commit of a build between releases, or `main` for a build without a version. `none` shows no link |
| `Branding:Logo`, `:Favicon`, `:SocialImage` | the Jagveer logo | Paths on this host. |
| `Branding:AccentColor`, `:Theme`, `:AllowUserTheme`, `:FontFamily`, `:Tagline` | | `#rrggbb`; `dark`, `light` or `system`; `false` hides the theme picker; `system`, `sans`, `serif` or `mono`; one line of text. |
| `Navigation:LandingPage`, `:ShowWorkspaceSwitcher`, `:ShowPoweredBy`, `:CustomLinks` | | The workspace page people start on (`overview`, `members`, `plans`, `billing`, `usage` or `settings`), menus to leave out, and more footer links (`Label`, `Url`). |

### Google Analytics

Accounts and the sign-in pages do not use GA4. Configure [optional analytics for an app](self-hosting.md#google-analytics)
on that app's API. Usage records and billing work independently.

### MCP connections

| Key | Default | Notes |
|---|---|---|
| `Connectors:Enabled` | `false` | Workspace-scoped OAuth for assistants. Needs `App:PublicUrl` and at least one `App:ProductLinks:<product>:AppUrl` for an app, each a distinct HTTPS origin; startup fails otherwise. |
| `Connectors:AdditionalRedirects` | `[]` | More hosted callbacks: entries with `ClientName` (`Claude` or `ChatGPT`) and `RedirectUri` (an exact HTTPS URI without credentials, wildcards, query or fragment). |
| `Connectors:GeminiApps` | `[]` | Your own apps in Google's Connected Apps: entries with `Product` (a key of `App:ProductLinks`) and `Callback` (the end of the app's callbacks, after `/r/`). See [An app listed with Google](connectors.md#an-app-listed-with-google). |

See [connector setup](connectors.md) for the callbacks, the consent flow, revocation and service access.

## Sign-in (Keycloak)

People sign in to the account center with its public client `account-center`, and its API accepts only access tokens issued
to that client. The apps' servers call the service APIs with client-credentials tokens.

| Key | Default | Notes |
|---|---|---|
| `Accounts:Issuer` | (required) | The Keycloak realm as browsers see it, e.g. `https://login.example.com/realms/jagveer`. `http` is accepted only for a realm on this computer. |
| `Accounts:MetadataAddress` | from the issuer | Where the API reads the realm's metadata when it can't use the issuer's own address (compose: `http://keycloak:8080/realms/jagveer/.well-known/openid-configuration`). |
| `Accounts:LinkedAccounts` | `false` | Show Linked accounts in the security settings. Only for a realm with an external sign-in provider such as Google. |

Account-center tokens must contain `sub`, `auth_time`, `email`, `email_verified`, `name` and `preferred_username`
(Keycloak's `basic`, `profile` and `email` scopes). An account is created on the first request with a new `sub`.

## Usage API

| Key | Default | Notes |
|---|---|---|
| `Usage:ReservationLifetime` | `00:15:00` | Reservations not committed or released by then are released by the worker. |
| `Usage:ReservationMaxLifetime` | `02:00:00` | The longest a reservation can live with extensions (`POST /v1/usage/reservations/{id}/extend`). At least `ReservationLifetime`, at most a day. |
| `Usage:ExpirySweepInterval` | `00:00:30` | How often the worker looks for expired reservations. |
| `Usage:RememberDeletedAccounts` | `false` | Someone who deletes their account and signs up again with the same email address gets only what is left of the month's free included usage. For that, a keyed HMAC-SHA256 digest of the address and the amount used are kept until the month ends (UTC): say so in your privacy policy before you turn it on. |

Usage periods are calendar months in UTC without billing. With `Billing:Provider=stripe` a workspace with a
subscription uses its billing period (monthly or yearly, from the subscription start); after a subscription ends,
the first Free period runs from its end to the end of that calendar month.

The usage API (`/v1/usage`) is cluster-internal (saas-design.md 12.15): it isn't routed through the public Gateway, the
Ingress or the account center's nginx. Products call the API Service, e.g.
`http://<release>-api.<namespace>.svc.cluster.local:8080/v1/usage` (the chart's NOTES print it), and
`networkPolicy.apiIngressFrom` lets their namespaces in. In compose it is `http://api:8080` on the compose network,
and `http://localhost:8301` from the host.

## Invitations and email

| Key | Default | Notes |
|---|---|---|
| `Invitations:Lifetime` | `7.00:00:00` | How long an invitation link works. |
| `Email:Provider` | `log` | `log` writes each message, including the invitation link, to the log (development). `smtp` sends it. |
| `Email:From` / `Email:FromName` | `no-reply@localhost` / `Jagveer account` | Sender. `From` must be an address with `smtp`. |
| `Email:SubjectPrefix` / `Email:Footer` | | Before the subject (up to 80 characters) and under the text (up to 500) of every email. |
| `Email:Smtp:Host` | | Required with `smtp`. |
| `Email:Smtp:Port` | `587` | |
| `Email:Smtp:Username` / `Email:Smtp:Password` | | Password is a secret. Sent only when `Username` is set. |
| `Email:Smtp:Security` | `auto` | How the connection is secured: `auto` (implicit TLS on port 465, STARTTLS on any other port), `starttls` (STARTTLS, required), `tls` (implicit TLS on any port) or `none` (plain text, for a local test server such as Mailpit). The server's certificate is checked; revocation isn't. |
| `BugReports:Email` | | Who gets what people write in "Report a bug" in their menu, in every app and in the account center: one address. Empty: no app shows it, except one that [sends its reports to Support](administration.md#retire-local-moderation-and-bug-reports). Needs `smtp`. |

Email goes out through [MailKit](https://github.com/jstedfast/MailKit). Besides invitations the control plane sends
usage alerts (to each Owner and Admin, at the thresholds they chose on the Email page), emails about a person's own
memberships and account, every app's messages and summaries, and bug reports (saas-design.md 12.17). They are outboxes in the database (`UsageAlerts`,
`NotificationEmails`), sent by workers (every minute and every 30 seconds) with retries (1, 2, 4 ... minutes, 8
attempts); an email not sent within two days is dropped rather than sent late. Sent and dropped notification emails are deleted after 30
days. An app's email may only link to its own `App:ProductLinks:<product>:AppUrl`, so set that for every app that sends any.

## Privacy keys

Supply a random, installation-specific `Privacy:HashSecret` of at least 32 characters. Back it up separately from
database backups. Accounts uses separate HMAC-SHA256 digests for invitation limits and opt-outs, deleted-account
usage and reserved handles. These records remain pseudonymous. On Helm the key is `privacy-hash-secret` in the
Accounts Secret. The chart generates it when managing the Secret itself.

For rotation, move the old key to `Privacy:PreviousHashSecrets:0` before switching the active key. Further previous
keys use consecutive indices. The chart exposes `privacy-previous-hash-secret-0` through `-2`. Keep previous keys
while any corresponding records remain, including permanent handle reservations and invitation opt-outs. Deploy
all replicas with the same key set before resuming writes. Losing a key prevents matching its records.

Upgrades without a dedicated key derive a separate key from the existing Keycloak client secret. The old lookup
works after installing the dedicated key while the client secret is unchanged. Before rotating that client secret,
preserve its former value in the previous keys if any records used this fallback. Pre-upgrade SHA-256 records
continue to match. Existing database backups still contain these original digests.

To protect those remaining records, first deploy the new lookup code on every replica. Pause writes, back up
the database, verify `PGDATABASE` and the other libpq connection settings, and load the **same** active
`Privacy__HashSecret` from your secret manager. Run `node scripts/privacy-backfill.mjs --apply` with Node.js 22.22.3+ (22.x) or 24.15+ (24.x)
and `psql`. The backfill replaces legacy digests in batches of 500. Run it again to confirm zero changes before
resuming writes. The operation can resume after interruption. Never use a different active secret or downgrade
to a version without keyed lookups after this step.

## Claim sync (Keycloak)

Every change to memberships, roles, workspace names and slugs, or deletions queues the affected accounts in an
outbox table in the same transaction. New accounts are created on their first account-center request, or earlier
from Keycloak's REGISTER and LOGIN events (`Keycloak:Events:*`). A user the poller can't provision (Keycloak
unreachable, a database error) is logged with the user ID and error type only, kept in
`IdentityProvisioningRetries` with backoff (5 s doubling to 30 minutes, 20 attempts), and never holds up the others;
the cursor always moves on. Profile fields longer than the columns are truncated, never refused; a truncated
email is stored as unverified, so it can never match an invitation. A background worker computes each account's claims ([api.md](api.md#the-workspaces-claim)), one per product, and
writes them to the Keycloak user attributes `workspaces_{product}` through the Admin REST API: it reads the user,
merges the attributes, and PUTs only the user-profile fields Keycloak requires with an attributes map (username,
email, first and last name, as read) plus the attributes. Keycloak 26.8.1 refuses an attributes-only PUT and drops
attributes missing from the map; fields left out of the PUT (`emailVerified`, `enabled`, `requiredActions`) are
kept, so a change made to them between the read and the write isn't undone. Just before the PUT the worker reads the
user again: if `email`, `emailVerified`, `firstName`, `lastName` or `username` changed since the first read it writes
nothing and tries again in the next round, and otherwise builds the PUT from the second read. Known issue: Keycloak
has no `If-Match`, so a profile change made between that second read and the PUT (one request) can still be
overwritten with the value just read. Failures are retried with exponential backoff; the
account records `ClaimSyncedAt`, `ClaimSyncAttemptedAt` and `ClaimSyncError`.

| Key | Default | Notes |
|---|---|---|
| `ClaimSync:PollInterval` | `00:00:02` | How often the worker looks for queued accounts. |
| `ClaimSync:BatchSize` | `50` | Accounts per round. |
| `ClaimSync:RetryBaseDelay` / `ClaimSync:RetryMaxDelay` | `00:00:05` / `00:30:00` | Backoff doubles from the base delay up to the maximum, with up to 20% jitter. |
| `Keycloak:BaseUrl` | | Keycloak as the API reaches it, e.g. `http://identity-keycloak.identity.svc.cluster.local:8080`. Required. |
| `Keycloak:Realm` | `jagveer` | |
| `Keycloak:ClientId` | `accounts-admin` | Confidential client whose service account may read users, update their attributes, delete users and read events (see "What the Keycloak realm must provide"). |
| `Keycloak:ClientSecret` | | Secret. Required. |
| `Keycloak:AttributePrefix` | `workspaces_` | The claim is written per product to `{prefix}{product}` (`workspaces_arxtic`, `workspaces_ayrport` and so on). |
| `Keycloak:Timeout` | `00:00:15` | Per request. |
| `Keycloak:Events:Enabled` | `true` | Read the realm's stored REGISTER and LOGIN events and provision every unknown user (account, Personal workspace, claim), so a new user's tokens get a `workspaces` claim within seconds without calling the control plane. |
| `Keycloak:Events:PollInterval` | `00:00:02` | How often events are read. |
| `Keycloak:Events:InitialLookback` | `1.00:00:00` | How far back the first read goes, also used to recover a cursor ahead of the local clock. After that a cursor in the database (`IdentityEventCursors`) is used. |
| `Keycloak:Events:Overlap` | `00:00:10` | A new scan starts this much before the newest event seen, to catch events stored out of order. |
| `Keycloak:Events:PageSize` / `:MaxPagesPerRound` | `100` / `10` | Paging of `GET /admin/realms/{realm}/events`. When a round ends on a full page, the next round resumes at the last timestamp and offset saved in `SystemStates`. A short page restores the normal overlap. The worker defers events ahead of its local clock to a later poll. |
| `Worker:Enabled` | `true` | Run the background workers (claim sync, Keycloak events, reservation expiry, billing, catalog claims) in this process. With several replicas a PostgreSQL advisory lock (a lease) usually lets one do each round. A lease is an efficiency guard, not a fence: if its connection drops, the lock goes with it while the holder keeps working, so two replicas can briefly run the same round. Workers must stay safe to overlap: correctness comes from row locks, idempotency keys and recomputing claims from the database, never from the lease. A queued claim sync wakes the local claim sync worker at once. |

## Billing (Stripe)

Off by default: every workspace is on Free and the billing endpoints answer 409 `billing-disabled`. With
`Billing:Provider=stripe` the control plane is the only Stripe client, the products never call Stripe: Checkout, subscriptions, the customer portal,
webhooks and the on-demand meter. [billing.md](billing.md) describes the Stripe account setup
(`scripts/stripe-bootstrap`), the restricted key, the webhook endpoint and the portal configuration.

| Key | Default | Notes |
|---|---|---|
| `Billing:Provider` | `none` | `stripe` needs `Stripe:ApiKey`, `Stripe:WebhookSecret` and catalog `Billing:Items`; startup stops otherwise. |
| `Billing:FreeLimits` | `false` | Without billing, Free uses Enterprise's product limits and unlimited included usage by default. Set `true` to keep Free's own limits and included usage ([Catalog](#catalog)). Stripe installations already use the catalog's limits. |
| `Billing:PastDueGracePeriod` | `7.00:00:00` | How long a past-due subscription keeps its features and limits (while the period is unpaid, its included usage is cut to what's used and on-demand usage is off); then the workspace has Free's features until the invoice is paid. Stripe's retries should last at least this long. |
| `Billing:PendingChangeLead` | `01:00:00` | How long before the period end a decrease (fewer seats, a product removed, leaving All Apps, Yearly to Monthly) is applied to Stripe without proration. Products, features and included usage stay at the higher values until the period ends; seats follow Stripe at once. Up to a day. |
| `Billing:WorkerInterval` | `00:01:00` | How often the billing worker runs: pending changes, seats raised to the billable members at renewal, entitlement changes over time (grace periods), on-demand meter events and their reconciliation, and retries of duplicate-subscription refunds and cancellations. |
| `Billing:ReconcileDelay` | `02:00:00` | How long after a period ends its Stripe meter total is compared with the ledger (mismatches are logged). |
| `Stripe:ApiKey` | | Secret. A restricted key (`rk_live_...`) with the permissions in [billing.md](billing.md#2-restricted-key). |
| `Stripe:WebhookSecret` | | Secret. The webhook endpoint's signing secret (`whsec_...`). Signatures older than 5 minutes are refused. |
| `Stripe:AutomaticTax` | `false` | Stripe Tax on Checkout (it collects the address) and in invoice previews. Turn it on only once Stripe Tax is set up. |
| `Stripe:PortalConfigurationId` | | The customer portal configuration (`bpc_...`) from `scripts/stripe-bootstrap`; empty uses the account's default configuration. |
| `Stripe:PriceRefreshInterval` | `00:10:00` | How often the catalog's lookup keys are resolved to prices again. |
| `Stripe:ApiBase` | | `stripe/stripe-mock` for development and tests only: refused unless `App:Environment=Development`. Each lookup key then resolves to stripe-mock's sample price. |

Webhook endpoints use the Stripe API version `2026-10-28.endive` (`StripeApi.Version`; an event of another version is
logged with a warning); create the webhook endpoint with that version. Stripe.net 53.3.0 itself calls the API as
`2026-12-16.endive`, a later monthly version of the same `endive` release, which only adds to it.

Readiness (`/health/ready`, check `billing`) fails outside Development while any catalog lookup key or the
on-demand meter has no active object in Stripe, or before the first successful load; the log names the missing
keys. A failed refresh later keeps the last prices. In Development it reports Degraded (still 200).

### Creator marketplace

Off by default. [marketplace.md](marketplace.md) explains how to set it up; start from
[marketplace.example.json](../deploy/marketplace.example.json). With `Marketplace:Enabled=false` its routes, worker
and Stripe client don't exist and the other keys aren't checked. When it's on, startup stops and names every key
that's wrong. In the chart the section goes into `config.extraAppSettings.Marketplace`.

| Key | Default | Notes |
|---|---|---|
| `Marketplace:Enabled` | `false` | Creators' sales, tips and memberships through Stripe Connect. Needs `Billing:Provider=stripe` and PostgreSQL. |
| `Marketplace:Live` | `false` | Which Stripe mode the installation sells in. `Stripe:ApiKey`, the publishable key and the stored records must match it. |
| `Marketplace:AcceptOrders` | `false` | Take new orders. Off pauses sales; existing access, refunds and settlement continue. |
| `Marketplace:ReleaseTransfers` | `false` | Send creators their shares and take back what is due. Off pauses both. |
| `Marketplace:ReserveShares` | `false` | Set the minimum balance that Stripe keeps back from the automatic payouts to your own bank to what buyers paid and creators haven't received yet. Turn it on when Stripe pays you out automatically and nothing else sets that minimum. |
| `Marketplace:InstallationId` | (required) | Binds the database to this installation, with the platform account and mode. The catalog's `InstallationId`, when it has one. |
| `Marketplace:OperatorCountry` | (required) | The operator's country (`US`). |
| `Marketplace:PlatformAccount` | (required) | The operator's Stripe account (`acct_...`). |
| `Marketplace:PublishableKey` | (required) | `pk_test_...` or `pk_live_...`, for Stripe's embedded account pages. |
| `Marketplace:RefundDays` | `14` | Refund window for configured offers (0 to 365). Creator listings use the policy captured with the order. |
| `Marketplace:ExpectedCreatorPolicy` | absent | Optional pin for the published agreement. Provide `Terms`, `BasisPoints`, `MinimumCents`, `MaximumCents`, `PayoutCents`, `HoldDays` and `RefundDays`. When set, the policy is read-only in Administration. A mismatch with the agreement version or stored policy pauses quotes and checkout for creator listings. Existing paid orders, refunds and transfers retain their terms. |
| `Marketplace:Routes` | `[]` | The payout routes: operator, creator and bank country, currencies, `Approved`, `FullAgreement`, `MaxDelayDays` and the `Evidence` of the approval. |
| `Marketplace:DeliveryChecks:{product}` | | Private `Url` and `Secret` for [delivery verification](marketplace.md#check-product-delivery). Required before accepting creator orders or enabling purchases of operator offers in products with `marketplace.items`. Inject through the runtime environment. |
| `Marketplace:Offers:{id}` | | What is for sale: `Product`, `Resource`, `Label`, `Kind` (`sale`, `tip`, `monthly`, `yearly`), `CreatorSub`, `Currency`, `Amount` in minor units, `Revision`, `Enabled`. |
| `Marketplace:SaleFees:{currency}`, `Marketplace:TipFees:{currency}` | | The operator's fee: `BasisPoints` and a `Minimum` in minor units. Every currency offered needs one. |
| `Marketplace:MinimumPurchase:{currency}` | | The lowest price an offer may have, in minor units. |
| `Marketplace:TaxTasks` | `[]` | Returns and forms that the operator files, for [Taxes to file](administration.md#taxes-to-file): `Id`, `Label`, `Region` (`US-WA`, or empty for a form about creators), `From` (the first of a month), `Months` (1, 3 or 12) and `DueDays` after the end of a period. |

## Administration and Support

Off by default. Administration is a separate, optional service for the people who run the installation. [administration.md](administration.md)
says how to connect it and what each delegation changes. In the chart these sections go into `config.extraAppSettings`, and the keys into
`backend.extraEnv` from a Secret. Every key is 32 to 64 random bytes in Base64, and no two are the same.

| Key | Default | Notes |
|---|---|---|
| `Administration:Enabled` | `false` | Lets the console read and change what the settings below hand over. |
| `Administration:InstanceId` | `accounts` | The name of this service in the console's settings. |
| `Administration:SigningKey` | | Required when enabled. The console signs every request with it. Secret. |
| `Administration:Grants` | `[]` | Who may do what: `Subject`, `Permissions`, and `MemberInstances` and `GrantInstances` for access to single apps. At least one when enabled. |
| `Administration:SoleOperator` | `false` | One person runs the installation, and what they decide needs no second person. Needs exactly one entry in `Grants` ([One operator](administration.md#one-operator)). |
| `Administration:ManageAccess` | `false` | The console decides who gets in, instead of `/operator` ([Move access decisions](administration.md#move-access-decisions)). |
| `Administration:ManageIdentity` | `false` | It also changes profiles, handles and blocks on invitations ([Exceptional identity decisions](administration.md#exceptional-identity-decisions)). |
| `Administration:ManageMarketplace`, `:LiveMarketplace` | `false`, empty | It reviews the marketplace, and what it may do with real payments ([Delegated marketplace review](administration.md#delegated-marketplace-review)). |
| `Administration:Catalog:Environment`, `:StripeAccount`, `:ProposalFiles`, `:Activation` | empty | Reviews of plans and prices. An `Environment` turns them on ([Prepare a release](administration.md#prepare-a-release)). |
| `ProfileSupport:Enabled` | `false` | Sends reports about people, Teams and agents to Support, and hides or shows them as decided there ([Profile support and visibility](administration.md#profile-support-and-visibility)). |
| `ProfileSupport:InstanceId` | `accounts` | The ID of Accounts' queue in Support. |
| `ProfileSupport:Origin`, `:AllowPrivateHttp` | empty, `false` | Support's private address, and whether it may be plain HTTP. |
| `ProfileSupport:ServiceKey` | | The key of that queue. Required when enabled. Secret. |
| `ProfileSupport:OwnerKey`, `:ReviewerKey`, `:DeletionReceiptKey` | | Each opens one private route for Support: who owns a workspace, whether a reviewer is outside it, and whether an account is deleted. Without its key a route doesn't exist. Secrets. |
| `ProfileSupport:DispatchKey`, `:ConsoleOrigin`, `:PublicOrigin` | | Let Administration send its notices as emails, with links to the console and to Support ([Emails about cases](administration.md#emails-about-cases)). The key is a secret. |
| `ProfileSupport:FreezeLegacy`, `:RetireLegacy`, `:LegacyReceipts` | `false`, `false`, `[]` | Two steps that close Accounts' own inbox for good ([Retire local moderation](administration.md#retire-local-moderation-and-bug-reports)). |
| `ProfileSupport:SubjectProducts` | `[]` | Older apps that still need a person's `sub` with a decision about them. |

## Catalog

When the catalog changes (a deploy with a new file), the `catalog-claims` worker raises every workspace's claim
revision and stores the catalog's fingerprint (in `SystemStates`) in one transaction, then queues a claim sync for
every account (docs/billing.md, "Catalog changes").

The catalog defines plan limits, allowances, meter rates and Stripe price lookup keys (saas-design.md 12.3).
Checkout uses prices resolved from Stripe. The catalog is a separate JSON file, read whole and never merged with
`appsettings.json`, the environment or `appsettings.extra.json` (saas-design.md 12.15). The image ships none.

| Key | Default | Notes |
|---|---|---|
| `Catalog:Path` | `config/catalog.json` | Relative to the content root (`/app` in the image). Missing or invalid stops startup. |

The following excerpt uses development values from [the example catalog](../deploy/catalog.example.json)
used by Compose, `dotnet run` and the tests. It shows only two Chaox tiers. Use the full file as a starting point.

```json
{
  "Tiers": {
    "free": { "Name": "Free", "IncludedUsagePersonalUsd": 5.00, "IncludedUsagePerSeatUsd": 0, "TeamsPerOwner": 3 },
    "pro": { "Name": "Pro", "IncludedUsagePersonalUsd": 0, "IncludedUsagePerSeatUsd": 10.00 },
    "team": { "Name": "Team", "IncludedUsagePersonalUsd": 0, "IncludedUsagePerSeatUsd": 10.00 },
    "enterprise": { "Name": "Enterprise", "IncludedUsagePersonalUsd": 0, "IncludedUsagePerSeatUsd": 20.00 }
  },
  "Products": {
    "chaox": {
      "Name": "Chaox",
      "FreeEnabled": true,
      "Tiers": {
        "free": { "Features": ["ai", "cloud"],
                  "Limits": { "simulations": 50, "concurrent_cloud_runs": 4, "max_run_minutes": 30,
                              "run_retention_days": null, "max_sweep_runs": null, "members": 5,
                              "storage_mb": 5120, "monthly_delivery_mb": 2048 } },
        "team": { "Features": ["ai", "cloud"],
                  "Limits": { "simulations": null, "concurrent_cloud_runs": 16, "max_run_minutes": 60,
                              "run_retention_days": null, "max_sweep_runs": null, "members": null,
                              "storage_mb": 102400, "monthly_delivery_mb": 25600 } }
      },
      "Meters": {
        "chaox.ai_tokens": { "Unit": "token", "UnitPriceUsd": 0.00000165, "Description": "AI tokens (input and output)" },
        "chaox.cloud_cpu_seconds": { "Unit": "second", "UnitPriceUsd": 0.00005, "Description": "Server run CPU time (cores x seconds)" }
      }
    }
  }
}
```

| Field | Notes |
|---|---|
| `Tiers.{free,pro,team,enterprise}` | All four are required. `IncludedUsagePersonalUsd` is the period's allowance for a **Personal** workspace, one pool shared by every app; `IncludedUsagePerSeatUsd` is added per seat on paid tiers. A Team on Free includes none, so creating free teams can't multiply it: its members use their own there (saas-design.md 12.5). With billing, subscriptions use their items' `IncludedUsageUsd` instead of the per-seat amount. |
| `Tiers.free.TeamsPerOwner` | How many Teams on Free one person can own, 1 or more. Without it there is no such limit. |
| `Products.{product}.Name` | Display name. Product keys are lowercase. |
| `Products.{product}.FreeEnabled` | Default `true`: every workspace includes the product's Free tier. Needs a `free` tier. |
| `Products.{product}.Tiers.{tier}.Features` | Feature flags the apps check. |
| `Products.{product}.Tiers.{tier}.Limits` | Caps. Every tier names every limit of its product; `null` is unlimited, and the claim lists it under `unlimited`. A missing one stops startup. `members` also caps a Team's membership: the smallest across included products, counting Viewers. |
| `Products.{product}.Meters.{product}.{meter}` | `Unit`, `UnitPriceUsd` (the rate card, 0 to 1000) and `Description`. Apps report the part after the product (`ai_tokens`). |

### Product descriptors

The installation owns the tiers, grants and prices. Each app release describes its supported keys in
`deploy/product.json`. The installer includes one copy per selected product in the catalog's
`ProductDescriptors` map. All instances of a product use the same contract. Supply the entire map when
using an explicit registry. Missing product IDs stop startup. Older catalogs that omit the map use the
[compatibility descriptors](../backend/Accounts.Application/Catalog/ProductDescriptors.json) for the original six apps.

To assemble the map offline, use release files from trusted sources. The command prints the **value** of
`ProductDescriptors` and rejects duplicate IDs. Review and pin that output in the catalog before deployment.
The API and Stripe bootstrap both validate the contract before using it.

```sh
node scripts/installation.mjs descriptors ../atelier/deploy/product.json
```

Here is an example catalog for a single fictional app that serves exhibitions.

```json
{
  "Tiers": { "free": {}, "pro": {}, "team": {}, "enterprise": {} },
  "ProductDescriptors": {
    "atelier": {
      "schemaVersion": 1,
      "id": "atelier",
      "features": ["exhibit"],
      "servingFeature": "exhibit",
      "limits": ["members", "delay"],
      "limitRules": {
        "delay": { "unit": "seconds", "minimum": 2, "maximum": 60, "allowUnlimited": false, "lowerIsBetter": true }
      },
      "meters": ["atelier.print"],
      "meterUnits": { "atelier.print": "page" }
    }
  },
  "Products": {
    "hall": {
      "ProductId": "atelier",
      "ConnectorsEnabled": false,
      "Tiers": {
        "free": { "Features": ["exhibit"], "Limits": { "members": 1, "delay": 60 } }
      },
      "Meters": { "hall.print": { "Unit": "page", "UnitPriceUsd": 0.05 } }
    }
  }
}
```

- The descriptor keys are case-sensitive. `schemaVersion` defaults to 1. Unknown fields and other versions
  stop startup. Supply `id`, `features`, `limits` (including `members`) and `meters` even for an unmetered app.
  Use lowercase product and instance IDs. An instance ID cannot shadow another product.
  `administrator`, `administration`, `administration-api`, `support` and `support-api` are reserved for Administration.
- Every tier must include all descriptor limits and any additional `RequiredLimits` of the instance.
  The default range is 0 to 2,147,483,647 or `null` for unlimited. A rule can narrow the range, label the
  `unit` and forbid unlimited values. `usage` is reserved for the platform.
- `lowerIsBetter` reverses upgrade comparisons and blocks increases through add-ons.
  Set `allowAddOn` to false to block other increases or `stackable` to false to allow just one add-on
  for the limit. Both default to true. The maximum applies to combined add-ons.
- `featureRequirements` maps a feature to the list of other features that its tier must include.
  `paidFeatures` lists proof-of-payment features. A free tier or manual grant cannot create one.
  A prerequisite or `servingFeature` must be available independently of payment.
- `servingFeature` enables the [serving API](api.md#entitlement-api-v1entitlements) and its loss feed.
  Keep this feature stable across releases to preserve the meaning of existing grants and deadlines.
- `marketplace` says what people can sell in the app, once the installation turns that on for an instance
  (`Marketplace:CreatorProducts`): the types of work with their names, pages and tax codes, and the page to sell one
  ([creator listings](creator-listings.md#give-an-app-a-marketplace)).
- `meterUnits` can pin each meter's unit. The descriptor qualifies a meter with the product ID, and its
  instance's rate card uses the instance ID. In this example the service client is `hall-service`
  and the rate card key is `hall.print`. Adding a descriptor alone creates no credentials, prices or grants.

The standard example and the compatibility registry describe these six products.

| Product | Features | Limits | Meters |
|---|---|---|---|
| Arxtic | `ai`, `public_pages`, `agents`, `source_hooks` | `projects`, `members`, `live_sections`, `guests`, `storage_mb`, `min_check_interval`, `monthly_delivery_mb` | `ai_tokens` |
| Biostox | `ai`, `agents` | `members` | `ai_tokens` |
| Caxadia | `ai`, `paid_badge`, `long_form`, `team_publishing`, `agent_members` | `members`, `spaces`, `storage_mb`, `monthly_delivery_mb` | `ai_tokens` |
| Chaox | `ai`, `cloud` | `members`, `simulations`, `concurrent_cloud_runs`, `max_run_minutes`, `run_retention_days`, `max_sweep_runs`, `storage_mb`, `monthly_delivery_mb` | `ai_tokens`, `cloud_cpu_seconds` |
| Ayrport | `ai`, `publish_games` | `games`, `published_games`, `upload_bytes_mb`, `retained_bytes_mb`, `monthly_delivery_mb`, `members` | `ai_tokens` |
| Xygnal | `ai`, `agents` | `products`, `sources`, `contacts`, `events`, `messages`, `source_interval_hours`, `members` | `ai_tokens`, `grounding_queries` |

Ayrport reads no claim: it asks the entitlement API ([api.md](api.md#entitlement-api-v1entitlements))
on every check. `publish_games` is what makes `canServe` true there. Every tier of the example grants it. `ai` is the AI in its
Studio, which counts against the usage that a workspace already has: the example's Ayrport plans add none.
Each Free Personal or Team workspace can publish 100 titles, upload up to 256 MiB at once, store 5 GiB and
deliver 5 GiB of play traffic a month. Ayrport enforces its five limits itself (`null` is unlimited, except `upload_bytes_mb`, at most
256); `members` is the control plane's, as for every product. The example's quotas are provisional: set approved ones
before deployment.

Arxtic enables a feature only when the claim lists it. Publishing and serving public pages
require `public_pages`. The `agents` feature enables workspace API keys and MCP access. Authorized users can
still list and revoke keys after a downgrade.
Source hooks also require `Sources:Hooks:Enabled` or a configured GitHub App.

The example gives every feature of every app on every tier: tiers differ in usage and limits. The one exception is
Caxadia's `paid_badge`, which shows that somebody pays.

`storage_mb` and `monthly_delivery_mb` mean the same in every app that has them: what a workspace's files may take, and
what they may send in a calendar month (UTC), both in MiB. Past the second, people outside the workspace can't download
until the next month. Members can, up to twice as much.

Arxtic's `storage_mb` caps workspace files in MiB. The example leaves `storage_mb`, `live_sections`, `guests`
and `min_check_interval` as `null` (unlimited) on every tier. To cap storage, set `Products.arxtic.Tiers.<tier>.Limits.storage_mb` in the deployed catalog.
`min_check_interval` is the shortest source check interval in minutes. The larger of this value and the
deployment's `Sources:MinCheckInterval` applies.

The example leaves Chaox's `run_retention_days` and `max_sweep_runs` as `null`: Chaox keeps runs and recordings and
allows up to 10,000 runs per sweep.

Xygnal's `source_interval_hours` is the shortest time between checks of a source, 1 to 720 hours, and can't be `null`.
What its research costs comes out of the workspace's usage pool, like every app's metered work.

Every limit is part of each workspace's entry in the claim. One product's claim for 50 workspaces must stay under
20,000 bytes (`WorkspacesClaimTests`); Chaox's, the largest, is about 17.7 KB.

### `Billing`

The `Billing` section identifies purchasable items by Stripe price **lookup key**. This example shows a
subset of the [development catalog](../deploy/catalog.example.json). `UnitAmountUsd` supplies the price
for `scripts/stripe-bootstrap`. The account center displays and charges the active price in Stripe.

```json
{
  "Billing": {
    "Currency": "usd",
    "ContactUrl": "mailto:billing@example.com",
    "Items": {
      "chaox_pro_monthly": { "Product": "chaox", "Tier": "pro", "Interval": "monthly", "UnitAmountUsd": 20, "IncludedUsageUsd": 10 },
      "chaox_team_yearly": { "Product": "chaox", "Tier": "team", "Interval": "yearly", "UnitAmountUsd": 300, "IncludedUsageUsd": 120 },
      "all_apps_team_monthly": { "Product": "all-apps", "Tier": "team", "Interval": "monthly", "UnitAmountUsd": 70, "IncludedUsageUsd": 25 }
    },
    "CreditPacks": { "credit_pack_50": { "CreditUsd": 50 } },
    "OnDemand": { "MeterEventName": "on_demand_usage", "Prices": { "monthly": "on_demand_usage", "yearly": "on_demand_usage_yearly" } }
  }
}
```

| Field | Notes |
|---|---|
| `Currency` | Lowercase ISO code of every price (`usd`). |
| `ContactUrl` | Where Enterprise's "Contact us" points; Enterprise is contact-only. |
| `Items.{lookupKey}` | A product key or `all-apps` (every product) × `pro` (flat, Personal workspaces) or `team` (per seat, teams) × `monthly` or `yearly`. One item per combination; every covered product needs that tier. |
| `Items.*.UnitAmountUsd` | Per seat (Team) or flat (Pro) per interval, in whole cents. Bootstrap uses it to create prices. A difference from the active Stripe price is logged. |
| `Items.*.IncludedUsageUsd` | Included usage per seat (Team) or flat (Pro) per billing period. A yearly item's period is the year. |
| `CreditPacks.{lookupKey}` | `CreditUsd` added to the workspace's credit when paid; `PriceUsd` (bootstrap only) defaults to it. |
| `OnDemand` | The billing meter's `event_name` (meter events carry whole cents) and the metered price per interval (1 cent per unit). A subscription's prices share one interval, so each interval sold needs one. |

How entitlements are computed (`EntitlementCalculator`, `PlanCalculator`): a product the workspace's subscription
covers gets its item's tier (All Apps covers every product); any other product gets Free when `FreeEnabled`, and is
otherwise not included. A subscription counts while it is active or trialing, or past due within
`Billing:PastDueGracePeriod` (after that, or when unpaid, Free's features while the paid grant stays); canceled,
incomplete or paused subscriptions mean Free. Included usage per
period is the sum over the subscription's items (per seat × seats, or flat), plus the Free tier's Personal allowance
for a Personal workspace; without a subscription a Personal workspace gets the Personal allowance and a Team nothing.
The ledger grants it per period: the whole amount at the period start, increases during the period prorated by the
time left, decreases never taken back (docs/billing.md, "Usage pool").
Seats (the Team items' quantity) cap billable members (Owner, Admin, Member); Viewers don't take a seat there, but on
Free they count toward the member cap. A team's member cap is the smallest `members` limit among the products its
subscription covers (among all its products on Free), so a Free product next to a paid one doesn't shrink the team.
Without billing (`Billing:Provider=none`) nobody can choose a plan. By default Free gives the features and
limits of the catalog's Enterprise tier, without `paid_badge`, and usage is recorded but never runs out. Set limits in
Enterprise's `Limits`, or keep Free as the catalog has it with `Billing:FreeLimits`.

## Database

| Key | Default | Notes |
|---|---|---|
| `ConnectionStrings:Database` | | Full connection string. When empty it is built from `Database:*`. |
| `Database:Host` / `:Port` / `:Name` / `:Username` / `:Password` / `:SslMode` | port `5432` | Lets the chart inject the password from a Secret. |
| `Database:MaxPoolSize` | unset (Npgsql's 100) | The most pooled connections each process (API replica, or the migration Job) opens; 1 or more. Applies to the parts and to `ConnectionStrings:Database`. Set it low for a database with a tight connection limit. The advisory locks (the workers' leases, the migrator's lock) use one more connection outside the pool, so that closing it always releases them: plan for `MaxPoolSize` + 1 per process. Requests and workers beyond the cap wait for a free connection (Npgsql's `Timeout`, 15 s). |
| `Database:Migrate` | `startup` | `startup` migrates before serving, `only` migrates and exits (the chart's Job), `skip` never migrates. An advisory lock serialises concurrent migrators. |

## HTTP

| Key | Default | Notes |
|---|---|---|
| `ForwardedHeaders:KnownNetworks` | `[]` (loopback) | Proxies whose `X-Forwarded-*` headers are trusted (CIDR or address). |
| `ForwardedHeaders:ForwardLimit` | `1` | Hops read from `X-Forwarded-For`. |

## Metrics

| Key | Default | Notes |
|---|---|---|
| `Metrics:Enabled` | `true` | Serve `GET /metrics` on the API port: Prometheus text format (0.0.4), anonymous. |

`/metrics` is cluster-internal like `/v1` and `/health`: the chart's Ingress and HTTPRoute route only `/api`, the exact OAuth metadata path and the
account center, `accounts-frontend`'s nginx answers 404 for it, and the API answers 404 to a request target that doesn't name
`/metrics` itself (`/api/../metrics`). Compose publishes it with the usage API (`http://localhost:8301/metrics`). It
holds counts, ages and outcome names, never an ID, email or workspace. The outbox gauges are read from the database
on each scrape (a few indexed counts); the counters count what each API process did since it started, so sum them
over the pods.

| Metric | Type | Labels | What |
|---|---|---|---|
| `accounts_outbox_pending` | gauge | `outbox` | Items the outbox still has to process. |
| `accounts_outbox_oldest_pending_age_seconds` | gauge | `outbox` | How long the oldest pending item has waited since it was due; 0 when none is pending. |
| `accounts_outbox_retrying` | gauge | `outbox` | Pending items that failed at least once (backing off). Not for `on_demand_reconciliation`. |
| `accounts_outbox_given_up` | gauge | `outbox` | Items given up on and kept as records: abandoned meter reports (`meter_event_reports`), users whose provisioning ran out of attempts (`identity_provisioning`; they are still provisioned on their first request). |
| `accounts_outbox_backlog_up` | gauge | | 1 when the outbox gauges were read; 0 when the database couldn't be read (they are left out then). |
| `accounts_on_demand_mismatched_periods` | gauge | | On-demand periods reconciled in the last 31 days whose Stripe meter total differs from what the ledger reported (the worker logs each one). Left out with the outbox gauges. |
| `accounts_worker_rounds_total` | counter | `worker` | Rounds this process's workers ran holding their lease (`claim-sync`, `identity-events`, `catalog-claims`, `maintenance`, `usage-alerts`, `notification-emails`, `billing`, and `marketplace` when it's on). |
| `accounts_worker_failures_total` | counter | `worker` | Rounds that threw; the worker tries again next round. |
| `accounts_worker_last_success_timestamp_seconds` | gauge | `worker` | When the worker last finished a round in this process (Unix time). With several replicas the lease moves between pods: take the maximum. |
| `accounts_billing_step_failures_total` | counter | `step` | Steps of the billing worker's round that failed (`ReportOnDemandUsageCommand`, …); the others still ran. |
| `accounts_rate_limit_rejections_total` | counter | `policy` | Requests refused with 429 ([api.md](api.md#conventions) has the limits). |
| `accounts_stripe_webhooks_total` | counter | `outcome` | Stripe webhook deliveries by outcome: what the handler did (`applied`, `ignored`, `unknown-workspace`, …), `duplicate`, `invalid-signature`, `too-large`, or `failed` (5xx; Stripe retries). |
| `accounts_catalog_stale` | gauge | | 1 while this process stands aside because a newer process runs another catalog (normal during a deploy): it postpones claim syncs and billing upkeep. |
| `accounts_build_info` | gauge | `version` | Always 1. |

The outboxes (`outbox` label):

| `outbox` | Pending | Oldest pending since |
|---|---|---|
| `claim_sync` | `ClaimSyncRequests` rows (claims to write to Keycloak) | `EnqueuedAt` |
| `identity_deletion` | `AccountDeletions` whose Keycloak user isn't deleted yet | `DeletedAt` |
| `identity_provisioning` | `IdentityProvisioningRetries` with attempts left | `FirstFailedAt` |
| `meter_event_reports` | `MeterEventReports` neither reported nor abandoned | `CreatedAt` |
| `on_demand_reconciliation` | `OnDemandPeriods` with reported usage, ended at least `Billing:ReconcileDelay` ago, not reconciled | the period's end plus `Billing:ReconcileDelay` |
| `duplicate_subscriptions` | `DuplicateSubscriptions` not both refunded and cancelled | `DetectedAt` |
| `usage_alerts` | `UsageAlerts` neither sent nor dropped | `CreatedAt` |
| `billing_customer_updates` | `BillingCustomerUpdates` rows (Stripe customers' names and emails to update) | `EnqueuedAt` |
| `notification_emails` | `NotificationEmails` (membership and account emails) neither sent nor dropped | `CreatedAt` |
| `marketplace_events` | With the marketplace on: Stripe events it hasn't applied yet. Given up after 20 attempts, until an operator retries them | when it was received |
| `marketplace_transfers` | Transfers and reversals sent to Stripe without a confirmed answer. Given up: they wait for an operator | when it was claimed |
| `marketplace_reviews` | Held payments that wait for an operator ([marketplace.md](marketplace.md#decide-held-payments)) | when it was held |

The log is one JSON object per line outside of development, with `severity`, `message` and, for an event that has a number,
`eventId`. **7001** (`CorrectByHand`) is money that stays wrong until a person corrects it: a payment that couldn't be refunded for
an hour, a subscription or a checkout that belongs to no workspace, a dispute to decide, usage that Stripe never got. Alert on
that number, and on `severity` `ERROR` and above: a worker that has failed for ten minutes writes one.

Alerts worth having: `accounts_outbox_oldest_pending_age_seconds{outbox="claim_sync"} > 300` (people's claims are
stale), `{outbox="meter_event_reports"} > 3600` or any `accounts_outbox_given_up{outbox="meter_event_reports"}`
increase (on-demand usage not billed), `accounts_on_demand_mismatched_periods > 0` (a period billed more or less than
the ledger says), `{outbox="identity_deletion"} > 3600` (a deleted person's Keycloak user still
exists), `increase(accounts_worker_failures_total[15m]) > 0`, and
`time() - max by (worker) (accounts_worker_last_success_timestamp_seconds) > 900` (a worker stopped, also with several
replicas). `min_over_time(accounts_catalog_stale[15m]) == 1` means versions with different catalogs keep running side
by side ([Catalog changes](billing.md#catalog-changes)). With the marketplace on, also
`{outbox="marketplace_reviews"} > 86400` and any `accounts_outbox_given_up{outbox=~"marketplace_.*"}` (a payment waits
for an operator).

## Account center container (`accounts-frontend`)

Preserve `Host` including its port at the edge and overwrite `X-Forwarded-Proto` with the original
`https` or `http` scheme. The app ignores `X-Forwarded-Host`. HTTPS responses from the frontend
and the non-development API set one year of HSTS including subdomains. The frontend uses
`Cross-Origin-Opener-Policy: same-origin-allow-popups` to support sign-in windows.

| Variable | Notes |
|---|---|
| `API_UPSTREAM` | When set (compose), nginx proxies `/api/` and `/.well-known/oauth-authorization-server` there. Empty in Kubernetes, where the route sends `/api` and the exact metadata path to the API. `/v1/`, `/metrics` and `/health/` are never proxied (404). nginx accepts headers up to 32 KB (`large_client_header_buffers 4 32k`). |
| `CSP_CONNECT_SRC` | Extra Content-Security-Policy sources; must include the Keycloak origin. The chart takes it from `config.accounts.issuer`. |
| `CSP_FRAME_SRC`, `CSP_SCRIPT_SRC` | More sources, if you need any. |
| `INSTANCE_NAME`, `INSTANCE_DESCRIPTION`, `INSTANCE_FAVICON`, `INSTANCE_SOCIAL_IMAGE`, `INSTANCE_ORIGIN` | The page's title, description, icon and link preview, before the app starts. The origin makes the preview image's address absolute. The chart sets them from `config.instance`, `config.branding` and `config.publicUrl`. |
| `CSP_MARKETPLACE` | `on` lets the pages load Stripe's embedded account components (`connect-js.stripe.com`). Default `off`. The chart sets it from `config.extraAppSettings.Marketplace.Enabled`. |

## Helm chart (`charts/accounts`)

The chart runs Accounts like the charts of the apps run them: the API is `backend`, the account center `frontend`, and most of
the templates are the same files. `values.yaml` explains every value. Each section of `config` is the section of the same name
above (`config.claimSync.batchSize` is `ClaimSync:BatchSize`), but for these:

| Value | Setting |
|---|---|
| `config.environment`, `config.appEnvironment` | `ASPNETCORE_ENVIRONMENT`, `App:Environment` (`Production` or `Staging`) |
| `config.publicUrl` | `App:PublicUrl`. Without it the first host of the Ingress or HTTPRoute |
| `config.returnUrlOrigins`, `config.productLinks` | `App:ReturnUrlOrigins`, `App:ProductLinks` |
| `config.extraAppSettings` | Everything else, in `config/appsettings.extra.json`: `Marketplace` and `Logging`, for example |
| `catalog.json` | The catalog, in `config/catalog.json`. Required |
| `externalDatabase.*`, `database.migrate` | `Database:*`. With a database of your own, a Job sets it up before each release |

What an installation has to say: `global.imageRegistry` (the images are `accounts-backend` and `accounts-frontend` there, in the
folder `image.repositoryPrefix`), `config.accounts.issuer`, `config.keycloak.baseUrl`, the catalog and the Secret. The bundled
PostgreSQL is for trying it out: set `postgresql.enabled: false` and `externalDatabase` for anything real.

`secrets.existingSecret` names a Secret with these keys. Without it the chart makes one from `secrets.*`:

| Key | Needed |
|---|---|
| `database-password` | unless `externalDatabase.existingSecret` has it |
| `keycloak-client-secret` | always |
| `smtp-password` | when the SMTP server wants one |
| `stripe-api-key`, `stripe-webhook-secret` | with `config.billing.provider: stripe` |
| `privacy-hash-secret` | in a Secret of your own, see [Privacy keys](#privacy-keys) |

The chart makes up the bundled database's password and `privacy-hash-secret` where you leave them out, and reads them back from the
cluster at each upgrade. Tools that render a chart without the cluster (Argo CD, `helm template`) can't, so each would be new every time.
Set them there, or use `secrets.existingSecret`.

The products call the service API through the Service `<release>-api`, inside the cluster only. With `networkPolicy.enabled`
and `ingressFrom`, their namespaces go into `networkPolicy.apiIngressFrom`, and whoever scrapes `/metrics` into `metricsFrom`.
Stripe calls `POST /api/stripe/webhook`, which the Ingress or HTTPRoute already routes with `/api`; `/v1`, `/health` and
`/metrics` stay internal. With `networkPolicy.allowExternalEgress: false`, add an egress rule for `api.stripe.com:443`.

## What the Keycloak realm must provide

The production realm is code in `identity/`; `deploy/keycloak/dev-realm.json` is a development copy for compose
and tests. The control plane assumes:

- Realm `jagveer`; `sub` in access tokens is the Keycloak user ID (the `basic` scope). Access tokens carry `typ`
  `Bearer` (Keycloak's default; ID tokens say `ID`): both APIs refuse any other `typ`, so don't bind access tokens
  with DPoP (`typ` `DPoP`) for these clients.
- Public client `account-center` (PKCE S256) whose access tokens have `aud` `account-center` (an audience mapper),
  the `profile` and `email` scopes (`email_verified` included) and `auth_time` (the `basic` scope's mapper): without
  it nobody can delete their account or a Team, or do anything else that needs a [recent sign-in](api.md#recent-sign-in).
- Bearer-only client `accounts-api`: the audience of the `/v1` APIs.
- A confidential client `<app>-service` for each app of the catalog, whose client-credentials tokens carry
  `aud: accounts-api` and `azp`, the client's ID. No other client may get that audience.
- Confidential client `accounts-admin` whose service account can search and read users, update their attributes,
  delete users (account deletion, saas-design.md 12.16) and read the realm's events. The production realm (`identity/`) grants:
  - the `realm-management` roles `query-users` and `view-events` (with `fullScopeAllowed: false`, also in the
    client's scope);
  - fine-grained admin permissions v2 (`adminPermissionsEnabled: true`): a permission on all Users with the scopes
    `view` and `manage` for that service account (`identity/realm/scripts/admin-permissions.sh`);
  - Keycloak's built-in client scope `kc-admin-api` as a default scope. Keycloak 26.8.2 and later (CVE-2026-19688)
    answer 401 to an Admin API token without the audience it adds.

  It has neither `manage-users` nor `view-users`, so it can't map roles, change group membership or impersonate.
  The development realm (`deploy/keycloak/dev-realm.json`) grants `manage-users`, `view-users`, `query-users` and
  `view-events` instead, which also works but is broader; don't copy that to a real realm.
- User profile attributes `workspaces_arxtic`, `workspaces_biostox`, `workspaces_caxadia`, `workspaces_chaox`,
  `workspaces_ayrport`, `workspaces_xygnal`: view and edit for `admin` only, single-valued, with a length validator large enough for the claim (Keycloak caps
  unvalidated attributes at 2,048 characters; one product's claim for 50 workspaces is up to about 15 KB, so 64 KiB is
  used). **One for every catalog product:** Keycloak silently drops an attribute its user profile doesn't declare,
  so a product added to the catalog without its attribute never gets a claim, and every sync rewrites the user. Ship
  the realm change first (or together); `RealmAttributesTests` checks both realms against the example catalog.
- On each product client, an `oidc-usermodel-attribute-mapper` reading that product's attribute, claim
  `workspaces`, JSON type, access token only (saas-design.md 12.15). The `caxadia` client also has a hardcoded-claim mapper
  `caxadia_actor: "human"` (access tokens only): Caxadia refuses OIDC tokens without it.
- Event storage on (`eventsEnabled: true`) with `REGISTER` and `LOGIN` among the saved types and an expiration of
  3 days (`eventsExpiration: 259200`).
