# Identity (Keycloak)

Sign-in for the Jagveer SaaS: one Keycloak realm, `jagveer`, shared by Arxtic,
Ayrport, Biostox, Caxadia, Chaox and Xygnal. This directory has everything Keycloak needs:

| Path | What |
|---|---|
| `Dockerfile` | The `accounts-keycloak` image: Keycloak optimized for PostgreSQL, health and metrics on port 9000, themes and realm files baked in, runs as uid 1000 |
| `themes/` | Login themes: `jagveer`, which extends Keycloak's `keycloak.v2` with the apps' UI kit (surfaces, Inter and Space Grotesk, inputs, buttons; `css/jagveer.css`) and the neutral Jagveer accent, and `arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox` and `xygnal`, which only swap the logo and accent colours (`css/accent.css`), copied from the shared packages, and a few messages. `ayrport` also has a look of its own (`css/ayrport.css`), like its app. `administration` is the operators' sign-in: the `jagveer` look, without Google and new accounts |
| `realm/jagveer.yaml` | The realm as code, applied by keycloak-config-cli. Every host and client secret is an environment variable; the Google and SMTP secrets come from Keycloak's vault |
| `realm/scripts/` | Run around keycloak-config-cli. Before: `prepare.sh` checks the secrets (`check-secrets.sh` refuses unsafe ones) and writes the realm, with an installation's own instances when it names them (`instances.sh`). After: `admin-permissions.sh` gives `accounts-admin` its fine-grained admin permissions |
| `dev/` | Development accounts and vault files, only for `compose.identity.yaml` |
| `tests/smoke.sh` | Smoke tests against a running Keycloak (CI runs them) |
| `scripts/user-token.sh` | Gets a user's access token from the command line |
| `password-blacklists/` | `common-passwords.txt`, the realm's list of common passwords, from SecLists (MIT, `LICENSE.SecLists`); `scripts/common-passwords.py` rebuilds it |

Related: `compose.identity.yaml` at the repository root, the Helm chart in
`charts/identity`, and CI in Cloud Build (`cloudbuild/checks.sh identity`, run by `cloudbuild/ci.yaml`).

Pinned versions (bump the tag and the digest together):

| Image | Version | Where |
|---|---|---|
| `quay.io/keycloak/keycloak` | `26.8.4-2@sha256:d6fa62cd…` | `Dockerfile` |
| `docker.io/adorsys/keycloak-config-cli` | `6.5.1-26.5.5@sha256:0955d98c…` | `compose.identity.yaml`, `charts/identity/values.yaml`, `stack/compose.saas.yaml` |

