# Self-hosting

An installation is Accounts, its Keycloak and one or more apps. One JSON file describes all of it. A script checks that
file and renders everything a deployment needs: Helm values for Kubernetes, a Compose file for a single server, the
Keycloak realm, the catalog and a list of the secrets to supply. Every app runs with Accounts. There is no mode without
it. To try the code on your own machine, use the development stack in the [README](../README.md) instead.

## Before you start

- Node.js 22.22.3+ (22.x) or 24.15+ (24.x), and Helm for Kubernetes or Docker Compose 2.30 for a single server.
- Your own build of the images, in a registry you control: `images/accounts-backend`, `images/accounts-frontend` and
  `images/accounts-keycloak` from this repository, and each app's images from its own.
- A PostgreSQL server with a database and a user of its own for Accounts (`accounts`), for Keycloak (`keycloak`) and for
  each app. `deployment.json` names the apps' databases. Turn on TLS.
- An HTTPS address for Accounts, one for sign-in and one for each app, a proxy that ends TLS, and an SMTP server.

## Describe the installation

Copy [installation.example.json](../deploy/installation.example.json) to a private directory outside the checkout. The
[schema](../deploy/installation.schema.json) lists every field.
[installation.ayrport.example.json](../deploy/installation.ayrport.example.json) shows one release of Ayrport running
as three separate sites, one of them by invitation.

