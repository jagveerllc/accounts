# Administration and commercial reviews

The opt-in provider exposes `/internal/administration/v1` on the private API listener. Keep it off all public
routes. Restrict network access to Administration and protect the link with TLS or a trusted service mesh.
Only the server may possess the dedicated random key. Set the same base64-encoded 32–64 random bytes in both
services through their secret stores. Never put a key in Helm values, a proposal, logs or a browser.

## Installation

Apply the Accounts migrations before enabling the provider. In Helm, these example values assume a pre-existing
Kubernetes Secret for the signing key and one for the candidate file. Replace the subject IDs, environment and
Stripe account. In Compose, use the same settings in `config/appsettings.extra.json`, the same environment
variable and a read-only file mount. Use the exact subject IDs of already active Accounts users.

```yaml
config:
  extraAppSettings:
    Administration:
      Enabled: true
      InstanceId: accounts
      Grants:
        - Subject: editor-subject
          Permissions: [catalog.read, catalog.import, catalog.validate, catalog.submit, catalog.reject]
        - Subject: finance-subject
          Permissions: [catalog.read, catalog.approve, catalog.reject]
      Catalog:
        Environment: test
        StripeAccount: acct_example
        ProposalFiles: [/review/proposal.json]
backend:
  extraEnv:
    - name: Administration__SigningKey
      valueFrom:
        secretKeyRef: { name: accounts-provider, key: key }
  extraVolumes:
    - name: proposals
      secret: { secretName: accounts-catalog-candidates }
  extraVolumeMounts:
    - { name: proposals, mountPath: /review, readOnly: true }
```

Generate the exact manifest offline from the same build. Review it and pin its SHA-256 in Administration.
Use the corresponding private Accounts origin, provider ID `accounts`, signing key and grant the same or fewer
operations there. No trailing newline is part of the manifest. Each request requires a 45-second signed delegation
bound to actor, instance and operation. Reads and writes require the approved manifest digest. Changes additionally
bind the request ID and body digest. Removing either service's permission blocks the operation.

Upgrade Administration before Accounts and replace all replicas. Accounts requires signed
`resource_permissions` and `resource_grants_sha256` claims for every resource read or change.
The signed action list and the Accounts grant must both allow every required operation. This includes
the underlying operation on approval and the override permission when replacing a paid override.
Live marketplace reviewers assigned in either service cannot propose a payment operation.

Identity, invitation and marketplace proposals include the signed grant digest in their fingerprint.
When a console assignment for that resource or the manifest pin changes, pending proposals made
under a different digest cannot be approved. Reject those requests and start fresh reviews.
Pending proposals from versions without the digest also need fresh reviews. Complete or reconcile
any outstanding dispatches before the upgrade. The stored history stays intact.

```sh
scripts/catalog-review manifest accounts catalog > accounts-manifest.json
sha256sum accounts-manifest.json
```

