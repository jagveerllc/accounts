// Development accounts and data for the development stack (dev/compose.yaml, dev/README.md). Safe to run again: it
// creates what is missing and leaves the rest.
//
//   node dev/seed.mjs            (make seed)
//
// 1. Keycloak (Admin API, the bootstrap admin service account): alice, bob and carol with verified emails and
//    known passwords; an existing account gets its password, names and verified email back.
// 2. The control plane: each signs in to the account center (login form, as user-token.sh does) and calls /api/me,
//    which provisions the account and its Personal workspace, and chooses their handle (alice, bob, carol).
// 3. Alice creates the team Acme (slug acme) and invites bob as Member and carol as Viewer; they accept.
// 4. Acme gets Team · All Apps · Monthly with 3 seats (every app's Team tier, so Caxadia's agents and team publishing
//    too; alice and bob take two seats, the third is free for a Caxadia agent), and alice's Personal workspace
//    Pro · Chaox · Monthly: Checkout in stripe-state, then the signed webhooks Stripe would send (stack/lib.mjs,
//    shared with e2e/run.mjs).
// 5. Credit (the development grant): Acme is topped up to $25, alice's Personal workspace to $10.
// 6. It waits until Keycloak has the new claims, so the next sign-in shows them.
//
// Ports and URLs come from dev/dev.env and the environment (dev/env.mjs); with DEV_APP=accounts it talks to the
// account center on the host.
import { checkoutSessionId, clientToken, completeCheckout, deliverCheckoutEvents, http, signIn, waitFor } from '../stack/lib.mjs';
import { APPS, NAMES, appUrl, config } from './env.mjs';

const users = [
  { key: 'alice', email: 'alice@example.com', firstName: 'Alice', lastName: 'Owner', password: 'dev-password-alice', role: 'owner' },
  { key: 'bob', email: 'bob@example.com', firstName: 'Bob', lastName: 'Member', password: 'dev-password-bob', role: 'member' },
  { key: 'carol', email: 'carol@example.com', firstName: 'Carol', lastName: 'Viewer', password: 'dev-password-carol', role: 'viewer' },
];
const TEAM = { name: 'Acme', slug: 'acme' };
const CREDIT = { team: 25, personal: 10 };
// Alice and bob take a seat each (carol is a Viewer); one more is free for a Caxadia agent.
const TEAM_SEATS = 3;

const KC = config.keycloak;
const ADMIN = `${KC}/admin/realms/jagveer`;
const ACCOUNTS = config.accounts;
const log = (message) => console.log(`- ${message}`);

function fail(what, response) {
  const problem = response.json?.detail ?? response.json?.title ?? response.text.slice(0, 300);
  throw new Error(`${what}: ${response.status} ${problem}`);
}

const code = (response) => response.json?.code ?? response.json?.type;

// --- 1. Keycloak accounts ----------------------------------------------------------------------------------
async function adminToken() {
  return clientToken(`${KC}/realms/master/protocol/openid-connect/token`, config.bootstrapAdmin.clientId, config.bootstrapAdmin.secret);
}

async function ensureKeycloakUser(token, user) {
  const found = await http('GET', `${ADMIN}/users?email=${encodeURIComponent(user.email)}&exact=true`, { token });
  if (found.status !== 200) fail(`Keycloak: looking up ${user.email}`, found);
  let id = found.json[0]?.id;
  if (!id) {
    const created = await http('POST', `${ADMIN}/users`, {
      token,
      body: {
        username: user.email, email: user.email, firstName: user.firstName, lastName: user.lastName,
        enabled: true, emailVerified: true, requiredActions: [],
        credentials: [{ type: 'password', value: user.password, temporary: false }],
      },
    });
    if (created.status !== 201) fail(`Keycloak: creating ${user.email}`, created);
    id = (await http('GET', `${ADMIN}/users?email=${encodeURIComponent(user.email)}&exact=true`, { token })).json[0].id;
    log(`Keycloak: created ${user.email}`);
  } else {
    // The whole representation goes back, so the control plane's workspaces_* attributes stay.
    const current = (await http('GET', `${ADMIN}/users/${id}`, { token })).json;
    const updated = await http('PUT', `${ADMIN}/users/${id}`, {
      token,
      body: { ...current, enabled: true, emailVerified: true, requiredActions: [], firstName: current.firstName || user.firstName, lastName: current.lastName || user.lastName },
    });
    if (updated.status !== 204) fail(`Keycloak: updating ${user.email}`, updated);
    const reset = await http('PUT', `${ADMIN}/users/${id}/reset-password`, { token, body: { type: 'password', value: user.password, temporary: false } });
    if (reset.status !== 204) fail(`Keycloak: setting the password of ${user.email}`, reset);
    await http('DELETE', `${ADMIN}/attack-detection/brute-force/users/${id}`, { token });
    log(`Keycloak: ${user.email} exists; password, names and verified email set`);
  }
  return id;
}

