# End-to-end test of the hosted stack

The whole hosted stack running together in docker compose, and a test that drives it like users would. The stack
is defined once, in `stack/compose.saas.yaml`, and shared with local development (`dev/`, dev/README.md):
`e2e/compose.saas.yaml` runs it as the compose project `saas-e2e` on the ports below.

- Keycloak with the **production realm as code** (`identity/`), applied by keycloak-config-cli and the
  admin-permissions script, with local URLs for every client;
- the **control plane**: the account center, the usage ledger, the claim sync and Keycloak event workers, and
  billing against stripe-mock;
- **the six apps** built from their checkouts, each with its sign-in client and its service client. Arxtic has its
  collab service (documents' real-time editing) and its own stub model. Caxadia Chat stays off: the test exercises its
  metering directly through the service client with fixed token counts.

The stack uses development-only settings. Run these commands from the Accounts repository root.

## Run it

You need Docker with compose, Node.js 22.22.3+ (22.x) or 24.15+ (24.x), Chrome, and `playwright-core` (any recent version), plus checkouts of
`arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox` and `xygnal` next to this repository (or set `ARXTIC_DIR`,
`BIOSTOX_DIR`, `CAXADIA_DIR`, `CHAOX_DIR`, `AYRPORT_DIR` and `XYGNAL_DIR` to absolute paths). The test builds
whatever those checkouts hold. Set `CHROME` to the path of your Chrome or Chromium executable.

```bash
python3 -I cloudbuild/packages.py . ../arxtic ../biostox ../caxadia ../chaox ../ayrport ../xygnal
export NPMRC="$HOME/.npmrc"
docker compose -f e2e/compose.saas.yaml up -d --build --wait --wait-timeout 1800
npm install --prefix /tmp/pw --no-save playwright-core
PLAYWRIGHT_CORE=/tmp/pw/node_modules/playwright-core \
CHROME="${CHROME:?Set CHROME to your browser executable}" \
  node e2e/run.mjs
# Stop it, keeping the database and other volumes.
docker compose -f e2e/compose.saas.yaml down
```

Add `-v` to `down` only to discard all data in this test stack.

- The first build takes a while (eighteen images; Chaox's frontend downloads Pyodide and its wheels, and its
  cloudrunner installs the simulations' Python packages). Later starts take about two minutes.
- Each run registers new accounts, so it can run again on the same stack.
- It prints one line per check and a table per scenario, and exits 1 if anything failed. Screenshots go to
  `E2E_OUT` (default: a new temp directory, printed at the end).
- Scenario 7, a Chaox server run (a batch run in the cloudrunner), takes about half a minute after the purchase.
- Scenarios 1 and 8 pause the `accounts-api` container for a few seconds (`docker pause`), so they need the Docker
  CLI and the compose project name `saas-e2e` (`E2E_PROJECT`). `E2E_PAUSE=0` skips the pause (and the checks that
  need it).
- Scenarios 10 and 11 restart the `caxadia-backend` container, because Caxadia asks about a team's agents and plan at
  most every ten minutes. Scenario 11 also waits for a cancelled plan's period end, 45 s ahead.
- Scenarios 12 and 13 (Ayrport) register their own user, so `E2E_ONLY=12,13` runs them alone, against a stack that
  needs only the control plane, Keycloak, Mailpit, stripe-mock and Ayrport:
  `docker compose -f e2e/compose.saas.yaml up -d --build --wait mailpit stripe-state accounts-web ayrport-frontend`.
  Scenario 13 waits for a period end 30 s ahead. The game they publish is Ayrport's sample (`examples/web-game` in
  its checkout).
- To check both deletion paths independently of scenarios 1–13, use `E2E_ONLY=14,15`.
- Scenario 14 (account deletion) registers its own two users too, so `E2E_ONLY=14` runs it alone, against the whole
  stack (every product erases the account). It waits for the products to read the account-deletion feed (once a
  minute; Ayrport every 10 s, then 30 s before it erases; Xygnal every five minutes), and checks their databases through
  `docker exec` in the `postgres` container (the compose project `saas-e2e`, `E2E_PROJECT`); without docker those
  checks pass with "not checked".
- Scenario 15 (team deletion) registers its own user too, so `E2E_ONLY=15` runs it alone, against the whole stack. Arxtic,
  Biostox, Caxadia, Chaox and Xygnal ask the control plane about their teams every five minutes, so it waits up to about six
  minutes for them, and checks their databases the same way.
- Scenario 16 (reports, blocks and profiles) makes its own people, so `E2E_ONLY=16` runs it alone, against a stack that needs only
  the control plane, Keycloak, Mailpit, stripe-mock and Caxadia. An app hears of a change within 30 seconds.
- Scenarios 17 (settings) and 18 (bug reports) make their own person, so `E2E_ONLY=17,18` runs them alone, against the whole stack.

Everything listens on 127.0.0.1. The ports can be changed with these variables, for compose and `run.mjs`
alike (`run.mjs` takes the URLs: `ACCOUNTS_URL`, `ARXTIC_URL`, ...):

| URL | What | Port variable |
|---|---|---|
| http://localhost:18600 | Account center (`/api` goes to the API) | `ACCOUNTS_PORT` |
| http://localhost:18601 | The control plane API itself, for `/v1` (the usage, workspace service and entitlement APIs) | `ACCOUNTS_API_PORT` |
| http://localhost:18610 | Arxtic | `ARXTIC_PORT` |
| http://localhost:18620 | Biostox | `BIOSTOX_PORT` |
| http://localhost:18630 | Chaox | `CHAOX_PORT` |
| http://localhost:18660 | Caxadia | `CAXADIA_PORT` |
| http://localhost:18640 | Ayrport; games on `http://g-l<launch id>.games.ayrport.localhost:18640` | `AYRPORT_PORT` |
| http://localhost:18670 | Xygnal | `XYGNAL_PORT` |
| http://localhost:18680 | Keycloak (admin console: `admin` / `admin`) | `KEYCLOAK_PORT` |
| http://localhost:18625 | Mailpit: every email Keycloak and the control plane send | `MAILPIT_PORT` |
| http://localhost:18641 | MinIO (Chaox's object storage) | `MINIO_PORT` |
| http://localhost:18690 | The stub model's call log (`/_calls`): Biostox and Chaox | `MODEL_PORT` |
| http://localhost:18691 | Arxtic's stub model's call log (`/_calls`; `run.mjs` takes `ARXTIC_MODEL_URL`) | `ARXTIC_MODEL_PORT` |
| http://localhost:18611 | stripe-state's test controls (`/_e2e/...`) | `STRIPE_PORT` |

## What runs

| Service | What |
|---|---|
| `postgres` | One server with the `keycloak`, `accounts`, `arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox` and `xygnal` databases (`stack/postgres/init.sql`) |
| `keycloak`, `keycloak-config-check`, `keycloak-config-cli`, `keycloak-admin-permissions` | `identity/Dockerfile`, and the production realm applied the way `compose.identity.yaml` applies it. No development users: the test registers its own |
| `mailpit` | SMTP for Keycloak (verification emails) and the control plane (invitations) |
| `accounts-api`, `accounts-web` | The control plane with `Email:Provider=smtp`, `Billing:Provider=stripe` and the example catalog |
| `stripe-mock`, `stripe-state` | Stripe's API mock, and a test-only layer in front of it (below) |
| `model` | `stack/model-stub.mjs`: an OpenAI-compatible model with deterministic answers and `usage` token counts for Biostox and Chaox |
| `arxtic-model` | Arxtic's own stub model (`test/stub-model/server.mjs`, mounted read-only from its checkout): block patches that verify, 1,000 + 200 tokens a call |
| `arxtic-backend`, `arxtic-worker`, `arxtic-collab`, `arxtic-frontend` | Arxtic's API, worker, collab service and web app, with development secrets |
| `biostox-backend`, `biostox-worker`, `biostox-frontend` | Biostox |
| `chaox-backend`, `chaox-frontend`, `chaox-cloudrunner`, `minio`, `minio-init` | Chaox `main` as its `compose.yaml` runs it: the standalone cloudrunner (subprocesses, one run at a time; not a sandbox) and recordings in MinIO |
| `caxadia-backend`, `caxadia-frontend` | Caxadia (jobs and media in its backend) |
| `ayrport-backend`, `ayrport-frontend` | Ayrport, uploads processed locally (the processor as a child process) into a volume, and every game origin served through the frontend's nginx |
| `xygnal-backend`, `xygnal-frontend` | Xygnal (its workers in the backend) |

### The catalog

The control plane uses `deploy/catalog.example.json` as is, as `compose.yaml` does. Its keys are the ones each
app reads (its `docs/workspaces.md`). The scenarios read plan limits and meter rates from the catalog.
They expect Free to include $5 of usage for a Personal workspace and $0 for a team, and Arxtic to offer
`ai`, `public_pages`, `agents` and `source_hooks` in every tier. The Chaox test requests one minute more
than Free allows (31 minutes with this catalog), which must still fit on Pro.

## What it covers

Each scenario's full checks are in the comment above it in `run.mjs`.

| # | Scenario | Checks |
|---|---|---|
| 1 | Registration | A new user registers through Keycloak, verifies the email and gets the same Personal workspace in every app once the control plane provisions the account. Each app refuses another app's token. |
| 2 | Team and roles | A team, an emailed invitation and role changes reach every app after a token refresh; a Viewer can't edit. |
| 3 | Usage | AI in Arxtic, Biostox and Chaox reserves and commits against the control plane, and the account center's Usage page shows each charge. |
| 4 | Limits | A Free team is on its members' own included usage: while that is used up, the same AI actions answer 402 `usage-limit`, and what is used in the team is charged in the member's Personal workspace. |
| 5 | Billing | Checkout for Team · Arxtic with signed webhooks (ignored with plain stripe-mock, applied with stripe-state) raises the team's claim; a duplicate and a bad signature are refused. |
| 6 | Return links | The apps' links open the account center with `product`, `workspace` and `return` and come back; other origins get no return link, and `/v1` isn't served publicly. |
| 7 | Server run | Free's run-time limit refuses a long Chaox server run; after Pro · Chaox it runs and is charged in `cloud_cpu_seconds`. |
| 8 | Caxadia: a new account | Caxadia answers 409 `account-not-ready` until the control plane has the account. Then the person chooses a handle, and it opens the Personal workspace and meters through its service client. |
| 9 | Caxadia Pro | An article is published on Free. Pro · Caxadia adds the paid badge. |
| 10 | Caxadia Team and agents | A Caxadia team gets seats, an invited member and agents up to the seat cap; badges follow membership, and removing an agent in the account center revokes it. |
| 11 | Caxadia downgrade | Cancelling Team to its period end takes the team's badges away. Its agent, its publishing and its articles go on. |
| 12 | Ayrport: publishing right | A new account can publish 25 games on Free. Ayrport checks the entitlement API for the higher limit immediately after upgrading to Pro. The test publishes and launches a game. |
| 13 | Ayrport: serving losses | A cancelled plan and a deleted team each give one `serving_lost` event at the right moment, and Ayrport unpublishes their games. A Free team can publish. |
| 14 | Account deletion | Account deletion waits while she is a team's only Owner, then erases her in every product; the shared team keeps its content. |
| 15 | Team deletion | A Team deleted in the account center is hidden at once and erased by each product's next sweep. |
| 16 | People | With Caxadia: a changed profile, a reported post that a moderator hides and an appeal brings back, and a block set in the app and ended in the account center each reach the other side. |
| 17 | Settings | A theme chosen in the account center is there in every app, and what is chosen in one app is there in a second browser, but not in another app. |
| 18 | Bug reports | "Report a bug" in the menu of the account center and of every app emails the installation's address, with a screenshot and the browser's logs. |

### Billing and stripe-mock

The control plane never trusts a webhook payload: for every event it reads the Checkout Session, subscription and
invoice again from Stripe. stripe-mock is stateless. It answers every read with the same sample object: a
subscription of customer `cus_QXg1o8vcGmoR32` whose price has no lookup key, and a Checkout Session in payment
mode that isn't paid. So with plain stripe-mock:

- **Covered:** prices by lookup key, customer creation, the Checkout Session with the right mode, customer,
  `client_reference_id`, line item and seats, signature verification, redelivery, and the outcomes
  `not-paid` (`checkout.session.completed`) and `customer-mismatch` (`customer.subscription.created`,
  `invoice.paid`): the workspace stays Free whatever the payload says.
- **Not possible:** the re-read can never return the workspace's own customer (stripe-mock gives each new
  customer a random ID) or a catalog price, so no workspace can become Team.