keycloak-config-cli 6.5.1 is built against Keycloak 26.5.5. CI tests it against the pinned server above.
Version 6.6.0 fails on a variable that holds a list, as the redirect URIs do
([adorsys/keycloak-config-cli#1796](https://github.com/adorsys/keycloak-config-cli/issues/1796)), and Dependabot
ignores 6.6 and later until that's fixed.

## Multiple instances on one realm

Without `realm.instances` the realm has the six products, one of each. An
installation that runs some of them, or one more than once, lists every
instance it runs. The renderer ([Self-hosting](../docs/self-hosting.md)) supplies the
whole list. For direct Helm use, `charts/identity/ci/instances-values.yaml` shows three
Ayrport communities and one Arxtic deployment. Keep `realm.clients.accountCenter.appUrls`
as a single canonical HTTPS origin and leave the per-product app URLs empty.

```yaml
realm:
  displayName: Studio
  clients:
    accountCenter:
      appUrls: [https://accounts.example.org]
  instances:
    poetry-garden:
      productId: ayrport
      origin: https://poetry.example.org
      name: Poetry Garden
    gallery:
      productId: ayrport
      origin: https://gallery.example.org
      name: Visual Arts
```

The instance key is permanent and must match its Accounts catalog key. Keep
the canonical ID for an existing deployment when adopting a registry. Treat
each addition as a new client and review the diff before applying. Each
origin has one callback under `/auth/callback` and one logout target at `/`.
The instance login theme shows the active client's display name. Shared
accounts keep the same issuer and subject. Only the intended instance's
workspace attribute is visible in its tokens.

| Binding | Poetry example | Gallery example |
| --- | --- | --- |
| Browser client and token audience | `poetry-garden` | `gallery` |
| Protected user attribute | `workspaces_poetry-garden` | `workspaces_gallery` |
| Service client | `poetry-garden-service` | `gallery-service` |
| Key in the existing realm Secret | `poetry-garden-service-client-secret` | `gallery-service-client-secret` |
| Variable in Compose's private clients file | `POETRY_GARDEN_SERVICE_CLIENT_SECRET` | `GALLERY_SERVICE_CLIENT_SECRET` |

Assign fresh, distinct alphanumeric credentials to each service and to
`accounts-admin`. Share each service credential only with its own product
deployment. Rotate one by updating the realm Secret and its product Secret,
running the configuration Job with `configCli.forceImport=true` and rolling
the affected instance. Verify that the old secret is rejected and its sibling
can still obtain tokens. Allow previously issued access tokens to expire or
revoke affected sessions. Keep IDs and issuer stable for a hostname change.
Update the app, Accounts links and return origins, and realm together, then
test that the former callback is refused. Config CLI leaves omitted clients
in place. Retirement requires explicit session revocation, removal of API
bindings and review of obligations and profile attributes before disabling
the identity client. Never recycle a retired ID.

When preparing a Compose realm offline, the renderer passes
`REALM_INSTANCES=gallery:ayrport,poetry-garden:ayrport` to
`realm/scripts/prepare.sh`. It writes a file with unresolved substitutions.
The config container takes `<ID>_ROOT_URL`, `<ID>_REDIRECT_URIS`,
`<ID>_POST_LOGOUT_REDIRECT_URIS`, optional `<ID>_DISPLAY_NAME` and a
service credential per instance. Uppercase the ID and replace hyphens with
underscores in these variable names. Use the validated installation
renderer for URL and display values. Config CLI performs substitutions
before it parses YAML.

From the Accounts root, run `bash identity/tests/products.sh` for the product
selections and six duplicate pairs, and run
`bash charts/identity/ci/template-assertions.sh` for the generated bindings.
To exercise PKCE and client credentials end to end, build the dev image with
`docker compose -f compose.identity.yaml build identity-keycloak` and run
`bash identity/tests/instances-live.sh`, which CI does too. This test uses a disposable database
and loopback port 18284. It checks same-subject workspace isolation, role
and audience scoping, callback and refresh rejection, service credentials
and the login destination. It rotates a service credential and changes the
redirect origin of a different client before cleaning up the test stack.

## Run it locally

```bash
docker compose -f compose.identity.yaml up --build
```

- Keycloak: http://localhost:8280. Admin console: http://localhost:8280/admin/
  (`admin` / `admin`).
- Mailpit: http://localhost:8325 shows every email Keycloak sends (verification,
  password reset). Keycloak signs in to it with SMTP auth, the password coming
  from the vault.
- Both listen on 127.0.0.1 only. `KEYCLOAK_PORT` and `MAILPIT_PORT` change the
  ports.
- Three one-shot services apply the realm and exit: `identity-config-check`,
  then `identity-config-cli` (`realm/jagveer.yaml`, then `dev/`), then
  `identity-admin-permissions`. Re-apply after editing the realm with
  `docker compose -f compose.identity.yaml run --rm identity-config-cli` (the
  others run with it or don't need re-running).
- The vault is `dev/vault/`, one file per key named `jagveer_<key>`, or the
  directory in `IDENTITY_VAULT_DIR`. Google sign-in is off unless you set
  `GOOGLE_ENABLED=true` and `GOOGLE_CLIENT_ID`, and put the client secret in
  `jagveer_google-client-secret`.
- `docker compose -f compose.identity.yaml down -v` deletes everything.

The products' web apps sign in with redirect URIs
`http://localhost:4200/auth/callback` (ng serve) or
`http://localhost:8080/auth/callback`, and authority
`http://localhost:8280/realms/jagveer`.

### Development accounts

| Email | Password | `workspaces_*` attributes |
|---|---|---|
| `alice@example.com` | `dev-password-alice` | A personal workspace in each product (Pro in Caxadia), and the team "Acme" (admin) in Caxadia and Chaox |
| `bob@example.com` | `dev-password-bob` | None |

Development client secrets: `dev-arxtic-service-secret`,
`dev-biostox-service-secret`, `dev-caxadia-service-secret`, `dev-chaox-service-secret`, `dev-ayrport-service-secret`,
`dev-xygnal-service-secret` and `dev-accounts-admin-secret`. The master realm's bootstrap service account is
`bootstrap-admin` / `dev-bootstrap-admin-secret`.

### Get tokens

A service client's token (client credentials):

```bash
curl -s http://localhost:8280/realms/jagveer/protocol/openid-connect/token \
  -d grant_type=client_credentials -d client_id=chaox-service \
  -d client_secret=dev-chaox-service-secret | jq -r .access_token
```

A user's token for a product client. The script signs in through the login form
the way a browser does (authorization code with PKCE), so no test client is
needed:

```bash
identity/scripts/user-token.sh alice@example.com dev-password-alice chaox
identity/scripts/user-token.sh --json bob@example.com dev-password-bob arxtic   # all tokens
```

Decode one with
`source identity/tests/lib.sh; jwt_payload "$token" | jq .`.

The control plane's admin client:

```bash
token=$(curl -s http://localhost:8280/realms/jagveer/protocol/openid-connect/token \
  -d grant_type=client_credentials -d client_id=accounts-admin \
  -d client_secret=dev-accounts-admin-secret | jq -r .access_token)
curl -s -H "Authorization: Bearer $token" \
  "http://localhost:8280/admin/realms/jagveer/users?email=alice@example.com&exact=true" | jq .
```

### Tests

```bash
identity/tests/smoke.sh                     # against compose.identity.yaml
RERUN_CONFIG_CLI="docker compose -f compose.identity.yaml run --rm -e IMPORT_CACHE_ENABLED=false identity-config-cli &&
  docker compose -f compose.identity.yaml run --rm identity-admin-permissions" \
  identity/tests/smoke.sh                   # also checks that re-applying changes nothing
charts/identity/ci/template-assertions.sh   # chart behaviour
```

The smoke tests create and delete their own accounts. They check:

- service client tokens are for `accounts-api` (`aud`) and carry no roles.
- Caxadia's access tokens carry `caxadia_actor: "human"` (ID tokens and the
  other products' tokens don't), and its sign-in page uses the `caxadia` theme;
- each `workspaces_<product>` attribute written with `accounts-admin` (one of
  them ~8 KB) comes back unchanged as the `workspaces` claim of that product's
  access token, with nothing from the other products, and not in ID tokens or
  userinfo;
- refresh tokens work once, and `offline_access` is refused;
- users can't see or change `workspaces_*` through the account REST API, the
  update-profile form or the registration form;
- registration sends a verification email, the verified account can sign in,
  and `accounts-admin` can read the `REGISTER` event;
- whoever registers somebody else's address gets nothing from it (see [Sign-in](#sign-in)),
  and nobody can change the address of their account;
- `accounts-admin` can't map roles or impersonate, no account holds a
  `realm-management` role, and the Admin API write is in the admin events;
- the operators' sign-in asks for a password and an authenticator app's code each
  time, whatever session the browser has, and Support's tokens name nobody;
- Google's sign-in (a second realm takes Google's place) asks for the code when the
  account has an authenticator app, and only then;