The manifest also arranges the pages in Administration, which grants nothing. The resources stand under **Creators**, **People and access**
and **Plans and prices**. Those whose changes are reviewed have tabs: their records, **Waiting for a second person** with every request that is
still open, and **History**. A change that you request waits there until it is approved or rejected, for at most 24 hours. If the record
changes in the meantime, the request can only be rejected: request the change again. An installation with [one operator](#one-operator)
has no such requests.

## Prepare a release

Work on nonpublic copies of the entire catalog. A proposal may add named profiles and new price keys or retire
old price keys. Retain all predecessor keys and existing subscriber terms. For example, retire the original
monthly item and copy it under a new key with a different amount. Changing a price in place, rewriting limits,
changing admission, migrating subscribers and changing usage rates are blocked. Use a new proposal ID for edits.
Installation, mode, Stripe account, prior catalog revision, audience, summary and effective time are bound to review.
Use `production` for live mode. Without billing, omit `StripeAccount` and pass `none` to the command.

```sh
umask 077
scripts/catalog-review prepare current.json candidate.json spring test acct_example \
  2030-01-01T00:00:00Z "New monthly offer for new buyers" > proposal.json
scripts/catalog-review inspect current.json proposal.json
```

Mount the proposal and restart Accounts. Up to 32 files of 2 MiB each are read once at startup. An empty
`ProposalFiles` list still enables review of previously imported releases. Enabling review records the current
configuration as the installation and environment baseline. A different baseline stops startup to avoid
silently replacing the approved reference catalog. Keep the original deployment file in place.

In Administration open **Commercial catalog**, search by proposal ID, review history, proposed terms and the
one-seat and five-seat comparisons, then create the draft, validate and submit. The comparisons exclude tax,
discounts and invoice-specific proration. A separate approver who took no earlier action on the proposal may
approve before the effective time. Rejection ends the review. The first import fixes the file contents. Reused
request IDs return the same receipt only for the same request. The journal and private proposals contain
commercial and admission data. Restrict database roles to the required operations, preserve backups, and
use a distinct read-only role with SELECT on `"CatalogJournal"` for exports.

```sh
# Set ACCOUNTS_CATALOG_DATABASE from a secret store before exporting.
scripts/catalog-review snapshot proposal.json > pricing-review.json
```

Only the exact independently approved document can be exported. The snapshot contains public, open, active
free and subscription offers, billing basis, coverage, features, quotas and effective time. It excludes
private instances, custom offers, add-ons, retired prices, subjects, provider identifiers, credit packs and internal rate cards.
It is an input for release verification. Keep it private until pricing parity and the effective date are checked.

## Activate an approved release

Approval stages the release. Activation is a separate deployment for installations with Stripe billing.
It does not create provider objects, edit subscriptions, simulate invoices or publish marketing pages.
[Stripe bootstrap](billing.md) keeps its independent approval and protected apply step. Stop on any
discrepancy. Rehearse against an isolated restore, take backups, pause checkout and billing writes,
drain pending work and stop all old replicas first. Do not mix old and new processes.

1. Provision and independently verify the candidate provider prices through the protected billing process.
   Preserve all historical price IDs and lookup keys. Never transfer an occupied key. Keep the existing
   subscriptions on their existing contracts. Obtain a fresh read-only inventory of the exact Stripe
   account, mode and installation at or after approval. Verify completeness against the provider, including
   every page of live subscriptions, separately from the person deploying. Keep this private export outside
   the repository, web roots and logs. Accounts validates its contents against local data. The source's
   authenticity and completeness require that external check.
2. Normalize the export as UTF-8 JSON using the exact camel-case [evidence fields](../backend/Accounts.Application/Billing/CatalogEvidence.cs).
   Use `version: 1`, `scope` from the approved proposal, UTC `capturedAt`, candidate `catalogRevision`,
   nullable `meterId`, `prices` and `subscriptions`. Include the full [StripePrice](../backend/Accounts.Application/Billing/IBillingGateway.cs)
   for every licensed key, including retired keys, credit pack and metered price. Use decimal cents for
   `unitAmountDecimal` or null. Include the original `catalog_item` and `managed_by` metadata as
   `catalogItem` and `managedBy`. Include Stripe's `productId`, recurring `intervalCount` (1 or null for a
   one-time purchase) and the price's own `meterId` (null for unmetered prices). The meter on each usage
   price must match the verified top-level ID. Each live subscription contains
   `id`, `customerId`, `workspaceId`, provider `status`, `cancelAtPeriodEnd`, UTC period `start` and
   `end`, nullable `onDemandItemId` and `meterPriceId`, and licensed `items` with `priceId` and `quantity`.
   Omit customer names, addresses, payment methods and credentials. The input cap is 16 MiB.
3. At or after the approved effective time run the following offline check against the pinned predecessor.
   Use a read-only database role with SELECT on `CatalogJournal`, `WorkspaceBillings` and
   `DuplicateSubscriptions`. The export must be at most 15 minutes old. Resolve pending checkout,
   subscription changes, retained transitions and duplicate cleanup first. A checkout deadline only schedules
   verification. The expiry webhook and billing worker re-read Stripe and clear confirmed expired, unpaid
   subscription sessions belonging to the workspace and customer. Missing sessions and delayed payments
   remain pending. Reconcile completed sessions through the original completion event before release.

   ```sh
   scripts/catalog-review reconcile proposal.json provider.json
   ```

4. Independently compare the returned digests with the approved proposal and the SHA-256 of the raw
   export. Mount the exact candidate as the new `Catalog:Path` and the export read-only. Keep the original
   scope and grants. Production activation requires `App:Environment=Production`, a production catalog,
   public HTTPS and a restricted live key. Test activation requires a nonproduction app and test key.
   Add the following under `Administration:Catalog`, replacing all example values.

   ```yaml
   Activation:
     Proposal: spring
     ApprovedDigest: APPROVED_PROPOSAL_DIGEST
     EvidenceDigest: VERIFIED_EXPORT_SHA256
     EvidenceFile: /review/provider.json
   ```

5. Start a single replica. Accounts repeats reconciliation under transaction locks and appends a new
   baseline sequence. Its receipt contains the digest, meter ID and price bindings without customer data.
   Confirm readiness and compare `GET /api/config` → `settings.catalogRevision` to the checked revision.
   An active price or meter mismatch makes refreshed prices unavailable. Subscription synchronization
   requires the pinned ID and exact terms for each licensed and metered line. An inactive retired price
   remains valid only for its original ID and terms, with its original catalog metadata. Failed mappings
   leave grants intact and the webhook pending for retry. Remove the export mount and
   `EvidenceFile` after success, retain the three pins on every restart, and apply the approved evidence
   disposal schedule. Redeploying the same release is idempotent. Removing review or reverting the catalog
   cannot bypass the active marker. A subsequent release requires a new review against this baseline.
   Disaster recovery requires coordinated restoration and provider reconciliation.
