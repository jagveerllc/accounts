# Local development

How to work on the hosted SaaS on your machine. There are three loops; pick the smallest one that covers your change.

| Loop | Use it for | Where |
|---|---|---|
| **1. The app's own repository** | Its tests, its migrations and what it can show with a stand-in for Accounts | The app's CONTRIBUTING.md |
| **2. The hosted stack** | An app as people use it, with hot reload (`DEV_APP=<app>`): sign-in, workspaces and roles, plans and limits, usage, links to the account center; and the control plane itself, with the apps around it (`DEV_APP=accounts`) | This directory |
| **3. The charts** | Templates, values and their schema | Each chart's `ci/template-assertions.sh`, with `helm lint` of its `ci/*-values.yaml` |

The rest of this page is loop 2.

## The hosted stack

`make up` runs everything from `stack/compose.saas.yaml` (the same stack the end-to-end test uses) in the compose
project `saas-dev`: Keycloak with the production realm (`identity/`), the control plane and account center, stripe-mock
with stripe-state, Mailpit, the stub models and every app built from its checkout. Caxadia's Chat and Xygnal's web
research and connected delivery are off in this stack.

`make up DEV_APP=<app>` leaves that app's containers out, so you run it on the host with hot reload while everything
else stays in containers. `DEV_APP=accounts` does the same for the account center and its API.
`make up APPS="arxtic ayrport"` runs only those apps, and needs only their checkouts.

You need Docker Desktop, GNU Make, Node 22.22.3+ in the 22.x series, the .NET 10 SDK, and the checkouts of the apps
next to this repository (`make clone-siblings` clones whatever is missing with `gh`). From a git worktree or another
layout, set `REPOS_DIR` to the folder that holds them (or `<APP>_DIR` for each).

`make up` gets the shared packages that each checkout locks. They come from a private registry until they are published:
the top of `cloudbuild/packages.py` lists the settings it needs.

```bash
cd dev
make clone-siblings      # once
make up                  # everything in containers; prints every URL (make urls prints them again)
make seed                # accounts, the team Acme, plans and credit
open http://localhost:17610   # Arxtic; sign in as bob@example.com / dev-password-bob
```

