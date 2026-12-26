# CLAUDE.md

Guidance for Claude Code (and other coding agents) working in this repository.

The Jagveer control plane (AGPL-3.0-only): accounts, workspaces (Personal and Team), members and roles, invitations, the
catalog of apps and plans, billing (Stripe), the usage ledger, email, reports, and the sign-in realm with the `workspaces`
claim. The account center is its UI. Every app needs it: Arxtic, Ayrport, Biostox, Caxadia, Chaox and Xygnal.

Read [docs/architecture.md](docs/architecture.md) before changing the backend and
[docs/saas-design.md](docs/saas-design.md) for what the service promises. The [README](README.md#read-on)
lists the other guides.

## Layout

```text
backend/            .NET 10 solution (Accounts.slnx)
  Accounts.Domain/         Entities and rules (roles, seats, ledger, plan changes)
  Accounts.Application/    MediatR commands and queries, a handler and validator per file; one folder per area; workers
  Accounts.Infrastructure/ EF Core (PostgreSQL) and migrations, Keycloak Admin API, email, Stripe
  Accounts.Api/            Minimal API endpoints, the two JWT schemes, ProblemDetails, Program.cs
  Accounts.StripeBootstrap/ scripts/stripe-bootstrap: the catalog's Stripe objects (owner-run)
  Accounts.Tests/          xUnit: domain, API (SQLite, signed JWTs, FakeStripe), golden claims; opt-in PostgreSQL and stripe-mock
spa/accounts/       Angular 22 account center (standalone components, signals, Tailwind 4)
identity/           Keycloak: image, themes, the production realm as code, its tests (identity/README.md)
charts/             Helm charts accounts and identity (values.schema.json, ci/ values, ci/template-assertions.sh)
docker/             Dockerfiles and nginx templates
deploy/             Example catalog, installation and marketplace files, the development realm
scripts/            installation.mjs (self-hosting), marketplace.mjs, compose-smoke.mjs, *.test.mjs
stack/              The whole hosted stack in compose, defined once; e2e/ (the end-to-end test) and dev/ (local
                    development) both include it
cloudbuild/         ci.yaml (checks.sh), images.txt, e2e.yaml (e2e.sh); the other files are copies from the shared packages
docs/               Guides
```

## Commands

```bash
python3 -I cloudbuild/packages.py            # first: the locked shared packages, and an hour's npm login
./test.sh                                    # backend and frontend tests

# The account center on http://localhost:8300 (alice@example.com / dev-password-alice)
NPMRC="$HOME/.npmrc" docker compose up -d --build --wait
# or only what it needs, with the API and the SPA on the host
docker compose up -d --wait postgres keycloak stripe-mock
dotnet run --project backend/Accounts.Api    # http://localhost:5280
(cd spa/accounts && npm ci && npm start)     # http://localhost:4200

# The backend with its PostgreSQL and Stripe tests, which are skipped without these
ACCOUNTS_TEST_POSTGRES="Host=localhost;Port=15433;Username=accounts;Password=accounts" \
  ACCOUNTS_TEST_STRIPE_MOCK=http://localhost:12111 dotnet test backend/Accounts.slnx
(cd spa/accounts && npm run format:check && npm run lint && npm run typecheck && npm test -- --watch=false && npm run build)
backend/scripts/add-migration.sh <Name>      # after a model change; check-migrations.sh fails without it
node --test scripts/*.test.mjs
charts/accounts/ci/template-assertions.sh && charts/identity/ci/template-assertions.sh

# In headless Chrome against that compose stack (PLAYWRIGHT_CORE and CHROME: see the script)
node scripts/compose-smoke.mjs

make -C dev up DEV_APP=arxtic && make -C dev seed    # every app, one of them on the host (dev/README.md)
```

`cloudbuild/ci.yaml` names every check that CI runs. The end-to-end test of all the apps runs before a production release
([e2e/README.md](e2e/README.md)).

## Conventions

- Use the words of saas-design.md 12.2 (Account, Workspace, Personal workspace, Team, Member, Role, Seat, Tier, Usage,
  Credit, Included usage) in code, screens and docs.
- Commands and queries are `sealed record`s with their handler and FluentValidation validator in the same file. Role checks
  live in the domain (`Workspace`), never in an endpoint.
- Create answers 201 with the entity. Deletes and actions without a result answer 204. JSON is camelCase with lowercase
  enum strings.
- A rule that refuses something throws `DomainException(kind, code, message)`. Every code is in docs/api.md (a test
  checks), and the message is a sentence for the person.
- A setting is a typed option bound with `ValidateOnStart`, with a safe default, a row in docs/configuration.md, the chart
  (values, schema, `_helpers.tpl`) and compose. Nothing reads raw `configuration["..."]`.
- Schema changes are EF Core migrations. API tests run on SQLite, so SQL that only PostgreSQL has stays in
  `Infrastructure`.
- Every worker must be safe to run twice at once.
- The claim's format is pinned by golden files. Change it only on purpose, together with the apps.
- The account center has no build-time configuration (`/api/config`) and no inline scripts. Pages use `rxResource` with
  `<app-loading>` and `<app-load-error>`, `OneAtATime` for actions and `Confirmation` for dialogs. Every route has a title.
  `?return=` counts only for origins in `App:ReturnUrlOrigins`.
- Shared code is in `jagveerllc/packages`: design, Angular and .NET packages, and the originals of the build scripts, lint
  rules and image digests that are copied here. Change it there. Its `CLAUDE.md` and `docs/standards.md` say what belongs
  there and how to upgrade.
- CI is Cloud Build ([CONTRIBUTING.md](CONTRIBUTING.md#ci-and-releases)). A new check goes into `checks.sh` under `cb_check`. Scripts that
  call a published port run through `cb_host_run`.
- Treat every app the same. A difference belongs in the catalog, not in code that names an app.

## Don'ts

- Don't commit secrets, `.env` or `config/appsettings.extra.json`.
- Don't route `/v1` publicly (Gateway, Ingress or nginx).
- Don't turn on `App:Environment=Development` anywhere real: it maps the credit grant endpoint and allows
  `Stripe:ApiBase`.
- Don't call Stripe from tests or CI: use `FakeStripe` or stripe-mock. Don't put Stripe IDs in the catalog, only lookup
  keys.
- Don't define the stack twice: change `stack/compose.saas.yaml`; `dev/overlay.yaml` only adds what it needs.
- Don't put development values (the host URLs of `dev/`) into the realm's defaults.
- Don't reuse Keycloak's built-in client names `account` and `account-console`.
- Don't commit a package archive or a `resolved` address for `@jagveer/*`.