6. Export the live projection with `scripts/catalog-review active-snapshot proposal.json` using the
   read-only journal role. Verify pricing parity and deployed revision before publishing. Both projection
   commands include `freeTerms` with `teamsPerOwner`, `includedUsagePersonalUsd` and
   `includedUsagePerSeatUsd`. The earlier `snapshot` command remains a private preview.

## Move access decisions

Set `Administration:ManageAccess` to `true` to move installation admissions, instance memberships and
workspace entitlements to Administration. Remove the `Catalog` section if catalog review is not needed.
Use `scripts/catalog-review manifest accounts access` for access alone. To combine modules use a
comma-separated list such as `access,catalog,identity`. The original `all` alias means only `access,catalog`. Repin in Administration after reviewing the new manifest. One example of additional grants follows.

```yaml
Grants:
  - Subject: registrar-subject
    Permissions: [admissions.read, admissions.allow, admissions.deny, admissions.invite]
  - Subject: curator-subject
    Permissions: [members.read, members.allow, members.deny, members.reset]
    MemberInstances: [gallery]
  - Subject: service-subject
    Permissions: [entitlements.read, entitlements.grant, entitlements.revoke]
    GrantInstances: [gallery, poems]
  - Subject: billing-lead-subject
    Permissions: [entitlements.read, entitlements.override, entitlements.suspend, entitlements.resume]
    GrantInstances: [poems]
```

Each read permission is required for the related actions. Specify separate exact instance scopes for
membership and entitlement access. There is no wildcard or implied installation-wide access. Each operator
must have one combined grant. Review grants on **both** servers. Restart all replicas together and restrict
routing to the new release. The private provider rechecks that the operator still has a live account.

Before enabling access management, ensure the initial operator accounts have already registered or can
register via the appropriate explicit admission list. Remove per-product `OperatorSubjects` after migrating
authorized access to explicit grants. Startup rejects any that are left. `Operator:Unlimited` stays with the
deployment, because it is about the operators' own workspaces. It may name people of `Administration:Grants`.
`Operator:Subjects` still covers the legacy moderation and marketplace surfaces. It does not bypass
registration in delegated mode. The old `/api/operator` access routes disappear and the Accounts SPA hides
their link. The signed-in user routes for requesting membership remain available.

* **New accounts** shows subjects who have yet to register: who is **Waiting**, and who was **Decided** before.
  An invitation (**Invite**, above the list) sets a prior authorization for an exact subject without sending email. It cannot override a
  previous decision. Installation closure still blocks new users.
* **Members of an app** lists existing requests and decisions. Search with a workspace ID or an exact
  workspace ID and account ID separated by a space for a member without a request. Allow, deny and reset
  never add a member. Role ceilings can only reduce an existing Team role. Personal access uses no ceiling.
* **Access of a workspace** requires an exact workspace ID. The rows show scoped decisions and audit history.
  A manual grant leaves paid access in place. Overriding it requires the distinct override permission and a
  future UTC expiry. Replacing an active override also requires that permission. A suspension is an independent
  hold. Resume leaves the underlying grant, expiry and billing intact. A hold or grant does not stop payment.
  An operator cannot change grants for any workspace in which they are a member.

Reasons and request IDs are retained with the original Accounts decisions. Stale or altered submissions fail.
Refresh before a different operation and retry an uncertain operation with the identical request and ID.

## Profile support and visibility

This integration is independently opt-in. Use a dedicated Administration support queue for Accounts with
`ItemKinds: [profile, agent]`. Apply the migrations first. Configure the private host and match the queue ID.

```yaml
config:
  extraAppSettings:
    ProfileSupport:
      Enabled: true
      InstanceId: accounts
      Origin: https://administration.internal.example.com
backend:
  extraEnv:
    - name: ProfileSupport__ServiceKey
      valueFrom:
        secretKeyRef: { name: accounts-support, key: queue }
    - name: ProfileSupport__OwnerKey
      valueFrom:
        secretKeyRef: { name: accounts-support, key: ownership }
    - name: ProfileSupport__ReviewerKey
      valueFrom:
        secretKeyRef: { name: accounts-support, key: independence }
```

Use three separate base64-encoded 32–64 byte random keys. Keep them separate from provider signing keys.
The service key matches the private Administration queue. The owner key is shared only with Administration's
member support surface. The reviewer key is shared only with the private staff surface. These checks can run
without forwarding or synchronization. Each endpoint is absent unless its own key is configured.
Keep the endpoints private, restrict ingress to the relevant service and protect the link in transit. Use HTTPS.
`ProfileSupport:AllowPrivateHttp` is only for an independently protected private network.

* `POST /internal/support/v1/{instance}/owns` checks whether somebody is an Owner or Admin of a workspace now. It receives
  `{subject, workspaceId}` and returns only `{owner}`.
