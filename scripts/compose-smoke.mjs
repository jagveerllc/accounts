// End-to-end smoke test against a fresh `CONNECTORS_ENABLED=true docker compose up` (the development realm;
// run `docker compose down -v` first: re-runs see the workspaces of earlier runs).
//
//   PLAYWRIGHT_CORE=/path/to/node_modules/playwright-core \
//   CHROME="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
//   node scripts/compose-smoke.mjs
//
// 1. Signs in to the account center as Alice through Keycloak (headless Chrome),
//    chooses her handle and checks her Personal workspace.
// 2. Creates a team from /teams/new?product=arxtic&return=..., checks
//    "Back to Arxtic", also on the pages after it, invites Bob, and has Bob sign in and accept.
// 3. Checks the `workspaces` claim in fresh access tokens: Alice's from the
//    sample product client `arxtic` (authorization code + PKCE) and Bob's from
//    the dev-only direct-grant client. The account-center API accepts only the
//    account center's own access tokens: not its ID token, not another client's.
// 4. Reserves, commits and over-spends usage with the arxtic-service client on
//    the cluster-internal usage API (published on localhost:8301 by compose),
//    and reads its workspaces' state from the workspace service API.
// 5. Creates a brand-new Keycloak user who signs in without ever calling the
//    control plane, and times how long until their token has a workspaces
//    claim (the control plane provisions them from Keycloak's events).
// 6. Has other people add Alice to 50+ workspaces with invite links and checks the capped per-product claim.
// 7. Billing against stripe-mock: the Plans and Billing pages, /checkout, and
//    the public webhook refusing an unsigned event.
// 8. Prometheus metrics on the API port (published with the usage API), and
//    not on the public host.
// 9. The rest of the pages: reports as the installation's operator (Alice, compose.yaml), decisions as the author,
//    a connection approved on the consent page, email settings, invite links and the links in emails.
// Along the way, axe-core checks every account-center page it reaches (WCAG 2.2 A and AA and best practices) in the
// dark and the light theme: serious and critical violations fail, the rest are printed as notes. The one page it
// doesn't reach is the marketplace, which this stack leaves off. axe-core is found next to playwright-core
// (install both: `npm install --prefix <dir> playwright-core axe-core`) or at AXE_CORE.
import { createHash, createHmac, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { join } from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_CORE ?? 'playwright-core');
const axeSource = readFileSync(
  process.env.AXE_CORE
    ? join(process.env.AXE_CORE, 'axe.min.js')
    : require.resolve('axe-core/axe.min.js', { paths: [process.env.PLAYWRIGHT_CORE ?? process.cwd()] }),
  'utf8'
);

const BASE = process.env.ACCOUNTS_URL ?? 'http://localhost:8300';
const USAGE_API = process.env.USAGE_API_URL ?? 'http://localhost:8301';
const KC = process.env.KEYCLOAK_URL ?? 'http://localhost:8380';
const REALM = `${KC}/realms/jagveer`;
const PRODUCT_URL = 'http://localhost:8080';
const AYRPORT_URL = 'http://localhost:18640';
const users = {
  alice: { email: 'alice@example.com', password: 'dev-password-alice' },
  bob: { email: 'bob@example.com', password: 'dev-password-bob' },
};

const results = [];
function check(name, condition, detail = '') {
  results.push({ name, ok: !!condition });
  console.log(`${condition ? 'ok  ' : 'FAIL'}  ${name}${detail ? ` (${detail})` : ''}`);
}

const AXE_TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22a', 'wcag22aa', 'best-practice'];

/**
 * Runs axe on the page as it is now, in both themes. Serious and critical violations fail the check; moderate and minor
 * ones are printed as notes. axe is evaluated through the DevTools protocol, which the page's CSP doesn't apply to.
 */
async function audit(page, name) {
  await page.evaluate(axeSource);
  const before = await page.evaluate(() => document.documentElement.dataset.theme);
  for (const theme of ['dark', 'light']) {
    await page.evaluate((value) => (document.documentElement.dataset.theme = value), theme);
    await auditTheme(page, `${name}, ${theme}`);
  }
  await page.evaluate((value) => {
    if (value) document.documentElement.dataset.theme = value;
    else delete document.documentElement.dataset.theme;
  }, before);
}

