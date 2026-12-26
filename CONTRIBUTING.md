# Contributing to Accounts

Bug reports, fixes, documentation and features are all welcome. By participating you agree to the
[Code of Conduct](CODE_OF_CONDUCT.md). Report security problems as [SECURITY.md](SECURITY.md) says, never in an
issue. For a larger change, open an issue before you build it. [CLAUDE.md](CLAUDE.md) has the layout and the rules, and
[docs/architecture.md](docs/architecture.md) says how the code is built.

## Development setup

You need the .NET 10 SDK, Node.js 22.22.3 or later in the 22.x series and Docker with Compose v2.

The shared `@jagveer/*` and `Jagveer.Platform.*` packages come from a private registry until they are published. Run
`python3 -I cloudbuild/packages.py` in a fresh checkout and again when its npm login has expired (an hour). The top of
the script lists the settings it needs. To build the images with Compose, also set `NPMRC="$HOME/.npmrc"`.

Start PostgreSQL, Keycloak and stripe-mock, then the API and the account center in two more terminals:

```bash
docker compose up -d --wait postgres keycloak stripe-mock
dotnet run --project backend/Accounts.Api    # http://localhost:5280
(cd spa/accounts && npm ci && npm start)     # http://localhost:4200
```

Sign in as `alice@example.com` with `dev-password-alice`. To work on Accounts with the apps around it, use the
[hosted development stack](dev/README.md).

## Checks

| Task | Command |
|---|---|
| Backend and account center | `./test.sh` |
| PostgreSQL and Stripe tests too | `ACCOUNTS_TEST_POSTGRES="Host=localhost;Port=15433;Username=accounts;Password=accounts" ACCOUNTS_TEST_STRIPE_MOCK=http://localhost:12111 dotnet test backend/Accounts.slnx` |
| Account center | `(cd spa/accounts && npm run format:check && npm run lint && npm run typecheck && npm test -- --watch=false && npm run build)` |
| Add a migration | `backend/scripts/add-migration.sh <Name>` |
| Scripts | `node --test scripts/*.test.mjs` |
| Charts | `helm lint --strict` with each chart's `ci/base.yaml`, if it has one, and each of its `ci/*-values.yaml`, then `charts/accounts/ci/template-assertions.sh` and `charts/identity/ci/template-assertions.sh` |
| The realm | [identity/README.md](identity/README.md) |
| Every app together | [e2e/README.md](e2e/README.md) |
| Shell scripts | `git ls-files '*.sh' \| xargs shellcheck -x` |

Add or update tests for behaviour you change, and the guide in `docs/` that describes it. A new setting needs a validated
option with a safe default, a row in `docs/configuration.md`, the chart (`values.yaml`, `values.schema.json`,
`_helpers.tpl`) and `compose.yaml`. The format of the `workspaces` claim is pinned by golden files, because every app
reads it. [Conventional Commits](https://www.conventionalcommits.org/) are encouraged.

Something that an app needs too belongs in the shared packages. Files that say they are a copy, such as
`cloudbuild/lib.sh`, come from the shared packages' repository, with the versions of the images and of the .NET
libraries. Change them there.

There are no pull-request builds: run the checks that your change touches before you ask for a review.

## CI and releases

CI and publishing run on Google Cloud Build, not on GitHub Actions. The triggers pass the registry, the reports
bucket and the source connection; the configs never name them.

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

## License

By contributing, you agree that your contributions are licensed under the [AGPL-3.0](LICENSE), the license of this
project.
