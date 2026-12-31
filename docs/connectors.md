# Connecting an assistant to a workspace

Accounts can authorize ChatGPT, Claude, Gemini, Codex or Claude Code to use any app's MCP endpoint. Each approval covers
one person, one workspace, one product and one client. The person signs in to Accounts as usual, chooses the workspace
and reviews the permissions. They can disconnect that client in **Your account → Connected apps**.
A Team connection uses that person's membership. It creates no agent profile, membership, seat or subscription.

## Operator setup

This is opt-in. Leave `Connectors:Enabled` false until the product endpoints and the account center
are ready in the same environment. Apply the Accounts migrations through the usual migration job.
The initial schema includes the optional desktop callback port. `ConnectorAccessOverlap` adds a short overlap
for Gemini servers that renew the same connection concurrently. The preceding access token keeps its own
permissions for at most one minute and never past its original expiry. Revoking the grant invalidates both.
With the [installer](self-hosting.md), set `connectors` to `true` in `installation.json` and render again.
Set an instance's `config.features.connectors` to `false` to exclude it. At least one eligible instance must
allow connections. The installer updates both the app settings and the Accounts catalog.

If you manage Helm values yourself, enable authorization in the Accounts chart and set
`config.features.connectors` to `true` in the participating app charts. In an instance catalog,
at least one product must allow connectors and be neither suspended nor retired.

```yaml
config:
  connectors:
    enabled: true
```

- `App:PublicUrl` identifies the issuer. Each supported `App:ProductLinks:<product>:AppUrl` identifies the
  product's origin. These must be HTTPS origins without paths, queries or credentials. Local development
  accepts HTTP loopback. Set at least one supported product link and use distinct origins.
- Configure the product's connector issuer to exactly match the Accounts origin, without a trailing slash.
  The resource is the product origin followed by `/mcp`. For example, `https://chaox.example.com/mcp`
  uses `https://account.example.com` as its issuer. Keep staging and production origins separate.
  Publish the product's protected resource metadata and the Accounts authorization server metadata.
  Ingress and HTTPRoute send the exact `/.well-known/oauth-authorization-server` path and the existing
  `/api` prefix to Accounts. Keep `/v1` on the internal service only.
- Local Compose reads `CONNECTORS_ENABLED` and the app origins in `ARXTIC_URL`, `BIOSTOX_URL`,
  `CAXADIA_URL`, `CHAOX_URL`, `AYRPORT_URL` and `XYGNAL_URL`. Arxtic and Ayrport have local defaults.
  Local protocol tests can inspect the returned redirect without visiting the provider.
