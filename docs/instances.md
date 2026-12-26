# Instances and app access

An instance is one installed app: Chaox, or one of three differently named Ayrports. All of an installation's instances
share its accounts, workspaces, plans and credit. Their content, moderation and local settings stay apart. The hosted
service has one instance per product, named after it. [self-hosting.md](self-hosting.md) shows how to install several.

## Identity

Each key under `Products` in the catalog is an instance ID and its `ProductId` says which software it runs (the key itself
when left out). An instance has its own

- browser client `<instance>`, service client `<instance>-service` and user attribute `workspaces_<instance>`,
- address, given in `App:ProductLinks:<instance>:AppUrl`,
- meters, for example `research-two.ai_tokens`.

Only an instance's own service client may ask or report on its behalf, with its ID as `product`. Assistant permissions keep
the product's names (`ayrport.read`) and are bound to the instance's address.

Accounts stores what each instance and price means in `SystemStates` when it starts. It refuses to start when an ID now
runs another product, a retired instance is active again or a price covers something else. Use a new ID or a new price.

All API processes must have the same catalog. While a deploy replaces them, a process with the old one answers 503 with
`Retry-After` and still accepts Stripe's events.

## Who gets in

An account, a workspace membership and admission to an instance are three separate things. An instance's `Admission` is
`open`, `approval`, `invite` or `closed`, with `ApprovedSubjects`, `InvitedSubjects` and `OperatorSubjects`. An instance's
operator decides about that instance, the installation's operators (`Operator:Subjects`) about all. A decision can lower
a Team member's role in one app. It can't add someone to a workspace or raise their role.

People ask for access on **App access** (`/account/access`): they pick a workspace and an app from the list, or enter the
ID of an unlisted app. Operators see the requests there too, choose the highest role, give a reason and confirm.

| Endpoint | Behaviour |
|---|---|
| `GET /api/me/apps` | The instances this person can use, unlisted ones included |
| `GET /api/me/instance-access?workspaceId={id}` | Roles and requests in one workspace |
| `POST /api/me/instance-requests` | Asks for access: `requestId` (a new UUID), `instanceId`, `workspaceId` |
| `GET /api/operator/instance-requests/{id}?cursor=&limit=` | A list of an instance's open requests, the longest waiting first |
| `POST /api/operator/instance-members` | A decision. Repeat it only with the identical body |

```json
{
  "requestId": "6704d6e1-a67d-42d7-a63c-b497f9864773",
  "workspaceId": "ws_example",
  "instanceId": "visual-arts",
  "subject": "keycloak-user-id",
  "action": "allow",
  "role": "viewer",
  "reason": "Read-only review"
}
```

`action` is `allow`, `deny` or `reset` (back to the catalog's rule). `role` is optional, for a Team and `allow` only:
`admin`, `member` or `viewer`. `pendingRequestId` ties the decision to a request, so an outdated one is refused. A denial
wins over the catalog. Each decision is recorded and updates the person's claims. An app has to refresh its own sessions,
because a token it already has stays valid until it expires.

## Prices and paid access

A workspace has one customer, one subscription and one credit balance, whatever it uses. An item covers one instance, or
the instances in its `Profiles` (a bundle). `all-apps` covers every product, so a catalog with `ProductId` entries can't
sell it. Never change what a price covers. Add a new key and retire the old one.

An instance's `CommerceState`:

| State | Effect |
|---|---|
| `active` | Its offers are on sale. |
| `closed` | Nothing new is sold, open checkouts expire and subscriptions end with their period. What was bought stays usable until it ends or is refunded. |
| `suspended` | For emergencies: no sales and no access. The records stay. |
| `retired` | Final. Accounts refuses to start while the instance still has subscriptions, purchases, open checkouts or unsettled payments. |

Closing an instance also closes every bundle with it. Keep Accounts, its workers and the app's delivery running while
anything bought remains. Only Owners and Admins see every line of the bill. Other members see seats and totals, and nothing
about apps they can't use.

## Tests

`dotnet test backend/Accounts.slnx --filter 'FullyQualifiedName~InstanceTests'` and, for the sign-in clients,
`bash identity/tests/instances-live.sh` (Docker). CI runs both.
