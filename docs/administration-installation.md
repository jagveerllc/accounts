# Include Administration in a self-hosted installation

An optional top-level `administration` section in the version 2 installation file adds a private
operator service and a separate public Support site. Existing installations keep their current routes
unless you opt in. Use a dedicated image digest, three different HTTPS hostnames, two independent
reviewers and a monitored email address. A named specialist or custodian must also be a reviewer.
These lists apply to every configured queue. Narrow them per queue in the final private registration.

```json
{
  "operatorOrigin": "https://operators.example.org",
  "supportOrigin": "https://help.example.org",
  "internalOrigin": "https://operations.internal.example.org",
  "fallbackEmail": "help@example.org",
  "source": "https://source.example.org/cooperative/administration/v1",
  "digest": "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
  "reviewers": ["first-reviewer", "second-reviewer"],
  "specialists": ["first-reviewer", "second-reviewer"],
  "custodians": ["second-reviewer"],
  "memberSignIn": true
}
```

Run `node scripts/installation.mjs check FILE` and `node scripts/installation.mjs render FILE NEW_DIRECTORY`.
The output is private installation material. Keep it out of version control. The installer records the
issuer, clients, image and database backup prefix in `operations.json`. Store the selected image at
`<registry>/images/administration-backend`. The digest in this example is illustrative.

1. Apply the identity configuration as with every change of the installation. The renderer turns on the operators' client, with
   its password and authenticator app, and with `memberSignIn` the one of Support
   ([Administration in the realm](../identity/README.md#administration)). Let each operator sign in there once and set up the
   authenticator app before their subject is in the settings.
2. Create a dedicated PostgreSQL database named `administration`, restrict the three database roles
   and verify backups. Complete processor, service, conflict and dispatch settings as described in Administration's
   `docs/support.md`. Keep operator grants, private routing keys and the migration login off the public service.
3. Install it one of two ways:
   - **Compose** reads `secrets/administration-operator.json`, `secrets/administration-support.json` and
     `secrets/administration-migrate.json`. Start with the generated `administration-*.template.json` files and add a
     `ConnectionStrings.Database` value for the corresponding role to each. The migration must succeed before either site
     starts. Each service has its own network and needs routed access to its dependencies. Proxy loopback port 5290 only on
     the protected operator origin, and port 5292, which other services call, only on the restricted private service origin.
     Port 5291 serves Support.
   - **Helm** takes `administration.values.json` for the Administration chart. Create the Secret `administration-secrets` with
     `database-password` and the keys that the chart's values name, and add your gateway or ingress and the network policy's
     entries in a second values file.
4. Check the public fallback with scripts and sign-in disabled. Test independent reviewer access,
   active Team ownership, routing, preservation and mailbox coverage. Switch the existing support
   link only when that deployment is verified. Products still require explicit provider grants,
   a matching SDK and a reconciled migration before changing the source of moderation decisions.

The public directory includes a general intake option. It lists individual instances only when
installation admission and instance admission are open and the instance is listed. Never identify
private installations in the general queue name. With member sign-in enabled,
the server-only `HistoryOnly` IDs allow authorized participants to access existing cases even
when the instance is missing from the public intake form. Without member sign-in, provide a
staffed fallback for case access and appeals before enabling private in-app routing. The renderer
rejects links and custom navigation targeting either private host.

## Discover owner decisions

Set `ProfileSupport:OwnerKey` for the public Support server and a distinct
`ProfileSupport:ReviewerKey` for the private reviewer service. Keep both independent of
the reporting service credential. Only expose the internal routes over private HTTPS.
`POST /internal/support/v1/{instance}/owned` uses the owner key and receives the authenticated
subject plus a nullable `workspaceId` cursor. It returns only up to 100 current owner workspace
IDs and a `more` flag. No member details, case data or contact information are exchanged.
The Support service uses the result to locate decisions and rechecks `/owns` on each read,
download and appeal. A role change must take effect without waiting for an account token refresh.
Verify owner access and non-owner denial in the intended deployment.
