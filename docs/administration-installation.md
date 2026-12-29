# Include Administration in a self-hosted installation

[Administration](https://github.com/jagveerllc/administration) is a service of its own, for the people who run an installation:
a private **console** for operators, and a public **Support** site where people report a problem, follow their case and appeal.
Accounts and the apps work without it. An existing installation keeps its addresses and its reports in Accounts until you change that.

An optional `administration` section in the version 2 installation file adds it. You need:

- the image's digest, and three different HTTPS hostnames: for the console, for Support, and for what services call privately;
- a mailbox that somebody reads (`fallbackEmail`);
- two reviewers who are independent of each other. Somebody who is a specialist or custodian is also a reviewer. If you run the
  installation alone, see [One person](#one-person).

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

The digest is an example. Keep the image at `<registry>/images/administration-backend`. The lists of people apply to every queue:
narrow them for a single queue in the rendered settings.

Run `node scripts/installation.mjs check FILE` and `node scripts/installation.mjs render FILE NEW_DIRECTORY`.
What it writes is private, so keep it out of version control. `operations.json` records the issuer, the clients, the image and the
prefix of the database backups.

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
4. Try it: Support's form without scripts and without signing in, a case that a reviewer opens and answers, an appeal by the Owner
   of a Team, and an email to the mailbox. Only then point `Links:support` at Support. The apps and Accounts keep their reports in
   Accounts until you [switch each of them over](administration.md#retire-local-moderation-and-bug-reports).

Support's form has a general entry and, if the installation is open to everybody, one for each app instance that is listed and open
too. Don't name a private
instance in the name of the general queue. With `memberSignIn`, people who take part in a case can open it even if its instance isn't in
the form (`HistoryOnly`). Without it, somebody has to answer such questions and appeals by email before an app sends its reports to
Support. The renderer refuses links and menus that point to either private address.

## One person

The installation file always asks for two reviewers. If nobody else can review:

1. Name a second person in the file to render it, and take them out of `Reviewers`, `Specialists` and `Custodians` of every queue in
   the rendered `administration-operator.template.json`, or in `administration.values.json` for Helm.
2. Set `Support.SoleReviewer` to `true` there. The one reviewer may then decide appeals of their own decisions and cases about their
   own content. Administration refuses to start with it while a queue names somebody else.
3. In Accounts, set `Administration:SoleOperator` for the same reason ([One operator](administration.md#one-operator)).

Rendering again brings the second person back, so repeat this after each change of the file.

## Decisions about a Team

Support asks Accounts who may read and appeal a decision about a Team's content, and whether a reviewer is a member of that Team. Set
`ProfileSupport:OwnerKey` for the first question and another key, `ProfileSupport:ReviewerKey`, for the second. Neither is the key
for reports. [Profile support and visibility](administration.md#profile-support-and-visibility) describes the routes, which are for
the private network only. Accounts answers with IDs and yes or no, never with names or addresses. Support asks again on every read,
download and appeal, so a changed role counts at once.