* `POST /internal/support/v1/{instance}/owned` accepts only the owner key. Send the authenticated
  member's `subject` and a nullable `workspaceId` cursor. It returns `{ids, more}` with up to 100 current
  Personal and Team workspace IDs in ascending order. Start with a null cursor. While `more` is true,
  use the last ID as the next exclusive cursor. This lets Support find existing decisions. Verify current
  ownership again for a specific workspace before revealing details or accepting an appeal.
* `POST /internal/support/v1/{instance}/independent` verifies a current signed-in account is outside
  the named live workspace. It receives `{subject, workspaceId}` and returns only `{independent}`.
* Use `X-Instance-Key` for all three endpoints. The reviewer key is required for `independent`, the owner
  key for `owns` and `owned`. Missing accounts and deleted workspaces confer no access.
  Browser requests, bearer tokens and mismatched credentials are refused.

When enabled, profile and agent submissions to `/v1/reports` go to Administration after Accounts verifies
the reporter, live target, product binding for an agent and independence from the target workspace. Supply
`requestId` as a fresh UUID and reuse it when retrying. The response ID is the Administration case UUID.
Accounts forwards a short summary, the submitted reason and the copy of what the person saw: address, text,
context and pictures. Administration shows the copy to reviewers only and removes it with the case. Personal
owners use their sign-in subjects. Team and agent owners use `workspace/<id>` so current authority can be
resolved on each read. If Administration cannot confirm the report, Accounts returns an error. It does not
store a second complaint locally. Legacy cases and other kinds of reports keep their original handlers.

### Emails about cases

Administration knows people by their subject and has no addresses. Accounts can send its notices as emails, so that no
separate relay is needed. Point `Support.DispatchUrl` of the private Administration service at
`/internal/support/v1/<InstanceId>/notices` of Accounts, turn on `Support.DispatchRecipients`, and give both the same key:

```yaml
config:
  extraAppSettings:
    ProfileSupport:
      ConsoleOrigin: https://admin.example.com
      PublicOrigin: https://support.example.com
backend:
  extraEnv:
    - name: ProfileSupport__DispatchKey
      valueFrom:
        secretKeyRef: { name: accounts-support, key: dispatch }
```

The key is another base64-encoded 32–64 byte random key. It works without `ProfileSupport:Enabled`. `ConsoleOrigin` and
`PublicOrigin` are the addresses that the emails link to, without a path or trailing slash.

* **Reviewers** get an email at once about an urgent case, one that nobody has taken, and one that is overdue. About
  everything else they get at most one an hour. These emails can't be turned off.
* **Whoever published an item** gets one about a decision or a message, for a Team its Owners and Admins. It can't be turned off.
* **Whoever reported or asked something** gets one about the answer, unless they turned off messages about themselves. A guest
  has no account and reads the answer in Support.

No email says what a case is about. A notice for reviewers of whom none has an account is refused with 422. It stays open in
Administration, where `GET /api/cases/health` counts it. The same notice again sends nothing.

At least one replica must run `Worker:Enabled`. The `profile-restrictions` worker reads consecutive decisions
and checkpoints each page before acknowledging it. A failed acknowledgement is retried. Missing positions
or a changed feed epoch stop ingestion without releasing a hold. Restore the matching data or reconcile the
queue and restrictions before restarting. Do not reset a cursor as a shortcut. A deleted target needs no new
restriction. The ordinary deletion and profile feeds handle removals.

Every active source and existing local case must be clear before access resumes. Accounts keeps only a
queue ID, profile ID, position, visibility state, time and local feed position for each external restriction.
The normal profile feed and the direct `/v1/report-decisions` feed carry the outcome. The latter shares the
original PostgreSQL sequence and lock with existing decisions, preserving old consumer cursors. Team holds
continue to govern their agents. Agent events remain scoped to the owning product and known former agents.
Turning synchronization off preserves stored holds and stops future changes. Plan a reconciliation before
changing the instance ID or retiring the queue.

With `ProfileSupport:Enabled`, a direct personal decision uses the workspace ID and omits the
sign-in subject by default. A legacy service that requires `sub` needs its exact product key listed in
`ProfileSupport:SubjectProducts`. This permission is granted in Accounts, outside request parameters.
Installations using the original report service alone retain their existing feed contract.

### Deleted accounts

Support can check that somebody who asked for the deletion of their account has deleted it, with a key of its own:
[Verify an account deletion for Support](privacy-receipts.md).

## Retire local moderation and bug reports

Existing installations keep their Accounts inbox by default. Profile forwarding alone leaves item cases,
appeals and bug mail in Accounts. To move them, run the following procedure during a maintenance window.
Administration's guide to migration (`docs/migration.md` in its repository)
covers the supported source schemas, evidence inventory, import, consumer replay and approval steps.

1. Upgrade every app API, worker and browser to a version that can report to Support. Configure each product
   queue for all its content kinds and for bug reports. Keep Accounts' dedicated profile and agent queue, ownership keys and
   visibility worker enabled. Configure the public Support member portal for history and appeals, including
   current workspace ownership checks. Test each surface and publish a fallback contact.