- Each app introspects with its existing [service client](api.md#service-clients-v1). No client, redirect rule, signing
  key or dynamic registration needs to be added to the Keycloak realm.
- Avoid logging authorization query strings, consent URLs, callback URLs, bearer headers, or request and
  response bodies in gateways or observability systems. Access and refresh credentials travel only in
  bodies or bearer headers. The one-minute authorization code returns through the registered callback.

Turning the feature off removes the public OAuth endpoints, consent API and internal introspection.
The signed-in connections list and disconnect operation stay available. Existing grants continue aging
and can resume if re-enabled before expiry. Disconnect a grant to revoke it permanently.

## Client registration and authorization

`GET /.well-known/oauth-authorization-server` advertises authorization code flow, public clients, PKCE
S256 and issuer identification in authorization responses. The registration adapter only returns a stable
client ID for a supported callback. A client's display name, logo and other supplied metadata
are ignored. No external metadata is fetched.

| Client | Exact redirect URI |
|---|---|
| Claude | `https://claude.ai/api/mcp/auth_callback` |
| ChatGPT | `https://chatgpt.com/connector_platform_oauth_redirect` or `https://chatgpt.com/connector/oauth/<callback ID>` |
| Gemini | `https://oauth-redirect.googleusercontent.com/r/user_bound_custom-mcp-<connection>`, or `/r/<callback>` of an [app listed with Google](#an-app-listed-with-google) |
| Desktop client | `http://127.0.0.1:<port>/callback` or `http://localhost:<port>/callback` |

Codex and Claude Code pick a loopback port when starting an authorization. Each literal host has a
stable public client ID. The port can differ from registration, but authorization, consent and
code exchange must use the same callback including the port. Only explicit decimal ports 1–65535
are allowed. The consent page shows the callback and calls the app **Desktop client**, since any local
process can listen on a port. Approve only connections you started on that device.

To connect Arxtic, run one of these commands on the computer with your browser.

```sh
codex mcp add arxtic --url https://arxtic.example.com/mcp
claude mcp add --transport http arxtic https://arxtic.example.com/mcp
```

Use `codex mcp login arxtic` if prompted, or open `/mcp` in Claude Code to authenticate.
Replace the name and URL together to connect another product. Disconnect from Accounts to revoke access.
For staging, use a separate name such as `arxtic-staging` with the staging app's address, and check that the consent page
opens on the staging Accounts. The steps for every client are in each app's docs, in "Set up your assistant".

ChatGPT uses the first of its two callbacks for all connections, and the second for one connection each. Which one it registers is
[OpenAI's choice](https://developers.openai.com/plugins/build/auth): its page for submitting a plugin registers the second.
The client ID contains the callback ID, so nothing is stored for a registration, and a code works only for the connection it was
given to.

The Gemini app registers each connection of each person with six callbacks at once: the `/r/` and `/a/` paths of Google's three relay
hosts. All must name the same `user_bound_custom-mcp-` connection, which Google binds to the person who added the server. Other
addresses on those hosts are refused, because they belong to any Cloud project, unless they are those of your own
[listed app](#an-app-listed-with-google). The client ID contains the connection, so nothing is stored for a registration.
Three things differ for this client:

- It asks for a client secret. The registration answers `token_endpoint_auth_method: "none"` and PKCE protects the code.
- It can leave out `resource`, which then follows from the host at the end of its callback or from the listed app, and it can ask for the
  permissions of every app. Only those of the chosen app are kept.
- Its refresh token stays the same until the grant ends, because Google keeps the first one it gets.

A registration with any other callback answers `400` with `invalid_redirect_uri`, and the API logs the address that it named: "Refused
to register a client whose callbacks aren't known". If a provider issues another callback, verify it in the provider console before adding a
`Connectors:AdditionalRedirects` entry (chart `config.connectors.additionalRedirects`) with `ClientName` (`Claude` or
`ChatGPT`) and `RedirectUri`. Use an exact HTTPS URI without credentials, wildcards, query or fragment. Changing
issuer or callback changes the client ID. Enabling the protocol does not submit an app to any provider's directory.

1. `POST /api/oauth/register` accepts JSON with one entry in `redirect_uris` (Gemini: its six) and
   `token_endpoint_auth_method: "none"`. Successful registration returns `201` with the public client ID.
2. `GET /api/oauth/authorize` requires `response_type=code`, `client_id`, `redirect_uri`, `state`, `resource`,
   `code_challenge` and `code_challenge_method=S256`. The space-separated `scope` must include the selected
   product's read permission and may only include that product's permissions and `offline_access`.
   Omitting scope requests read only. The browser is redirected to `/connect/consent#request=<secret>` in the account
   center. The secret works for ten minutes. It comes after the hash, so the browser sends it to no server and no log has it.
   Invalid clients or callbacks receive no redirect.
3. The signed-in account center sends `{request}` to `POST /api/oauth/requests/open` to bind the preview to the user
   and see the available permissions per workspace. `POST /api/oauth/requests/decide` accepts
   `{request, approve:true, workspaceId, scopes}` or `{request, approve:false}`. Approval must be a subset of the requested
   and currently available scopes. The UI follows the server-supplied `redirectUrl` to the registered
   callback with `code` or `error=access_denied`, plus `state` and `iss`.
4. `POST /api/oauth/token` takes form fields `grant_type=authorization_code`, `client_id`, `redirect_uri`,
   `code`, `code_verifier` and the same `resource`. Omitting the resource inherits the one authorized
   resource. Authorization and token requests can repeat the identical `resource` value when a client
   supplies it through both discovery and configuration. Distinct audiences and other duplicate fields
   are rejected. The response gives the opaque bearer token, expiry in seconds, granted scope and, only
   for `offline_access`, a refresh token. Send the access token only to the approved MCP resource.
5. Refresh with form fields `grant_type=refresh_token`, `client_id` and `refresh_token`. Serialize refreshes
   and replace both tokens together (Gemini's refresh token doesn't change). Access lasts at most ten minutes. With `offline_access`, the grant
   expires thirty days after the first exchange. Refresh never extends that deadline. Reusing a spent
   refresh token or a correctly bound code revokes the grant. Reconnect after a lost token response.
6. `POST /api/oauth/revoke` takes `client_id` and `token` as form fields. Signed-in users can also
   `GET /api/oauth/connections` and `DELETE /api/oauth/connections/{id}`. The data export includes only
   connection metadata. Tokens, request references and codes are stored as SHA-256 digests.
   Expired grants fail immediately. The existing expiry worker prunes them in batches. Revocation, account
   deletion, workspace deletion and leaving a workspace remove the associated grants and refresh history.

### An app listed with Google

In [Connected Apps](https://developers.google.com/connected-apps) you publish one app for all users of Gemini. It has six callbacks of
its own, which end with `<app ID>-<domain>` instead of a person's connection. Google's console shows them under **Access credentials**.
Accounts refuses them until you name that end, so do this before you choose **Register client** there:

```yaml
config:
  connectors:
    geminiApps:
      - { product: chaox, callback: <app ID>-app_example_com }
```

`product` is a key of `productLinks`, and `callback` is what follows `/r/`. The console's five other addresses follow from it. All
people who connect through the listed app share its client ID, as they do with ChatGPT's and Claude's directories, and each approves for
themselves.

## Permissions and resource servers

Only read access is required, and it is all that someone gives who changes nothing on the page. "Stay connected" is selected
from the start for ChatGPT, Claude and Gemini, because a connection without it ends after ten minutes. For desktop clients,
which nobody can verify, it isn't. Viewers can select optional refresh and manage their own Biostox follows
and reviews. All other optional actions require Member, Admin or Owner. Arxtic, Biostox and Xygnal require
the `agents` feature, including for read access. Current plan and role checks apply on every call: a
permission the role or plan no longer allows (a Member made Viewer with `chaox.write`, a plan without
`cloud` with `chaox.run`) is left out of the introspected `scope` until it is allowed again, and Connected
apps shows it as paused. The connection stops (`active:false`) only when no product permission is left
(Arxtic, Biostox or Xygnal without `agents`) or the membership ends.

| Permission | Access |
|---|---|
| `arxtic.read` | Read documents, history, comments and source names |
| `arxtic.comment` | Add comments |
| `arxtic.suggest` | Suggest edits or new documents |
| `arxtic.apply` | Create projects and documents, edit directly and resolve suggestions |
| `arxtic.manage` | Manage web sources, feeds and live sections. Runs can use the workspace's included AI usage. Automatic edits also require `arxtic.apply`. |
| `biostox.read` | Read research, follows and saved views |
| `biostox.follow` | Manage personal follows and mark updates reviewed |
| `biostox.views` | Save views and explicitly share views within a Team. Personal views remain private. |
| `chaox.read` | Simulation summaries and results in the chosen workspace |
| `chaox.source` | Read private source code, separate from editing |
| `chaox.write` | Create and edit private simulations |
| `chaox.run` | Propose a run or sweep on a workspace with cloud access. Execution always requires approval in Chaox. |
| `caxadia.read` | Network content the user may see and content of the selected workspace |
| `caxadia.drafts` | Save unpublished article drafts |
| `caxadia.post` | Publish posts and replies directly as the selected identity. There is no second approval per post. |
| `ayrport.read` | Browse the catalog and workspace details. Studio data and statistics require editor access to the title. |
| `ayrport.write` | Create and edit multimedia titles, upload release files and edit release notes with `publish_games`. New titles are private drafts. |
| `ayrport.project` | Read and change private project source and asset references, and prepare previews. Also select `ayrport.read` and `ayrport.write`. Requires editor access and `publish_games`. Saving source never publishes it. |
| `ayrport.publish` | Change the audience or live listing, activate or roll back validated releases, publish or unpublish with `publish_games`. A moderator can take the title offline. This permission cannot lift a hold. |
| `xygnal.read` | Read products, opportunities and results, with permitted evidence and source health. Contact details stay private. |
| `xygnal.triage` | Add signals and review opportunities |
| `xygnal.drafts` | Draft actions. Each send or publication still needs approval in Xygnal. |
| `xygnal.outcomes` | Record outcomes |

Both Caxadia writing permissions require `team_publishing` in a Team. No scope grants access to other
workspaces, raw Chaox input files, account management, moderation or an autonomous Team agent.

Call `POST /v1/oauth/introspect` with a product service bearer token and JSON
`{product, resource, token}`. The product must match the service client's configured product.
For a first-party action review, use `{product, resource, connectionId, sub}` instead. Recover the
connection ID from the stored proposal and the subject from the signed-in session. The latter checks
the grant lifetime, even after an individual access token has expired.

A valid response includes `active:true`, `sub`, `client_id`, `client_name`, `aud`, `exp` (Unix seconds),
`scope` (space-separated: the granted permissions the role and plan allow now), `connection_id` and `workspace`. The single workspace uses the current
product-filtered workspace service format. Keep it separate from the user's full membership snapshot.
Check the resource, expiry and required scope, then enforce the product's own access and usage rules.
Reject `active:false`, errors, malformed responses and unavailable introspection. Never cache a grant as
proof of continued membership or approval.

## Register another product's consent screen

Include the canonical product's approved operations in its trusted `deploy/product.json` release.
Collect the descriptors into the catalog as described in the installation guide. This example
requires `exhibit` in the descriptor's features and a product that implements both operations.

```json
{
  "connectorScopes": [
    {"scope":"atelier.read","label":"Read frames","viewers":true},
    {"scope":"atelier.hang","label":"Hang artwork","feature":"exhibit"}
  ]
}
```

Use up to 24 distinct product-qualified scopes, including `<product>.read`. Each needs a
plain-text label. Add `detail` for important consequences. Viewers are excluded unless
`viewers` is true. The `feature` check applies to all workspaces and `teamFeature` adds
a requirement for teams. Set `warning` to `publish` or `share-views` for an additional
workspace-specific warning. If the user loses read access, every permission pauses. Check each role against the product's implementation. Never reuse
a granted scope name to add authority. Revoke affected connections before broadening access.

Two instances of the same product share this vocabulary. They use different instance keys,
resource URLs, workspace checks and grants. Register exact origins and enable connections on
each eligible instance. Accounts returns the reviewed `scopeGuide` to the consent screen and to
the list of existing grants. It never takes explanations from a client. Update the API before
the SPA. A missing guide blocks consent and users can still disconnect old clients.

Set `connectorScopes` to an empty array to disable a product's operations. Older releases
that omitted it retain the bundled rules for the original products for compatibility. An
unrecognized product with no scopes cannot participate. Treat a changed explicit registry
as a reviewed configuration release. Keep old catalog bytes, review any open pricing proposals
and verify the new revision before switching writers.