async function auditTheme(page, name) {
  // Menus and dialogs fade in, and colours change over with the theme: they are only final once the animations end.
  // A spinner's never does.
  await page.evaluate(() =>
    Promise.all(
      document
        .getAnimations()
        .filter((a) => a.effect?.getComputedTiming().endTime !== Infinity)
        .map((a) => a.finished.catch(() => undefined))
    )
  );
  const violations = await page.evaluate((tags) => {
    // Experimental rules are left out, as axe does by default. Nothing is preloaded: the only rule that reads
    // stylesheets is experimental, and fetching cross-origin ones (the web fonts) would break the page's CSP.
    const rules = Object.fromEntries(window.axe.getRules(['experimental']).map((r) => [r.ruleId, { enabled: false }]));
    const options = { runOnly: { type: 'tag', values: tags }, rules, resultTypes: ['violations'], preload: false };
    return window.axe.run(document, options).then((r) =>
      r.violations.map((v) => ({ id: v.id, impact: v.impact, help: v.help, targets: v.nodes.map((n) => n.target.join(' ')) }))
    );
  }, AXE_TAGS);
  const describe = (v) => `${v.impact} ${v.id}: ${v.help} at ${v.targets.slice(0, 4).join(', ')}${v.targets.length > 4 ? ', ...' : ''}`;
  const blocking = violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  for (const v of violations.filter((v) => !blocking.includes(v))) console.log(`note  axe on ${name}: ${describe(v)}`);
  check(`Accessibility: ${name}`, blocking.length === 0, blocking.map(describe).join('; '));
}

function claims(token) {
  return JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString('utf8'));
}

