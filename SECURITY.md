# Security policy

## Reporting a vulnerability

Please **do not** report security vulnerabilities through public issues,
discussions or pull requests.

Report them privately through GitHub:
[Report a vulnerability](https://github.com/jagveerllc/accounts/security/advisories/new)
(the repository's **Security** tab → **Advisories** → **Report a
vulnerability**).

Please include:

- the affected version (shown by `GET /api/config`) and how Accounts is deployed,
- a description of the issue and its impact,
- steps to reproduce or a proof of concept, with made-up people and data,
- any suggested fix.

You can expect an acknowledgement within a few days and an assessment within
two weeks. We'll keep you updated, coordinate a fix and a release, and credit
you in the advisory unless you prefer otherwise. Please give us a reasonable
time to release a fix before disclosing the issue publicly.

## Supported versions

Security fixes are made in the latest release. Older versions aren't patched;
upgrade to the latest release to get fixes.

## Scope and hardening notes

In scope: the API and its workers, the account center, the realm and the login
themes, the container images, the Helm charts and the Compose files in this
repository. Report a problem in Keycloak itself to the
[Keycloak project](https://www.keycloak.org/security).

Deployment choices that matter for security:

- Never route `/v1` publicly. It is the apps' service API, and whoever holds an app's client secret can ask it about the
  people and workspaces of that app.
- Keep secrets (database password, client secrets, Stripe and mail credentials) in a Secret or `.env` file, never in
  values files or images. No two client secrets may be the same.
- `App:Environment=Development` turns on an endpoint that grants credit, and lets `Stripe:ApiBase` point anywhere. Use it
  only on your own machine. The accounts and passwords in `identity/dev`, `dev/` and `compose.yaml` are for development too.
- Only the API may write the `workspaces_*` attributes in Keycloak: the apps trust the claim that is made from them.
- Names, bios and links of profiles, and what people write in reports, are untrusted text.
- The account center keeps the sign-in in the browser, so the strict Content-Security-Policy (`script-src 'self'`) matters.
- The Helm charts run every container as non-root and offer NetworkPolicies (`networkPolicy.enabled`).