`stack/stripe-state.mjs` sits between the control plane and stripe-mock (`Stripe:ApiBase`) and closes that gap without
touching the control plane: it forwards every request to stripe-mock and remembers the customers and Checkout
Sessions the control plane creates. Its test control `POST /_e2e/checkout/sessions/{id}/complete` does what
Stripe does when the customer pays, making an active subscription and a paid `subscription_create` invoice from
stripe-mock's own samples. Reads of those objects then answer consistently, so the real webhook handling (re-read,
sync, entitlements, claim revision, ledger grant) runs as in production. The account center's Cancel and Resume
update such a subscription there (`cancel_at_period_end`), and two more controls play what Stripe does later:
`POST /_e2e/subscriptions/{id}/period-end` moves the current period's end (a test clock), and
`POST /_e2e/subscriptions/{id}/end` ends a subscription set to cancel (status `canceled`, `ended_at`). The control
plane has no test hooks for billing besides the development credit grant, and none were added. The Checkout and webhook helpers are in
`stack/lib.mjs`, which `dev/seed.mjs` uses too.

## What it doesn't cover

- **Google sign-in.** Google needs a real OAuth client; the realm's Google identity provider is off.
- **Real Stripe.** No hosted Checkout page, card payments, 3D Secure, customer portal, invoices, renewals, failed
  payments, plan changes or on-demand meter events. Plan changes (`/billing/changes`) would update a subscription
  that stripe-mock answers with its sample; they aren't run here. The API tests run them against an in-memory Stripe
  (`FakeStripe`), Ayrport's serving across them included (`AyrportPlanChangeTests`). docs/billing.md describes
  testing against a Stripe test account by hand.