2. Review active reports, appeal deadlines and unresolved user notices. Legacy profiles and agents are outside the
   product importer. Resolve all open or appealed profile and agent cases and reconcile every legacy profile or agent
   hold, verifying any necessary independent replacement is already effective before a local release.
   Never clear a restriction simply to pass startup. Resolve pending local hide or restore requests.
   Drain all pending bug mail and moderation notifications. Take restorable backups. Stop public submissions
   and every prior writer, including workers, across all replicas. Do not roll old and new writers together.
3. Delegate access and identity through the private provider. Remove `Operator:Subjects`
   and the provider permissions `profiles.hide` and `profiles.restore`. Delegate any enabled marketplace first.
   A marketplace that cannot be safely delegated must remain on the existing deployment.
   Replace the `identity` module with `identity-support` when generating and inspecting the manifest,
   for example `catalog manifest accounts access,identity-support`. Retain any other enabled modules.
   Approve and repin that manifest in Administration. Use the existing profile configuration above and add
   these settings under `config.extraAppSettings` in Helm, or the equivalent server configuration.

   ```yaml
   ProfileSupport:
     FreezeLegacy: true
     RetireLegacy: false
     PublicOrigin: https://support.example.com
     LegacyReceipts: []
   ```

   `PublicOrigin` is the public Support HTTPS origin without a path or trailing slash. It must be distinct
   from the private service origin. Only this public address appears in the browser. Keep the public portal
   and both backends under maintenance until the import and member access checks are complete.
4. Freeze removes local case, appeal and operator routes, stops reminders and copy pruning, and blocks all
   local bug report intake, even with an old mailbox setting. Remove the obsolete mailbox setting.
   Local decision readers keep their original item events during reconciliation. The one remaining
   submission bridge, authenticated `POST /v1/reports` for profiles and agents, requires a stable nonzero
   UUID in `requestId`. It verifies live ownership and forwards to Support only. There is no local fallback.
5. Rehearse and apply the import under the write freeze. Independently compare the full transfer digest,
   review evidence held outside the import, verify each app has replayed and acknowledged all decisions,
   and test effective visibility, appeals and notification handling. Keep every product's verified
   `receipt` object with the signed-off export, including `Product`, `Instance`, `Digest` and `SourceRevision`.
   Use a distinct product queue for each receipt. The profile and agent queue cannot be a product target.
   Set `LegacyReceipts` to those objects unchanged, one per product with ordinary item cases, then switch
   `FreezeLegacy` to false and `RetireLegacy` to true together. An empty source needs no receipt.
   Startup checks the source case metadata against the receipts. Verification of the full transfer and
   destination remains an independent release step. Accounts does not contact the target database.
6. At the first successful retirement Accounts records the approved receipts' fingerprint and per-case
   fingerprints in the immutable staff journal. Subsequent starts require the same receipts, support
   instance and retirement settings. New or changed legacy cases block startup. Erasure can remove rows.
   Keep the frozen records protected under the approved retention and legal hold schedule. Retirement
   itself never deletes migration evidence. Audit any disposal separately. The Accounts decision feed
   now supplies only profile and agent visibility, including final local releases for lagging consumers.
   Product item decisions come from Support. Verify existing hidden items again before opening traffic.

Until retirement, keep all intake paused if reconciliation fails. Resume the previous service only after
reconciling any external changes. After retirement a configuration rollback cannot reactivate old writers.
Recovery requires a coordinated restoration and reconciliation of all databases, queues and consumers.
Never remove journal entries or reset cursors to bypass this safeguard.

## Exceptional identity decisions