| Field | What it is |
|---|---|
| `installationId` | Names this installation in Stripe. Never change it. |
| `accountOrigin`, `identityOrigin` | The HTTPS addresses of Accounts and of sign-in. |
| `links` | Your home, support, privacy and terms pages. `source` is only for code you changed ([below](#offer-the-source)). |
| `minimumAge` | Asks people after their first sign-in to confirm that they are at least this old, and to agree to your terms and privacy pages. Without it nobody is asked. Accounts from before aren't asked either. |
| `images`, `releases` | The registry, and the digest of every image. Tags aren't enough. |
| `smtp`, `mail` | How Accounts and Keycloak send email. The apps send theirs through Accounts. |
| `bugReports` | The address that gets what people write in "Report a bug", from every app. Without it nobody sees that. |
| `billing` | `none` uses [Enterprise product limits and unlimited included usage](configuration.md#catalog) by default. `stripe` sells plans ([billing.md](billing.md)). |
| `connectors` | Lets people connect assistants ([connectors.md](connectors.md)). |
| `admission`, `invited`, `approved` | Who gets an account: `open`, `invite`, `approval` or `closed`. |
| `operators` | The people who run the installation, by their Keycloak user ID. Everything but `open` needs one. |
| `instances` | The apps, by instance ID: `productId`, `origin`, a loopback `port` for Compose, `config`. |
| `bundles` | Prices that cover several instances. A bundle names what it covers and never grows. |
| `config` | Settings for every app. An instance's own `config` replaces single fields. |

An instance ID is permanent. It names the app's sign-in client, its data and its prices, so never give it to something
else, even after the app moved or was renamed. Running a product once? Use the product's name.

`config` holds the name, languages, admission and time zone (`instance`), logo, colours and theme (`branding`), menus
(`navigation`, where a page is the last part of its address), switches (`features`, from
[capabilities.json](../deploy/capabilities.json)), storage and what is specific to a product. An app that isn't `open`
isn't listed and shows nothing to people who aren't signed in.

## Offer the source

The license asks you to offer everyone who uses your installation the source of what it runs. Every page's footer does
that: its **Source code** link leads to the release in our repositories. If you changed the code, link yours instead, with
`links.source` for Accounts and `config.links.source` for an app. When your repository isn't public, pack the commit you
built and put the archive at that address:

```sh
node scripts/source-archive.mjs "$(git rev-parse HEAD)" ../operator/source-1
```

## Check and render

```sh
node scripts/installation.mjs check ../operator/installation.json
node scripts/installation.mjs render ../operator/installation.json ../operator/release-1
```

`render` needs a directory that doesn't exist yet. It contacts nothing and writes no secrets.

| File | Use |
|---|---|
| `identity.values.json`, `accounts.values.json`, `<instance>.values.json` | Helm values |
| `compose.json` | Everything on one server |
| `jagveer.yaml` | The Keycloak realm |
| `catalog.json`, `appsettings.extra.json` | Plans and prices, and the marketplace's settings |
| `deployment.json` | Each app's release, namespace, database, secret and images |
| `operations.json` | Secret files, files to publish, backup locations, and work that needs Kubernetes |
| `services.json` | Each app's addresses and sign-in clients |

Read the plans, limits and prices in `catalog.json` before you sell anything. Changes to it belong in
`accounts.values.json` too (`catalog.json`), and have to be made again after the next render.

The installer pins [product descriptors](configuration.md#product-descriptors) for the selected releases in the
catalog. You can [register another product](instances.md#register-another-product-for-self-hosting)
with an unmetered profile, supported workload layout and matching identity release. Provision its service
credentials and exact origins. Enable [connector consent](connectors.md#register-another-products-consent-screen)
only for operations declared and implemented by that release. A catalog alone does not deploy the app.
For a billing-free installation, review the Free limits setting below before accepting work.

To keep Free's own limits without billing, set `config.billing.freeLimits: true` in a Helm override or
`Billing__FreeLimits=true` in `secrets/accounts.env` for Compose. Listing someone in `operators` gives them
administrative access. To grant unlimited usage to workspaces they created and still own, add their Keycloak
ID to `config.operator.unlimited` in Helm or set `Operator__Unlimited__0` in `secrets/accounts.env`.
Only listed operators qualify. Existing paid subscriptions continue to bill.

With billing off, the default included usage allowance never runs out. Apps still enforce their
hourly or daily AI limits. Only the explicit `Operator:Unlimited` grant adds `usage` to the
workspace's `unlimited` list and lifts those limits. The AI provider's quotas and charges still apply.

## Secrets

Use random letters, digits, `-` and `_`, and a different value for each.

On Kubernetes, create these Secrets:

| Secret | Keys |
|---|---|
| `identity-postgres` | `database-password` |
| `identity-bootstrap` | `client-id`, `client-secret` of the client that sets up the realm |
| `identity-realm` | `accounts-admin-client-secret`, `smtp-password`, and `<instance>-service-client-secret` for each app |
| `accounts-runtime` | `database-password`, `keycloak-client-secret` (the same as `accounts-admin-client-secret`), `privacy-hash-secret`, `smtp-password`, and with Stripe `stripe-api-key` and `stripe-webhook-secret` |
| the `secret` in `deployment.json` | What the app's own guide lists: at least its database password and its service client's secret |

On a single server, put them in `secrets/` next to `compose.json`, one `NAME=value` per line without quotes:

| File | Entries |
|---|---|
| `identity.env` | `KC_DB_PASSWORD`, `KC_BOOTSTRAP_ADMIN_CLIENT_SECRET` |
| `bootstrap.env` | `KEYCLOAK_CLIENTSECRET` (the bootstrap client's secret) |
| `clients.env` | `ACCOUNTS_ADMIN_CLIENT_SECRET`, and `<INSTANCE>_SERVICE_CLIENT_SECRET` for each app (`-` becomes `_`) |
| `accounts.env` | `Database__Password`, `Keycloak__ClientSecret`, `Privacy__HashSecret`, `Email__Smtp__Password`, and with Stripe `Stripe__ApiKey` and `Stripe__WebhookSecret` |
| `jagveer_smtp-password` | The SMTP password alone, readable by user 1000 |
| `<release>-runtime.env` | `Database__Password`, `Accounts__ClientSecret` (the app's `<INSTANCE>_SERVICE_CLIENT_SECRET`), and for every app but Ayrport `App__SigningSecret`: 32 characters or more, and the same after every update, because it signs links and encrypts connected accounts |
| `<release>-collab.env` | Arxtic: the collab service's database password and secrets |
| `<release>-store.env`, `<release>-bucket.env` | Chaox with its own storage: MinIO's and the bucket's credentials |

`operations.json` lists the files your installation needs. Use at least 32 random characters for the privacy key and
keep it across upgrades. See [privacy keys](configuration.md#privacy-keys) for existing installations and rotation.

## Kubernetes

```sh
helm upgrade --install identity charts/identity -n accounts -f ../operator/release-1/identity.values.json
helm upgrade --install accounts charts/accounts -n accounts -f ../operator/release-1/accounts.values.json
```

Install identity first and wait for its realm job. Then install Accounts, and then each app's chart with its values, using
the release name and namespace in `deployment.json`. Add your own values for the gateway and TLS. Expose the sign-in
pages listed in the identity chart. On the Accounts host, route `/api` and the exact path
`/.well-known/oauth-authorization-server` to the backend and all other public pages to the frontend.
See [assistant connections](connectors.md#operator-setup) for discovery. Keep `/v1`, Keycloak's admin pages and databases private.

By default every pod in the cluster can reach Accounts' internal API, where only the service clients' tokens protect it. To
let in just your gateway and your apps, set `networkPolicy.enabled: true` and `networkPolicy.ingressFrom` (your gateway's
namespace) for Accounts. The rendered values already name the apps' namespaces.

A pod that is told to stop goes on answering for 60 seconds (`shutdownDelaySeconds`), because a cloud load balancer can take
that long to notice. Behind an ingress controller in the cluster 20 seconds are enough.

Chaox's server runs and Ayrport's processing of uploads run other people's code, so they need Kubernetes: a namespace of
their own, a sandboxed runtime and strict network policies. Give what people upload to Ayrport a domain
of its own (`workDomain` of the instance).

## Single server

```sh
docker compose -f ../operator/release-1/compose.json config --quiet
docker compose -f ../operator/release-1/compose.json up -d
```

Sign-in listens on 127.0.0.1:8380, Accounts on 127.0.0.1:8300 and each app on its own port. Point your proxy at them and
let it replace the forwarded headers. The API has no port: each app reaches it on a network of its own. Compose leaves
out the workloads that need Kubernetes. `config` without `--quiet` prints the secrets.

## Google Analytics

Accounts and sign-in do not use Google Analytics. Each product starts with analytics off. To enable it for one
instance, use your own GA4 stream and a website that collects consent. See **Google Analytics** in that product's
`docs/self-hosting.md` for the events and `docs/shared-settings.md` for the website integration and four API settings.

The installer rejects `config.analytics`. Keep the settings outside `installation.json` and reapply them after each render.

- With Helm, pass an additional values file after `<instance>.values.json`. Use `backend.extraEnv` and read
  `Analytics__ApiSecret` from a Kubernetes Secret with `valueFrom.secretKeyRef`.
- With Compose, find the release name in `deployment.json`. Add a private `env_file` to the `<release>-api` service
  in an override file. Pass it with a second `-f` after `compose.json` for both `config --quiet` and `up -d`.
  Keep the GA4 secret out of the shared runtime file, which a separate worker can also read.

## A console for operators, and Support

People's reports arrive in Accounts (`/moderation`), and bug reports in the mailbox that you name. [Administration](https://github.com/jagveerllc/administration), a
separate service, can take both over: it has a console for the people who run the installation, and a public Support site where
people follow their case and appeal. [Include Administration](administration-installation.md) shows how to add it with Compose or Helm.

## Limit sign-ups

Creating an account and "Forgot password" send an email to whatever address someone types, and Keycloak doesn't count them.
Let your proxy or load balancer refuse one internet address that sends more than about 30 `POST` requests an hour to
`/realms/jagveer/login-actions/registration` and `/realms/jagveer/login-actions/reset-credentials`. Whoever guesses
passwords is locked out by Keycloak already, and Accounts limits the requests to its own API.

## Upgrade

1. Back up both control databases, every app's database and files, and the secrets. Try restoring them somewhere else.
2. Change the digests in `installation.json` and render into a new directory.
3. Compare the two directories, then deploy the same way. The databases migrate themselves.

- Keep `installationId` and every instance ID.
- To change what a bundle covers or costs, add a new one and take the old one off sale. People who bought it keep it.
- Before you turn off Chaox's server runs or Ayrport's processing, stop new work and let the running work finish.
- Taking an app out of the file doesn't remove its sign-in clients, data or subscriptions. Close its sales first
  ([instances.md](instances.md#prices-and-paid-access)).
- To go back, deploy the previous directory. If the new version changed a database, restore the backup too.

## After a restore

Keep traffic, writes and outbound work paused. If an app has read past the last committed
[account deletion](api.md#account-deletion-feed-v1account-deletions) in Accounts, its next read gets
`409 deletion-cursor-ahead`. The app keeps its cursor and retries. Look for `read deleted accounts` in the worker log.
Never lower a cursor or let new writes catch up to it. Equal positions cannot detect IDs reused for different people.

In isolation, compare the retained deletion IDs and subjects with a trusted pre-restore copy and each app's
deletion records. Keep subjects out of logs. Reconcile any differences under an authorized recovery procedure,
let the worker retry, and check that every expected deletion has finished (`ErasedAt`) before reopening.
This check depends on retaining all deletions. Filtered or compacted feeds can have legitimate gaps.

## See also

[configuration.md](configuration.md) has every setting of Accounts, [instances.md](instances.md) who gets into which app,
and [marketplace.md](marketplace.md) the sale of single works, which is off by default.
The optional [self-service creator marketplace](creator-marketplace.md) requires delegated staff review
and compatible product instances.