- **Live AI.** The stub models answer instantly with fixed text and token counts. This stack leaves Caxadia Chat off.
- **Arxtic beyond documents, live sections and usage**: sharing, public pages, agents and MCP, connectors and
  source hooks, the assistant and email. Arxtic's own end-to-end suite covers them; the stack leaves its connectors,
  hooks and email off, as a hosted deployment does until it sets them up.
- **Caxadia.** Personal tokens and [Accounts connections](../docs/connectors.md) have separate permissions.
  See Caxadia’s `e2e/` suite for its two workspace modes, media and moderation.
- **Chaox beyond server runs and the AI agent's hand-over**: reservation extensions of long runs, sweeps, browser
  runs in the player, data files, the agent's own checks and runs, MCP, and model calls from runs (`cx.llm`, off as in
  prod). Chaox's own tests cover them.
- **Reports, blocks and profiles in the other apps.** Scenario 16 uses Caxadia. Chaox and Ayrport read the same feeds with the same
  shared packages, and their own suites cover what they hide.
- **Emails that an app sends** through Accounts, such as a summary: the API tests and the apps' own suites cover them.
- **Ayrport.** Direct publication, later suspension, player saves, sharing and media are covered separately
  from this stack. See Ayrport’s `test/e2e/` suite and `docs/publishing.md`.
