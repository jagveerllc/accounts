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

```sh
scripts/catalog-review manifest accounts catalog > accounts-manifest.json
sha256sum accounts-manifest.json
```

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
private instances, add-ons, retired prices, subjects, provider identifiers, credit packs and internal rate cards.
It is an input for release verification. Keep it private until pricing parity and the effective date are checked.

Approval is a staging decision. Checkout, entitlements, old subscriptions, billing renewals and live marketing
stay on the deployed catalog. Automatic activation, provider ID reconciliation, invoice simulation, customer
transitions and public site publication require a separate release. Never use removal of the baseline guard as
a publication procedure. [Stripe bootstrap](billing.md) has a separate protected apply step.
