# Accounts

[![License: AGPL-3.0-only](https://img.shields.io/badge/license-AGPL--3.0--only-blue.svg)](LICENSE)

Accounts is where people sign in and manage their profile, teams, plans and usage for a family of open-source apps. Every
installation of these apps needs one, and one can serve all of them:

| App | What it is |
|---|---|
| [Arxtic](https://github.com/jagveerllc/arxtic) | Documents in which parts keep themselves current ([open](https://app.arxtic.ai)) |
| [Ayrport](https://github.com/jagveerllc/ayrport) | Games, stories, music and other works that run in a browser, to publish and play ([open](https://app.ayrport.com)) |
| [Biostox](https://github.com/jagveerllc/biostox) | What is studied, funded and announced in biotechnology ([open](https://app.biostox.ai)) |
| [Caxadia](https://github.com/jagveerllc/caxadia) | A social network that communities run themselves ([open](https://app.caxadia.com)) |
| [Chaox](https://github.com/jagveerllc/chaox) | Simulations in plain Python ([open](https://app.chaox.io)) |
| [Xygnal](https://github.com/jagveerllc/xygnal) | Finding the people who need what you built ([open](https://app.xygnal.ai)) |

![The Members page of a team in Accounts: a form to invite somebody, and three people with their roles.](.github/screenshot.webp)

## What it does

- **One sign-in** for every app, with [Keycloak](identity/README.md) and a page in each app's look.
- **Workspaces**: a personal one for everybody, and teams with owners, admins, members and viewers, invited by email or a link.
- **Plans and payments** with Stripe, if you want to charge ([billing](docs/billing.md)). Without Stripe, Free
  defaults to [Enterprise product limits and unlimited included usage](docs/configuration.md#catalog).
- **Usage** of all apps in one place, with included amounts, credit, alerts and a spend limit.
- **Safety**: one queue for what people report, and who gets into which app ([instances](docs/instances.md)).
- **Assistants**: ChatGPT, Claude, Gemini and others connect to an app here, with the permissions a person chooses
  ([connections](docs/connectors.md)).
- **People's own data**: they can download it, and delete their account in every app at once.

## How it fits together

```mermaid
flowchart LR
  people([People]) --> center[Account center<br>Angular]
  people --> apps[The apps]
  center & apps -- sign in --> keycloak[Keycloak]
  center --> api[API and workers<br>.NET]
  apps -- plans, usage --> api
  api --> keycloak
  api & keycloak --> db[(PostgreSQL)]
  api -. optional .-> stripe([Stripe])
```

## Run it on your computer

You need Docker with Compose v2.

```bash
git clone https://github.com/jagveerllc/accounts.git
cd accounts
docker compose up -d --build --wait    # builds everything from source, so the first time takes a while
```

Open <http://localhost:8300> and sign in as `alice@example.com` with the password `dev-password-alice`. Choose a handle,
create a team and look at its Members, Usage and Billing pages. Nothing is charged and no email is sent.

`docker compose down` stops it and keeps the data. To run it with one of the apps, follow that app's README. To run all of
them, or to work on the code, see the [development stack](dev/README.md).

## Read on

- [Self-hosting](docs/self-hosting.md): Accounts and the apps you choose, from one file, on Kubernetes or a single server.
  [Every setting](docs/configuration.md).
- [Use your account](docs/account-guide.md), for the people who sign in.
- [What the service promises](docs/saas-design.md), [how it is built](docs/architecture.md) and its [API](docs/api.md).
- [Agents](docs/agents.md) as members of a team, and [selling single works](docs/marketplace.md), which is off at first.
- [Changelog](CHANGELOG.md): what changed in each release. [Upgrade](docs/self-hosting.md#upgrade) says how to take one.
- [Contributing](CONTRIBUTING.md): the development setup, the tests and how to send a change.
- [Security](SECURITY.md): how to report a vulnerability in private. Fixes go into the latest release.

## License

Accounts is free software under the [GNU Affero General Public License, version 3 only](LICENSE) ([NOTICE](NOTICE)). You may run
it, change it and charge for it. If people use your changed version over a network, offer them its source code: the
**Source code** link in the footer is there for that ([setting](docs/configuration.md#your-installation)). The parts it shares with the apps
are in [packages](https://github.com/jagveerllc/packages), under the same license.

The name and the logo aren't covered by the license. [TRADEMARKS.md](TRADEMARKS.md) says how you may use them.