Every URL, with its login, is in [What's running](#whats-running).

| Command | What |
|---|---|
| `make up [DEV_APP=<app>\|accounts] [APPS="arxtic ayrport"]` | Builds what changed and starts the stack, without `DEV_APP`'s containers and with only the apps in `APPS` (default: all six). Run it again after pulling app changes: containers always run what the checkouts hold |
| `make seed` | Creates what's missing of the seed below. Safe to run again |
| `make urls` | Prints every URL and login (the [What's running](#whats-running) list) |
| `make host-env DEV_APP=...` | Prints the environment for `DEV_APP`'s API on the host |
| `make host-api DEV_APP=...`, `make host-spa DEV_APP=...` | `dotnet watch` and `ng serve` for `DEV_APP` with that environment |
| `make host-collab DEV_APP=arxtic` | Arxtic's collab service from its checkout, with that environment |
| `make logs [SERVICE=accounts-api]`, `make ps` | Logs (follows) and status |
| `make down` | Stops everything and keeps the data |
| `make reset` | Stops everything and deletes the data (`down -v`); then `make up` and `make seed` |

## One app on the host (`DEV_APP`)

1. `make up DEV_APP=arxtic`. Arxtic's backend, worker, collab and frontend containers are stopped and removed; the
   rest starts. `export DEV_APP=arxtic` saves typing it each time.
2. `make seed`, if this stack hasn't been seeded yet.
3. Terminal 1: `make host-api DEV_APP=arxtic`. It runs `dotnet watch --project Arxtic.Api` in `../../arxtic/backend` with
   the environment from `make host-env`. Or do it yourself:

   ```bash
   eval "$(make -s host-env DEV_APP=arxtic)"
   cd ../../arxtic/backend && dotnet watch --project Arxtic.Api      # http://localhost:5080
   ```

   The environment is the containers' configuration with localhost URLs: `App:Role=all` (the worker runs in the API
   process), PostgreSQL on `localhost:17602`, Keycloak and the account center as below, the service API (`/v1`, which
   is cluster-internal in production) on `localhost:17601`, and the stub model (Arxtic's own, on 17691). For Arxtic
   it also has the collab service's URL (`http://localhost:8081`) and secrets, and a link signing secret.
4. In terminal 2, run `make host-collab DEV_APP=arxtic`. It builds `packages/doc-core` and `collab/` in the
   checkout and starts the collab service (`/collab` on :8080, its internal API on :8081).
   Without it Arxtic can't create or open documents (502 `collab-unavailable`).
   Once `doc-core` is built, run `make host-spa DEV_APP=arxtic` in terminal 3. It runs `npm ci` once and
   `ng serve` in `../../arxtic/spa/arxtic` (http://localhost:4200, proxying `/api` to :5080 and `/collab` to :8080).
5. Open http://localhost:4200 and sign in. Edits to the API are applied while it runs (`dotnet watch` restarts it
   for edits hot reload can't apply); the SPA reloads in the browser.
6. To switch apps, stop all three processes and run `make up DEV_APP=chaox`: Arxtic's containers come back and Chaox's go.
   `make up` without `DEV_APP` puts every app back in containers.

The realm's product clients accept `http://localhost:4200/auth/callback` next to each container's URL, and the account
center's `App:ReturnUrlOrigins` includes `http://localhost:4200`, so the account center's "Back to Arxtic" links come
back to the app on the host. These are development-only values in `overlay.yaml`; the production realm's defaults are
unchanged.

**Chaox on the host** uses the cloudrunner container (published on 17644) for checks and server runs, and MinIO.
With `DEV_APP=chaox` the cloudrunner calls back to the API at `http://host.docker.internal:5080/api`.
After `make up DEV_APP=chaox`, run `make host-api DEV_APP=chaox` in one terminal. The frontend container
normally serves `/player`, so also start the sandboxed player in a second terminal from the Chaox checkout.

```bash
(cd player && npm ci && npm run build)
(cd sandbox && npm ci && npm run vendor && npm run build)
node sandbox/test/server.mjs
```

In a third terminal, from `accounts/dev`, start the SPA with
`CHAOX_PLAYER_URL=http://127.0.0.1:17715 make host-spa DEV_APP=chaox`. The player server uses ports 17715
and 17716. See the Chaox README for the local toolchain.

**Caxadia on the host** (`make up DEV_APP=caxadia`) runs its API on http://localhost:5085 (`HOST_CAXADIA_API_PORT`,
where its SPA's `proxy.conf.json` sends `/api`, `/mcp` and `/read`), with its jobs in the API process, and its SPA on
http://localhost:4200 like the other apps (`make host-spa` runs `ng serve --port 4200`; Caxadia's own `npm start`
uses 4205). An agent removed in the account center stops within ten minutes, or when you restart the API.

**Ayrport on the host** (`make up DEV_APP=ayrport`) runs its API on http://localhost:5084 (`HOST_AYRPORT_API_PORT`,
where its SPA's `proxy.conf.json` sends `/api`; `make host-api` runs it without its launch profile) and its SPA on
http://localhost:4200. Storage and processing are local, in the checkout's git-ignored `data/`, and game origins are
`http://g-l<launch id>.games.ayrport.localhost:5084` (use a Chromium browser, which resolves `*.localhost`).

**Xygnal on the host** (`make up DEV_APP=xygnal`) runs its API with its worker on http://localhost:5080 and its SPA on
http://localhost:4200. Its key ring is in the checkout's git-ignored `tmp/keys`.

## The account center on the host (`DEV_APP=accounts`)

The control plane from this repository: its API with every background worker (claim sync, Keycloak events,
reservation expiry, billing) and the account center SPA, against the containerized Keycloak, PostgreSQL,
stripe-state and Mailpit, with the apps in containers.

1. `make up DEV_APP=accounts`. The `accounts-api` and `accounts-web` containers are stopped and removed. The apps now
   call the internal APIs at `http://host.docker.internal:5280/v1` and link to the account center at
   http://localhost:4200, and they start without waiting for the control plane.
2. Terminal 1: `make host-api DEV_APP=accounts`: `dotnet watch --project Accounts.Api` in `../backend` (API on
   http://localhost:5280) with the environment from `make host-env DEV_APP=accounts`. That's the container's
   configuration with localhost URLs: PostgreSQL on 17602 (it migrates on start), Keycloak's Admin API on 17680,
   Mailpit's SMTP on 17626, stripe-state on 17611, and the example catalog.
3. Terminal 2: `make host-spa DEV_APP=accounts`: `ng serve` in `../spa/accounts` (http://localhost:4200, which proxies
   `/api` to :5280).
4. `make seed` (it finds the account center on the host), then open http://localhost:4200 and sign in. The apps'
   account links come back to the host.

The realm's `account-center` client accepts `http://localhost:4200/auth/callback` next to the container's URL, as the
product clients do.

## What's running

All on 127.0.0.1, with the ports in `dev.env` (the end-to-end test's ports minus 1000, so both stacks can run at once).
A variable in your environment or on the make command line wins. `make urls` prints the same list.

**Apps** (sign in with a [seeded account](#seeded-accounts))

| URL | What | Variable |
|---|---|---|
| http://localhost:17610 | Arxtic | `ARXTIC_PORT` |
| http://localhost:17620 | Biostox | `BIOSTOX_PORT` |
| http://localhost:17630 | Chaox | `CHAOX_PORT` |
| http://localhost:17660 | Caxadia | `CAXADIA_PORT` |
| http://localhost:17640 | Ayrport; games on `http://g-l<launch id>.games.ayrport.localhost:17640` | `AYRPORT_PORT` |
| http://localhost:17670 | Xygnal | `XYGNAL_PORT` |
| http://localhost:17600 | Account center (account.jagveer.com; `/api` goes to the control plane) | `ACCOUNTS_PORT` |
| http://localhost:5080, :4200 | `DEV_APP`'s API (`dotnet watch`) and SPA (`ng serve`) on the host; Caxadia's API is on :5085, Ayrport's on :5084 | `HOST_API_PORT` (`HOST_CAXADIA_API_PORT`, `HOST_AYRPORT_API_PORT`), `HOST_SPA_PORT` |
| http://localhost:5280, :4200 | The account center on the host (`DEV_APP=accounts`): API and SPA | `HOST_ACCOUNTS_API_PORT`, `HOST_SPA_PORT` |

**Sign-in and email**

| URL | What | Login | Variable |
|---|---|---|---|
| http://localhost:17680/realms/jagveer/account | The Jagveer account page (Keycloak with the production realm, as login.jagveer.com): profile, password, sessions | a seeded account | `KEYCLOAK_PORT` |
| http://localhost:17680/admin/ | Keycloak's admin console (realm `jagveer`) | `admin` / `admin` | `KEYCLOAK_PORT` |
| http://localhost:17625 | Mailpit: every email Keycloak and the control plane send (verification, invitations, password resets); SMTP on localhost:17626 | | `MAILPIT_PORT`, `MAILPIT_SMTP_PORT` |

**Services**

| URL | What | Login | Variable |
|---|---|---|---|
| http://localhost:17601 | The control plane API itself; `/v1` is its service API (cluster-internal in production) | the products' service tokens | `ACCOUNTS_API_PORT` |
| http://localhost:17611/_e2e/state | stripe-state, Stripe in development (in front of stripe-mock): checkouts, subscriptions, webhooks | | `STRIPE_PORT` |
| http://localhost:17641 | MinIO, Chaox's object storage | `minioadmin` / `minioadmin` | `MINIO_PORT` |
| http://localhost:17690/_calls | The stub model: every AI call Biostox and Chaox make | | `MODEL_PORT` |
| http://localhost:17691/_calls | Arxtic's stub model (its checkout's `test/stub-model`): every AI call Arxtic makes | | `ARXTIC_MODEL_PORT` |
| http://localhost:17644 | Chaox's cloudrunner: checks and server runs, each a Python subprocess of its container | | `CHAOX_CLOUDRUNNER_PORT` |
| localhost:17602 | PostgreSQL: databases `keycloak`, `accounts`, `arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox`, `xygnal`, each with an owner of the same name and password (Caxadia's media are in its database) | `postgres` / `postgres` | `POSTGRES_PORT` |

The public websites (jagveer.com and the products' sites) are in a repository that isn't open source. With a checkout of it
at `MARKETING_DIR`, `make up` builds and runs them too, and `make urls` lists them.

`HOST_API_PORT`, `HOST_CAXADIA_API_PORT`, `HOST_AYRPORT_API_PORT`, `HOST_ACCOUNTS_API_PORT` and `HOST_SPA_PORT` are the repositories' own
defaults (`launchSettings.json`, `proxy.conf.json`), so one app (or the account center) runs on the host at a time.

## Seeded accounts

`make seed` creates them through Keycloak's Admin API with verified emails, signs each in once so the control plane
provisions it, and buys the plans the way a customer would (Checkout in stripe-state, then Stripe's signed webhooks;
the helpers are shared with the end-to-end test in `stack/lib.mjs`).

| Account | Password | In Acme |
|---|---|---|
| `alice@example.com` | `dev-password-alice` | Owner |
| `bob@example.com` | `dev-password-bob` | Member |
| `carol@example.com` | `dev-password-carol` | Viewer |

- **Acme** (`/w/acme`): Team · All Apps · Monthly with 3 seats (alice and bob take two; Viewers take none), and $25
  of credit. All Apps includes Caxadia's Team tier, so alice can connect an agent there: a Member agent takes the
  third seat. (A stack seeded before this had 2 seats, and plan changes don't run against stripe-state: `make reset`
  and seed again for the third.)
- **alice's Personal workspace**: Pro · Chaox · Monthly, and $10 of credit.
- bob's and carol's Personal workspaces stay on Free, with $5 of included usage a month across all the apps.

Re-running `make seed` resets the passwords and tops the credit back up; it leaves plans and memberships that exist.
To register more accounts, use "Create account" on any sign-in page; the verification email is in Mailpit.

## Real AI

By default every app uses a stub model, which answers instantly with fixed text and token counts (Arxtic's builds
its block patches from the prompt). With
`GEMINI_API_KEY` set in your shell, `make up` and `make host-env` switch the apps to Gemini (`GEMINI_MODEL`, default
`gemini-3.5-flash-lite`):

```bash
export GEMINI_API_KEY=...            # never in a file in this repository
make up REAL_AI=chaox                # only Chaox uses Gemini; the default is all three
```

To point one app elsewhere, set `<APP>_AI_PROVIDER`, `<APP>_AI_BASE_URL`, `<APP>_AI_MODEL` and `<APP>_AI_API_KEY` (for
example `ARXTIC_AI_PROVIDER=openai ARXTIC_AI_BASE_URL=http://host.docker.internal:11434/v1 ARXTIC_AI_MODEL=llama3.2` for
Ollama on the host). The key only travels in the environment: `make host-env` prints `$GEMINI_API_KEY` for your shell
to expand, never the key, and nothing writes it to a file (`make config` prints the resolved compose file, keys
included, to the terminal only). Real usage is metered like the stub's.

## Performance on an Intel Mac

- **Edit on the host, run the rest in containers.** `dotnet watch` and `ng serve` are much faster natively than in a
  container with bind-mounted sources; the stack's containers run prebuilt images and need no file sharing.
- **Docker Desktop memory.** The stack takes about 2 GB when idle (Keycloak and the control plane are the largest)
  and more while Chaox's cloudrunner runs a simulation. 8 GB for Docker Desktop is enough for it, the host app and a
  browser, and also for the end-to-end stack running next to it (about 4 GB for both).
- **First start.** The first `make up` builds about sixteen images and the websites (Chaox's frontend downloads Pyodide and
  its wheels, and its cloudrunner installs the simulations' Python packages), which takes a long while on this
  hardware. Later starts reuse the build cache: about 1 to 2 minutes, most of it waiting for Keycloak and the .NET
  services to be healthy.
- **Chaox server runs.** Simulations are Python and need no build. The cloudrunner runs one server run at a time
  (`PROCESS_MAX_CONCURRENCY=1`) and two checks; Chaox's player runs simulations in the browser.
- **Tools.** Install Node, .NET and command-line tools from their official installers or release binaries rather
  than Homebrew formulas that build from source.
- `make down` instead of `make reset` keeps the databases, so you don't have to seed again.

## Troubleshooting

- **"Invalid parameter: redirect_uri"** at Keycloak: the realm doesn't know the URL you came from. `make up` re-applies
  the realm with the current ports (`make logs SERVICE=keycloak-config-cli`); the host SPA must be on
  `HOST_SPA_PORT`.
- **A port is in use**: change it in your environment (`ACCOUNTS_PORT=27600 make up`) or in `dev.env`, and run `make up`
  again so the realm and the links follow.
- **`make seed` can't reach the control plane**: the stack isn't up or healthy yet (`make ps`), or, with
  `DEV_APP=accounts`, `make host-api DEV_APP=accounts` isn't running.
- **`keycloak-config-cli` can't sign in (401) after updating**: the stack's development secrets were renamed
  (`stack…`), and Keycloak keeps the bootstrap admin it was first started with. `make reset` once.
- **The app says "Setting up your account…"** for more than a few seconds: the control plane hasn't written the claim
  (`make logs SERVICE=accounts-api`).
- **`caxadia-backend` can't connect to its database** after updating: the PostgreSQL volume was created before
  Caxadia joined the stack, and `stack/postgres/init.sql` only runs on a new volume. `make reset`, or create it in
  place: `docker compose -f dev/compose.yaml exec postgres psql -U postgres -c "CREATE ROLE caxadia LOGIN PASSWORD
  'caxadia'" -c "CREATE DATABASE caxadia OWNER caxadia"`, then `make up` again. The same goes for `ayrport-backend`
  (role and database `ayrport`) and `xygnal-backend` (`xygnal`).
- **Changes in the account center don't show in the app**: tokens carry the claim and live 5 minutes. Reload the app
  after the token expires, or sign out and in.
- **"Usage limit reached"**: the workspace's pool is empty. Free Teams have no included usage; use Acme or a Personal
  workspace, or top up with `make seed`.
- **Checkout or webhooks fail in `make seed` after a restart**: stripe-state keeps Checkout Sessions in memory only.
  Plans already bought stay in the control plane's database; run `make seed` again, or `make reset` to start over.
- **The host API can't connect to PostgreSQL or Keycloak**: run it with the environment from `make host-env` (an
  `appsettings.Development.json` connection string to `localhost:5432` wins otherwise).
- **`dotnet watch ❌ Failed to read '.../obj\Debug/net10.0/staticwebassets.development.json'`** on macOS: a harmless
  message from the .NET 10 SDK; the API still starts and hot reload works.
- **Chaox server runs never finish with Chaox on the host**: start the stack with `make up DEV_APP=chaox`, so the
  cloudrunner calls back to the host (the API also polls it, so a lost callback only delays the result).
- **Anything else**: `make logs SERVICE=<service>`, the screenshots and checks in `e2e/README.md` "When something fails",
  and `make reset`.