// --- 2. The control plane ----------------------------------------------------------------------------------
async function accountCenterToken(user) {
  const tokens = await signIn({
    issuer: config.issuer, clientId: 'account-center', redirectUri: `${ACCOUNTS}/auth/callback`,
    username: user.email, password: user.password,
  });
  return tokens.access_token;
}

const api = (method, path, token, body) => http(method, `${ACCOUNTS}/api${path}`, { token, body });

async function me(user) {
  const response = await api('GET', '/me', user.token);
  if (response.status !== 200) fail(`account center: /api/me for ${user.email}`, response);
  return response.json;
}

// --- 3. The team -------------------------------------------------------------------------------------------
async function ensureTeam(owner) {
  const existing = (await me(owner)).workspaces.find((w) => w.kind === 'team' && w.slug === TEAM.slug);
  if (existing) {
    log(`${TEAM.name}: exists (${existing.id})`);
    return existing;
  }
  const created = await api('POST', '/workspaces', owner.token, TEAM);
  if (created.status !== 201) fail(`account center: creating ${TEAM.name}`, created);
  log(`${TEAM.name}: created by ${owner.email} (${created.json.id})`);
  return created.json;
}

async function ensureMember(team, owner, user) {
  const members = await api('GET', `/workspaces/${team.id}/members`, owner.token);
  if (members.status !== 200) fail(`account center: members of ${TEAM.name}`, members);
  const member = members.json.find((m) => m.email.toLowerCase() === user.email);
  if (member?.role === user.role) return log(`${TEAM.name}: ${user.email} is ${user.role}`);
  if (member) {
    const changed = await api('PATCH', `/workspaces/${team.id}/members/${member.accountId}`, owner.token, { role: user.role });
    if (changed.status !== 200) fail(`account center: making ${user.email} ${user.role}`, changed);
    return log(`${TEAM.name}: ${user.email} is now ${user.role} (was ${member.role})`);
  }
  // A pending invitation from an earlier run can't be accepted without its token (only its hash is stored).
  const pending = await api('GET', `/workspaces/${team.id}/invitations`, owner.token);
  for (const invitation of pending.json ?? []) {
    if (invitation.email.toLowerCase() === user.email) await api('DELETE', `/workspaces/${team.id}/invitations/${invitation.id}`, owner.token);
  }
  const invited = await api('POST', `/workspaces/${team.id}/invitations`, owner.token, { email: user.email, role: user.role });
  if (invited.status !== 201) fail(`account center: inviting ${user.email}`, invited);
  const token = new URL(invited.json.acceptUrl).searchParams.get('token');
  const accepted = await api('POST', '/invitations/accept', user.token, { token });
  if (accepted.status !== 200) fail(`account center: ${user.email} accepting the invitation`, accepted);
  log(`${TEAM.name}: ${user.email} invited as ${user.role} and accepted`);
}

// --- 4. Plans ----------------------------------------------------------------------------------------------
async function billing(workspace, owner) {
  const response = await api('GET', `/workspaces/${workspace.id}/billing`, owner.token);
  if (response.status !== 200) fail(`account center: billing of ${workspace.name}`, response);
  return response.json;
}

