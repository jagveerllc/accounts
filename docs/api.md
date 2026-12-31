# API

The account center, product services and optional connectors share one host.

- **Account center API** (`/api`): for the account center SPA, with user tokens from the `account-center` client.
- **[MCP authorization](connectors.md)** (optional) at `/.well-known/oauth-authorization-server` and `/api/oauth`.
  An app checks the tokens it receives with `POST /v1/oauth/introspect`, cluster-internal, with its service token.
- **Usage API** (`/v1/usage`): for the products' backends, with client-credentials tokens from their service
  clients (saas-design.md 12.13). Cluster-internal: products call the API Service
  (`http://<release>-api.<namespace>.svc.cluster.local:8080/v1/usage`); it isn't routed publicly.
- **Workspace service API** (`/v1/workspaces`, `/v1/accounts`): for the products' backends too, with the same kind of
  token: reads of workspaces and people's memberships, and the products' agents. Cluster-internal as well.
- **Entitlement API** (`/v1/entitlements`) lets backends check workspaces, roles, publishing rights and limits,
  and read the serving-loss feed. These routes also require a service token and stay internal to the cluster.
- **Reports** (`/v1/reports`, `/v1/report-decisions`): for every product's backend: what people report, and what to
  hide or show again. Cluster-internal as well.
- **Profiles** (`/v1/profiles`, `/v1/profile-changes`, `/v1/pictures`): for every product's backend: handles, profiles,
  follows and blocks, the same in every app. Cluster-internal as well.
- **Email** (`/v1/emails`, `/v1/digests/recipients`): for every product's backend: every email to a person. Cluster-internal
  as well.
- **Bug reports** (`/v1/bug-reports`): for every product's backend: what people say is wrong with the app. Cluster-internal as
  well.
- **Account-deletion feed** (`/v1/account-deletions`): for every product's backend, with the same token it uses for
  one of the APIs above: the subjects of deleted accounts, to erase their data. Cluster-internal as well.

`/v1` answers only requests whose target, as received, is `/v1` or under `/v1/` (any case; an absolute-form target by
its path). One that only gets there by removing dot segments (`/api/../v1/...`, `/api/%2e%2e/v1/...`) is `404`, like
an unknown route, so a gateway that forwards the public `/api` prefix by its raw path can't reach the service APIs.

## Conventions

- JSON with camelCase names. Enums are lowercase strings: kinds `personal`, `team`; roles `owner`, `admin`,
  `member`, `viewer`; tiers `free`, `pro`, `team`, `enterprise`.
- IDs are a prefix plus a 26-character ULID in lowercase: `ws_` (workspace), `acc_` (account), `inv_`
  (invitation), `lnk_` (invite link), `rsv_` (reservation), `usg_` (usage record), `agt_` (agent), `cas_` (reported
  item), `rep_` (report), `pic_` (picture). IDs are case-insensitive on input.
- Workspaces can be addressed by ID or by slug in `/api` paths. The slug is the handle of the person or the Team
  (saas-design.md 12.19): lowercase `[a-z0-9-]`, 3 to 40 characters, not starting or ending with `-`. Until a person has
  chosen a handle, their Personal workspace has a random one, `personal-xxxxxx`.
- Money is USD. The ledger stores micro-dollars; the API returns decimal strings with six places (`"0.001600"`).
  A charge is `quantity × unit price`, rounded **up** to a whole micro-dollar. Quantities have at most 9 decimal
  places (more is `400 validation`) and a single charge is at most 1,000,000 USD (`400 charge-too-large`).
- Ledger operations on one workspace are serialised by a row lock, so concurrent requests wait for each other. A
  request that can't get the lock within about 2 seconds answers `503 busy` with `Retry-After: 1`, never a 500.
- Times are UTC (ISO 8601). Usage periods are calendar months in UTC, or a workspace's billing period while it has
  a subscription (docs/configuration.md, "Usage API").
- Errors are RFC 9457 problem details (`application/problem+json`) with a stable code in both `type` and
  `code`. Validation errors (`code: validation`) add `errors: {field: [messages]}`.
- A list that goes on takes `?cursor=&limit=` and answers `{items, nextCursor}`: `nextCursor` is the `cursor` of the page
  after it, and null on the last one. A page has 50 items without a `limit`, and at most 100. A cursor of another list is
  `400 invalid-request`.
- Limits are per minute and per API process, for each account, or each client address when signed out. Past one, the
  answer is `429`:

  | Requests | A minute |
  |---|---|
  | Account center writes (every `POST`, `PATCH`, `PUT` and `DELETE` a signed-in person sends), opening an assistant's request (`POST /api/oauth/requests/open`, which binds it to the person) and the usage export | 60 |
  | A workspace's invoices and its next invoice, which are read from Stripe each time | 60 |
  | Download your data (`GET /api/account/export`) | 5 in 10 minutes |
  | Invitation and invite link previews, and `GET /api/oauth/authorize` | 30 |
  | Whether a handle is free (`GET /api/handles/{handle}`) and unsubscribe links | 300 |
  | Assistants registering, renewing and ending connections (`/api/oauth/register`, `/token`, `/revoke`): all the people of a hosted assistant share its few addresses | 3,000 |
  | `POST /v1/oauth/introspect`, for each app | 6,000 |

## Account center API

`GET /api/config`, `POST /api/invitations/preview` and `POST /api/invite-links/preview` are public.
`POST /api/stripe/webhook` checks Stripe's signature. [Connector registration, authorization, token exchange and revocation](connectors.md) use OAuth when enabled. Other account center endpoints require an access token from the
`account-center` client. `aud` contains `account-center`, `azp` is `account-center` and `typ` is
`Bearer`, else `401`. ID tokens (`typ` `ID`, which the SPA sends in its logout URL) and other clients' tokens are
refused, even with the right `aud`. The first request with a new `sub` creates the account
and its Personal workspace.

Who may do what follows saas-design.md 12.4. People who aren't members of a workspace get `404 workspace-not-found`.