- **Deployment wiring.** The Gateway, TLS and hostnames, NetworkPolicies that keep `/v1` cluster-internal, the
  Helm charts and the realm Job. Here `/v1` is only kept off the account center's nginx.
- **Development-only settings.** Keycloak runs on plain HTTP, `App:Environment=Development` turns on the control
  plane's credit grant endpoint and allows `Stripe:ApiBase`, and Mailpit accepts SMTP without TLS.

## CI

[`cloudbuild/e2e.yaml`](../cloudbuild/e2e.yaml) runs this on Cloud Build before a production release, or by hand. The substitutions `_ARXTIC_REF`,
`_BIOSTOX_REF`, `_CAXADIA_REF`, `_CHAOX_REF`, `_AYRPORT_REF` and `_XYGNAL_REF` choose each app's branch, release tag
(`vX.Y.Z`) or full commit SHA (each defaults to `main`), and `_ONLY=14,15` repeats only those scenarios. The build clones
the app repositories with read tokens from the build project's GitHub connection, so no token is stored anywhere. It runs
on a 32-vCPU machine and takes about 20 minutes; the screenshots go to `reports/e2e-screenshots/` in the build's folder of
the reports bucket. Maintainers start it, for a commit that is pushed.

## When something fails

- `docker compose -f e2e/compose.saas.yaml logs <service>`; the API logs each webhook's outcome and every claim
  sync.
- The screenshots in `E2E_OUT`.
- Mailpit (http://localhost:18625) has every email; stripe-state's `/_e2e/state` lists the customers and sessions.
- A stack that ran many times keeps every test account. `down -v` starts over.