/** Buys a plan the way a customer would: Checkout, then Stripe's signed webhooks (stripe-state plays Stripe). */
async function ensurePlan(workspace, owner, plan) {
  const before = await billing(workspace, owner);
  if (before.subscription) {
    log(`${workspace.name}: already on ${before.subscription.plan?.label ?? before.subscription.status}`);
    return before;
  }
  const checkout = await api('POST', `/workspaces/${workspace.id}/billing/checkout`, owner.token, plan);
  let sessionId;
  if (checkout.status === 200) {
    sessionId = checkoutSessionId(checkout.json.url);
  } else if (code(checkout) === 'checkout-completed') {
    // Paid in an earlier, interrupted run: deliver its webhooks again.
    const state = (await http('GET', `${config.stripeState}/_e2e/state`)).json;
    sessionId = state?.sessions?.find((s) => s.client_reference_id === workspace.id && s.status === 'complete')?.id;
  } else {
    fail(`account center: Checkout for ${workspace.name}`, checkout);
  }
  if (!sessionId) throw new Error(`no Checkout Session for ${workspace.name}; stripe-state may have restarted: run make seed again`);
  const paid = await completeCheckout(config.stripeState, sessionId);
  const { outcomes } = await deliverCheckoutEvents(ACCOUNTS, paid, config.webhookSecret);
  if (outcomes.some((o) => o !== 'applied' && o !== 'duplicate')) throw new Error(`webhooks for ${workspace.name}: ${outcomes.join(', ')}`);
  const after = await billing(workspace, owner);
  if (!after.subscription?.entitled) throw new Error(`${workspace.name} has no paid plan after the webhooks (${outcomes.join(', ')})`);
  log(`${workspace.name}: bought ${after.subscription.plan.label} (Checkout ${sessionId}, webhooks ${outcomes.join(', ')})`);
  return after;
}

// --- 5. Credit ---------------------------------------------------------------------------------------------
async function ensureCredit(workspace, owner, usd) {
  const usage = await api('GET', `/workspaces/${workspace.id}/usage`, owner.token);
  if (usage.status !== 200) fail(`account center: usage of ${workspace.name}`, usage);
  const current = Number(usage.json.pool.creditUsd);
  if (current >= usd) {
    log(`${workspace.name}: credit $${current.toFixed(2)}`);
    return current;
  }
  const granted = await api('POST', `/workspaces/${workspace.id}/dev/credit`, owner.token, { amountUsd: Number((usd - current).toFixed(6)), reason: 'dev seed' });
  if (granted.status !== 200) fail(`account center: granting credit to ${workspace.name} (needs App:Environment=Development)`, granted);
  log(`${workspace.name}: credit topped up to $${Number(granted.json.creditUsd).toFixed(2)}`);
  return Number(granted.json.creditUsd);
}

// --- 6. Claims ---------------------------------------------------------------------------------------------
/** Waits until the control plane has written `predicate`-satisfying claims into the user's Keycloak attributes. */
async function waitForClaim(token, userId, product, predicate) {
  return waitFor(async () => {
    const user = (await http('GET', `${ADMIN}/users/${userId}`, { token })).json;
    const value = user?.attributes?.[`workspaces_${product}`]?.[0];
    return value && predicate(JSON.parse(value));
  }, 60000, 1000);
}

// --- Run ---------------------------------------------------------------------------------------------------
const health = await http('GET', `${config.accountsApi}/health/ready`).catch(() => null);
if (health?.status !== 200) {
  const how = config.devApp === 'accounts' ? 'make host-api DEV_APP=accounts' : 'make up';
  console.error(`The control plane at ${config.accountsApi} isn't ready${health ? ` (${health.status})` : ''}: start it first (${how}).`);
  process.exit(1);
}