| Method and path | Who | Result |
|---|---|---|
| `GET /api/config` | anyone | What the account center needs to start, in the shape every app has: `app` (`name`, `version`), `signIn` (`authority`, `clientId`), `account` (this service's own address), `customization` (the installation's name, links, branding and navigation, [configuration.md](configuration.md#your-installation)), `bugReports` (people can report a bug) and `settings`: `products` (`key`, `productId`, `name`, `appUrl`, `siteUrl`; both addresses from `App:ProductLinks`, or null; with the marketplace on also `marketplace`, where the product's descriptor has it: `items` with their `type`, `name` and `page`, and `sellAt` while creators can sell in it), `returnUrlOrigins`, and what is on: `billing`, `marketplace`, `connectors`, `linkedAccounts`, `devCredit`. |
| `GET /api/me` | signed in | The account (`id`, `sub`, `email`, `emailVerified`, `name`, `username`), its `handle` (null until they have chosen one), its `workspaces`, `operator` (one of `Operator:Subjects`) and `appAccess` (the person has something to do on the App access page: an app isn't listed or open to everyone, or they are one of its operators). |
| `GET /api/me/apps` | signed in | `{instances: [{id, productId, name, appUrl, allowedReturnOrigin}]}`: the apps the person can use, unlisted ones included, for the Apps menu and the way back. |
| `GET /api/me/instance-access`, `POST /api/me/instance-requests` | signed in | The person's roles in each app, and asking for access to one ([instances.md](instances.md#who-gets-in)). |
| `GET /api/operator/instance-requests/{id}`, `POST /api/operator/instance-members` | an app's or the installation's operators | The requests for an app, and deciding on them ([instances.md](instances.md#who-gets-in)). |
| `GET /api/account/deletion` | signed in | What deleting the account would do now (saas-design.md 12.16): `canDelete`, `recentSignInRequired` (the token's `auth_time` is missing, more than 15 minutes old or more than a minute ahead), `confirmation` (the text to type: the account's email, or `delete my account` without one), `deleted` (the Personal workspace and the Teams where the caller is the only person) and `left` (the other Teams), each `{id, slug, name, kind, role, creditUsd}`, and `blockers` (`{code, workspaceId, workspaceSlug, workspaceName, message}`, `code` `sole-owner`, `subscription-active`, or `marketplace-membership`). Marketplace blockers are account-wide and leave the three workspace fields empty. |
| `POST /api/account/delete` `{confirmation}` | signed in | `204`: the account is deleted at once (saas-design.md 12.16). `403 recent-sign-in-required` without a sign-in in the last 15 minutes, `400 confirmation-mismatch` when `confirmation` isn't the preview's (ignoring case and surrounding spaces), `409 account-deletion-blocked` while there are blockers (the first one's message). The open Stripe Checkout Sessions of the workspaces it deletes are expired first; `409 checkout-completed` when one was paid meanwhile. Afterwards every request with the account's tokens is `403 account-deleted`. |
| `GET /api/account/notifications` | signed in | The caller's email preferences (saas-design.md 12.17), for every app: `{activity, digest, usageAlerts: {includedUsage, spendLimit, thresholds}}`. `activity` is whether they get the apps' messages about them (default `true`), `digest` how often they get summaries (`off`, the default, `weekly` or `daily`). `usageAlerts` has the percentages of included usage and of the spend limit the caller wants usage alerts for (default `[80, 100]` each; `[]` is none) and `thresholds`, the ones offered (`[50, 80, 100]`). |
| `PUT /api/account/notifications` `{activity, digest, usageAlerts: {includedUsage, spendLimit}}` | signed in | Saves them and answers like `GET`. Everything is required; the lists' values are from `thresholds` (`400 invalid-threshold` otherwise; duplicates are dropped). |
| `GET /api/settings`, `PUT /api/settings/{key}` `{value}` | signed in | What the caller chose for every app: `{theme, language, singleKeys}`, each only once it was chosen, and `204` for keeping one (saas-design.md 12.20). Every app has the same two routes, with its own settings beside these. |
| `POST /api/me/invitation-consent` `{request}` | signed in recently, verified email | Available with `Administration:ManageIdentity`. A blocked owner can request future invitations (`true`) or withdraw the request (`false`). Returns `{state}`, either `requested` or `blocked`. The block remains through independent review. `GET /api/me` includes `invitationConsent` while eligible. |
| `POST /api/email/unsubscribe?token=&kind=` | anyone with the token | `204`: turns one kind of email off for whoever's unsubscribe link has the token: `activity` or `digest` for a person, `invitation` for an address, which may have no account. Mail programs post here too (RFC 8058, one click). `404 unsubscribe-link-not-found` for any other token. |
| `GET /api/account/export` | signed in | Download your data (saas-design.md 12.17): one JSON document (`application/json`, `Content-Disposition` `account-data-<date>.json`, `Cache-Control: no-store`), streamed: `format` (`account-export/1`), `exportedAt`, `account` (`id`, `sub`, `email`, `emailVerified`, `name`, `username`, `createdAt`, `lastSeenAt`, `lastSignInAt`), `notificationPreferences`, `invitationPreferences` (owner requests and outcomes), `profile` (as shown, every `handles` they had, `knownToApps`, and whom the caller `follows` and `blocks`; of followers only the number), `memberships` (each workspace with the caller's `role` and `joinedAt`), `settings` (`{app, name, value, updatedAt}`, without `app` for those of every app), `connections` (unexpired grants with permissions and dates only), `invitationsReceived` (accepted by the caller or still unaccepted and addressed to the caller's verified email) and `invitationsSent`, `inviteLinksCreated` (without their addresses) and `emailDomainsAdded`, `agentsCreated`, `usageRecords` (the caller's own, in every workspace), `reports` (sent by the caller), `contentDecisions` (about the caller's own content), `appeals` (written by the caller) and `activity` (the activity entries where the caller is the actor or the target). Limited to 5 in 10 minutes per account. |
| `GET /api/workspaces` | signed in | The caller's workspaces, Personal first, then by name. |
| `POST /api/workspaces` `{name, slug?}` | signed in | `201` the new Team; the caller is its Owner. `slug` is its handle; without one it is made of the name. `409 too-many-free-teams` for someone who owns as many Teams on Free as the catalog allows (`TeamsPerOwner`); `429 too-many-teams` after 10 new Teams in 30 days, deleted ones included; `409 too-many-workspaces` for someone in 50. |
| `GET /api/workspaces/{workspace}` | member | The workspace with the caller's `role` and `permissions` (`canRename`, `canManageMembers`: members, invitations and invite links; `canDelete`, `canTransferOwnership`, `canLeave`, `canManageEmailDomains`), `memberCount` (people) and `agentCount` (the products' agents). |
| `PATCH /api/workspaces/{workspace}` `{name}` | Owner, Admin | The updated workspace. Its handle changes on its [profile](#profiles). |
| `DELETE /api/workspaces/{workspace}` | Owner, [recent sign-in](#recent-sign-in) | `204`. Teams only (soft delete). With billing, the team's open Stripe Checkout Sessions (plan and credit packs) are expired first, under its billing lock; `409 checkout-completed` when one was paid meanwhile. |
| `POST /api/workspaces/{workspace}/leave` | member | `204`. Not the last Owner; not a Personal workspace. |
| `POST /api/workspaces/{workspace}/transfer-ownership` `{accountId}` | Owner, [recent sign-in](#recent-sign-in) | The target becomes Owner, the caller Admin. `409 too-many-free-teams` when the target can't own another Team on Free; the same for `PATCH .../members/{accountId}` and an accepted invitation that make an Owner. |
| `GET /api/workspaces/{workspace}/members` | member | Members (people) with `role`, `billable`, `joinedAt`, `isYou`, and `lastActiveAt`: the later of their last sign-in in any product (from Keycloak's LOGIN and REGISTER events) and their last account-center request; only Owners and Admins get it, `null` for everyone else. |
| `GET /api/workspaces/{workspace}/agents` | member | The products' agents in the Team: `id`, `product`, `productName`, `name`, `role` (`member` or `viewer`), `billable`, `createdByName` and `createdByEmail` (the person who added it, both empty once they aren't a member of the Team; their identity provider subject is never shown), `createdAt`; Members first, then by name. Only the products add agents (the workspace service API). |
| `PATCH /api/workspaces/{workspace}/agents/{agentId}` `{role?, name?}` | Owner, Admin | The agent, as in the list. `role` is `member` or `viewer` (else `400 invalid-role`); at least one field (else `400 validation`). Raising a Viewer to Member needs the agent's product to include `agent_members` (`402 feature-not-included`) and a free seat (`409 seat-limit`); lowering to Viewer and renaming always work, also after a downgrade. |
| `DELETE /api/workspaces/{workspace}/agents/{agentId}` | Owner, Admin | `204`, also when the agent is already gone. The product stops the agent's access when it next reads the Team (every few minutes). |
| `PATCH /api/workspaces/{workspace}/members/{accountId}` `{role}` | Owner, Admin | Admins can't change Owners or make Owners; the last Owner can't be demoted. Making an Owner needs a [recent sign-in](#recent-sign-in). |
| `DELETE /api/workspaces/{workspace}/members/{accountId}` | Owner, Admin | `204`. Admins can't remove Owners. Removing yourself is leaving. |
| `GET /api/workspaces/{workspace}/invitations?all=true` | Owner, Admin | Pending invitations (all of them with `all=true`, the newest 200), each `{id, email, role, status, invitedBy, createdAt, expiresAt, lastSentAt}`. |
| `POST /api/workspaces/{workspace}/invitations` `{email, role}` | Owner, Admin | `201 {invitation, acceptUrl, emailSent}`. Only Owners invite Owners, with a [recent sign-in](#recent-sign-in). Returns `409 invitation-exists` if a pending invitation exists for the address, including when two requests race. Needs a verified email of the caller (`403 email-not-verified`): the invitation names it. `emailSent` is `false` when the email failed or the address turned invitations off: share the link by hand. `429 too-many-invitations` when the address got five today, or the caller sent 50 in 24 hours, from the apps too. Sending one again counts as well. |
| `DELETE /api/workspaces/{workspace}/invitations/{id}` | Owner, Admin | `204` (revoke). Only Owners may revoke an Owner invitation (`403 owner-only`). |
| `POST /api/workspaces/{workspace}/invitations/{id}/resend` | Owner, Admin | `200 {invitation, acceptUrl, emailSent}`: a pending or expired invitation sent again with a new link (the old one stops working) and a new 7-day expiry; `lastSentAt` records when. The rules of inviting apply (only Owners resend an Owner invitation, room in the workspace, not a member yet); `409 invitation-exists` when the address has another pending invitation, `invitation-accepted` or `invitation-revoked` for those. |
| `POST /api/invitations/preview` `{token}` | anyone | Workspace name, role, inviter, masked email (`emailHint`), `status`, `expiresAt`. |
| `POST /api/invitations/accept` `{token}` | signed in | The workspace. Needs the token **and** a verified email (`email_verified`) equal to the invited one, ignoring case. An email longer than 254 characters is stored truncated and counts as unverified. Accepting again returns the workspace. |
| `GET /api/workspaces/{workspace}/invite-links?all=true` | Owner, Admin | The Team's invite links, newest first (the newest 100), each `{id, role, status, createdBy, createdAt, expiresAt, maxUses, useCount, lastUsedAt, renewedAt}`; `status` is `active`, `expired`, `usedUp` or `revoked` (revoked ones only with `all=true`); `useCount` counts since the link was created or last renewed. |
| `POST /api/workspaces/{workspace}/invite-links` `{role?, expiresInDays?, maxUses?}` | Owner, Admin | `201 {link, url}`: a link for `member` (default) or `viewer` (`400 invalid-role` otherwise), valid for `expiresInDays` (1 to 30, default 7; else `400 invalid-expiry`) and `maxUses` people (1 to 400, default 50; else `400 invalid-max-uses`). `url` (`{App:PublicUrl}/join/{token}`) is shown only now. `409 invite-link-limit` past 20 active links. |
| `POST /api/workspaces/{workspace}/invite-links/{id}/renew` `{expiresInDays?, maxUses?}` | Owner, Admin | `200 {link, url}`: a new address (the old one stops working), expiry and use count, with the same defaults and limits. `409 invite-link-revoked` for a revoked link. |
| `DELETE /api/workspaces/{workspace}/invite-links/{id}` | Owner, Admin | `204`: revoked for good. `409 invite-link-revoked` when it already was. |
| `POST /api/invite-links/preview` `{token}` | anyone | `{workspaceName, role, createdBy, memberCount, status, expiresAt}`; `404 invite-link-not-found` for an unknown token or a deleted Team. |
| `POST /api/invite-links/join` `{token}` | signed in | The workspace, joined with the link's role. Needs a verified email (`403 email-not-verified`) and an active link (`409 invite-link-revoked`, `invite-link-expired`, `invite-link-used-up`); the Team's limits apply. Joining a Team you're already in returns it and uses nothing. |
| `GET /api/workspaces/{workspace}/email-domains` | Owner, Admin | The Team's allowed email domains, `{domain, addedBy, createdAt}` by domain. |
| `POST /api/workspaces/{workspace}/email-domains` `{domain}` | Owner | `201 {domain, addedBy, createdAt}`. The domain is stored in lower case without `@` (`400 invalid-domain` for anything but an ASCII domain name; internationalized ones in their `xn--` form). `400 public-email-domain` for a public provider, `403 domain-not-verified` unless the Owner's own verified email is on it, `409 email-domain-exists`, `409 email-domain-limit` past 10. |
| `DELETE /api/workspaces/{workspace}/email-domains/{domain}` | Owner | `204`; `404 email-domain-not-found`. Members who joined by it stay. |
| `GET /api/joinable-teams` | signed in | "Teams you can join": the Teams that allow the domain of the caller's verified email and that the caller isn't in, `{id, slug, name, memberCount, domain}` by name (at most 50). Empty without a verified email. |
| `POST /api/joinable-teams/{workspace}/join` | signed in | The workspace (by ID or slug), joined as a Member. A Team the caller can't join this way (no verified email on one of its domains) is `404 workspace-not-found`; the Team's limits apply; joining again returns it. |
| `GET /api/workspaces/{workspace}/usage` | member | This period's pool, its totals (`totalUsd`, `byProduct`, `byMember`, `byMeter`, `daily`, as in `usage/breakdown`), and its 25 most recent records (`recent`). Owners and Admins see everyone's usage (`scope: workspace`); others only their own (`scope: self`). The pool is always the whole workspace's: `includedUsd` (this period's grant: the plan's amount at the period start, plus increases prorated, nothing while a renewal is unpaid), `includedUsedUsd`, `creditUsd` (negative after a refunded credit pack was spent), `reservedUsd`, `availableUsd` (including on-demand headroom), `onDemandUsd` (usage past the pool), `onDemandBilledUsd` (the billed part), `spendLimitUsd` (null when on-demand usage is off), `unlimited` (included usage never runs out, so ignore the remaining balance for that allowance) and `membersOwn` (a Team without a plan: past its credit, members use their own included usage, recorded in their Personal workspaces). Owners and Admins are emailed when usage passes 50%, 80% or 100% of the included usage or of the spend limit, as each chose (`/api/account/notifications`; 80% and 100% by default; saas-design.md 12.5, "Usage alerts"). `periods`: the starts of the periods that can be broken down and exported, newest first (this one and up to 23 earlier ones with usage the caller can see). |
| `GET /api/workspaces/{workspace}/usage/breakdown?period=` | member | A period's usage: this period, or the one starting at `period` (a value from `periods`). Owners and Admins get everyone's usage (`scope: workspace`), others their own (`scope: self`). `totalUsd`; `byProduct` and `byMember` (by cost); `byMeter` (`product`, `productName`, `meter`, the catalog's `unit` and `description`, the summed `quantity`, `records` (how many charges) and `usd`); `daily`: the UTC days with usage, oldest first (`day` as `yyyy-mm-dd`, `usd`, and `byProduct` with each product's part). `periodEnd` bounds the period's days: this period's end; for an earlier one, its end by the current billing schedule (a month after its start if the schedule no longer starts a period there), never past this period's start and always after its last day with usage. Read from daily rollups written with every usage record, so it costs the same however busy the workspace is. |
| `GET /api/workspaces/{workspace}/usage/export?period=` | member | The usage records of a period as CSV (`text/csv`, RFC 4180, CRLF line ends; `Content-Disposition` names it `usage-<slug or personal>-<period start>.csv`): this period, or the one starting at `period` (a value from `periods`). Owners and Admins get everyone's records, others their own. Columns: `id`, `created_at`, `product`, `meter`, `quantity`, `amount_usd` and its parts `included_usd`, `credit_usd`, `on_demand_usd`, `on_demand_billed_usd`, `member_id`, `member_name`, `member_email`, `reservation_id`. A text field starting with `=`, `+`, `-` or `@` gets a leading apostrophe so spreadsheets don't read it as a formula. Limited like writes (60 a minute per account). |
| `GET /api/workspaces/{workspace}/entitlements` | member | Every catalog product with `included`, `tier`, `features`, `limits`; `members` and `seats` (count and limit; agents count: every agent as a member, a Member agent as a seat); `includedUsageUsd`. With billing they follow the subscription (see "Billing"). |
| `POST /api/workspaces/{workspace}/dev/credit` `{amountUsd, reason?}` | Owner | Only mapped with `App:Environment=Development`. Adds credit without payment. |

Agents in the account center: Owners and Admins of a Team change any product's agent (the agent's product decides
the feature gate) with the same rules, retries and counting as the workspace service API (below), and agent changes
here don't touch the `workspaces` claim either. Members and Viewers get `403 role-not-allowed` (the workspace service
API's code, where the members endpoints say `insufficient-role`), a Personal workspace `409 team-only`, an unknown
agent `404 agent-not-found` on `PATCH`, and people outside the Team `404 workspace-not-found`.

The `/account` page shows the deletion preview and requests another sign-in when `recentSignInRequired`
is true. The person types the preview's `confirmation` before deleting the account. The account stays as
a tombstone (its subject is never provisioned again), the Keycloak user is deleted right after (retried until
Keycloak confirms), and the products erase their data from the account-deletion feed (below). Keycloak's own
account-console deletion stays disabled.

Invitations: the token is 32 random bytes (only its SHA-256 is stored), valid for `Invitations:Lifetime` (7 days by default).
Inviting is refused when the workspace is already at its member or seat limit, but pending invitations don't use a
place; accepting fails with `409 member-limit` (or `seat-limit`) when the workspace has filled up meanwhile. Agents
take places like people (a Member agent a seat), and the account center says so when they hold some of the places.
Both refusals carry `links.manageWorkspace`. On a
`seat-limit` refusal the account center offers Owners and Admins "Add a seat (prorated $X)": a plan change to one
more seat, then the invitation. Changing the email, role or Team invalidates that offer. Send the invitation
again to request a new price. Invite links and allowed email domains add people within the same limits
(saas-design.md 12.4, "Joining a Team"). Ended invitations and invite links (accepted, revoked, expired or used up)
are deleted 90 days after they ended; deleting a Team revokes its pending invitations and links and drops its allowed
domains.

### Recent sign-in

What can't be undone, or gives a Team, money or power away, needs a sign-in within the last 15 minutes: the token's `auth_time`.
Otherwise the answer is `403 sign-in-needed`. Send the person to the sign-in page with `prompt=login`, then ask again.
Deleting an account has its own code for it, `recent-sign-in-required`.

### Profiles

`{id}` is a profile: a person's Personal workspace, a Team or an agent (saas-design.md 12.19). Its workspace's Owners and Admins
edit it. Other members get `403 insufficient-role`, everyone else `404 profile-not-found`.

| Method and path | Who | Result |
|---|---|---|
| `GET /api/profiles/{id}` | Owner, Admin | `{id, kind, teamId, handle, oldHandles, handleFixedUntil, name, bio, links, picture, hidden, followers, following, blocked}`. `kind` is `person`, `team` or `agent`; `handle` is null until one is chosen; `oldHandles` lead here; `picture` is the JPEG in base64; the last three are numbers. |
| `PUT /api/profiles/{id}` `{name, bio, links}` | Owner, Admin | The profile. `name` (one line, 80 characters) is only a person's: a Team's and an agent's are changed where they are used. `bio` has up to 500 characters of plain text, `links` up to 4 addresses that start with `https://`. What is left out is removed. |
| `PUT /api/profiles/{id}/handle` `{handle}` | Owner, Admin | The profile. The one before leads here from then on. `handleFixedUntil` says when it can change again: 30 days after a change, except the first. |
| `PUT /api/profiles/{id}/picture` `{data}`, `DELETE` | Owner, Admin | The profile. `data` is a JPEG of 256 by 256 pixels and at most 60 KB in base64; the page makes it from any picture. |
| `GET /api/profiles/{id}/followers`, `/following`, `/blocked` `?cursor=&limit=` | Owner, Admin | A list, newest first. Each `{id, kind, handle, name, since}`. |
| `DELETE /api/profiles/{id}/following/{target}`, `/blocked/{target}` | Owner, Admin | `204`: ends a follow or a block, in every app. |
| `GET /api/handles/{handle}?profileId=` | signed in | `{available, reason}` for the form. `profileId` is a profile you manage. Omit it for a new Team. |
| `GET /api/moderation/profiles/{id}` | moderators | The profile, as above. |
| `POST /api/moderation/profiles/{id}/clear` `{parts, handles, reason}` | moderators | The profile without those `parts` (`name`, `picture`, `bio`, `links`) and `handles` (names, the current one or `oldHandles`): at least one of either. The Owners and Admins get an email with the reason. A handle that is taken back leads nowhere and stays taken. `403 own-content` for the moderator's own or their Team's. |

### Reports and decisions

In [Support freeze or retirement](administration.md#retire-local-moderation-and-bug-reports),
all `/api/moderation` and `/api/decisions` routes below are absent. `GET /api/config` returns
`settings.supportOrigin` for the member portal. Existing decision links open Account with that portal link.

When `Administration:ManageIdentity` is enabled, Accounts omits `/api/moderation/profiles/*`. Existing
profile cases use `identityDelegated: true` and a direct decision returns `403 administration-denied`.
Use the [private Administration provider](administration.md#exceptional-identity-decisions) to review changes.

Moderators are the people in `Operator:Subjects`; others get `403 operator-required`. Texts and pictures of a case come
from people: show them as text and images only.

| Method and path | Who | Result |
|---|---|---|
| `GET /api/moderation/cases?closed=&cursor=&limit=` | moderators | A list: the cases that wait (`open`, `appealed`), the urgent ones and then the longest waiting first, or with `closed=true` the decided ones, newest first. Each `{id, product, kind, summary, state, hidden, urgent, reports, openedAt, closedAt, author: {workspaceId, name, kind, slug}}`. `product` is `accounts` for a `profile`. `urgent`: someone called it unsafe, illegal or malware, or reports hid it. |
| `GET /api/moderation/cases/{id}` | moderators | The case with the copy (`version`, `url`, `title`, `text`, `context`, `images` as `{type, data}` in base64), `own` and `canDecide` (false for their own while another moderator could), `authorHidden`, `reports` (`{id, reporterName, product, category, reason, createdAt, waiting}`), `decisions` (`{id, hidden, reason, moderator, decidedAt, appeal: {name, text, createdAt}}`, `moderator` null when several reports hid it) and up to 20 `otherCases` of the author. |
| `PUT /api/moderation/cases/{id}` `{version, hidden, reason}` | moderators | Decides, closes the case and returns it. The answer to an appeal is the same call. `version` is the one the moderator looked at: `409 case-changed` when a newer one was reported since. `409 already-decided` when it changes nothing. `403 own-content` for the moderator's own content or their Team's, while another moderator could decide. |
| `PUT /api/moderation/profiles/{workspaceId}` `{hidden, reason}` | moderators | The same decision about a person or a Team as a whole, reported or not: suspends them in every app, or ends it. `409 operator-account` for an operator's own. |
| `GET /api/decisions?cursor=&limit=` | signed in | A list, newest first: the decisions about what the caller published, and about the Teams where they are an Owner or Admin. Each `{id, product, kind, url, summary, team, hidden, reason, automatic, decidedAt, appealUntil, appealText, appealedAt}`. `automatic` is true, without a `reason`, when several reports hid it. `appealUntil` is set while the caller can appeal. |
| `POST /api/decisions/{id}/appeal` `{text}` | the same people | `204`. Up to 2,000 characters. `409 appeal-closed` once `appealUntil` is null. |

### Activity

`GET /api/workspaces/{workspace}/activity?cursor=&limit=` (Owners and Admins; others in the workspace get `403
insufficient-role`): the workspace's activity log, a list, newest first. Entries are recorded in the same transaction as
the change and kept for a year. Each is `{id, at, action, actor, actorProduct, target, subject,
product, from, to}`: `actor` and `target` are `{accountId, name, email}` as the person is now (a deleted account is
"Deleted account" without email), `actorProduct` the product that made the change through the workspace service API
(with or without a person), `subject` what the change was about when it isn't a person (an invited address, an
agent's name), `product` an agent's product, `from` and `to` the values before and after (roles in lower case, names,
plans as their label with seats when more than one, on-demand usage as `off` or `on, up to $X`).

| `action` | Recorded when |
|---|---|
| `workspace.created`, `workspace.renamed`, `workspace.slug_changed` | the Team is created, renamed or given a new handle |
| `member.joined`, `member.role_changed`, `member.removed`, `member.left`, `ownership.transferred` | membership changes (`member.joined`: by invitation; `member.left` also when an account is deleted) |
| `member.joined_by_link`, `member.joined_by_domain` | someone joins with an invite link, or as a Member by an allowed email domain (`subject` is the domain); `to` is the role |
| `invitation.sent`, `invitation.resent`, `invitation.revoked` | an Owner or Admin invites, resends or revokes (`subject` is the address, `to` the role) |
| `invite_link.created`, `invite_link.renewed`, `invite_link.revoked` | an Owner or Admin creates, renews or revokes an invite link (`to` is its role) |
| `email_domain.added`, `email_domain.removed` | an Owner allows an email domain or stops allowing it (`subject` is the domain) |
| `agent.added`, `agent.renamed`, `agent.role_changed`, `agent.removed` | a product's agent is added, renamed, given a role or removed, in the product or the account center |
| `billing.plan_changed`, `billing.change_scheduled`, `billing.change_dropped`, `billing.cancelled`, `billing.resumed`, `billing.on_demand_changed` | someone changes the plan in the account center: an increase now, a decrease at renewal, dropping a scheduled decrease, cancelling or resuming at the period end, on-demand usage and its spend limit |

New codes may be added; clients show unknown ones generically.

Some entries also email the people they concern (saas-design.md 12.17): `member.role_changed` to Owner or Admin
(the member), `ownership.transferred` (both people), `member.removed` (the person removed; not `member.left`). An
accepted invitation emails the person who sent it.

### Account center entry points (saas-design.md 12.6)

Apps can link to `/`, `/plans`, `/billing`, `/usage`, `/members` or `/teams/new` with
`?product={key}&workspace={ws_… id or slug}&return={url}`.

- With `workspace`, the page opens in that workspace (`/w/{slug}/{page}`). Without it, the account center opens
  the last workspace used by this signed-in account in this browser, or the Personal one. A picker appears if the
  requested workspace is unavailable to the account.
- `product` and `return` are kept on the way into `/w/{workspace}/...` and across its pages. The account center
  shows "Back to {Product}" (and after creating a team or accepting an invitation), but only when `return`'s origin
  is in `App:ReturnUrlOrigins`.
- `/w/{ref}/{overview|members|plans|billing|usage|settings}` can also be linked directly (`ref` is the ID or the slug;
  apps should use the ID, which never changes).
- Team Owners and Admins can open `/w/{ref}/settings/activity` from the workspace's settings.
- `/settings` has what the person chose for every app (saas-design.md 12.20).
- `/account` opens the signed-in person's name and email, sign-in options, data export and account deletion, independent of
  the selected workspace. `/profile` is what everyone sees of them, and `/account/connections` the assistants they connected.
- `/marketplace` lists what the person bought from creators, and `/marketplace/selling` is a seller's page
  (`?view=sales|payouts|account|tax|application`). `/marketplace?view=…` leads there too. With `resource` or `offer`,
  `/marketplace` offers that one thing and nothing else ([creator listings](creator-listings.md)).
- `/welcome?product=&return=` is where a person chooses their handle. An app sends someone there who wants to publish, follow
  or comment and has none yet. "Continue" leads back to `return`, if its origin is allowed. With a handle, the page only
  says which one it is. Someone who opens the account center itself without a handle is sent there too, from every page
  but `/account`, `/email` and `/decisions`.
- `/profiles/{id}?product=&return=` is where a person edits their own profile, or one of a Team or agent they manage (`id` is
  the workspace or the agent). A person's opens as `/profile` and a Team's as `/w/{slug}/settings/profile`. It lists the
  followers, who is followed and who is blocked.
- `/email` is where a person chooses what every app and Accounts may email them about. Apps link to it with `?product=`
  instead of having email settings of their own. `/unsubscribe?token=&kind=` is an email's unsubscribe link and works
  without signing in.
- `/invitations/accept?token={token}` previews an email invitation. Accept with the account whose verified
  email matches the invitation. Opening a different token loads a new preview before acceptance.
- `/join/{token}` is an invite link's page (the address `POST .../invite-links` returns): it previews the Team, signs
  the person in and joins. "Teams you can join" is on the Personal workspace's overview and on `/teams/new`.
- `/checkout?product=<arxtic|ayrport|biostox|caxadia|chaox|xygnal|all-apps>&tier=<pro|team>&interval=<monthly|yearly>` (the sites'
  pricing pages, `return` is kept) confirms the workspace and opens Stripe Checkout. Pro uses the Personal workspace.
  Team defaults to the first owned team only when `workspace` is absent. An ID or slug preselects an owned team.
  If that team is unavailable the owner must choose one before seeing a total. Team seats range from the billable
  member count (minimum 1) to 10,000. Unknown combinations show the plans. A workspace that already has a subscription is sent to
  its Plans page (`?add=<product>`) to change it.
- Stripe sends people back to `/w/{workspace}/plans?checkout=success|cancelled` after a checkout for a plan, and to
  `/w/{workspace}/billing?credit=success|cancelled` after one for credit. On success the page waits for the plan or the credit.
  The server verifies payment with Stripe. Visiting the return URL alone grants neither a plan nor credit.

## Billing (`/api`)

With `Billing:Provider=none` the endpoints below answer `409 billing-disabled` (except `GET .../billing` and
`GET /api/billing/pricing`, which say `enabled: false`) and the webhook is 404. Who may do what (saas-design.md 12.4, decided
for CP2): **Owners** change billing; **Admins** add seats (never remove them), buy credit and set the on-demand spend
limit; **Members and Viewers** read the plan. Stripe errors are `502 billing-unavailable`; a declined payment is
`402 payment-failed`.

To change a plan, preview it first. Display the immediate estimate (`amountDueNow`) separately from
`proration` and the estimated renewal (`nextInvoice`). The total can include a new billing period,
discounts, tax and credits. Confirm with the same target and the returned `previewRevision` within ten
minutes. Accounts checks the subscription, pending plan and price again under the billing lock. On
`409 stale-preview` reload billing and ask the user to review a fresh quote. A missing or incomplete
immediate estimate returns `502 billing-unavailable`. The plan stays unchanged.

When the answer to a confirmation is lost, send it again: a change that is already in place is returned as
done, and Stripe charges a quote once. After a refusal such as `402 payment-failed` ask for a new preview,
because Stripe repeats its answer to the same quote.

| Method and path | Who | Result |
|---|---|---|
| `GET /api/billing/pricing` | signed in | `{enabled, currency, contactUrl, products, plans, creditPacks, catalogRevision}`: every catalog item with Stripe's `unitAmount` (major units, `"30.00"`), `perSeat`, `includedUsageUsd`, `available`. |
| `GET /api/workspaces/{workspace}/billing` | member | `enabled`, the `tier` this workspace can buy (`pro` or `team`), `permissions` (including `canViewInvoices` for Owners and Admins even after paid access ends), `subscription` (`status`, `entitled`, `plan`, period start and end, `cancelAtPeriodEnd`, `pastDue`, `graceEndsAt`, `pending` and `pendingEffectiveAt`, `retained` and `retainedUntil`, `ended` and `endedAt`), `onDemand`, `creditUsd`, `includedUsageUsd` (what the workspace includes each period, on Free too), `billableMembers`, and `duplicateSubscription` (`subscriptionId`, `detectedAt`, `status` `pending` or `cancelled`, `refunded`, `canceledAt`) while a second subscription is being refunded and cancelled automatically, and for 30 days after. A `plan` is `{label, tier, allApps, products, interval, seats, items, includedUsageUsd}`, the label written as in saas-design.md 12.2 ("Team · Chaox · Monthly"). `status` is Stripe's as last recorded. `ended` says the plan has ended and the workspace is on Free: it was set to cancel at its period end and that moment has come (`entitled` is false from then on, while `status` stays `active` (or `past_due`) until Stripe's `customer.subscription.deleted` arrives), or Stripe ended it (`canceled`, `incomplete_expired`); `endedAt` is when (the period end, or Stripe's `ended_at`), null while it runs. An ended subscription can't be resumed or changed; a new checkout subscribes again. |
| `GET .../billing/invoices` | Owner, Admin | `{invoices}`: the workspace's latest 24 invoices from Stripe, newest first, drafts left out. Each is `{id, number, status, total, amountDue, amountPaid, currency, created, hostedUrl, pdfUrl}` (amounts in major units, `"30.00"`; `status` is Stripe's: `open`, `paid`, `uncollectible`, `void`); the links are Stripe's invoice page and PDF, null unless https. `customer` is who they are for, `{name, email}` (the Stripe customer's billing name and email). Empty, with `customer` null, before the first checkout. |
| `GET .../billing/upcoming-invoice` | Owner, Admin | `{exists, amountDue, currency, nextPaymentAt, lines}` from Stripe's invoice preview; `exists: false` without a subscription or when it ends at the period end. |
| `POST .../billing/checkout` `{lookupKey, catalogRevision, seats?}` | Owner | Send the exact offer and revision displayed by pricing. An activated catalog requires the current revision even for older `{product, tier, interval}` clients. On `409 stale-catalog`, reload and obtain confirmation again. Success returns `{url}` of a Stripe Checkout Session (subscription mode, `client_reference_id` = the workspace ID). Pro only on Personal workspaces, Team only on teams (`400 wrong-workspace-kind`), Enterprise is `400 contact-sales`, seats below the billable members `400 seats-below-members`, an existing subscription `409 subscription-exists`, one that ended at its period end but that Stripe hasn't closed yet `409 subscription-ending` (the old subscription is read from Stripe first, so a late deletion event doesn't block it). The customer is created on first use (metadata `workspace_id`). The session expires after 31 minutes; while it is open the same request returns it again. Every replacement requires provider confirmation of expiry even after the local timer elapses (`409 checkout-completed` when it was paid meanwhile). |
| `POST .../billing/changes/preview` `{products, interval, seats?}` | Owner; Admin for up to 25 more seats, 100 in all | `{when, target, amountDueNow, proration, nextInvoice, currency, effectiveAt, previewRevision}`. Timing is `now`, `renewal` or `none`. |
| `POST .../billing/changes` `{products, interval, seats?, previewRevision}` | Owner; Admin for up to 25 more seats, 100 in all | The billing state. `products` is the target plan: product keys, or `["all-apps"]`. Increases (a product, All Apps, Monthly to Yearly, more seats) are prorated and invoiced at once (`always_invoice`), and their included usage is granted prorated; a declined card is `402 payment-failed` and a card that needs 3D Secure `402 payment-authentication-required`, and nothing changes. Decreases (removing a product, leaving All Apps, Yearly to Monthly, fewer seats) are stored and applied at the period end they were requested for; products, features and included usage keep the higher values until then, seats don't. A request that does both is `400 mixed-change`; an increase while a decrease waits is `409 pending-change`; seats below the billable members `409 seats-below-members`; a subscription that isn't active `409 subscription-not-active`, is ending `409 subscription-canceling` or has ended (`ended`) `409 subscription-ended`; an active subscription whose current period isn't paid yet (the hour after renewal while Stripe's invoice is a draft) `409 period-unpaid`, also for the preview. Requesting the current plan drops a pending change. |
| `DELETE .../billing/changes/pending` | Owner | Drops the change waiting for renewal. |
| `POST .../billing/cancel`, `POST .../billing/resume` | Owner | Cancel at the period end, or keep the subscription. Once the period end of a cancellation has passed, both are `409 subscription-ended` (Stripe can't resume it; a new checkout subscribes again), and after Stripe's deletion event `409 no-subscription`. |
| `POST .../billing/portal` | Owner | `{url}` of Stripe's customer portal: invoices, payment methods and billing details only. `409 no-customer` before the first checkout. |
| `POST .../billing/credit` `{pack}` | Owner, Admin | `{url}` of a Checkout Session (payment mode) for a credit pack. On every plan, Free too. The credit is added when Stripe reports the payment (refunded instead when the workspace was deleted meanwhile). |
| `PUT .../billing/on-demand` `{enabled, spendLimitUsd}` | Owner, Admin | Turns on-demand usage on or off and sets the spend limit per period (0 to 100,000 USD). Needs a paid plan (`409 plan-required`). Turning it on attaches the metered price to the subscription. |

Deleting a team with a subscription that isn't ending is `409 subscription-active`.

### `POST /api/stripe/webhook`

Public (routed with `/api`), for Stripe only. The raw body is verified against `Stripe-Signature` with
`Stripe:WebhookSecret` (timestamps within 5 minutes; otherwise `400 invalid-signature`). Each event ID is handled
once (`ProcessedStripeEvents`, kept 30 days); redeliveries answer `200 {"received": true, "outcome": "duplicate"}`. Objects are
always read again from Stripe, under a row lock per workspace, so the order of events doesn't matter. The workspace is
the one whose stored customer or subscription matches; the metadata is only a fallback, and a subscription whose
customer isn't the workspace's stored customer is ignored and logged. Handled:

| Event | Effect |
|---|---|
| `checkout.session.completed`, `checkout.session.async_payment_succeeded` | Subscription mode: the subscription is recorded for `client_reference_id`. Payment mode: once `payment_status` is `paid`, the pack's credit is added (once per session); for a deleted workspace the payment is refunded in full instead (outcome `refunded-deleted-workspace`). |
| `customer.subscription.created`, `.updated`, `.deleted` | The subscription is read and recorded: items, seats, status, period, cancel at period end. A second live subscription for a workspace is recorded, its latest payment refunded, then it is cancelled (outcome `duplicate-cancelled`, logged as an error); if Stripe refuses a step, the outcome is `duplicate-pending` and the billing worker retries. For a deleted workspace, a live subscription other than its recorded one is refunded and cancelled the same way (`deleted-workspace-cancelled`, or `deleted-workspace-pending`), and its recorded one is set to end at its period end again if it would renew (`deleted-workspace-ending`). |
| `invoice.paid`, `invoice.payment_failed` | The invoice's subscription is read and recorded (past due starts the grace period; paid ends it). A paid first or renewal invoice (`billing_reason` `subscription_create` or `subscription_cycle`) also records how far the subscription is paid (its lines' latest service period end), which restores the period's included usage. So does an interval change that charges the period starting then in full (`subscription_update`), wherever it was made. Other prorations and manual invoices don't. |
| `customer.subscription.trial_will_end` | Logged. |
| `charge.refunded`, `refund.updated`, `refund.failed`, `charge.dispute.created`, `.updated`, `.funds_reinstated`, `.closed` | For a credit-pack payment, the credit is taken back in proportion to the amount refunded or disputed, once; the balance may go negative. A failed refund, a won dispute or a closed inquiry gives back what it took (`credit-restored`). An event that changes nothing is `nothing-to-reverse`. For a subscription payment, a full refund of the current period ends its plan, and what isn't clear is left to a person: outcome `refund-review`, or `dispute-review` for a dispute and `dispute-lost` when it is lost ([billing.md](billing.md#refunded-subscriptions)). Payments of deleted workspaces (`deleted-workspace`) and others are ignored. |

Other events, and subscriptions of workspaces this control plane doesn't have, are acknowledged (`200`) and logged.
A `5xx` makes Stripe retry. With the creator marketplace on, events about its own orders are stored for its worker
instead.

## Creator marketplace (`/api/marketplace`)

The [self-service extension](creator-marketplace.md) adds `creatorProgram` to the signed-in view, including current terms, policy and application status. See [creator listings](creator-listings.md) for product routes and the signed quote required at checkout. A creator listing also requires `termsVersion`, `adult: true` and `country: "US"` on checkout. Delegated review removes the local `/operator` routes below.

Mapped only with `Marketplace:Enabled=true` ([marketplace.md](marketplace.md)); `404` otherwise. Every call needs an
account-center token. Amounts are Stripe's minor units (1500 is $15.00). When Stripe is unreachable, or its answer
doesn't match the installation's records, the answer is `502 billing-unavailable`.

"Recent sign-in" is [the same as everywhere](#recent-sign-in).

| Method and path (after `/api/marketplace`) | Who | Result |
|---|---|---|
| `GET /` | signed in | The offers the person may buy; their `purchases` (the newest 50 payments), open `memberships` (one entry each, with its latest payment, and `ending` once it is cancelled) and `sales` (the newest 100 payments to them as a creator); whether they are a `creator`, the `countries` they may enroll from, `publishableKey`, `acceptOrders`, `refundDays` and `test` (no real money moves). |
| `POST /checkout` `{offer, revision, attempt}` | signed in | `{url}` of a Stripe Checkout Session. `attempt` is a UUID the caller keeps, so asking again returns the same order. `409 offer-changed`, `creator-unavailable`, `order-exists`, `sales-closed`, or `product-check-failed` when the product [can't deliver it](marketplace.md#check-product-delivery) or doesn't answer; `403 product-check-required` when the product didn't check access in the last 15 minutes, `invalid-seller` for one's own offer. |
| `POST /orders/{id}/cancel`, `POST /orders/{id}/refund-request` | the buyer | Ends a membership at its period end; asks the operator for a refund (`202`). For recurring payments pass the selected payment’s `?receipt=` from `purchases`. `409 refund-decided` once a creator's order got its answer: write under the order's help instead. |
| `POST /apply` | verified account, recent sign-in | With the extension enabled, submit `terms`, `termsUrl`, `policyRevision`, `adult`, `country`, `acceptsTerms`, `ownsRights`, `description` (10–1000 characters) and `revision` (initially 0). Returns `{submitted: true}` pending review. |
| `GET /purchases?after=` | buyer | What the person paid for, 50 payments at a time, newest first: sales, tips and each payment of a membership. `after` is the last `receipt` of the page before. A tip grants no license. A purchase includes the status, revision, target date and last answer of its question in `support`. Sellers see only an open or closed `support_notice` in their `sales`. |
| `GET /orders/{id}` | the buyer | The payments of one order, newest first. An order that isn't paid has one entry without amounts. `404` for anybody else's. |
| `GET /receipts/{receipt}` | the buyer | `{url}` of Stripe's receipt for one payment, by its `receipt` from `purchases`: what was bought, the tax, how it was paid and any refund. Stripe ends the link after 30 days, so ask for it each time and don't keep it. `404` for anybody else's. |
| `GET /statement` | signed in | The person's sales and tips as a creator by `month` (UTC), `kind`, `currency` and the `region` where sales tax was collected (`US-WA`, or null): `payments`, `net` (before tax), `tax`, `returned` and `share`. |
| `POST /orders/{id}/support` | buyer | Creator orders only. Send `{reason, message, revision}` with a single-line message of 10–500 characters. Use revision 0 and `purchase` or, for a sale, `delivery`. Use the current revision and `appeal` once after an answer. Returns 202 on acceptance, 404 for an ineligible order or 409 `support-changed` for a stale or duplicate request. Use the separate refund endpoint to request a refund. |
| `POST /enroll` `{country}` | an approved creator, recent sign-in | Creates the creator's Stripe account. `403 creator-approval-required` or `verification-required`, `409 enrollment-required`. |
| `POST /session`, `POST /dashboard`, `GET /payouts` | a creator, recent sign-in | `{clientSecret}` for Stripe's embedded pages (onboarding, account, payouts, tax forms), `{url}` of the Express dashboard, the latest payouts. `403 creator-required`. |
| `GET /operator` | an operator, recent sign-in | `{queue, orders, requests}`: what waits for a decision, recent orders and the audit log. A held payment has its amounts, `reason` and `revision` in `payment`. `403 operator-required` for others, here and below. |
| `POST /operator/payments/{charge}/release`, `.../refund` `{revision, reason}` | an operator, recent sign-in | `204`. Settles a held payment at its current amounts, or refunds what is left of it. `404 payment-not-held`; `409 payment-changed` (another `revision`), `payment-pending`, `transfer-unconfirmed`, `payment-refunded` or `refund-refused`. |
| `POST /operator/moves/{id}/check` | an operator, recent sign-in | `{found}`: looks an unconfirmed transfer up in Stripe and confirms it, or forgets it and holds its payment. `409 transfer-pending` in the five minutes after the last attempt. |
| `POST /operator/moves/{id}/confirm`, `POST /operator/orders/{id}/recover` `{providerId}` | an operator, recent sign-in | Links an existing Stripe transfer, reversal or Checkout Session after checking that it belongs. |
| `POST /operator/events/{id}/retry` | an operator, recent sign-in | `202`: processes a Stripe event again that was given up on. |

Products ask `POST /v1/commerce/access` `{accountSub, product, resource}` with their service token (cluster-internal):
`{granted}` says whether the person has paid access to the resource now. `GET /v1/commerce/offers?product=` answers
`{offers: [{resource, label, kind, amount, currency}]}`: what the product sells now, for the price next to it. `kind` is `sale`,
`monthly` or `yearly`, tips aren't in it, and prices are before tax. It names no person and doesn't open a checkout.

`POST /v1/commerce/purchases` `{accountSub, product}` answers `{resources: [...]}`: every resource of the product that `access` grants the person
now, for a list of what they bought. The latest purchase comes first, and there are at most 500. It doesn't open a checkout either.

`POST /v1/commerce/sales` `{accountSub, workspaceId, product, resource, days}` answers what a creator sold of one work and the tips
for it, for the product to show next to its statistics: `{sales: [{kind, currency, period, allTime}]}`, both `{count, returned, net,
share}`. `count` is payments and `returned` how many of them went back, wholly or in part. `net` is before tax and `share` what the
creator gets, both as in the statement above. `period` is the last `days` UTC days, 1 to 366 (30 without it). It never says who bought or
when. Another owner of the workspace gets an empty list, and somebody who isn't an owner `403 creator-required`.


## Service clients (`/v1`)

Each app calls the `/v1` APIs from its backend with a client-credentials token of its own service client. They are
cluster-internal and never routed publicly. One set of rules covers all of them:

- `aud` contains `accounts-api` and `typ` is `Bearer` (an access token), else `401`;
- the client is named after its app, `<app>-service` (`azp`). It may call every `/v1` API and always acts for that one
  app of the catalog. Any other client gets `403 unknown-client`;
- a request that names a `product` names its own: another one is `403 product-mismatch`, and none is
  `400 product-required` where it is required.

## Usage API (`/v1/usage`)

For [service clients](#service-clients-v1). Naming the product is optional.

### `POST /v1/usage/reservations`

Hold the estimated price before a metered action.

```json
{ "workspaceId": "ws_01jbx...", "product": "chaox", "accountSub": "4f1c0a6e-...",
  "meter": "cloud_cpu_seconds", "quantity": 120, "idempotencyKey": "run-8d2f" }
```

- `201 {"reservationId": "rsv_...", "expiresAt": "2026-10-31T23:15:00Z"}`.
- In a Team without a plan, whose included usage is nothing, the team's credit pays first. What it can't cover is held
  against the **member's own** included usage, in their Personal workspace, and the record is there too. Their credit and
  on-demand usage are never spent on a team. The app does nothing for it: it commits or releases the same reservation.
- `402` problem `usage-limit` when the pool can't cover the price:

  ```json
  { "type": "usage-limit", "title": "Usage limit reached", "status": 402,
    "detail": "Usage limit reached. Add credit or upgrade the workspace's plan to continue.", "code": "usage-limit",
    "links": { "usage": "https://account.example.com/w/ws_01jbx.../usage?product=chaox",
               "upgrade": "https://account.example.com/w/ws_01jbx.../plans?product=chaox" },
    "workspaceId": "ws_01jbx...", "product": "chaox", "requestedUsd": "0.006000", "availableUsd": "0.002000" }
  ```

- `meter` is the product's own meter name (`ai_tokens`, `cloud_cpu_seconds`); the control plane looks up the catalog
  key `{product}.{meter}`. An already-qualified name (`chaox.cloud_cpu_seconds`) is accepted when its prefix is
  `product`; another product's prefix is `400 meter-product-mismatch`. Records and the account center show the
  qualified key.
- `403 role-not-allowed` (Viewers can't use metered features), `403 not-a-member`, `403 product-not-included`,
  `404 workspace-not-found`, `400 unknown-meter`, `400 meter-product-mismatch`, `400 validation`,
  `400 charge-too-large`.
- Retrying with the same `idempotencyKey` (per product) returns the same reservation; the same key with a different
  workspace, account, meter or quantity is `409 idempotency-key-reused`. A matching replay can still resolve
  a deleted account's ID while the reservation is retained. New requests require a live member.
- The pool is the remaining included usage for the period plus credit, less what active reservations hold. A pool
  at or below zero refuses every reservation (402) until the next period or more credit, including after commits
  that went past their holds.

### `POST /v1/usage/reservations/{id}/commit`

`{"quantity": 95}` → `200 {"chargedUsd": "0.004750"}`. Charges the actual quantity and releases the hold. The
quantity isn't bounded by the reservation, because the usage happened; what the pool can't cover is booked as
on-demand usage and the pool then blocks new reservations. Payment order (saas-design.md 12.5): included usage, then credit, then on-demand usage; whatever isn't covered
is recorded as on-demand usage, because the usage already happened. Committing again with the same quantity is
`200` with the same `chargedUsd` (nothing is charged twice); a different quantity is `409 reservation-committed`; a
released reservation is `409 reservation-released`, so release only once nothing more can run. Retry transient failures with the
original reservation ID and quantity. An **expired** reservation can still be committed (it is charged without a hold).
Reservations that ended (committed, released or expired) are deleted 90 days later, so a commit or an idempotent
retry that late is `404 reservation-not-found`; their usage records are kept.
Reservations of another product are `404 reservation-not-found`.

### `POST /v1/usage/reservations/{id}/release`

`204`. Releases the hold without charge. Releasing again, or after expiry, is a no-op; a committed reservation is
`409 reservation-committed`. The initial hold lasts `Usage:ReservationLifetime` (15 minutes by default).
The expiry worker rechecks the deadline under lock so a successful extension keeps the hold active.

### `POST /v1/usage/reservations/{id}/extend`

`{"minutes": 10}` → `200 {"reservationId": "rsv_...", "expiresAt": "..."}`. Keeps an active reservation alive during
a long action (a cloud run): its expiry moves to now + `minutes` (1 to 15 per call), never earlier, so repeating a
call has the same effect. The reservation can't live longer than `Usage:ReservationMaxLifetime` (2 hours) from its
creation: an extension past that is `409 reservation-max-lifetime`. Committed, released and expired reservations are
`409 reservation-committed`, `reservation-released` and `reservation-expired`; a reservation past its expiry is
`reservation-expired` even before the sweep releases it (an expired one can still be committed). Same authentication and product check as commit; it takes the workspace's ledger lock. Apps call it
about every 10 minutes while the action runs.

Every charge is recorded against the workspace, product, member and meter.

## Workspace service API (`/v1/workspaces`, `/v1/accounts`)

A product-generic pull API: a product's backend reads the current state of its workspaces and of a person's
memberships, and manages its own agents. Products poll for workspace state (Caxadia every few minutes, and before
trusting stored state older than that; Arxtic, Biostox, Chaox and Xygnal read `POST /v1/workspaces/state` to learn which of
their Teams were deleted). It is for [service clients](#service-clients-v1), and every request names its `product`
(query or body).

A product only ever sees and changes its own agents: another product's agents are invisible to it (`agents` lists
only the caller's, and `agent-not-found` answers for the others), though every product's Member agents count in
`seats` and every agent in `members`.

### `WorkspaceState`

```json
{"workspaceId":"ws_01jbx...","slug":"acme","name":"Acme","kind":"team","deleted":false,"v":12,
 "tier":"team","features":["agent_members","long_form","paid_badge","team_publishing"],"limits":{},
 "paidThrough":"2026-12-25T00:00:00Z","validUntil":null,
 "agents":[{"agentId":"agt_01jbx...","agentRef":"6f9619ff-8b86-d011-b42d-00c04fc964ff","name":"Scout",
            "handle":"acme-scout","role":"member","createdAt":"2026-11-25T12:00:00Z"}],
 "seats":{"used":4,"max":5},"members":{"count":6,"max":null},"checkedAt":"2026-11-25T12:00:00Z"}
```

- `tier`, `features` and `limits` are exactly what the product's `workspaces` claim would carry now (unlimited limits
  left out; a Personal workspace has no `members` limit). `tier` is null if the workspace doesn't include the
  product (a product without a Free tier).
- `v` is the claim revision. Agent changes don't raise it.
- `paidThrough` is the end of the latest period the subscription paid for, or null.
- `validUntil` is the next moment these entitlements change on a schedule, or null when none is: the past-due grace
  period or retained items running out, a subscription set to cancel at its period end (so cancelling keeps
  everything until exactly then, and from then on the state is Free, before Stripe reports the subscription ended),
  or a pending decrease taking effect at renewal. Past it, treat the entitlements as
  Free until you read them again. Changes from Stripe events (a new plan, an ended subscription) have no
  `validUntil`; products see them at their next read.
- `seats.used` counts billable people (Owners, Admins, Members) and Member agents of every product; `seats.max` is
  the paid seats on the Team and Enterprise tiers, null otherwise. `members.count` counts people and agents;
  `members.max` is the members limit (null when unlimited; 1 for a Personal workspace).
- `agents` are the calling product's, oldest first. Roles are lower case.
- A deleted Team answers `deleted: true` with tier `free`, no features, limits or agents (deleting a Team removes its
  agents), `paidThrough` and `validUntil` null, and zero seats and members.
- Without billing (`Billing:Provider=none`), the base tier is Free. By default it uses Enterprise's product limits
  and features except `paid_badge`, with unlimited included usage. `Billing:FreeLimits=true` preserves the catalog's
  Free tier instead. See [catalog settings](configuration.md#catalog) and [operator grants](#who-may-use-the-installation).

### Endpoints

| Method and path | Body or query | Result |
|---|---|---|
| `GET /v1/workspaces/{workspaceId}?product=` | | `200 WorkspaceState`; `404 workspace-not-found` for an ID that was never created (a deleted Team is `200` with `deleted: true`) |
| `POST /v1/workspaces/state` | `{product, workspaceIds: [1..100]}` | `200 {workspaces: [WorkspaceState], missing: [ids]}`, in the order asked (duplicates once); IDs never created (or malformed) are in `missing`. No IDs, or more than 100, is `400 validation` |
| `GET /v1/accounts/{sub}/workspaces?product=` | | `200 {sub, workspaces: [...]}`: exactly the entries of that person's `workspaces` claim for the product (the same builder and serializer: shape, order, 50 at most, deleted Teams left out), each with `validUntil` added; `404 account-not-found` |
| `GET /v1/accounts/{sub}/settings?product=` | | `200 {settings: {<key>: <value>}}`: what the person chose for every app (`theme`, `language`, `singleKeys`) and in this one (saas-design.md 12.20). Empty for someone Accounts doesn't know |
| `PUT /v1/accounts/{sub}/settings/{key}` | `{product, value}` | `204`. `key` is up to 64 letters and digits with dots between its parts, `value` any JSON but `null`, up to 2,000 characters; `400 validation` otherwise, and for a shared key with a value it doesn't have. `404 account-not-found` |
| `POST /v1/workspaces/{workspaceId}/agents` | `{product, actorSub, agentRef, name, handle?, role}` | `201 {agent, seats, members}` (`Location` is the agent); the same `(workspace, product, agentRef)` again is `200` with the existing agent, unchanged (change it with `PATCH`) |
| `PATCH /v1/workspaces/{workspaceId}/agents/{agentId}` | `{product, actorSub, role?, name?, handle?}` (at least one) | `200 {agent, seats, members}` |
| `DELETE /v1/workspaces/{workspaceId}/agents/{agentId}?product=&actorSub=` | `actorSub` optional | `204`, also when the agent is already gone or the Team was deleted; `404 workspace-not-found` for an ID never created |

- `actorSub` is the person acting in the product (their token's `sub`). Creating and changing need a current Owner or
  Admin of the Team. Removing needs one when `actorSub` is given; without it the product removes its own agent on
  its own authority (reconciliation, moderation, the product's own lifecycle).
- `agentRef` is the product's own ID for the agent (Caxadia: the agent profile's GUID), 1 to 128 printable ASCII
  characters without spaces; unique per workspace and product. `name` is 1 to 100 characters (trimmed). `role` is
  `member` or `viewer` (any case). `handle` is the agent's handle, from the same set as people's and Teams'; it is needed only
  for what the agent does in public ([Profiles](#profiles-v1profiles-v1profile-changes-v1pictures)).
- Agents belong to Teams only. They have no identity provider user, email or account, so they never sign in to the
  account center, never own a Personal workspace and never control billing.
- **The feature gate.** Creating an agent (of either role) or raising a Viewer agent to Member needs the product's
  current entitlements to include `agent_members` (the platform's name for "this product's agent members"). Making
  an agent a Viewer, renaming it and removing it never need it, so a downgraded Team can still clean up.
- **Counting.** A Member agent takes a seat and a Viewer agent doesn't; every agent counts against the members
  limit. The account center's checkpoints count agents the same way (invitations, acceptance, role changes,
  ownership transfer, checkout and plan changes (`seats-below-members`), and the billing worker raising seats to the
  billable members at renewal).
- **Concurrency.** Each write checks and changes the counts under the workspace's concurrency token and retries from
  fresh state when another change won, so parallel creates never exceed the seats or the members limit, and parallel
  creates of one `agentRef` make one agent (the others answer `200` with it).
- Agents never appear in anyone's `workspaces` claim, and agent changes queue no claim sync.

Refusals are problem details like everywhere else.

| Status | `code` | When |
|---|---|---|
| 400 | `invalid-role` | `role` isn't `member` or `viewer` |
| 400 | `invalid-name`, `validation`, `product-required` | |
| 400, 409 | `invalid-handle`, `handle-reserved`, `handle-taken`, `handle-changed-recently` | The agent can't have the handle |
| 402 | `feature-not-included` | The product's plan lacks the feature; carries `feature` (`agent_members`), `product`, `workspaceId` and `links.upgrade` (the Team's Plans page) |
| 403 | `not-a-member` | `actorSub` isn't a current member (or has no account) |
| 403 | `role-not-allowed` | `actorSub` isn't an Owner or Admin |
| 403 | `unknown-client`, `product-mismatch` | Authentication, above |
| 404 | `workspace-not-found` | Never created; for agent writes also a deleted Team |
| 404 | `agent-not-found` | No such agent of this product in the workspace |
| 404 | `account-not-found` | `GET /v1/accounts/{sub}/workspaces`, `PUT /v1/accounts/{sub}/settings/{key}` |
| 409 | `seat-limit`, `member-limit` | The Team is full; carry `workspaceId` and `links.manageWorkspace` (its members page) |
| 409 | `team-only` | A Personal workspace |
| 409 | `too-many-settings` | The app already keeps 100 settings for the person |
| 503 | `busy` | Contention that outlasted the retries; retry after `Retry-After` |

## Entitlement API (`/v1/entitlements`)

Apps that publish content register a `servingFeature` in their [product descriptor](configuration.md#product-descriptors).
Ayrport registers `publish_games`. The service checks membership, publishing rights and limits against current
database state. Check on each request so revocations, removed members and deleted workspaces take effect immediately.
Every POST names the instance in `product`. The feed derives the instance from its [service client](#service-clients-v1).
The `resolve` call checks that the capability matches the registered serving feature. Its response only establishes
membership. Also check availability and the required role before permitting publication.

| Method and path | Body or query | Result |
|---|---|---|
| `POST /v1/entitlements/workspaces` | `{product, accountSub}` | `200 [{workspaceId, slug, name, kind, role, canPublish, paidThrough}]`: the person's workspaces (deleted Teams left out), Personal first, then by name; `[]` for a subject without an account |
| `POST /v1/entitlements/availability` | `{product, workspaceIds: [1..100]}` | `200 [{workspaceId, workspaceState, canServe, paidThrough, validUntil, permanent, limits, endedAt, grantSource, revision}]`: one entry per ID, in the order asked (duplicates once), with the ID as sent. No IDs or more than 100 is `400 validation`, as on `/v1/workspaces/state` |
| `POST /v1/entitlements/resolve` | `{product, workspaceId, accountSub, capability}` | `200 {workspaceId, role}`; `404 workspace-not-found` when the person isn't a member, or the workspace doesn't exist or was deleted. An unregistered or mismatched `capability` returns `400 validation` |
| `GET /v1/entitlements/events?after=&limit=` | `after` 0 or more (default 0), `limit` 1 to 100 (default 100) | `200 {events: [{id, workspaceId, product, kind, effectiveAt}], nextCursor}` |

```json
[{"workspaceId":"ws_01jbx...","workspaceState":"active","canServe":true,"paidThrough":"2026-12-25T00:00:00Z",
  "validUntil":"2026-12-25T00:00:00Z","permanent":false,
  "limits":{"games":2000,"published_games":2000,"upload_bytes_mb":256,"retained_bytes_mb":51200,"monthly_delivery_mb":51200,"members":1},
  "endedAt":null,"grantSource":"subscription","revision":14}]
```

- `workspaceState` is `active`, `suspended` (an operator's hold, or the whole product suspended), `deleted` or `unknown`
  (never created, or not a workspace ID). Only `deleted` means the workspace is gone: missing billing data never
  authorizes a cleanup. In the other three states `canServe` is false, there are no dates and `limits` is `{}`.
- `grantSource` says where the right comes from: `subscription`, `manual` (an operator's grant, or
  [`Operator:Unlimited`](configuration.md#your-installation)), `free` or `none`.
- `permanent` is true for a right without an end date (Free's, or a grant without a deadline). Any other right has an
  exclusive `validUntil`.
- `endedAt` is when the last right ended, null while one lasts or when there never was one. Ayrport counts how long it
  keeps games from it.

- `canServe` is true while the workspace has a live plan whose tier for the product grants its serving feature
  and a period that covers this instant: one a paid invoice covers, or the current period while Stripe holds its
  renewal invoice as a draft (about an hour after a renewal; the subscription is active and that period isn't paid
  yet). It turns false at exactly the covered period's end (exclusive), also when a webhook or the billing worker is
  late, and at once when a payment fails: unlike the other products' entitlements there is no past-due grace. A
  subscription set to cancel stops at its period end.
- Free publishes when its tier has the serving feature. Expect `canServe: true`, `permanent: true`, `grantSource: free`, no dates and
  Free's limits whenever no plan or grant covers the product, also while a renewal is late. When a paid plan or a grant ends, the feed still records the loss: the consumer takes
  the titles offline and the person publishes again within Free's limits.
- `canPublish` (`workspaces`) is `canServe` for an Owner, Admin or Member, and false for a Viewer.
- `paidThrough` is the end of the covered period while `canServe` (in the draft hour, the new period's end);
  otherwise the end of the latest period a paid invoice covers, kept after the plan ends, or null when the workspace
  never paid. `validUntil` is null unless `canServe`; then it is when that ends on its own: `paidThrough`, or earlier
  when publishing comes only from retained items that run out first. Ayrport serves until the earlier of the two.
- Past the period end with no word from Stripe yet (an active subscription that isn't set to cancel: the renewal may
  simply be late), `canServe` is false until the renewal arrives, but that isn't a loss (below).
- `limits` is always a map: the product's tier limits (the paid tier while `canServe`, Free otherwise; `null` is
  unlimited), and `{}` when the workspace doesn't include the product.
- A workspace whose right only ended keeps its `paidThrough`.
- `kind` (`personal`, `team`) and `role` (`owner`, `admin`, `member`, `viewer`) are lower case.

**The serving-loss feed.** Every event has `kind` `serving_lost` and the product of the calling client. One is
recorded when a workspace stops being able to serve:

- the covered period ends and nothing renews it: a subscription set to cancel, or a plan change that drops publishing
  at renewal, at its period end (recorded when the feed is read, so a late webhook or worker can't hide it), or a
  renewal Stripe reports as failed or ended after the period end, at that period end. A renewal that arrives, even with its invoice still a draft, is no loss; while it is
  only pending (an active subscription that isn't set to cancel), nothing is recorded however often the feed is read;
- the right ends early: a renewal whose payment fails in its draft hour, a plan change that drops publishing applied
  after Stripe already renewed (the billing worker was late; the rest of the period is credited), an immediate
  cancellation or suspension, at that moment;
- the workspace is deleted (a Team's deletion; an account's deletion when it deletes workspaces), at that moment.

`effectiveAt` is when serving ended. A later payment covers serving again but adds no event: the loss stands. IDs grow in commit order; `nextCursor` is the last ID returned, or `after` when there are none. Events
are kept, so a consumer may replay from any cursor; it should store the cursor only after applying the page.

## Email (`/v1/emails`, `/v1/digests/recipients`)

Accounts sends every email to a person, for every app. An app says what to tell whom, by `sub`, and never learns the
address. Accounts knows what the person wants (their Email page, `/email`), writes the email around the content, adds
the unsubscribe links, and sends it with retries. Any app's service client may call it
([Service clients](#service-clients-v1)).

### `POST /v1/emails`

```json
{
  "product": "arxtic",
  "accountSub": "5f0c...",
  "kind": "activity",
  "subject": "Bob replied to you",
  "intro": "Bob wrote:\nLooks good.",
  "items": [{ "title": "Launch plan", "text": "2 new comments", "url": "https://arxtic.example.com/w/acme/d/1" }],
  "action": { "label": "Open the document", "url": "https://arxtic.example.com/w/acme/d/1#c2" },
  "idempotencyKey": "comment-812"
}
```

- `kind` is `activity` (something concerns this person: a reply, a mention, a finished run; on by default) or `digest`
  (a summary they asked for; off by default).
- Everything is plain text. `subject` (150 characters), `items[].title` (200) and `action.label` (60) are one line;
  `intro` has up to 2,000 characters and `items[].text` 1,000, and may have line breaks. `intro`, `items` (at most 50)
  and `action` are optional.
- Links are absolute and open the calling app at its configured address (`App:ProductLinks:<app>:AppUrl`), else
  `400 invalid-link`.
- `idempotencyKey` (up to 200 characters) names this email in the app. The same key sends one email, for 30 days.

`202 {"status":"queued"}`, or `202 {"status":"skipped","reason":...}` when there is nothing to send: `turned-off`,
`no-verified-email` or `unknown-account`. Neither is an error, and neither should be tried again. What the person
chose is checked again when the email goes out.

### `POST /v1/emails/invitations`

Someone shares an item with an email address, which may have no account:

```json
{
  "product": "arxtic",
  "fromSub": "5f0c...",
  "address": "guest@example.com",
  "title": "Launch plan",
  "url": "https://arxtic.example.com/shared/1",
  "idempotencyKey": "share-77-1"
}
```

Accounts writes the email: who shares what in which app, the sender's verified address, a button to the `url`, that it opens
with this address, and a link that turns off every invitation to it, from Teams too. `title` (200 characters) is one line.
`url` and `idempotencyKey` are as above.

`202 {"status":"queued"}`, or `skipped` with `turned-off` (the address wants no invitations), `no-verified-email` or
`unknown-account` (both about the sender). It never says whether the address has an account. An address gets five
invitations a day from everyone together, and a person sends 50 in 24 hours, those to their Teams included, else
`429 too-many-invitations`. The app checks
that whoever opens the item has verified the address.

### `GET /v1/digests/recipients?product=&period=&after=&limit=`

Who wants a summary every `period` (`daily` or `weekly`): `{"recipients": ["<sub>", ...], "nextCursor": "..."}`, at most
`limit` (1 to 500, the default). Pass `nextCursor` as `after` until it is null. An app that has something new for one of them
sends it as a `digest` with a key per person and period, such as `digest-2026-12-21-<sub>`. The list is the same for
every app; skip the people the app doesn't know.

## Bug reports (`/v1/bug-reports`)

In Support freeze or retirement, both methods here and `POST /api/bug-reports` are absent,
and `GET /api/config` returns `bugReports: false`. Use the public Support portal or the app's
Support integration. The following mail behavior applies only before cutover.

What people write in "Report a bug" in an app goes to the installation's one address for it, `BugReports:Email`
(saas-design.md 12.17). `GET /v1/bug-reports` answers `{"open":true}` when there is one, and an app shows the item only then.

`POST /v1/bug-reports` queues the email and answers `202` without a body:

```json
{
  "reporter": "5f0c...",
  "text": "The list is empty after I add a paper.",
  "path": "/w/lab/papers",
  "version": "1.4.0",
  "browser": "Mozilla/5.0 ...",
  "window": "1280 × 800, 2x",
  "language": "de",
  "screenshot": "<base64>",
  "log": "2026-12-26T12:03:04.123Z error   GET /api/papers failed 500"
}
```

- `reporter` is the subject of the signed-in person. `text` has 4,000 characters at most.
- `path` is the page of the app, without its query. `version` is the app's.
- `screenshot` (a JPEG of up to 500 KB) and `log` (60,000 characters) are only there when the person included them. The rest
  may be left out too. The whole request is at most 1 MB.

Refusals: `400 validation`, `400 unknown-person`, `404 bug-reports-off` and `429 too-many-bug-reports`. When Accounts doesn't
answer, tell the person and keep what they wrote in the form.

## Reports (`/v1/reports`, `/v1/report-decisions`)

In [Support freeze or retirement](administration.md#retire-local-moderation-and-bug-reports),
only authenticated `profile` and `agent` submissions remain here. They require a stable nonzero UUID
in `requestId` and go directly to the dedicated Support queue after current membership checks. Other
kinds return 404. An unavailable Support service returns 503 with no local write. During freeze the
old visibility feed remains available. In retirement it contains only profile and agent events.
Each app reads ordinary content visibility from its Support queue.

With local moderation, one queue takes the reports of every app (saas-design.md 12.18). An app sends each report with a copy of the item, and
reads what to hide and what to show again. It keeps no reports, moderators or appeals of its own. Any app's service
client may call both ([Service clients](#service-clients-v1)).

### `POST /v1/workspaces/independence`

A registered app service can check a reporter or reviewer's `subject` against one known
`ownerSubject` or `workspaceId`. The response contains only the boolean `independent`.
Unknown or deleted subjects or owners, missing workspaces and current members of the owner's
workspace return false. Unregistered service clients receive `403 unknown-client`.

### `POST /v1/reports`

```json
{
  "reporter": "5f0c...",
  "category": "harassment",
  "reason": "Third time today",
  "item": {
    "kind": "post",
    "id": "0193...",
    "version": "7",
    "author": { "sub": "81ab..." },
    "url": "https://caxadia.example.com/p/0193...",
    "title": null,
    "text": "...",
    "context": "The post this one replies to",
    "images": [{ "type": "image/webp", "data": "<base64>" }]
  }
}
```

- `reporter` is the subject of the signed-in person. Agents and API keys don't report.
- `category` is `spam`, `harassment`, `unsafe`, `illegal`, `copyright`, `impersonation`, `malware` or `other`. `reason`
  (1,000 characters) is required for `other`.
- `item.kind` is the app's own word (`[a-z-]`, 32 characters), such as `post`, `title` or `comment`. Two are the same in
  every app: `profile`, a person or a Team as a whole (`id` is the workspace, for a person their Personal one), and
  `agent` (`id` is `agt_...`).
- `item.id` and `item.version` (64 characters each) are the app's. The version changes whenever what the public sees
  changes; Accounts only compares it.
- `item.author` has the `sub` of a person or the `workspaceId` of a Team. What an agent posts belongs to its Team. A
  `profile` or an `agent` has no `author`.
- `item.url` opens the calling app at its configured address (`App:ProductLinks:<app>:AppUrl`).
- `item.title` (200 characters), `text` (10,000) and `context` (2,000) are what the reporter saw. The app cuts them.
- `item.images` has at most 4 pictures (WebP, JPEG or PNG, 300 KB each), so that a moderator can judge an item that is
  already hidden. The whole request is at most 2 MB.

`201 {"id":"rep_..."}`, or `200` with the ID of the report this person already has waiting on the item, unchanged.
Refusals: `400 validation`, `400 unknown-person` (no account or workspace for the reporter, the author or the agent),
`400 own-content` (the reporter is the author or in the author's Team) and `429 too-many-reports` (20 a day per person,
for all apps together). When Accounts doesn't answer, tell the person and keep what they wrote in the form.

### `GET /v1/report-decisions?after=<id>&limit=<1..100>`

```json
{"events":[
  {"id":41,"kind":"post","itemId":"0193...","hidden":true,"decidedAt":"2026-12-22T05:01:00Z"},
  {"id":42,"kind":"profile","itemId":"ws_...","sub":"81ab...","hidden":true,"decidedAt":"2026-12-22T05:02:00Z"}
],"nextCursor":42}
```

Profile decisions use the workspace ID as `itemId`. A legacy personal decision includes `sub`.
With `ProfileSupport:Enabled`, only exact product keys listed under `ProfileSupport:SubjectProducts`
receive that additional field. Agent events are scoped to the relevant product.

The decisions on the calling app's items and on every `profile` are read like the
[account-deletion feed](#account-deletion-feed-v1account-deletions): from a stored cursor, the whole page checked first,
applied, then the cursor stored. Read it every 30 seconds. Applying an event twice changes nothing. Skip an item that no
longer exists. Decisions about a deleted account or Team are gone from the list, so IDs have gaps.

- **Hidden**: nobody but the author sees the item, in any list, page, search, feed, API or assistant tool. The author
  sees that it is hidden, with a link to `/decisions` in the account center, and can't publish it again.
- **Not hidden**: the item is back as it was.
- A hidden **`profile`**: everything public by that person or Team is hidden and they can't publish. Their private work,
  their Teams and their plan stay as they are. Hiding a Team also hides what its agents posted, but not what its members
  posted as themselves.
- A hidden **`agent`**: its public work is hidden and it can't publish.

## Profiles (`/v1/profiles`, `/v1/profile-changes`, `/v1/pictures`)

One handle, profile, follow list and block list for every app (saas-design.md 12.19). An app keeps a copy of the people, Teams and
agents it knows and of what is between them, so its pages and filters work without a call. Any app's service client may call
these ([Service clients](#service-clients-v1)).

| Method and path | Result |
|---|---|
| `POST /v1/profiles` `{ids}` | `{profiles: [card]}`: "I know these", up to 100 IDs. Unknown and deleted ones are left out. From then on the app hears what changes about them |
| `GET /v1/profile-changes?after=<id>&limit=<1..100>` | What changed about those it knows, below |
| `GET /v1/pictures/{picture}` | The picture on a card: JPEG, 256 by 256 pixels, at most 60 KB. It never changes; a new picture has a new ID |
| `PUT`, `DELETE /v1/profiles/{id}/follows/{target}` | `204`: `{id}` follows `{target}`, or no longer. `{id}` is the person who is signed in to the app, or one of its own agents |
| `PUT`, `DELETE /v1/profiles/{id}/blocks/{target}` | `204`: the same for a block. Blocking ends follows both ways. A block on a Team is one on its agents too |

A card:

```json
{"id":"ws_...","kind":"person","sub":"81ab...","teamId":null,"handle":"ada","oldHandles":["ada-l"],
 "name":"Ada Lovelace","bio":"...","links":["https://ada.example"],"picture":"pic_...","hidden":false}
```

- `id` is the workspace, for a person their Personal one, or the agent. `kind` is `person` (with `sub`), `team` or `agent`
  (with `teamId`).
- Without a `handle`, nothing about them is public. `oldHandles` lead to them.
- `name` is the one a person chose to show, the Team's or the agent's. When it is null, the handle is the name.
- `hidden`: a moderator hid them. What they published is hidden with them, and they can't publish. A hidden Team's agents are
  hidden with it, without a card that says so.
- An agent that its Team removed keeps its card, so that what it published still has an author. Whether it may do anything is in
  the [workspace's state](#workspacestate).

The changes, read like the [account-deletion feed](#account-deletion-feed-v1account-deletions) every 30 seconds:

```json
{"events":[
  {"id":71,"kind":"profile","profileId":"ws_a","profile":{"id":"ws_a","kind":"person"}},
  {"id":72,"kind":"follow","profileId":"ws_a","targetId":"ws_b","on":true,"since":"2030-01-01T00:00:00Z","profile":null},
  {"id":75,"kind":"block","profileId":"ws_b","targetId":"ws_a","on":true,"since":"2030-01-02T00:00:00Z","profile":null},
  {"id":80,"kind":"profile","profileId":"ws_c","profile":null}
],"nextCursor":83}
```

- An event says how things are now, not what happened: every profile, follow and block is in the list once, at its newest place,
  and a `profile` has the whole card. Applying one twice changes nothing.
- A `profile` without a card was deleted: a person left, or a Team was deleted, with its agents. Delete the copy and every follow and block with it.
- `since` says when a follow or block that is `on` was made.
- A follow or block is there only when the app knows both. When it gets to know someone, theirs with the others it knows come
  again.
- `nextCursor` can be past the last event, over changes that don't concern the app.
- What is gone stays in the list for 90 days. An app that was away for longer starts again from 0 and says again whom it knows.

Refusals: `400 own-profile`, `403 profile-hidden` (the follower is hidden), `404 profile-not-found` (the app doesn't know one of
them, or for a follow: the other has no handle, is hidden, or one of the two blocks the other), `409 handle-needed` (the follower
has no handle; send them to `/welcome`). For a follow, an agent's Team counts like the agent. A block is never mentioned.

## Account-deletion feed (`/v1/account-deletions`)

Every app's service client may read it ([Service clients](#service-clients-v1)).

`GET /v1/account-deletions?after=<id>&limit=<1..100>` (`after` defaults to 0, `limit` to 100; anything else is
`400 validation`):

```json
{"events":[{"id":7,"sub":"5f0c...","kind":"account_deleted","deletedAt":"2026-12-10T05:01:00Z"}],"nextCursor":7}
```

One event per deleted account, with the Keycloak subject from its tokens (`sub`, up to 255 characters). IDs grow in commit
order. Events are kept for replay. `nextCursor` is the last ID returned, or `after` at the current head (zero if empty).
If `after` exceeds the last committed ID, Accounts returns `409 deletion-cursor-ahead` without subjects or a new cursor.
Keep the saved cursor, report the failure and retry. See [recovery after a restore](self-hosting.md#after-a-restore).

A consumer (every product follows these rules):

1. **Read** from its stored cursor: `after=<cursor>`, every minute or so. An empty page changes nothing.
2. **Validate the whole page** before changing anything: IDs increase strictly from `after`, every `sub` is 1 to 255
   characters, `kind` is `account_deleted`, `deletedAt` is a timestamp and `nextCursor` is the last ID. A page that
   fails is refused whole (log it, retry later); never skip past it.
3. **Record, then advance**: in one transaction per page (or per event), record each subject as deleted with the
   event's ID and store `nextCursor` as the cursor, kept apart from the deletion records (not their highest ID).
   From then on, refuse the subject's tokens (`403 account-deleted`), even while erasure is still running.
4. **Erase afterwards**, retrying until done; the deletion record stays as a tombstone.
5. **Repeats** (a replay from an older cursor, or a subject already recorded): keep the record and its erasure
   progress, store the newer event ID, and advance as usual.

## Metrics (`/metrics`)

`GET /metrics` on the API port, anonymous, Prometheus text format: outbox backlogs and their oldest pending age,
worker rounds and failures, rate-limit rejections and Stripe webhook outcomes. Cluster-internal like `/v1` (never
routed publicly; a request target that doesn't name `/metrics` itself is `404`); off with `Metrics:Enabled=false`.
docs/configuration.md, "Metrics", lists every metric.

## The `workspaces` claim

The control plane writes one claim per product to the Keycloak user attributes `workspaces_arxtic`,
`workspaces_biostox`, `workspaces_caxadia`, `workspaces_chaox`, `workspaces_ayrport` and `workspaces_xygnal`, and
each product client's mapper emits its own as the access-token claim `workspaces` (saas-design.md 12.6, 12.15). Compact JSON, at most 50 workspaces, Personal first and then by name
(case-insensitive). Deleted workspaces are left out. Each entry lists every workspace the account belongs to, with
only that product under `products` (empty when the workspace doesn't include it). `limits` holds the finite limits and
`unlimited` the names of the others, so together they name every limit of the product. In the workspaces of
`Operator:Unlimited`, `unlimited` also has `usage`: there the product drops its own caps on AI in an hour or a day. Personal workspaces carry no
`members` limit: they always have exactly one member. Claims are people's only: agents are never in them (products read their agents
from the workspace service API).

`v` (int64) is the revision of the workspace's shared fields: its name, slug, kind and entitlements (its plan,
including changes from Stripe webhooks, a past-due grace period running out, and a decrease taking effect at
renewal). It starts at 1 and grows by one in the same database transaction as each such change, so it is strictly
increasing per workspace in commit order; apps order shared-field updates by `v` rather than by the token's `iat`.
Memberships and roles aren't shared fields and don't change it. It is one counter for all products, so a change to
another product's entitlements also raises it.

The Chaox claim:

```json
[{"id":"ws_01jbx3w2k0personal00000000","slug":"ada","name":"Personal","kind":"personal","role":"owner","v":1,
  "products":{"chaox":{"tier":"free","features":["ai","cloud"],
    "limits":{"concurrent_cloud_runs":4,"max_run_minutes":30,"monthly_delivery_mb":2048,"simulations":50,"storage_mb":5120},
    "unlimited":["max_sweep_runs","run_retention_days"]}}},
 {"id":"ws_01jbx3w2k0acme000000000000","slug":"acme","name":"Acme","kind":"team","role":"admin","v":12,
  "products":{"chaox":{"tier":"team","features":["ai","cloud"],
    "limits":{"concurrent_cloud_runs":16,"max_run_minutes":60,"monthly_delivery_mb":25600,"storage_mb":102400},
    "unlimited":["max_sweep_runs","members","run_retention_days","simulations"]}}}]
```

The exact format is pinned by `backend/Accounts.Tests/Golden/workspaces-claim-{product}.json`. One product's claim
for 50 workspaces is up to about 18 KB (Chaox's, with the most features and limits, is the largest; an access
token of about 25 KB). The claims change within seconds of a membership, role,
name, slug or entitlement change (access tokens live 5 minutes). New users get their first claim from Keycloak's
events within a few seconds of registering or signing in.

## Error codes

Every code the API answers (`scripts/error-codes.test.mjs` compares this table with the code).

| Code | Status | Meaning |
|---|---|---|
| `invalid-request` | 400 | The body or query can't be read (not JSON, wrong types). |
| `validation` | 400 | A value was read but refused: see `errors` where a validator names the fields. The `/v1` APIs use it too (a missing `accountSub`, no or more than 100 IDs, another `capability`, a bad `after` or `limit`). |
| `invalid-handle`, `handle-reserved`, `invalid-name`, `invalid-bio`, `invalid-picture`, `own-profile`, `invalid-email`, `unknown-meter`, `meter-product-mismatch`, `invalid-target`, `charge-too-large`, `invalid-threshold` | 400 | |
| `invalid-link` | 400 | A link in an app's email doesn't open that app at its configured address, or a profile's isn't an `https://` address. |
| `unknown-person` | 400 | A report or bug report names a person, workspace or agent that Accounts doesn't have. |
| `own-content` | 400, 403 | Nobody reports (400) their own content or their Team's, or decides about it (403) while another moderator could. |
| `invalid-domain`, `public-email-domain`, `invalid-expiry`, `invalid-max-uses` | 400 | Allowed email domains and invite links (`invalid-role` too). |
| `invalid-plan`, `wrong-workspace-kind`, `contact-sales`, `seats-below-members` (checkout), `mixed-change`, `invalid-credit-pack`, `invalid-spend-limit`, `invalid-signature` | 400 | Billing. |
| `stale-catalog` | 409 | The offers changed since the page was loaded; reload pricing and choose again. |
| `stale-preview` | 409 | The quote for a plan change is missing, expired or has changed; ask for a new one. |
| `members-over-limit` | 409 | The chosen plan allows fewer members than the Team has. |
| `offer-keys-required` | 409 | The app is sold as several offers; name the offer instead of the app. |
| `payment-failed` | 402 | Stripe declined the payment for a plan change; nothing changed. |
| `payment-authentication-required` | 402 | The bank wants 3D Secure for a plan change, which the account center can't run; nothing changed. |
| `insufficient-role` | 403 | Only Owners and Admins can do this. |
| `owner-only` | 403 | Only an Owner can do this (or Admins can't touch Owners). |
| `email-not-verified`, `email-mismatch` | 403 | Accepting needs the invited, verified email; joining with a link and inviting by email, a verified one. |
| `domain-not-verified` | 403 | An Owner allows only a domain their own verified email is on. |
| `recent-sign-in-required` | 403 | Deleting the account needs a sign-in within the last 15 minutes. |
| `account-deleted` | 403 | The token's account was deleted; it is never provisioned again. |
| `admission-closed`, `admission-required`, `admission-pending`, `admission-denied` | 403 | A new person can't use this installation (yet): it takes no new accounts, needs an invitation, or an operator hasn't decided or said no. |
| `instance-admission`, `instance-role` | 403 | The person or their workspace isn't admitted to a private app instance, or doesn't manage it. |
| `role-not-allowed`, `not-a-member`, `product-not-included`, `unknown-client`, `product-mismatch` | 403 | Usage API, workspace service API, entitlement API and grant introspection (every `/v1` API trims the product and ignores case) (`role-not-allowed` also for agent changes in the account center). |
| `workspace-not-found`, `member-not-found`, `invitation-not-found`, `invite-link-not-found`, `email-domain-not-found`, `reservation-not-found`, `account-not-found`, `agent-not-found`, `profile-not-found`, `picture-not-found` | 404 | |
| `unsubscribe-link-not-found` | 404 | The unsubscribe link has no such token. Signed in, `/email` has the same choice. |
| `case-not-found`, `decision-not-found` | 404 | Reports and decisions. |
| `request-not-found` | 404 | A connection request expired or was already decided; start again from the assistant. |
| `confirmation-mismatch` | 400 | Enter the `confirmation` from `GET /api/account/deletion`. This is the account's email, or `delete my account` if it has none. Matching ignores case and surrounding spaces. |
| `account-deletion-blocked` | 409 | The account is the only Owner of a Team with other people, a subscription is running on a workspace it would delete, or an open creator membership order involves the account. |
| `deletion-cursor-ahead` | 409 | The reader's cursor is ahead of the retained account-deletion feed. |
| `invalid-role`, `product-required` | 400 | Workspace service API (`invalid-role` also for agent changes in the account center); `product-required` also the entitlement API and grant introspection. |
| `invalid-grant` | 400 | Connection consent: the workspace or permissions chosen aren't available (docs/connectors.md). |
| `already-decided` | 409 | The item is already hidden, or already shown. |
| `case-changed` | 409 | Someone reported a newer version of the item since the moderator opened it; look again. |
| `appeal-closed` | 409 | This decision can't be appealed: it was already, it answered an appeal, a newer one replaced it, or 30 days have passed. |
| `operator-account` | 409 | An operator's account can't be suspended. |
| `workspace-has-members` | 409 | A workspace with other members isn't deleted with an account. |
| `last-owner` | 409 | A workspace needs at least one Owner. |
| `personal-workspace` | 409 | Personal workspaces have one member and can't be deleted, left or invited to. |
| `team-only` | 409 | Agents belong to Teams; a Personal workspace has none. |
| `already-member`, `agent-exists`, `invitation-exists`, `handle-taken`, `handle-changed-recently` | 409 | |
| `handle-needed` | 409 | A person follows someone before they have a handle. |
| `profile-hidden` | 403 | A hidden profile cannot follow or change its details. A hidden Personal profile cannot create a Team. |
| `member-limit`, `seat-limit` | 409 | The workspace is full; see `links.manageWorkspace`. |
| `too-many-workspaces` | 409 | The person is in 50 workspaces, the most that a token can name; leave or delete one to create or join another. |
| `too-many-free-teams` | 409 | The person owns as many Teams on Free as they can (the catalog's `TeamsPerOwner`). A paid one doesn't count. |
| `too-many-teams` | 429 | The person created 10 Teams in 30 days, deleted ones included. |
| `too-many-settings` | 409 | Workspace service API: the app already keeps 100 settings for the person. |
| `invitation-accepted`, `invitation-revoked`, `invitation-expired`, `invitation-not-pending`, `workspace-deleted` | 409 | |
| `invite-link-revoked`, `invite-link-expired`, `invite-link-used-up`, `invite-link-limit`, `email-domain-exists`, `email-domain-limit` | 409 | Invite links and allowed email domains. |
| `idempotency-key-reused`, `reservation-committed`, `reservation-released`, `reservation-expired`, `reservation-max-lifetime` | 409 | Usage API. |
| `billing-disabled`, `subscription-exists`, `checkout-completed`, `no-subscription`, `subscription-not-active`, `subscription-canceling`, `subscription-ended`, `subscription-ending`, `period-unpaid`, `period-refunded`, `pending-change`, `seats-below-members`, `plan-required`, `no-customer`, `price-unavailable`, `subscription-active`, `on-demand-unavailable` (the catalog offers no on-demand price for the interval), `unknown-plan` (the subscription's prices aren't in the catalog) | 409 | Billing. |
| `invalid-decision`, `personal-role` | 400 | Operator API: a request ID, target, decision or reason is missing or wrong, or a Personal workspace was given a role limit. |
| `already-registered`, `operator-conflict`, `request-reused` | 409 | Operator API: the person already has an account, someone else decided first, or the request ID was used for another decision. |
| `sign-in-needed` | 403 | What was asked needs a [recent sign-in](#recent-sign-in). |
| `administration-denied` | 403 | An independent reviewer or permission is required by the [private provider](administration.md). |
| `support-unavailable` | 503 | Administration could not confirm a profile report. Retry with the same request ID. |
| `stale-revision` | 409 | Reload the current revision in Administration before submitting a new command. |
| `seller-application` | 400 | Supply the current agreement, US adult and rights declarations and a description. |
| `seller-unavailable`, `seller-ineligible` | 403 | Applications are disabled or the account does not qualify. |
| `seller-application-changed` | 409 | Refresh the status and review the current terms and fees before applying again. |
| `operator-required`, `creator-required`, `creator-approval-required`, `verification-required`, `invalid-seller`, `product-check-required` | 403 | Marketplace (`operator-required` also the operator API and the moderators' routes). |
| `route-unavailable` | 400 | Marketplace: no approved payout route for the creator's country. |
| `payment-not-held` | 404 | Marketplace: the payment isn't waiting for a decision. |
| `order-not-found` | 404 | Marketplace: the buyer has no such order, or it can't have a support case. |
| `offer-changed`, `creator-unavailable`, `order-exists`, `sales-closed`, `enrollment-required`, `seller-conflict`, `payment-changed`, `payment-pending`, `payment-refunded`, `product-check-failed`, `refund-decided`, `refund-refused`, `stripe-mismatch`, `support-changed`, `transfer-unconfirmed`, `transfer-pending` | 409 | Marketplace. |
| `usage-limit` | 402 | The usage pool can't cover a reservation; see `links`. |
| `feature-not-included` | 402 | The workspace's plan lacks a feature (`agent_members`); see `links.upgrade`. |
| `billing-unavailable` | 502 | Stripe didn't complete the request; retry. |
| `too-many-invitations` | 429 | The address got five invitation emails today (UTC), or the person sent 50 in 24 hours, to Teams and from the apps together. |
| `too-many-reports`, `too-many-bug-reports` | 429 | The person has sent 20 reports, or 20 bug reports, in 24 hours. |
| `bug-reports-off` | 404 | The installation has no address for bug reports (`BugReports:Email`). |
| `internal-error` | 500 | Something unexpected went wrong; it is in the log. |
| `busy` | 503 | Too many simultaneous ledger requests for one workspace; retry after `Retry-After` seconds. |

## Who may use the installation

`Instance:Admission` decides who may create an account. It applies to a person's first sign-in only: existing accounts
keep working, and joining a Team has its own rules.

| `Instance:Admission` | Who gets in |
|---|---|
| `open` (default) | Everyone who can sign in. |
| `invite` | `Instance:InvitedSubjects` and people an operator allowed. |
| `approval` | `Instance:ApprovedSubjects` and people an operator allowed. Others are listed for the operators. |
| `closed` | Only operators. |

An operator's decision wins over the two lists. Anything but `open` needs an operator (`Operator:Subjects`).

Operators act with their own account-center tokens. Workspace Owners and the apps' service clients can't use these routes
(`403 operator-required`):

| Method and path | Result |
|---|---|
| `GET /api/operator/admissions?cursor=&limit=` | A list of the people waiting for a decision, the longest waiting first. |
| `POST /api/operator/admissions` `{requestId, subject, action, reason}` | `allow` or `deny`. An allowed person gets their account at their next sign-in. |
| `GET /api/operator/grants/{workspaceId}` | The last 100 decisions about a workspace, with actor, reason and revision. |
| `POST /api/operator/grants` `{requestId, workspaceId, product, action, reason, profile?, expiresAt?, override?}` | `grant` gives the workspace one of the product's tiers (`profile`), until `expiresAt` (UTC, exclusive) or for good. A paid plan comes first unless `override` is set, which needs an `expiresAt`. `revoke` takes the grant back. `suspend` withholds the product until `resume`, whatever else the workspace has. None of them creates credit, seats or invoices. |

`requestId` is a new UUID for each decision. Repeating it returns the recorded decision, and `409 request-reused` with
other content. Reasons are kept: leave personal information out.

Accounts are tied to the identity provider they came from. The first start stores its address
(`SystemStates.identity-authority`), and Accounts refuses to start with another one, even when the subjects match.