async function tokenRequest(form) {
  const response = await fetch(`${REALM}/protocol/openid-connect/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams(form),
  });
  const body = await response.json();
  if (!response.ok) throw new Error(`token endpoint: ${response.status} ${JSON.stringify(body)}`);
  return body;
}

const passwordToken = (user) =>
  tokenRequest({ grant_type: 'password', client_id: 'accounts-dev-cli', username: user.email, password: user.password, scope: 'openid' });

async function api(method, path, token, body) {
  const base = path.startsWith('/v1/') ? USAGE_API : BASE;
  const response = await fetch(`${base}${path}`, {
    method,
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  return { status: response.status, body: text ? JSON.parse(text) : null };
}

/** Polls until the claim in a fresh token satisfies `predicate` (the sync runs in the background). */
async function waitForClaim(getToken, predicate, timeoutMs = 30000) {
  const started = Date.now();
  for (;;) {
    const token = await getToken();
    const workspaces = claims(token).workspaces;
    if (Array.isArray(workspaces) && predicate(workspaces)) return { token, workspaces };
    if (Date.now() - started > timeoutMs) return { token, workspaces };
    await new Promise((resolve) => setTimeout(resolve, 1000));
  }
}

/** A new person in Keycloak with a verified address, who has never been here. */
async function createPerson(adminToken, name) {
  const person = { email: `${name}-${Date.now().toString(36)}@example.com`, password: `dev-password-${name}` };
  const response = await fetch(`${KC}/admin/realms/jagveer/users`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${adminToken}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({
      username: person.email, email: person.email, emailVerified: true, enabled: true, firstName: 'New', lastName: 'Comer',
      credentials: [{ type: 'password', value: person.password, temporary: false }],
    }),
  });
  return { ...person, created: response.status === 201 };
}

async function signIn(page, user) {
  await page.waitForURL(`${REALM}/protocol/openid-connect/auth**`, { timeout: 30000 });
  await page.fill('#username', user.email);
  await page.fill('#password', user.password);
  await page.click('#kc-login');
}

/**
 * The token response for `clientId` via authorization code + PKCE, reusing the browser's Keycloak session, or signing
 * `user` in. The code is read from the redirect itself; an app at `redirectUri` that loads has no state for it and
 * can't redeem it.
 */
async function sessionTokens(context, clientId, redirectUri, user) {
  const verifier = randomBytes(32).toString('base64url');
  const challenge = createHash('sha256').update(verifier).digest('base64url');
  const page = await context.newPage();
  let code = null;
  page.on('request', (request) => {
    if (request.url().startsWith(redirectUri)) code = new URL(request.url()).searchParams.get('code');
  });
  // Nothing needs to load there.
  await page.route(`${redirectUri}**`, (route) => route.fulfill({ status: 200, contentType: 'text/plain', body: 'ok' }));
  const params = new URLSearchParams({
    client_id: clientId, response_type: 'code', scope: 'openid', redirect_uri: redirectUri,
    code_challenge: challenge, code_challenge_method: 'S256', state: 'smoke',
  });
  await page.goto(`${REALM}/protocol/openid-connect/auth?${params}`).catch(() => undefined);
  if (user) {
    await signIn(page, user);
    await page.waitForURL(`${redirectUri}**`, { timeout: 30000 });
  }
  await page.waitForTimeout(300);
  await page.close();
  if (!code) throw new Error(`no authorization code for the ${clientId} client`);
  return tokenRequest({ grant_type: 'authorization_code', client_id: clientId, code, redirect_uri: redirectUri, code_verifier: verifier });
}

/** An access token for the product client `arxtic`. */
const productToken = async (context) => (await sessionTokens(context, 'arxtic', `${PRODUCT_URL}/auth/callback`)).access_token;

/** The account center's own tokens (access and ID token), as the SPA gets them. */
const centerTokens = (context, user) => sessionTokens(context, 'account-center', `${BASE}/auth/callback`, user);

/** An access token for the account-center API: only the account center's own client's are accepted. */
const centerToken = async (context, user) => (await centerTokens(context, user)).access_token;

const browser = await chromium.launch({ executablePath: process.env.CHROME, headless: true });
try {
  // --- 1. Sign in, Personal workspace -------------------------------------
  const aliceContext = await browser.newContext();
  const page = await aliceContext.newPage();
  const consoleErrors = [];
  page.on('console', (m) => m.type() === 'error' && consoleErrors.push(m.text()));
  await page.goto(BASE);
  await signIn(page, users.alice);
  // A fresh account chooses its handle, then lands in its one workspace; on a re-run Alice has a handle and several
  // workspaces, and "/" shows a picker.
  const landed = '[data-testid=workspace-name], [data-testid=workspace-picker]';
  await page.waitForSelector(`#handle, ${landed}`, { timeout: 30000 });
  if (await page.locator('#handle').count()) {
    await audit(page, 'choose a handle');
    await page.fill('#handle', 'alice');
    await page.waitForSelector('#handle-verdict:has-text("is free")');
    await page.click('button[type=submit]');
    await page.waitForSelector(landed, { timeout: 30000 });
  }
  if (await page.locator('[data-testid=workspace-picker]').count()) {
    await page.locator('[data-testid=workspace-picker] a').first().click();
  }
  await page.waitForURL(`${BASE}/w/**/overview`, { timeout: 30000 });
  await page.waitForSelector('[data-testid=workspace-name]');
  check('Alice lands on her Personal workspace', (await page.textContent('[data-testid=workspace-name]')) === 'Personal', page.url());
  await page.waitForSelector('[data-product=chaox]');
  check('Overview shows every product on Free', (await page.textContent('[data-product=chaox]')).includes('Free'));
  await audit(page, 'workspace overview');
  await page.click('[data-testid=user-menu]');
  await page.waitForSelector('[role=menu][aria-label=Account]');
  const accountMenu = (await page.locator('[role=menu][aria-label=Account] a:visible').allInnerTexts()).map((text) => text.trim()).join();
  check('The account menu has only the profile and the account', accountMenu === 'Your profile,Your account', accountMenu);
  await audit(page, 'account menu');
  await page.keyboard.press('Escape');
  // compose.yaml links Arxtic's app (App:ProductLinks).
  check('The overview opens Arxtic', (await page.getAttribute('[data-product=arxtic] [data-testid=open-app]', 'href')) === PRODUCT_URL);
  await page.click('[data-testid=apps-menu]');
  check('The Apps menu opens Arxtic', (await page.getAttribute('[role=menu] [data-product=arxtic]', 'href')) === `${PRODUCT_URL}/`);
  await audit(page, 'apps menu');
  await page.keyboard.press('Escape');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.click('[data-testid=settings-menu]');
  await page.waitForSelector('[data-testid=settings-nav] a');
  await audit(page, 'workspace overview on a phone, with the pages open');
  await page.setViewportSize({ width: 1280, height: 720 });

  // --- 2. Team with ?product=&return=, invitation --------------------------
  const teamName = `Smoke ${Date.now().toString(36)}`;
  const returnUrl = `${PRODUCT_URL}/w/smoke/projects`;
  await page.goto(`${BASE}/teams/new?product=arxtic&return=${encodeURIComponent(returnUrl)}`);
  await page.waitForSelector('#team-name');
  await audit(page, 'create a team');
  await page.fill('#team-name', teamName);
  await page.click('button[type=submit]');
  await page.waitForSelector('[data-testid=team-created]');
  await audit(page, 'team created');
  const isBack = async (link) => (await link.textContent()).trim() === 'Back to Arxtic' && (await link.getAttribute('href')) === returnUrl;
  const back = page.locator('[data-testid=back-to-product]');
  check('"Back to Arxtic" after creating a team', await isBack(page.locator('[data-testid=return-to-product]')));

  await page.goto(`${BASE}/teams/new?product=arxtic&return=${encodeURIComponent('https://evil.example.com/')}`);
  await page.waitForSelector('#team-name');
  check('No open redirect: other origins get no "Back to" link', (await page.locator('main :text("Back to")').count()) === 0);

  const me = (await api('GET', '/api/me', await centerToken(aliceContext))).body;
  const team = me.workspaces.find((w) => w.name === teamName);
  check('The team exists with Alice as Owner', team?.role === 'owner' && team.kind === 'team', team?.slug);

  await page.goto(`${BASE}/w/${team.slug}/members`);
  await page.fill('#invite-email', users.bob.email);
  await page.click('form button[type=submit]');
  await page.waitForSelector('[data-testid=invitation-link] code');
  const acceptUrl = (await page.textContent('[data-testid=invitation-link] code')).trim();
  check('Invitation link is shown to the inviter', acceptUrl.startsWith(`${BASE}/invitations/accept?token=`));
  await audit(page, 'members, with a new invitation');

  const bobContext = await browser.newContext();
  const bobPage = await bobContext.newPage();
  await bobPage.goto(acceptUrl);
  await bobPage.waitForSelector('text=Sign in to join');
  await audit(bobPage, 'invitation, signed out');
  await bobPage.click('text=Sign in to join');
  await signIn(bobPage, users.bob);
  await bobPage.waitForSelector('[data-testid=join-team]', { timeout: 30000 });
  await audit(bobPage, 'invitation, signed in');
  await bobPage.click('[data-testid=join-team]');
  await bobPage.waitForSelector('[data-testid=joined-team]');
  await audit(bobPage, 'invitation accepted');
  check('Bob accepts the invitation', (await bobPage.textContent('[data-testid=joined-team]')).includes(teamName));

  // Entry points for the apps: /usage?workspace=&product=&return= opens that workspace's page, and the tab keeps the
  // way back; /members without a workspace opens the last-used one.
  await page.goto(`${BASE}/usage?workspace=${team.id}&product=arxtic&return=${encodeURIComponent(returnUrl)}`);
  await page.waitForURL(`${BASE}/w/${team.slug}/usage`);
  check('Entry point /usage?workspace= opens that workspace, with "Back to Arxtic"', await isBack(back));
  await page.goto(`${BASE}/members`);
  await page.waitForURL(`${BASE}/w/${team.slug}/members`);
  check('Entry point /members opens the last-used workspace, still with "Back to Arxtic"', await isBack(back), page.url());
  await page.waitForSelector('section[aria-labelledby=members-title] li', { timeout: 30000 });
  await page.goto(`${BASE}/billing?workspace=ws_unknown`);
  await page.waitForSelector('[data-testid=workspace-picker]');
  await audit(page, 'workspace picker');
  await page.goto(`${BASE}/w/${team.slug}/settings`);
  await page.waitForSelector('[data-testid=delete-workspace]', { timeout: 30000 });
  await page.waitForSelector('app-email-domains h2');
  await audit(page, 'team settings, with who may join');
  await page.goto(`${BASE}/w/${team.slug}/settings/activity`);
  await page.waitForSelector('[data-testid=activity]', { timeout: 30000 });
  await audit(page, 'team activity');
  await page.goto(`${BASE}/account`);
  await page.waitForSelector('[data-testid=delete-account]', { timeout: 30000 });
  await audit(page, 'your account');
  await page.goto(`${BASE}/profiles/${me.workspaces.find((w) => w.kind === 'personal').id}`);
  await page.waitForSelector('[data-testid=linked-profiles]', { timeout: 30000 });
  await page.setInputFiles('input[type=file]', join(import.meta.dirname, '../spa/accounts/public/apple-touch-icon.png'));
  await page.waitForSelector('main img[src^="data:image/jpeg"]');
  check('A picture is made small in the browser and saved', (await page.locator('main img').evaluate((i) => i.naturalWidth)) === 256);
  await page.fill('#profile-bio', 'Checks the account center.');
  await page.click('section[aria-labelledby=about-title] button[type=submit]');
  await page.waitForSelector('section[aria-labelledby=about-title] button[type=submit]:disabled');
  await audit(page, 'your profile');

  // --- 3. The workspaces claim in fresh tokens ----------------------------
  const alice = await waitForClaim(() => productToken(aliceContext), (ws) => ws.some((w) => w.id === team.id));
  const aliceClaims = claims(alice.token);
  check('Product token (arxtic) carries the workspaces claim', Array.isArray(alice.workspaces), `aud=${aliceClaims.aud}`);
  check('Claim lists Personal first, then the team', alice.workspaces[0]?.kind === 'personal' && alice.workspaces.some((w) => w.id === team.id && w.role === 'owner'));
  check('The arxtic token carries only Arxtic entitlements', alice.workspaces.every((w) => Object.keys(w.products).join() === 'arxtic') && alice.workspaces[0].products.arxtic.tier === 'free');
  const bob = await waitForClaim(async () => (await passwordToken(users.bob)).access_token, (ws) => ws.some((w) => w.id === team.id));
  check("Bob's fresh token lists the team as Member", bob.workspaces.some((w) => w.id === team.id && w.role === 'member'));
  check('Each claim entry carries its revision v', alice.workspaces.every((w) => Number.isInteger(w.v) && w.v >= 1));

  // Only access tokens issued to the account center itself (typ Bearer, azp account-center) reach its API.
  const center = await centerTokens(aliceContext);
  check("The account center's access token says typ Bearer, its ID token typ ID",
    claims(center.access_token).typ === 'Bearer' && claims(center.id_token).typ === 'ID' && claims(center.id_token).azp === 'account-center');
  check("The account center's access token is accepted", (await api('GET', '/api/me', center.access_token)).status === 200);
  check("The account center's ID token is refused as a bearer", (await api('GET', '/api/me', center.id_token)).status === 401);
  const otherClient = (await passwordToken(users.alice)).access_token;
  check("Another client's access token with the account center's aud is refused",
    [].concat(claims(otherClient).aud).includes('account-center') && (await api('GET', '/api/me', otherClient)).status === 401);

  // --- 4. Usage API with a service token ----------------------------------
  const service = (await tokenRequest({ grant_type: 'client_credentials', client_id: 'arxtic-service', client_secret: 'dev-arxtic-service-secret' })).access_token;
  const serviceClaims = claims(service);
  check('Service token: aud accounts-api and typ Bearer', [].concat(serviceClaims.aud).includes('accounts-api') && serviceClaims.typ === 'Bearer');
  const notRouted = await fetch(`${BASE}/v1/usage/reservations`, { method: 'POST', headers: { Authorization: `Bearer ${service}` } });
  check('The usage API is not served on the public host', notRouted.status === 404);
  const personal = alice.workspaces[0].id;
  const usage = { workspaceId: personal, product: 'arxtic', accountSub: aliceClaims.sub, meter: 'ai_tokens', quantity: 1000, idempotencyKey: `smoke-${Date.now()}` };
  const freeTeam = await api('POST', '/v1/usage/reservations', service, { ...usage, workspaceId: team.id, idempotencyKey: `smoke-team-${Date.now()}` });
  check("In a Free team the person's own included usage counts: 201", freeTeam.status === 201, JSON.stringify(freeTeam.body));
  const reserved = await api('POST', '/v1/usage/reservations', service, usage);
  check('Reserve: 201', reserved.status === 201, JSON.stringify(reserved.body));
  const committed = await api('POST', `/v1/usage/reservations/${reserved.body?.reservationId}/commit`, service, { quantity: 800 });
  check('Commit: chargedUsd', committed.status === 200 && committed.body?.chargedUsd === '0.001320', JSON.stringify(committed.body));
  const mismatch = await api('POST', '/v1/usage/reservations', service, { ...usage, product: 'chaox', idempotencyKey: 'smoke-mismatch' });
  check('Another product: 403', mismatch.status === 403 && mismatch.body?.code === 'product-mismatch');
  const tooMuch = await api('POST', '/v1/usage/reservations', service, { ...usage, quantity: 10_000_000, idempotencyKey: `smoke-big-${Date.now()}` });
  check('Beyond the pool: 402 with links', tooMuch.status === 402 && tooMuch.body?.links?.upgrade?.includes(`/w/${personal}/plans`), JSON.stringify(tooMuch.body?.links));
  // The same client reads its workspaces' state (which Teams were deleted). It adds no agents: no plan of the app includes them.
  const states = await api('POST', '/v1/workspaces/state', service, { product: 'arxtic', workspaceIds: [team.id, personal] });
  check('Workspace state with the service token: 200, not deleted', states.status === 200 &&
    states.body?.workspaces?.length === 2 && states.body.workspaces.every((w) => w.deleted === false), JSON.stringify(states.body));
  const agent = await api('POST', `/v1/workspaces/${team.id}/agents`, service,
    { product: 'arxtic', actorSub: aliceClaims.sub, agentRef: 'smoke', name: 'Smoke', role: 'member' });
  check('No plan of the app includes agents: 402', agent.status === 402 && agent.body?.code === 'feature-not-included', JSON.stringify(agent.body));
  await page.goto(`${BASE}/w/${personal}/usage`);
  await page.waitForSelector('[data-testid=pool-available]');
  check('Usage page shows the charge', (await page.textContent('body')).includes('arxtic.ai_tokens'));
  await audit(page, 'usage');

  // --- 7. Billing (stripe-mock) -------------------------------------------
  await page.goto(`${BASE}/w/${personal}/plans`);
  await page.waitForSelector('[data-testid=pricing-table]', { timeout: 30000 });
  check('Plans page: Free, with the plans priced from Stripe', (await page.textContent('[data-testid=plan-label]')).trim() === 'Free' &&
    (await page.locator('[data-testid=choose-chaox_pro_monthly]').count()) === 1);
  await audit(page, 'plans');
  await page.goto(`${BASE}/w/${personal}/billing`);
  await page.waitForSelector('section[aria-labelledby=credit-title]', { timeout: 30000 });
  check('Billing page: what is paid, and no plans', (await page.locator('[data-testid=pricing-table], [data-testid=plan-label]').count()) === 0);
  await audit(page, 'billing');
  await page.goto(`${BASE}/checkout?product=chaox&tier=pro&interval=monthly`);
  await page.waitForSelector('[data-testid=checkout-continue]', { timeout: 30000 });
  check('Checkout confirms the Personal workspace and shows the price', (await page.textContent('[data-testid=checkout-total]')).includes('$'));
  await audit(page, 'checkout');
  await page.goto(`${BASE}/checkout?product=chaox&tier=enterprise&interval=monthly`);
  await page.waitForSelector('[data-testid=unknown-plan]');
  check('An unknown checkout combination shows the plans', (await page.locator('[data-testid=pricing-table]').count()) === 1);
  await audit(page, 'checkout, unknown plan');

  // Pages people reach signed out, in a browser of their own (a failed sign-in logs an error on purpose).
  const visitor = await (await browser.newContext()).newPage();
  await visitor.goto(`${BASE}/invitations/accept?token=not-a-token`);
  await visitor.waitForSelector("text=This link doesn't work");
  await audit(visitor, 'invitation not found');
  await visitor.goto(`${BASE}/auth/callback?code=x&state=not-a-state`);
  await visitor.waitForSelector('text=Sign-in failed');
  await audit(visitor, 'sign-in failed');
  await visitor.goto(`${BASE}/account-deleted`);
  await visitor.waitForSelector('[data-testid=account-deleted]');
  await audit(visitor, 'account deleted');
  const session = await api('POST', `/api/workspaces/${personal}/billing/checkout`, await centerToken(aliceContext), { product: 'chaox', tier: 'pro', interval: 'monthly' });
  check('Checkout Session created (stripe-mock)', session.status === 200 && session.body?.url?.startsWith('https://'), JSON.stringify(session.body));
  const payload = JSON.stringify({ id: 'evt_smoke', object: 'event', type: 'customer.subscription.updated', data: { object: { id: 'sub_x', object: 'subscription' } } });
  const forged = await fetch(`${BASE}/api/stripe/webhook`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'Stripe-Signature': `t=${Math.floor(Date.now() / 1000)},v1=${createHmac('sha256', 'wrong').update('x').digest('hex')}` },
    body: payload,
  });
  check('The public webhook refuses a bad signature', forged.status === 400);

  // --- 5. A new Keycloak user gets a claim without calling the API --------
  const adminToken = (await (await fetch(`${KC}/realms/master/protocol/openid-connect/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ grant_type: 'password', client_id: 'admin-cli', username: 'admin', password: process.env.KEYCLOAK_ADMIN_PASSWORD ?? 'admin' }),
  })).json()).access_token;
  const newcomer = await createPerson(adminToken, 'newcomer');
  check('A new Keycloak user is created', newcomer.created);
  const signedUpAt = Date.now();
  const first = claims((await passwordToken(newcomer)).access_token);
  const arrived = await waitForClaim(async () => (await passwordToken(newcomer)).access_token, (ws) => ws.length > 0, 20000);
  const seconds = ((Date.now() - signedUpAt) / 1000).toFixed(1);
  check("The new user's first token has no claim yet, or already has one", first.workspaces === undefined || Array.isArray(first.workspaces));
  check('The claim appears within 10 s of the first sign-in, with no API call', arrived.workspaces?.[0]?.kind === 'personal' && Number(seconds) <= 10, `${seconds} s`);

  const kcUser = await (await fetch(`${KC}/admin/realms/jagveer/users/${aliceClaims.sub}`, { headers: { Authorization: `Bearer ${adminToken}` } })).json();
  check('Keycloak has one claim attribute per product, and the profile is intact',
    ['arxtic', 'ayrport', 'biostox', 'caxadia', 'chaox', 'xygnal'].every((p) => kcUser.attributes?.[`workspaces_${p}`]?.length === 1) &&
      kcUser.firstName === 'Alice' && kcUser.lastName === 'Developer' && kcUser.emailVerified === true);

  // --- 6. 50 workspaces ---------------------------------------------------
  // One person can own 3 Teams on Free, so sixteen people create them and Alice joins with their invite links.
  const aliceApi = await centerToken(aliceContext);
  const links = [];
  const found = async (person) => {
    const founder = await createPerson(adminToken, `founder-${person}`);
    const context = await browser.newContext();
    const token = await centerToken(context, founder);
    await context.close();
    const urls = [];
    for (let i = 0; i < 3; i++) {
      const created = await api('POST', '/api/workspaces', token, { name: `Bulk team ${person}${i} with a longer name` });
      const link = await api('POST', `/api/workspaces/${created.body.id}/invite-links`, token, {});
      if (link.status !== 201) throw new Error(`invite link: ${link.status} ${JSON.stringify(link.body)}`);
      urls.push(link.body.url);
    }
    links.push(urls);
  };
  for (let person = 0; person < 16; person += 4) await Promise.all([0, 1, 2, 3].map((next) => found(person + next)));
  const refusedJoins = [];
  for (const url of links.flat()) {
    const joined = await api('POST', '/api/invite-links/join', aliceApi, { token: url.split('/').pop() });
    if (joined.status !== 200) refusedJoins.push(`${joined.status} ${joined.body?.code}`);
  }
  check('Alice joins 48 Teams with their invite links', refusedJoins.length === 0, refusedJoins.join(', '));
  const big = await waitForClaim(() => productToken(aliceContext), (ws) => ws.length >= 50);
  const size = JSON.stringify(big.workspaces).length;
  check('50 workspaces: the per-product claim round-trips', big.workspaces.length === 50, `${size} bytes of claim, ${big.token.length} byte token`);

  // --- 8. Metrics -----------------------------------------------------------
  const scrape = await fetch(`${USAGE_API}/metrics`);
  const metrics = await scrape.text();
  check('The API serves Prometheus metrics with every outbox read',
    scrape.status === 200 && (scrape.headers.get('content-type') ?? '').startsWith('text/plain; version=0.0.4') &&
      /^accounts_outbox_backlog_up 1$/m.test(metrics) && /^accounts_outbox_pending\{outbox="claim_sync"\} \d+$/m.test(metrics));
  check('Metrics count worker rounds and webhook outcomes',
    /^accounts_worker_rounds_total\{worker="claim-sync"\} [1-9]/m.test(metrics) &&
      /^accounts_stripe_webhooks_total\{outcome="invalid-signature"\} [1-9]/m.test(metrics));
  check('/metrics is not served on the public host', (await fetch(`${BASE}/metrics`)).status === 404);
  for (const path of ['/invitations/accept?token=t', '/join/lnk_t', '//Join/lnk_t', '/unsubscribe?token=t&kind=product']) {
    const page = await fetch(`${BASE}${path}`);
    check(`${path.split('?')[0]} sends no Referer and isn't cached`,
      page.status === 200 && page.headers.get('referrer-policy') === 'no-referrer' && page.headers.get('cache-control') === 'no-store');
  }

  // --- 9. The rest of the pages ---------------------------------------------
  const author = claims((await passwordToken(newcomer)).access_token);
  const report = await api('POST', '/v1/reports', service, {
    reporter: claims(bob.token).sub, category: 'spam', reason: 'The same text in every document',
    item: {
      kind: 'document', id: 'smoke-1', version: '1', author: { sub: author.sub }, url: `${PRODUCT_URL}/p/smoke-1`,
      title: 'Buy now', text: 'The same text again', context: null, images: [],
    },
  });
  check('An app sends a report', report.status === 201, JSON.stringify(report.body));
  await page.goto(`${BASE}/moderation`);
  await page.waitForSelector('[data-testid=cases] a');
  await audit(page, 'reports');
  await page.click('[data-testid=cases] a');
  await page.waitForSelector('#item-title');
  await audit(page, 'one report');
  const casePath = `/api/moderation/cases/${page.url().split('/').pop()}`;
  const { version } = (await api('GET', casePath, await centerToken(aliceContext))).body;
  const decided = await api('PUT', casePath, await centerToken(aliceContext), { version, hidden: true, reason: 'Repeated advertising' });
  check('The operator hides what was reported', decided.status < 300, JSON.stringify(decided.body));
  await page.goto(`${BASE}/operator`);
  await page.waitForSelector('main h1:has-text("Instance access")');
  await audit(page, 'instance access');
  await page.goto(`${BASE}/email`);
  await page.waitForSelector('[data-testid=save-email]');
  await audit(page, 'email settings');

  const authorContext = await browser.newContext();
  const authorPage = await authorContext.newPage();
  await authorPage.goto(`${BASE}/decisions`);
  await signIn(authorPage, newcomer);
  await authorPage.waitForSelector('[data-testid=decisions] li', { timeout: 30000 });
  check('The author reads why it was hidden', (await authorPage.textContent('[data-testid=decisions]')).includes('Repeated advertising'));
  await audit(authorPage, 'decisions about your content');
  await authorPage.goto(BASE);
  await authorPage.fill('#handle', 'admin');
  await authorPage.waitForSelector('#handle-verdict .field-error');
  check('A reserved handle is refused while typing', (await authorPage.textContent('#handle-verdict')).includes('reserved'));

  // An assistant asks for access. Nothing listens at its address: the browser only has to be sent there.
  await page.goto(`${BASE}/account/connections`);
  await page.waitForSelector('main :text("No connected apps")');
  await audit(page, 'connected apps, none yet');
  const callback = 'http://127.0.0.1:45999/callback';
  await page.route(`${callback}**`, (route) => route.fulfill({ status: 200, contentType: 'text/plain', body: 'ok' }));
  const client = await (await fetch(`${BASE}/api/oauth/register`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ redirect_uris: [callback], token_endpoint_auth_method: 'none' }),
  })).json();
  await page.goto(`${BASE}/api/oauth/authorize?${new URLSearchParams({
    response_type: 'code', client_id: client.client_id, redirect_uri: callback, state: 'smoke', resource: `${AYRPORT_URL}/mcp`,
    scope: 'ayrport.read offline_access', code_challenge: createHash('sha256').update('smoke').digest('base64url'), code_challenge_method: 'S256',
  })}`);
  await page.waitForSelector('#workspace');
  await page.selectOption('#workspace', personal);
  await page.waitForSelector('main fieldset');
  await audit(page, 'connect an app');
  await page.click('main button.btn-primary');
  await page.waitForURL(`${callback}?**`);
  check('Approving sends the browser back to the assistant with a code', new URL(page.url()).searchParams.has('code'));

  await visitor.goto(links[0][0]);
  await visitor.waitForSelector('main h1:has-text("Join Bulk team")');
  await audit(visitor, 'invite link, signed out');
  await visitor.goto(`${BASE}/unsubscribe?token=not-a-token&kind=product`);
  await visitor.waitForSelector('h1:has-text("Turn off")');
  await audit(visitor, 'unsubscribe');
  await visitor.goto(`${BASE}/no-such-page`);
  await visitor.waitForSelector('h1');
  await audit(visitor, 'page not found');

  check('No console errors in the account center', consoleErrors.length === 0, consoleErrors.join(' | '));
} finally {
  await browser.close();
}

const failed = results.filter((r) => !r.ok);
console.log(`\n${results.length - failed.length}/${results.length} checks passed`);
process.exit(failed.length === 0 ? 0 : 1);
