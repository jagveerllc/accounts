# Jagveer Accounts

The self-hostable control plane and account center for Arxtic, Biostox, Caxadia,
Ayrport, Chaox and Xygnal. People manage their profile, Personal workspace, Teams,
invitations, usage and billing here. The API also provisions accounts from
Keycloak and supplies the products with workspace access and plan information.

Accounts is licensed under [AGPL-3.0-only](LICENSE). See the [source offer and distribution notes](NOTICE) before deploying a modified version.

This guide follows `main`. See the [changelog](CHANGELOG.md) for changes
since the last tagged release.

To run Accounts and the apps yourself, see [Self-hosting](docs/self-hosting.md). If you have an account and want to join a team,
change a plan or download your data, see [Use your account](docs/account-guide.md).

## Run the account center

The shared `@jagveer/*` and `Jagveer.Platform.*` packages come from a private registry until
they are published. `cloudbuild/packages.py` gets the locked versions. Run it in a fresh checkout
and again when its npm login has expired (an hour). The top of the script lists the settings it needs.

With Docker and Compose v2, run this from the repository root.

```bash
python3 -I cloudbuild/packages.py
NPMRC="$HOME/.npmrc" docker compose up -d --build --wait
```

Open <http://localhost:8300> and sign in as `alice@example.com` with
`dev-password-alice`. Create a Team, invite a member and review the
workspace’s Members, Usage and Billing pages. **Your account** is where you
manage notifications, download your account data and review the impact of
deleting your account. Alice also runs the installation: her account menu has
**Instance access** and **Reports**.

If a session expires during checkout, **Sign in** resumes the same account
center page. Configure the [app links and allowed
origins](docs/configuration.md#app) per environment.

| Local service | Default address or port |
|---|---|
| Account center | <http://localhost:8300> |
| Keycloak development realm | <http://localhost:8380> |
| API readiness | <http://localhost:8301/health/ready> |
| PostgreSQL | `localhost:15433` |
| Stripe mock | `localhost:12111` |

This stack uses local demo credentials, logs email and calls stripe-mock.
It needs no Stripe account. For a simulated purchase that changes the plan,
use the [hosted development stack](dev/README.md). To stop the standalone services while
keeping the database volume, run `docker compose down`.

## Choose a development setup

- **Accounts on the host.** With the .NET 10 SDK and Node.js 22.22.3 or later in
  the 22.x series, start the dependencies with
  `docker compose up -d --wait postgres keycloak stripe-mock`. Run
  `dotnet run --project backend/Accounts.Api` in one terminal and
  `(cd spa/accounts && npm ci && npm start)` in another. Open
  <http://localhost:4200>. The web app proxies API requests to port 5280.
- **Multiple apps.** The [hosted Compose stack](stack/compose.saas.yaml) runs the
  shared realm with local URLs, the control plane and the product checkouts.
  From `dev/`, run `make up` and `make seed`. Use
  `APPS="chaox ayrport"` to run only some of the apps and
  `DEV_APP=accounts` to develop the account center on the host.
- **Identity only.** Follow the [realm guide](identity/README.md) to work
  on the Keycloak image, themes, clients and realm configuration.

Run `./test.sh` for backend and frontend tests. The [development commands](CLAUDE.md#commands)
cover opt-in PostgreSQL and Stripe mock tests and packaging, and [CONTRIBUTING.md](CONTRIBUTING.md) says how to send a change.
The [hosted end-to-end suite](e2e/README.md) drives real sign-in, Team access,
AI usage, publishing, plan changes and deletion across every app.

## CI and releases

CI and publishing run on Google Cloud Build, not on GitHub Actions. The triggers pass the registry, the reports
bucket and the source connection; the configs never name them. There are no pull-request builds.

| Event | Config | What it does |
|---|---|---|
| Push to `main` | [`ci.yaml`](cloudbuild/ci.yaml) | Backend tests with PostgreSQL and stripe-mock (results in the reports bucket), the SPA's lint, type check and tests, the images of [`images.txt`](cloudbuild/images.txt), both charts, the shell scripts, no secrets in the files or the history, the compose files and `dev/`'s tooling, the compose smoke test in headless Chrome, and Keycloak with the realm applied and its smoke tests. Every revision must pass its own checks. |
| Push to `main` | [`publish.yaml`](cloudbuild/publish.yaml) | `accounts-backend`, `accounts-frontend` and `accounts-keycloak` tagged `sha-<sha7>` for staging, and `main` unless a newer push is building |
| Tag `vX.Y.Z` on `main` | [`release.yaml`](cloudbuild/release.yaml) | The three images as `X.Y.Z`, `X.Y` and `latest`, then the `accounts` and `identity` charts as `X.Y.Z` |
| Tag `vX.Y.Z-rc.1` on `main` | [`release.yaml`](cloudbuild/release.yaml) | The same at `X.Y.Z-rc.1`, without moving `X.Y` or `latest` |
| By hand | [`e2e.yaml`](cloudbuild/e2e.yaml) | The [hosted end-to-end suite](e2e/README.md) against the app repositories |

`lib.sh`, `publish.yaml`, `release.yaml` and `release-aliases.py` are copies of the shared packages' repository, as are the
digests of all images: change them there.

Images are `linux/amd64` only. There are no GitHub Releases: notes stay in the [changelog](CHANGELOG.md), and a tag on
a commit that isn't on `main` fails the release build.

## Reference

- [Use your account](docs/account-guide.md): teams, plans, payments, email and your data, for the people who sign in.
- [Self-hosting](docs/self-hosting.md): installing Accounts and the apps from one file.
- [Configuration](docs/configuration.md): every setting, the [chart](charts/accounts) and what the realm must provide.
- [Instances and app access](docs/instances.md): several copies of one app, and who gets into each.
- [Billing](docs/billing.md): Stripe setup, prices, the customer portal, webhooks and renewals.
- [Creator sales](docs/marketplace.md): the optional marketplace, off by default.
- [Assistant connections](docs/connectors.md): how ChatGPT, Claude, Gemini and others connect to an app.
- [API](docs/api.md): the account center's routes, the internal APIs for the apps, the claim and every error code.
- [Platform design](docs/saas-design.md): the words we use, roles, seats, plans, usage and the life of an account.
- [Architecture](docs/architecture.md): how the code is built, for people changing it.
- [Agents](docs/agents.md): an app's agents as members of a Team.
- [Identity](identity/README.md): the sign-in pages, clients and realm.
- [Local development](dev/README.md) and the [end-to-end test](e2e/README.md) of all the apps together.