- the realm settings, and that re-applying the realm changes nothing;
- the page about [age and terms](#age-and-terms), when it is on: with a password and with
  Google, declining it, agreeing, and not being asked again. Accounts from before aren't asked.

## The realm

Settings:

- Access tokens live 5 minutes. Refresh tokens rotate: each works once, and
  reusing one fails with `invalid_grant`. No client offers `offline_access`
  (requesting it fails with `invalid_scope`), so apps must ask for
  `openid profile email` only.
- SSO sessions last 1 day idle and 14 days at most, or 14 and 30 days with
  "Remember me".
- Email verification is on (links last a day), and so is brute-force
  protection (10 failures, then an increasing wait of up to 15 minutes).
- Registration uses the email as the username. The password policy is at least
  10 characters, not the username or email, and not one of the 143,539 common
  passwords in `password-blacklists/common-passwords.txt`, in any case.
- User events are kept 3 days: `REGISTER`, `LOGIN` and the other account and
  security events in `enabledEventTypes`. The control plane polls `REGISTER`
  and `LOGIN` to provision new accounts. Admin events (every
  Admin API change, without request bodies) are kept 30 days as the audit
  trail.
- The realm's `admin-cli` client has the password grant off.

With email verification on, Keycloak 26.8 asks for the password after the
email is verified: the registration form has no password fields. Its template
still looks for one, so the browser console shows a script error there. It has
no effect.

### Clients

| Client ID | Type | Purpose |
|---|---|---|
| `arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox`, `xygnal` | public, authorization code with PKCE S256 | Product web apps. Login theme: the product's own |
| `account-center` | public, authorization code with PKCE S256 | The account center (`account.example.com`). Login theme `jagveer`. Its fixed home URL `/account` returns from security settings |
| `arxtic-service`, `biostox-service`, `caxadia-service`, `chaox-service`, `ayrport-service`, `xygnal-service` | confidential, client credentials only | The apps' servers calling the control plane's service API (`/v1`) |
| `accounts-admin` | confidential, client credentials only | The control plane: reads `REGISTER` and `LOGIN` events and writes the `workspaces_*` attributes through the Admin API |
| `accounts-api` | bearer-only | The control plane API as a resource server, the audience of the apps' service clients |
| `administrator` | public, authorization code with PKCE S256, off by default | The operators' console of [Administration](#administration). Login theme `administration` |
| `support` | public, authorization code with PKCE S256, off by default | Sign-in at Support, Administration's public site. Login theme `jagveer` |

Keycloak's own `account`, `account-console`, `admin-permissions`, `broker`,
`realm-management` and `security-admin-console` clients are unchanged;
`admin-cli` only loses the password grant.

What each client's tokens carry:

| Client | `aud` | Roles | Default client scopes | Protocol mappers |
|---|---|---|---|---|
| `arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox`, `xygnal` | its own client ID | none (full scope off) | `basic acr web-origins profile email`; no optional scopes | `workspaces`, `<client>-audience`; `caxadia` also `caxadia-actor` (hardcoded claim `caxadia_actor: "human"`, access tokens only) |
| `account-center` | `account-center` only | none | `basic acr web-origins profile email`; no optional scopes | `account-center-audience` |
| the six `<app>-service` clients | `accounts-api` | none | `basic service_account` | `accounts-api-audience` |
| `administrator` | `administration-api` only | none | `basic acr web-origins`; no optional scopes | `administration-api-audience` |
| `support` | `support-api` only | none | `basic web-origins`; no optional scopes | `support-api-audience` |
| `accounts-admin` | `realm-management` and the realm's Admin API URL (`<host>/admin/realms/jagveer`) | `realm-management`: `query-users`, `view-events` | `basic roles service_account kc-admin-api` | none (`kc-admin-api` adds the Admin API audience) |

The control plane takes the app from the service client's name (`azp`), and lets it act for that app only.

- The `scope` claim of a product token is `openid profile email`.
- `aud` is a string when it has one value and an array otherwise; JWT libraries
  accept both.
- Service tokens have `azp` and `client_id` set to the calling client. The
  control plane maps `arxtic-service` to `arxtic`, and so on.

### `workspaces`

- **One attribute per product.** The control plane writes `workspaces_arxtic`,
  `workspaces_biostox`, `workspaces_caxadia`, `workspaces_chaox`, `workspaces_ayrport` and `workspaces_xygnal`, each holding the 12.6
  claim with only that product under `products`. That keeps each product's tokens small.
- **One mapper per product client.** `arxtic`, `ayrport`, `biostox`, `caxadia`, `chaox` and `xygnal` each have
  a User Attribute mapper named `workspaces` that reads that product's
  attribute, parses it as JSON and emits it as the claim `workspaces` in
  access tokens, and in token introspection. It's never in ID tokens or
  userinfo, and `account-center` tokens have none.
- **User profile.** These attributes can be seen and edited by admins
  only. Users can't see them in the account console or the account API, and
  forms that submit them are refused. Each has a 64 KiB length limit;
  Keycloak's default for attributes is 2048 characters.
- **How the control plane writes them:** with an `accounts-admin` token, `GET
  /admin/realms/jagveer/users/{id}`, set `attributes.workspaces_<product>` to
  a one-element list holding the JSON string, and `PUT` the whole
  representation back. A user who has never had one written has no
  `workspaces` claim in that product.
- **Token size.** The control plane includes at most 50 workspaces per
  product. With the example catalog, the full Chaox claim in
  `WorkspacesClaimTests` is about 12.8 KB of JSON. The encoded token is
  larger (about 18 KB), and actual sizes vary with names and entitlements.
  Allow room for the entire Authorization header at each proxy. For nginx,
  set `large_client_header_buffers 4 32k`.

### Admin rights of `accounts-admin`

`accounts-admin` has only the `realm-management` roles `query-users` and
`view-events`. Reading and updating users comes from a fine-grained admin
permission (Keycloak's admin permissions v2, `adminPermissionsEnabled`):
`realm/scripts/admin-permissions.sh` creates the user policy `accounts-admin`
(its service account) and the permission `accounts-admin-users` on all users
with the scopes `view` and `manage`.

Its tokens also carry Keycloak's built-in client scope `kc-admin-api`. Since
Keycloak 26.8.2 (CVE-2026-19688) the Admin API refuses a token without the
audience that scope adds (`Expected audience not available in the token`,
answered 401).

Compared with `manage-users`, it can't map roles (so it can't make anyone an
admin), change group membership or impersonate. In Keycloak 26.8 `manage`
still lets it reset passwords, set required actions, log users out and delete
or create users. keycloak-config-cli can't manage the `admin-permissions`
client, which is why a separate script (Keycloak's `kcadm.sh`) applies it.

### Sign-in

- Email and password, with SMTP settings from the environment and the SMTP
  password from the vault.
- Google, when `GOOGLE_ENABLED` is true. Google accounts are trusted as
  verified. Keycloak's default first-login flow handles a Google sign-in for an
  email that already has an account (it offers to link them, and asks for that
  account's password or a click in an email to it). An account with an
  authenticator app then gives its code, as after a password (the flow
  `after google`).
- "Forgot password?" sends an email that leads to a new password, which is then
  used to sign in.
- Registering somebody else's address gives nothing. Keycloak doesn't keep a
  password until the address is confirmed: its owner chooses one after the
  click in the email, and a browser that waits at that point stays out.
- The required actions `VERIFY_EMAIL` and `VERIFY_PROFILE` are on. Keep
  `delete_account` off in Keycloak's account console. Use the account center
  for deletion (`POST /api/account/delete`) so workspace ownership and
  billing checks run first and the products can process the deletion.

### Age and terms

An installation can ask everybody who signs up to confirm their age and to agree to its terms:
`realm.terms` in the chart, `minimumAge` in an [installation file](../docs/self-hosting.md), or the
variables `TERMS_*`. It is off by default.

- The page comes after the first sign-in, with a password or with Google, in whichever app that was. It says
  "I am at least 18, and I agree to the Terms of Service and the Privacy Policy", with links to both.
- Declining leads back to the app without a sign-in, and the next sign-in asks again. The account stays, and its owner
  can have it deleted.
- It is Keycloak's required action `TERMS_AND_CONDITIONS`. The account's attribute `terms_and_conditions` has the time of
  the agreement, in seconds since 1970.
- Accounts from before aren't asked. An account that an administrator creates is.
- Changing an address or the age doesn't ask anybody again.

### Administration

Administration is a separate, optional service: a console for the people who run the installation, and Support, a public
site. Its two clients are off until `ADMINISTRATOR_ENABLED` and `SUPPORT_ENABLED` are `true` (in the chart: an origin in
`realm.administration.consoleUrl` and `realm.administration.supportUrl`).

- **`administrator` has a sign-in flow of its own**, `administrator`: a password (level 1), then an authenticator app's code
  (level 2). Neither accepts an earlier sign-in, so the session of an app is never enough, and Google isn't offered. The tokens
  say `acr: "2"`, which the console's API requires, with the time of the sign-in.
- **Nobody is an operator through the realm.** Everyone with an account can sign in there. The console refuses each subject that its
  own settings don't name.
- **An operator who has no authenticator app yet sets one up at the first sign-in**, after the password. Do that before the console's
  settings name the subject, so that nobody who only knows the password can do it first. From then on every sign-in asks for the
  code too, with a password or with Google.
- **An operator who signs in with Google has no password.** "Forgot password?" on the sign-in page sets one.
- **A forgotten password never replaces the authenticator app.** The realm has a flow of its own for it, `forgot password`, because
  Keycloak's sets up a new app for whoever opens the email. An operator who lost the app needs somebody who runs Keycloak to
  remove the credential `otp` from the account. The next sign-in sets up a new one.
- **`support` gives a token that names nobody**: the subject, and neither a name, an address nor the workspaces.

### Environment variables

keycloak-config-cli substitutes these into `realm/jagveer.yaml`. A variable
without a default must be set, or the import fails. Values are inserted as raw
text, so the client secrets may have only letters, digits, `-` and `_`, and no
two may be the same: `realm/scripts/check-secrets.sh` refuses anything else
before keycloak-config-cli runs.

| Variable | Default | What |
|---|---|---|
| `REALM_DISPLAY_NAME` | `Jagveer` | The realm's display name; emails say "a Jagveer account" |
| `ARXTIC_ROOT_URL` | | The app's home URL, e.g. `https://arxtic.example.com` |
| `ARXTIC_REDIRECT_URIS` | | JSON list of redirect URIs, e.g. `["https://arxtic.example.com/auth/callback"]` |
| `ARXTIC_POST_LOGOUT_REDIRECT_URIS` | | Post-logout redirect URIs separated by `##`, e.g. `https://arxtic.example.com/` |
| `BIOSTOX_*`, `CAXADIA_*`, `CHAOX_*`, `AYRPORT_*`, `XYGNAL_*`, `ACCOUNT_CENTER_*` | | The same three for `ayrport`, `biostox`, `caxadia`, `chaox`, `xygnal` and `account-center` |
| `ADMINISTRATOR_ENABLED`, `SUPPORT_ENABLED` | `false` | The two clients of [Administration](#administration) |
| `ADMINISTRATOR_*`, `SUPPORT_*` | empty | The same three for them, needed with `true`. The redirect URI is the origin with a slash |
| `ARXTIC_SERVICE_CLIENT_SECRET` | | Secret of `arxtic-service` |
| `BIOSTOX_SERVICE_CLIENT_SECRET` | | Secret of `biostox-service` |
| `CAXADIA_SERVICE_CLIENT_SECRET` | | Secret of `caxadia-service` |
| `CHAOX_SERVICE_CLIENT_SECRET` | | Secret of `chaox-service` |
| `AYRPORT_SERVICE_CLIENT_SECRET` | | Secret of `ayrport-service` |
| `XYGNAL_SERVICE_CLIENT_SECRET` | | Secret of `xygnal-service` |
| `ACCOUNTS_ADMIN_CLIENT_SECRET` | | Secret of `accounts-admin` |
| `GOOGLE_ENABLED` | `true` | Google sign-in |
| `GOOGLE_CLIENT_ID` | | The Google OAuth client. Authorized redirect URI: `{KC_HOSTNAME}/realms/jagveer/broker/google/endpoint` |
| `TERMS_ENABLED` | `false` | Asks for age and agreement after a new account's first sign-in ([Age and terms](#age-and-terms)) |
| `TERMS_URL`, `PRIVACY_URL` | empty | What people agree to, needed with `true` |
| `MINIMUM_AGE` | `18` | |
| `SMTP_HOST`, `SMTP_FROM` | | Mail server and sender address |
| `SMTP_PORT` | `587` | |
| `SMTP_FROM_DISPLAY_NAME` | `Jagveer` | |
| `SMTP_REPLY_TO` | empty | |
| `SMTP_AUTH`, `SMTP_USER` | `true`, empty | |
| `SMTP_STARTTLS`, `SMTP_SSL` | `true`, `false` | |

Web origins are `+`: the origins of the redirect URIs.

### The vault

The Google client secret and the SMTP password aren't substituted. The realm
refers to them as `${vault.google-client-secret}` and
`${vault.smtp-password}`, and Keycloak reads them when it needs them from its
file vault, `/opt/keycloak/vault/jagveer_<key>` (the chart mounts them from
the realm Secret). They never pass through keycloak-config-cli or the
database, can contain any character, and can be rotated by updating the file.

### Running keycloak-config-cli

It runs between two scripts from the image: `realm/scripts/check-secrets.sh`
before it (with the same client secret variables), and
`realm/scripts/admin-permissions.sh` after it (with `KEYCLOAK_URL`,
`KEYCLOAK_CLIENTID` and `KEYCLOAK_CLIENTSECRET`). Besides the variables above,
it needs:

- `IMPORT_VARSUBSTITUTION_ENABLED=true`;
- `IMPORT_MANAGED_CLIENTSCOPE=no-delete` and
  `IMPORT_MANAGED_CLIENTSCOPEMAPPING=no-delete`. Without them, keycloak-config-cli
  deletes Keycloak's own client scopes and client scope mappings that aren't in
  the file. The file repeats the account console's mapping in case they're
  missing;
- `IMPORT_MANAGED_AUTHENTICATIONFLOW=no-delete`, for the same reason: the file has only the operators' flow;
- `IMPORT_BEHAVIORS_CHECKSUMWITHCACHEKEY=false`, so each file keeps its own
  checksum and unchanged files are skipped. `IMPORT_CACHE_ENABLED=false` forces
  a full re-apply.

The compose file and the chart set all of these. Other notes:

- It changes only what the files define. Users, including the control plane's
  `workspaces_*` attributes, are never removed.
- The realm lists Keycloak's built-in `admin-cli` (to turn its password grant
  off), so keycloak-config-cli now manages it: removing it from the file would
  delete the client.
- A second file for the same realm (like `dev/`) must only add users. A file
  that lists clients, roles or client scopes replaces those of `jagveer.yaml`.
- Substitution runs on comments too, so a comment must not contain `$(`.

## Deploying (Helm)

`charts/identity` runs this image against an external PostgreSQL, and applies
the realm with a Job after every install and upgrade: the secret check,
keycloak-config-cli and the admin permissions. The Job takes the realm files
and scripts from the image, so the realm always matches the image version. Values are documented in `charts/identity/values.yaml`. The
minimum:

```yaml
global:
  imageRegistry: registry.example.com   # the image is <registry>/images/accounts-keycloak
keycloak:
  hostname: https://login.example.com
  bootstrapAdmin:
    existingSecret: keycloak-bootstrap-admin   # client-id, client-secret (+ optional username, password)
database:
  host: 10.0.0.5
  existingSecret: keycloak-database           # database-password
realm:
  existingSecret: keycloak-realm  # *-service-client-secret, accounts-admin-client-secret (letters and digits), google-client-secret, smtp-password (vault)
  clients:
    arxtic: {appUrls: [https://arxtic.example.com]}
    biostox: {appUrls: [https://biostox.example.com]}
    caxadia: {appUrls: [https://caxadia.example.com]}
    chaox: {appUrls: [https://chaox.example.com]}
    ayrport: {appUrls: [https://ayrport.example.com]}
    xygnal: {appUrls: [https://xygnal.example.com]}
    accountCenter: {appUrls: [https://account.example.com]}
  google: {clientId: "....apps.googleusercontent.com"}
  terms: {termsUrl: https://example.com/terms, privacyUrl: https://example.com/privacy}   # optional
  smtp: {host: smtp.example.com, from: no-reply@example.com, user: apikey}
httpRoute:
  enabled: true
  parentRefs: [{name: gateway, namespace: gateway}]
  hostnames: [login.example.com]
```

- The bootstrap admin is created on the very first start only. The config Job
  signs in with its client credentials, so keep that client in the master
  realm.
- Several replicas form a cluster through the database (`jdbc-ping`, with mTLS
  between them). On a first install into an empty database, one replica may
  restart once while another creates the schema.
- The HTTPRoute or Ingress only routes `/realms/jagveer/` and `/resources/`.
  For the admin console, set `keycloak.hostnameAdmin: http://localhost:8080` and
  `kubectl port-forward` the Service, or set `routing.exposeAdminConsole`.
- Health and metrics are on the management port (9000), which is never routed.