console.log('Seeding the development stack');
let admin = await adminToken();
for (const user of users) user.keycloakId = await ensureKeycloakUser(admin, user);
for (const user of users) {
  user.token = await accountCenterToken(user);
  const account = await me(user);
  const personal = account.workspaces.find((w) => w.kind === 'personal');
  if (!account.handle) {
    const chosen = await api('PUT', `/profiles/${personal.id}/handle`, user.token, { handle: user.key });
    if (chosen.status !== 200) fail(`account center: the handle ${user.key}`, chosen);
    personal.slug = user.key;
  }
  user.personal = { ...personal, name: `${user.key}'s Personal workspace` };
  log(`control plane: ${user.email} provisioned, Personal workspace ${user.personal?.slug}`);
}
const [alice, bob, carol] = users;
const team = await ensureTeam(alice);
await ensureMember(team, alice, bob);
await ensureMember(team, alice, carol);
const teamBilling = await ensurePlan(team, alice, { product: 'all-apps', tier: 'team', interval: 'monthly', seats: TEAM_SEATS });
const personalBilling = await ensurePlan(alice.personal, alice, { product: 'chaox', tier: 'pro', interval: 'monthly' });
const teamCredit = await ensureCredit(team, alice, CREDIT.team);
const personalCredit = await ensureCredit(alice.personal, alice, CREDIT.personal);

admin = await adminToken();
const synced = await waitForClaim(admin, bob.keycloakId, 'arxtic', (list) => list.some((w) => w.id === team.id && w.role === 'member' && w.products?.arxtic?.tier === 'team')) &&
  await waitForClaim(admin, carol.keycloakId, 'chaox', (list) => list.some((w) => w.id === team.id && w.role === 'viewer')) &&
  await waitForClaim(admin, alice.keycloakId, 'chaox', (list) => list.some((w) => w.id === alice.personal.id && w.products?.chaox?.tier === 'pro'));
log(synced ? 'Keycloak has the new claims: sign in (or refresh) to see them' : 'the claims are not in Keycloak yet (make logs SERVICE=accounts-api)');

// The app on the host, and those answering in containers (make up APPS=... runs fewer).
const answers = (url) => fetch(url, { signal: AbortSignal.timeout(2000) }).then((r) => r.ok, () => false);
const running = await Promise.all(APPS.map((app) => app === config.devApp || answers(appUrl(app))));
const listed = APPS.filter((_, i) => running[i]);
// The websites run only with a checkout of theirs (dev/Makefile).
const sites = (await Promise.all(Object.entries(config.sites).map(async (site) => (await answers(site[1])) && site))).filter(Boolean);

const plan = (b) => b.subscription?.plan ? `${b.subscription.plan.label}, ${b.subscription.plan.seats} seat${b.subscription.plan.seats === 1 ? '' : 's'}` : 'Free';
console.log(`
Accounts (Keycloak at ${KC}; every email goes to Mailpit, ${config.mailpit})

| Account | Password | ${TEAM.name} |
|---|---|---|
${users.map((u) => `| ${u.email} | ${u.password} | ${u.role[0].toUpperCase()}${u.role.slice(1)} |`).join('\n')}

Workspaces
- ${TEAM.name} (team, /w/${team.slug}): ${plan(teamBilling)}, credit $${teamCredit.toFixed(2)}
- ${alice.email}'s Personal workspace (/w/${alice.personal.slug}): ${plan(personalBilling)}, credit $${personalCredit.toFixed(2)}
- ${bob.email} and ${carol.email}: Personal workspaces on Free

Open
- Account center  ${ACCOUNTS}${config.devApp === 'accounts' ? ' (on the host: make host-api and make host-spa)' : ''}
${listed.map((app) => `- ${NAMES[app].padEnd(15)} ${appUrl(app)}${app === config.devApp ? ' (on the host: make host-api and make host-spa)' : ''}`).join('\n')}
${sites.map(([site, url]) => `- ${site.padEnd(15)} ${url}\n`).join('')}- Sign-in         ${config.issuer}/account (the Jagveer account page; admin console ${KC}/admin/, admin / admin)
- Mailpit         ${config.mailpit}
dev/README.md ("What's running") lists everything else.`);