Enable `Administration:ManageIdentity` and add `identity` to the reviewed manifest modules. The Accounts
API stops serving profile moderation routes and refuses profile decisions through the legacy case endpoint.
Until the [full Support cutover](#retire-local-moderation-and-bug-reports), legacy moderators can still
read existing cases and handle other types. Existing owner appeals and notices remain in Accounts during
that period. External restrictions stay independent and must be resolved through the support queue
that issued them. Configure two distinct operator accounts before cutover, or see
[one operator](#one-operator). For example, the following
grants permit profile field removal and invitation review only.

```yaml
Grants:
  - Subject: identity-reviewer
    Permissions: [profiles.read, profiles.clear, invitations.read, invitations.reinstate]
  - Subject: identity-lead
    Permissions: [profiles.read, profiles.clear, profiles.approve, profiles.reject,
                  invitations.read, invitations.reinstate, invitations.approve, invitations.reject]
```

Each operation needs the resource's read permission. Approval requires the same operation permission and
`profiles.approve` or `invitations.approve`. Both accounts and grants must still be active. An owner or
member of the affected workspace cannot propose, approve or reject. Rejection requires a different reviewer
even if the request is stale. Requests expire in 24 hours. **Waiting for a second person** shows each one
with the current state of its target. Keep reasons free of unnecessary personal data. Owners receive the reason given for an
applied profile change. The immutable journal stores references, decisions and reasons. It does not copy
removed profile text or pictures.

* **Names and profiles** uses an exact workspace or agent ID. Grant `profiles.hide` and `profiles.restore`
  separately for Accounts suspensions of people and Teams. `profiles.clear` removes a single selected field
  from a profile. Only a personal profile can have its name removed. `profiles.reclaim` retires an exact
  current or earlier handle selected from the numbered history. Zero means the current handle. Up to 30
  previous handles are offered. A changed profile, membership or restriction invalidates approval.
* **Reserved handle exceptions** require `profiles.reserve`. A profile owner has 24 hours from approval
  to choose the exact installation or product brand handle under normal ownership and cooldown checks.
  System names stay reserved. Static operator status no longer bypasses reservation.
* **Release review** requires `profiles.release` and an independent request. Search for `release-` followed
  by the original 32-character reclaim request ID from the approved audit entry. Only a reclaimed handle of
  a current Personal workspace can qualify after 30 days. Names known to any app, with relations or cases,
  reservations, active references, missing provenance or restrictions cannot be released. Check external
  links and impersonation risk before proceeding. When in doubt leave the name retired. Deleted identities
  and old orphaned handles stay unavailable.
* **Invitations by email** uses `invitations.reinstate`. A verified address owner with a recent sign-in
  first requests future invitations on **Your account**. Staff see only the account reference and time.
  Withdrawal, expiration or another unsubscribe invalidates consent. A fresh opt-in is then required.
  Allowing invitations preserves the existing rate counters and unsubscribe link. The account export
  includes the person's requests and outcomes without reviewer identities or private notes.

### One operator

An installation that one person runs has nobody to approve their requests. Set `Administration:SoleOperator` there, with exactly
one entry in `Administration:Grants`. What that person decides is done at once: people, sellers and listings, payments, order cases
and their appeals, also where it is about themselves or their own work. Everything is still checked again at that moment, and the
journal has both the request and its approval, under their name. Only a new price catalog keeps its steps.

The manifest then has no **Waiting for a second person** and no `approve` and `reject` of these reviews. So add the word `one-operator`
to the modules when you generate it, for example `scripts/catalog-review manifest accounts access,marketplace,creators,one-operator`. The
permissions `approve` and `reject` can stay in the grants: they count again when a second operator joins. Then remove the setting and
pin the new manifest.

## Delegated marketplace review

For an enabled marketplace in test mode, set `Administration:ManageMarketplace` and leave
`Administration:LiveMarketplace` absent. A live one needs [its approval](#live-marketplace). Use separate credentials and databases.
Each delegated marketplace verifies its database binding before writing a catalog baseline or
retiring local moderation, even with workers disabled. A fresh test database may establish its first
binding. A mismatch in installation, platform account or live mode blocks startup and leaves the
existing binding untouched.
Add `marketplace` to the comma-separated manifest modules, for example
`scripts/catalog-review manifest accounts access,catalog,marketplace`. Review the manifest, pin it and
configure the same explicit permissions in each service. Delegation removes the original Accounts
marketplace operator routes and controls. Buyer and creator features keep their existing checks.
The bootstrap settings `marketplaceDelegated` and `accessDelegated` suppress legacy controls even
when a cached response still claims operator access.

### Permanent loss of a paid title

In **Payments and refunds → To decide**, paste the product ID, a space and the permanent title resource,
for example `ayrport title-0123456789abcdef0123456789abcdef`. Use the 32 lower-case UUID digits without
hyphens. Check the private Ayrport retirement list once for historical retirements and include separately
confirmed permanent legal removals by ID. Check every page across releases. Repeat the lookup after pending
captures settle and at the next payout review. Keep statements, evidence and buyer correspondence private.

Confirm the loss across releases, stop sales and rule out temporary restrictions, renamed titles and playable
replacements. A paused listing alone proves nothing. Check the amount still exposed, earlier decisions and
the support status. A refund and dispute can overlap. Use the existing reconciliation process before counting
any additional credit. Use the order ID in **Buyers who need help** to review correspondence under its separate
permissions. A buyer can send new facts to Support from the order even after their one appeal.

Grant `marketplace.loss` explicitly to finance in both services and include `loss` in the live approval where
applicable. Re-pin the reviewed manifest. **Review permanent loss** requires a private reason and a fresh,
opaque evidence reference such as `retired-case42` or `legal-case43`. The action checks the charge with Stripe,
holds the payment for a new decision and reopens an existing closed case without resetting an appeal.
After a partial refund, only the verified remainder can be returned. If a payment is already held,
the title search opens its existing payment review. Recheck any changed or pending balances before acting.
The lookup itself has no side effects. No new case or refund is created. Check the payment again and make
the separate refund or release decision in the payment queue. For a two-person review, clear the search
in **Waiting for a second person** to see pending proposals. Resolve delivery holds before rolling back
the delivery review migration.

### Creator applications, listings and policy

For the [creator extension](creator-marketplace.md), enable both `Administration:Enabled` and `Administration:ManageMarketplace`. Include `creators` alongside `marketplace` and the other modules that the installation exposes. For example, run `scripts/catalog-review manifest accounts access,catalog,marketplace,creators`. Review and pin the exact resulting manifest in Administration. Configure the same least-privilege grants in Accounts and Administration.

| Review area | Permissions within the creators resource |
| --- | --- |
| View applications and listings | `creators.read` |
| Decide applications or suspend and restore sellers | `creators.admit`, `creators.decline`, `creators.suspend`, `creators.reinstate` |
| Decide offers or stop and restore listings | `creators.accept`, `creators.return`, `creators.restrict`, `creators.restore` |
| Change future terms | `creators.commission` (basis points), `creators.minimum`, `creators.maximum`, `creators.threshold` (cents), `creators.hold`, `creators.window` (days) |
| Confirm or reject a proposal | `creators.approve`, `creators.reject` |

Grant read and the specific action to each operator. Give the independent reviewer approval rights. Operators cannot approve their own proposals or act on their own seller records, unless the installation has [one operator](#one-operator). Search by account ID, listing ID or resource for a specific case. What waits for a decision is under **To review**, with the title, its price, its seller and a link to its page. The defaults are under **Fees and limits**. A listing goes on sale as soon as it is approved or restored, without another step of the seller. Nobody can buy it before Stripe has everything it needs for the seller’s payouts: its status says so, and a decision never waits for that. Use the response field for a message to the seller and keep internal evidence in the staff reason. Recheck stale proposals against the current revision. Payment decisions use the separate `marketplace` permissions below.

The same module exposes **Payouts to sellers** as a separate resource, with `balances.read` and, for the independent reviewer, `balances.approve` or `balances.reject`.

It lists each seller with a Stripe account and what they are still owed. **Hold payouts** (`balances.withhold`) stops every transfer to that seller, takes their offers off sale and tells them why. **Resume payouts** (`balances.payout`) ends that. Suspending a seller in the creators resource only stops new sales: someone who leaves in good standing still gets what they earned. So hold the payouts as well when you doubt the sales themselves. Money that was already transferred is in the seller's own Stripe balance: pause their payouts in Stripe's Dashboard too.

For a closing seller with less than the threshold, use `balances.qualify`. Verify the closure request and pause all listings or suspend the seller first. Search for the seller account ID or order UUID. Each approval waives only the threshold on one mature unpaid share. The worker still verifies the account, provider state, disputes, refund holds and transfer settings. The buyer, seller and members of the seller workspace cannot participate in the decision.

A later refund or chargeback can reverse a transfer after account deletion. The worker checks the original Stripe transfer against the stored operation, destination, currency and amount. It cannot issue a new payout through this recovery path. For a refused reversal, retry recovery through the payment review queue if appropriate. If recovery is exhausted after closure, two independent staff with `balances.absorb` can book the exact unpaid recovery as an operator loss. The second reviewer also needs `balances.approve`. Include the protected case and provider evidence references in each reason. This action moves no funds. It requires a first-attempt `balance_insufficient` refusal and no unconfirmed movement, open refund request or pending provider decision. Reconcile other refusals or mismatched transfers with the provider first. A later provider correction can unwind the loss in the journal. While the seller still sells, a refused recovery is tried again by itself as soon as they get a share that covers it.

### Taxes to file

The `creators` module also publishes **Taxes to file** with the permissions `taxes.read`, `taxes.done`, `taxes.approve` and
`taxes.reject`. It lists what is configured as `Marketplace:TaxTasks`: each period that is over and not filed, first the one that is
due first, then the current period and what was filed. A sales tax return shows the creators' sales in that state before tax, the tax
collected and what was refunded. The return also covers your own plans, so take the totals from Stripe's tax report. A yearly form
shows how many creators were paid, and how many of them passed the federal limits. Stripe's list also knows the states' limits.

Nothing is filed from here. File the return with the state and the forms in Stripe's Dashboard, then choose **Record as filed** with
the confirmation number. Operators are emailed from 14 days before a due date until it is recorded.

### Buyers who need help

The `creators` module also publishes **Buyers who need help**. Refresh the manifest pin and explicitly grant
`remedies.read` and the applicable action, `remedies.respond` for a progress update or `remedies.resolve`
for a decision. The second person needs the same permissions and `remedies.approve`. A reviewer can
decline a proposal with `remedies.reject`. Prepare four eligible people for a full case and appeal. The
original decision makers cannot read or act on the appeal, unless the installation has [one operator](#one-operator). The buyer, seller and current members of
the seller workspace are excluded throughout, except where there is only one operator.

Check the queue by deadline each shift. Search an order UUID to see its current case and decision records.
Use the staff reason for the private evidence reference and the response field for the buyer. Keep personal
and payment details out of messages. An approved update assigns the proposer as owner, escalates the case
and sets the next 48-hour response target. Coordinate payment issues in the finance queue. A support
decision cannot grant access, initiate a payment or clear a hold. Confirm delivery and any refund outcome
before resolving. Run the [pilot checks](creator-marketplace-pilot.md) to find overdue cases.

### Live marketplace

A marketplace with real payments needs this second opt-in. Neither this setting nor a Support cutover
accepts orders, enables transfers or provisions Stripe.
Before migrating, rehearse every action with simulated provider responses, check pending operations,
and independently approve the exact installation, account, allowed actions and finance staff.
Record that decision in your change-control system. `ApprovalId` references that external record.
Accounts verifies the configuration and separate grants, not the record in an external system.

For example, to permit only closing existing refund requests after separate verification, use the
following server configuration with your approved IDs. A closure makes no refund. Keep all other
required provider settings, including the signing key, and grant the corresponding permissions in
Administration. Never copy production credentials into the manifest tool or test environment.

```yaml
Administration:
  ManageMarketplace: true
  LiveMarketplace:
    InstallationId: studio
    PlatformAccount: acct_platform
    ApprovalId: CHG-82
    Actions: [resolve]
  Grants:
    - Subject: clerk-subject
      Permissions: [marketplace.read, marketplace.resolve]
    - Subject: finance-subject
      Permissions: [marketplace.read, marketplace.resolve, marketplace.approve, marketplace.reject]
```

Generate the matching manifest with
`scripts/catalog-review manifest accounts marketplace-live:studio:acct_platform:CHG-82:resolve`.
For multiple approved operations join their names with `+`. Include all other enabled modules.
Inspect the label **Payments and refunds (live)**, installation, platform account, approval ID and actions
before changing the digest trusted by Administration. Any of those changes requires a new pin.
Choose a unique approval reference for each release and finish or reject outstanding requests first.

* Production requires `App:Environment=Production`, a non-loopback HTTPS account center, a
  non-development host and a live Stripe key. The first start with the approval binds an unbound
  database to exactly the approved installation, account and live mode. A mismatched or test binding blocks
  startup before Support retirement. Never change a binding by hand. Configured catalog review must use
  the same production context.
* For each live action grant its permission to a proposer without `marketplace.approve` and a separate
  approver with it. Approvers cannot propose. Both must remain active, independent of the order and
  authorized when approving. [One operator](#one-operator) has all of these permissions. Live events without a linked order are informational only. Reconcile
  those directly through the existing protected payment incident process.
* A real approval can move money. In particular, refund submits a provider request and release can
  allow settlement. Recovery and retry can resume pending work. Use only the necessary permissions.
  The deployment approval and the per-operation second review are separate. An unresolved dispatch
  remains blocked even if a later change alters the approval reference.
* If these prerequisites are unavailable, leave live delegation and full legacy retirement off.
  Preserve the existing operator service until obligations can be safely transitioned. Do not switch
  a live database into test mode or turn off outstanding payment processing to force a cutover.

### Review workflow

Grant `marketplace.read` only to finance staff. It includes the same recent orders, audit and queue as the
previous finance view, including charge references. Grant only the required operations from
`marketplace.refund`, `marketplace.release`, `marketplace.resolve`, `marketplace.retry`,
`marketplace.recover`, `marketplace.check` and `marketplace.confirm`.
The latter recovery and verification forms accept a provider reference. Transfer amounts and destinations
come from the original order and provider. For creator sales, grant `marketplace.reconcile`
to both reviewers who can [verify a partial chargeback and refund](marketplace.md#decide-held-payments).
This action records a reviewed total and supporting reference. It never sends a refund. Approval requires a second person with the same operation
permission plus `marketplace.approve`. Both accounts and grants are checked before dispatch.
`marketplace.reject` ends a request without authorizing payment. Neither the buyer nor seller of an
identified order may propose, approve or reject a financial decision on it. For a creator listing,
the same restriction covers everyone in the seller workspace. A proposer cannot reject
their own request. Movements and events wait until their retry time. Unconfirmed movements block both
release and refund of their charge. Readiness is checked again under a row lock before dispatch.

The [one operator](#one-operator) of an installation decides alone, also on their own orders.

Requests expire after 24 hours. Reopen the queue to review the referenced order and current amounts.
The approval is bound to the exact queue state and Stripe account, installation and mode. An approved
external action first records a durable dispatch and then uses the existing marketplace operations.
A confirmation follows success. Replaying a confirmed request with its original ID retrieves the receipt.
A rejection before any provider call, a refund that Stripe refused, or a lookup that found nothing records an abort. When eligibility
returns, start a new review against the refreshed revision. If Stripe gave no answer, the item is blocked for 15 minutes. Then it has a new
revision and can be decided again: a refund is only ever what is left of the charge, and Stripe counts a repeated one once. Look at the
payment in Stripe first. Never clear the audit record to force a retry.
Marketplace enrollment, live-mode enablement, payout route evidence and fee policy remain deployment decisions.
