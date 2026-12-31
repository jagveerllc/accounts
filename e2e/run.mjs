// End-to-end test of the hosted stack (e2e/compose.saas.yaml, which runs stack/compose.saas.yaml): the production
// Keycloak realm, the control plane (account center, usage ledger, billing against stripe-mock) and the six apps
// connected to it. Headless Chrome through playwright-core, plus HTTP calls (helpers shared with dev/seed.mjs in
// stack/lib.mjs). e2e/README.md describes what it covers.
//
//   docker compose -f e2e/compose.saas.yaml up -d --build --wait --wait-timeout 1800
//   PLAYWRIGHT_CORE=/path/to/node_modules/playwright-core \
//   CHROME="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" node e2e/run.mjs
//
// Every run registers new accounts, so it can run again on the same stack. It prints one line per check and a
// table per scenario, and exits 1 if any check failed. Screenshots go to E2E_OUT (default: a temp directory).
//
// Environment (defaults match compose.saas.yaml): ACCOUNTS_URL, ACCOUNTS_API_URL, ARXTIC_URL, BIOSTOX_URL,
// CHAOX_URL, CAXADIA_URL, AYRPORT_URL, XYGNAL_URL, KEYCLOAK_URL, MAILPIT_URL, MODEL_URL, ARXTIC_MODEL_URL,
// STRIPE_STATE_URL, STRIPE_WEBHOOK_SECRET, E2E_PROJECT (the compose project, for pausing the control plane in
// scenarios 1 and 8; E2E_PAUSE=0 skips that), E2E_ONLY
// (scenario numbers to run, e.g. "12,13"; the others build on each other, 12 and 13 only on themselves, 14 to 17 on
// nothing), E2E_OUT, PLAYWRIGHT_CORE, CHROME.
import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { crc32, deflateRawSync, deflateSync } from 'node:zlib';
import {
  claims, clientToken, completeCheckout, deliverCheckoutEvents, deliverWebhook, http, sleep, stripeEvent, waitFor,
} from '../stack/lib.mjs';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_CORE ?? 'playwright-core');

const ACCOUNTS = process.env.ACCOUNTS_URL ?? 'http://localhost:18600';
const ACCOUNTS_API = process.env.ACCOUNTS_API_URL ?? 'http://localhost:18601';
const ARXTIC = process.env.ARXTIC_URL ?? 'http://localhost:18610';
const BIOSTOX = process.env.BIOSTOX_URL ?? 'http://localhost:18620';
const CHAOX = process.env.CHAOX_URL ?? 'http://localhost:18630';
const CAXADIA = process.env.CAXADIA_URL ?? 'http://localhost:18660';
const AYRPORT = process.env.AYRPORT_URL ?? 'http://localhost:18640';
const XYGNAL = process.env.XYGNAL_URL ?? 'http://localhost:18670';
const KC = process.env.KEYCLOAK_URL ?? 'http://localhost:18680';
const MAILPIT = process.env.MAILPIT_URL ?? 'http://localhost:18625';
const MODEL = process.env.MODEL_URL ?? 'http://localhost:18690';
// Arxtic's own stub model (arxtic-model): 1,000 + 200 tokens for every call.
const ARXTIC_MODEL = process.env.ARXTIC_MODEL_URL ?? 'http://localhost:18691';
const ARXTIC_TOKENS_PER_CALL = 1200;
const catalog = JSON.parse(fs.readFileSync(new URL('../deploy/catalog.example.json', import.meta.url), 'utf8'));
const limitsFor = (product, tier) => catalog.Products[product].Tiers[tier].Limits;
/** What AI tokens cost, the same in every app: the rate in the example catalog. */
const aiTokenUsd = catalog.Products.arxtic.Meters['arxtic.ai_tokens'].UnitPriceUsd;
const aiUsd = (tokens) => tokens * aiTokenUsd;
/** What the control plane says when usage is refused: on the workspace's own pool, or on a member's in a Free team. */
const usageRefused = /usage limit|own included usage/i;
/** Caxadia's features on Free, as the claim lists them: every one but the paid badge. */
const caxadiaFree = 'agent_members,ai,long_form,team_publishing';
const STRIPE = process.env.STRIPE_STATE_URL ?? 'http://localhost:18611';
const WEBHOOK_SECRET = process.env.STRIPE_WEBHOOK_SECRET ?? 'whsec_saas_stack';
const PROJECT = process.env.E2E_PROJECT ?? 'saas-e2e';
const OUT = process.env.E2E_OUT ?? fs.mkdtempSync(path.join(os.tmpdir(), 'saas-e2e-'));
const ISSUER = `${KC}/realms/jagveer`;
fs.mkdirSync(OUT, { recursive: true });

// --- Results -----------------------------------------------------------------------------------------------
const scenarios = [];
let current = null;

function check(name, condition, detail = '') {
  const ok = !!condition;
  current.checks.push({ name, ok, detail });
  console.log(`${ok ? 'ok  ' : 'FAIL'}  ${name}${detail ? ` (${detail})` : ''}`);
  return ok;
}

// E2E_ONLY: run only these scenarios (by number). Most scenarios use what earlier ones made.
const only = process.env.E2E_ONLY ? new Set(process.env.E2E_ONLY.split(',').map((n) => n.trim())) : null;

async function scenario(title, run) {
  if (only && !only.has(title.split('.')[0])) return;
  current = { title, checks: [], error: null };
  scenarios.push(current);
  console.log(`\n# ${title}`);
  try {
    await run();
  } catch (error) {
    current.error = error;
    console.log(`FAIL  ${title} stopped: ${error.stack ?? error}`);
  }
}

async function shot(page, name) {
  await page.screenshot({ path: path.join(OUT, `${name}.png`), fullPage: true }).catch(() => undefined);
}

// --- Small helpers (the rest are in stack/lib.mjs) -----------------------------------------------------------
const run = Date.now().toString(36);

/** The compose service's container ID (for pausing it), or null without docker. */
function container(service) {
  try {
    return execFileSync('docker', ['ps', '-q', '--filter', `label=com.docker.compose.project=${PROJECT}`,
      '--filter', `label=com.docker.compose.service=${service}`], { encoding: 'utf8' }).trim() || null;
  } catch {
    return null;
  }
}

// --- Keycloak and Mailpit ----------------------------------------------------------------------------------
/** Keycloak's verification email for `email` (the newest, sent at or after `since` when given), and the link in it. */
async function verificationLink(email, since = 0) {
  const message = await waitFor(async () => {
    const found = await http('GET', `${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${email}"`)}`);
    return found.json?.messages?.find((m) => /verif/i.test(m.Subject) && Date.parse(m.Created) >= since - 1000);
  }, 30000);
  if (!message) throw new Error(`no verification email for ${email}`);
  const text = (await http('GET', `${MAILPIT}/api/v1/message/${message.ID}`)).json.Text;
  const link = text.match(new RegExp(`${ISSUER}/login-actions/action-token\\S+`))?.[0];
  if (!link) throw new Error(`no link in the verification email for ${email}`);
  return { subject: message.Subject, link };
}

/**
 * From Keycloak's sign-in page: "Create account", the registration form (email and names; Keycloak asks for the
 * password after the email is verified), then `beforeSubmit`, then submit. Returns the verification page's text.
 */
async function register(page, user, beforeSubmit = async () => undefined) {
  await page.waitForURL(`${ISSUER}/protocol/openid-connect/auth**`, { timeout: 30000 });
  await page.locator('a[href*="registration"]').first().click();
  await page.waitForSelector('#kc-register-form', { timeout: 30000 });
  await page.fill('#email', user.email);
  await page.fill('#firstName', user.firstName);
  await page.fill('#lastName', user.lastName);
  await beforeSubmit();
  await page.locator('#kc-register-form [type=submit]').click();
  await page.waitForLoadState('domcontentloaded');
  return page.locator('body').innerText();
}

/** Opens the verification link in the same browser (it continues the sign-in) and sets the password. */
async function verifyAndSetPassword(page, user, since = 0) {
  const { link } = await verificationLink(user.email, since);
  await page.goto(link);
  await page.waitForSelector('#password-new', { timeout: 30000 });
  await page.fill('#password-new', user.password);
  await page.fill('#password-confirm', user.password);
  await page.locator('#kc-passwd-update-form [type=submit]').click();
}

// --- Apps --------------------------------------------------------------------------------------------------
const apps = {
  arxtic: { name: 'Arxtic', url: ARXTIC, client: 'arxtic' },
  biostox: { name: 'Biostox', url: BIOSTOX, client: 'biostox' },
  chaox: { name: 'Chaox', url: CHAOX, client: 'chaox' },
  caxadia: { name: 'Caxadia', url: CAXADIA, client: 'caxadia' },
  ayrport: { name: 'Ayrport', url: AYRPORT, client: 'ayrport' },
  xygnal: { name: 'Xygnal', url: XYGNAL, client: 'xygnal' },
  accounts: { name: 'Account center', url: ACCOUNTS, client: 'account-center' },
};

/** The six products, without the account center. */
const products = Object.values(apps).filter((app) => app !== apps.accounts);

/** The access token oidc-client-ts keeps in the page's localStorage. */
async function storedToken(page, app) {
  const key = `oidc.user:${ISSUER}:${app.client}`;
  const user = await page.evaluate((k) => localStorage.getItem(k), key);
  return user ? JSON.parse(user).access_token : null;
}

/**
 * A token refresh as the app does it when the access token expires: marks the stored token expired and reloads,
 * so the app renews it with its refresh token. Returns the new access token.
 */
async function refreshToken(page, app) {
  const before = await storedToken(page, app);
  await page.evaluate(() => {
    for (const key of Object.keys(localStorage)) {
      if (!key.startsWith('oidc.user:')) continue;
      const user = JSON.parse(localStorage.getItem(key));
      user.expires_at = Math.floor(Date.now() / 1000) - 60;
      localStorage.setItem(key, JSON.stringify(user));
    }
  });
  await page.reload();
  const token = await waitFor(async () => {
    const value = await storedToken(page, app);
    return value && value !== before ? value : null;
  }, 20000, 300);
  if (!token) throw new Error(`${app.name}: the token wasn't refreshed`);
  return token;
}

/** Refreshes until the `workspaces` claim satisfies `predicate`; returns {token, workspaces}. */
async function waitForClaim(page, app, predicate, timeoutMs = 45000) {
  let last = null;
  const found = await waitFor(async () => {
    const token = await refreshToken(page, app);
    last = { token, workspaces: claims(token).workspaces };
    return Array.isArray(last.workspaces) && predicate(last.workspaces) ? last : null;
  }, timeoutMs, 1500);
  return found ?? last;
}

/**
 * Signs in from an app's sign-in page; with a Keycloak session the redirect comes straight back. Someone already
 * signed in is sent on without the button.
 */
async function signInToApp(page, app) {
  await page.goto(`${app.url}/signin`);
  const button = page.locator('[data-testid=sign-in]').first();
  if (await button.waitFor({ timeout: 10000 }).then(() => true, () => false)) await button.click();
  await page.waitForURL((url) => url.pathname === '/welcome' || url.toString().startsWith(`${app.url}/`) &&
    !url.pathname.startsWith('/auth/') && !url.pathname.startsWith('/signin'), { timeout: 45000 });
  if (app !== apps.accounts) await openWithHandle(page, app);
}

/**
 * An app with profiles sends whoever has no handle to the account center to choose one, and gets them back. True once it
 * knows the handle of whoever is signed in on `page`, and in an app without profiles.
 */
async function withHandle(page, app) {
  if (new URL(page.url()).pathname === '/welcome') {
    await chooseHandle(page);
    await page.waitForURL(`${app.url}/**`, { timeout: 30000 });
  }
  // The page can leave for the account center while it is asked.
  const me = page.url().startsWith(`${app.url}/`) ? await appApi(page, app, 'GET', '/profiles/me').catch(() => null) : null;
  // Without a profile the app has only just met them: it doesn't know yet, and may still send the page away.
  return me?.status === 404 || me?.json?.needsHandle === false && !!me.json.profile;
}

async function openWithHandle(page, app) {
  if (!await waitFor(() => withHandle(page, app), 60000, 500)) throw new Error(`${app.name} doesn't open: ${page.url()}`);
}

async function appApi(page, app, method, apiPath, body) {
  return http(method, `${app.url}/api${apiPath}`, { token: await storedToken(page, app), body });
}

async function toast(page) {
  await page.waitForSelector('app-toast-container :text-matches(".+")', { timeout: 15000 }).catch(() => undefined);
  await sleep(500);
  return (await page.locator('app-toast-container').innerText().catch(() => '')).trim();
}

const ws = (workspaces, predicate) => workspaces?.find(predicate) ?? null;

// --- Biostox -----------------------------------------------------------------------------------------------
/** Keep the invitation usable for the next step and verify the recipient is visible before revoking. */
async function checkInvitationOnPhone(center, email) {
  const viewport = center.viewportSize();
  try {
    await center.setViewportSize({ width: 320, height: 740 });
    const recipient = center.locator('[data-testid=invitations]').getByText(email, { exact: true });
    await recipient.waitFor();
    check('Pending invitations show the entire address at 320px',
      await recipient.evaluate((el) => el.scrollWidth <= el.clientWidth && document.documentElement.scrollWidth <= innerWidth));
    const revoke = center.getByRole('button', { name: `Revoke the invitation for ${email}`, exact: true });
    await revoke.press('Enter');
    const dialog = center.getByRole('alertdialog');
    await dialog.waitFor();
    check('Revoke confirms the recipient and starts on Cancel',
      (await dialog.innerText()).includes(email) && await dialog.getByRole('button', { name: 'Cancel' }).evaluate((el) => document.activeElement === el));
    await center.keyboard.press('Escape');
    await dialog.waitFor({ state: 'hidden' });
    check('Escape leaves the invitation intact and restores focus', await revoke.evaluate((el) => document.activeElement === el));
  } finally {
    await center.setViewportSize(viewport);
  }
}

/** The account center asks a new account for its handle before it opens a page. */
async function chooseHandle(center) {
  // The sign-in's callback has a main part too.
  await center.waitForFunction(() => !location.pathname.startsWith('/auth/') && document.querySelector('#main-content'),
    null, { timeout: 60000 });
  if (new URL(center.url()).pathname !== '/welcome') return;
  await center.fill('#handle', `e2e-${run}-${Math.random().toString(36).slice(2, 8)}`);
  await center.click('button[type=submit]');
  await center.waitForURL((url) => url.pathname !== '/welcome', { timeout: 30000 });
}

/** Opens a page of the account center as someone who is signed in. */
async function openCenter(center, url) {
  await center.goto(url);
  await chooseHandle(center);
}

/** The isolated realm disables external providers. Its security console returns to account settings. */
async function checkSecurityReturn(center) {
  await openCenter(center, `${ACCOUNTS}/account`);
  await center.waitForSelector('[data-testid=security-section]');
  check('No Linked accounts link without external sign-in providers',
    await center.locator('[data-security="account-security/linked-accounts"]').count() === 0);
  await center.click('[data-security="account-security/signing-in"]');
  const back = center.getByRole('link', { name: /Back to Account center/i });
  await back.waitFor();
  check('Keycloak links back to account settings', await back.getAttribute('href') === `${ACCOUNTS}/account`);
  await back.click();
  await center.waitForSelector('[data-testid=security-section]');
  check('The security console returns to the same account screen', center.url() === `${ACCOUNTS}/account`);
}

/** A link to a filtered Explore or to one program opens just that, in the team's workspace. */
async function biostoxLinks(page, teamSlug) {
  const team = `${BIOSTOX}/w/${teamSlug}`;

  await page.goto(`${team}/explore?lens=network&kinds=ClinicalStudy`);
  await page.waitForSelector('#network-search');
  const link = new URL(page.url());
  check('A filtered Explore link preserves the lens and record kind',
    link.pathname === `/w/${teamSlug}/explore` && link.searchParams.get('lens') === 'network' &&
      link.searchParams.get('kinds') === 'ClinicalStudy', page.url());

  await page.goto(`${team}/programs/casgevy`);
  await page.getByRole('heading', { name: 'Casgevy', exact: true }).waitFor();
  check('A program deep link stays in the team and links to its evidence there',
    page.url() === `${team}/programs/casgevy` &&
      await page.locator(`a[href="/w/${teamSlug}/d/fda-casgevy-approval-2023"]`).isVisible(), page.url());
}

/** Viewing team records allows personal follows, even when shared edits are forbidden. */
async function biostoxFollows(owner, viewer, teamSlug, ownerSlug, viewerSlug) {
  const api = (page, slug, method = 'GET', body) => appApi(page, apps.biostox, method, `/workspaces/${slug}/follows`, body);
  const program = { kind: 'program', targetId: 'casgevy' };
  const matches = (f) => f?.kind === program.kind && f.targetId === program.targetId;
  const follow = await api(viewer, teamSlug, 'POST', program);
  check('The Biostox Viewer can follow a team program privately', follow.status === 200 && matches(follow.json), follow.status);
  const mine = await api(viewer, teamSlug);
  check('The follow appears in the Viewer’s team list', mine.status === 200 && Array.isArray(mine.json) && mine.json.some(matches));
  for (const [page, slug, label] of [[owner, teamSlug, 'the Owner’s team list'], [viewer, viewerSlug, 'the Viewer’s Personal list']]) {
    const other = await api(page, slug);
    check(`Biostox keeps the follow out of ${label}`, other.status === 200 && Array.isArray(other.json) && !other.json.some(matches));
  }
  const privateList = await api(viewer, ownerSlug);
  check('The Viewer cannot read the Owner’s Personal follows', privateList.status === 404, privateList.status);
}

// --- Caxadia -----------------------------------------------------------------------------------------------
/** A Caxadia agent's call with its credential (Bearer cax_…). */
const agentApi = (token, method, apiPath, body) => http(method, `${CAXADIA}/api${apiPath}`, { token, body });

/** The workspace and usage APIs (/v1, cluster-internal) as Caxadia calls it, with caxadia-service's client credentials. */
async function serviceApi(method, apiPath, body) {
  const token = await clientToken(`${ISSUER}/protocol/openid-connect/token`, 'caxadia-service', 'stackCaxadiaServiceSecret');
  return http(method, `${ACCOUNTS_API}/v1${apiPath}`, { token, body });
}

/** A short summary of a problem response for a check's detail. */
const problem = (response) => `${response.status} ${response.text.slice(0, 400)}`;

// --- Ayrport and the entitlement API -------------------------------------------------------------------------
/**
 * The entitlement API (/v1/entitlements, cluster-internal) as Ayrport calls it, with ayrport-service's client
 * credentials by default, or another client's to see it refused.
 */
async function entitlementApi(method, apiPath, body, client = ['ayrport-service', 'stackAyrportServiceSecret']) {
  const token = client ? await clientToken(`${ISSUER}/protocol/openid-connect/token`, ...client) : undefined;
  return http(method, `${ACCOUNTS_API}/v1/entitlements${apiPath}`, { token, body });
}

/** One workspace's entry from POST /v1/entitlements/availability. */
async function availability(workspaceId) {
  const answer = await entitlementApi('POST', '/availability', { product: 'ayrport', workspaceIds: [workspaceId] });
  return answer.status === 200 ? answer.json[0] : null;
}

/** Every serving-loss event after `after`, page by page: {events, cursor}. */
async function servingLosses(after) {
  const events = [];
  let cursor = after;
  for (;;) {
    const page = await entitlementApi('GET', `/events?after=${cursor}&limit=100`);
    if (page.status !== 200) throw new Error(`the serving-loss feed answered ${problem(page)}`);
    events.push(...page.json.events);
    if (page.json.events.length < 100) return { events, cursor: page.json.nextCursor };
    cursor = page.json.nextCursor;
  }
}

/** A ZIP of these entries: `stored` ones as they are, the others compressed with Deflate. */
function zip(entries) {
  const parts = [];
  const directory = [];
  let offset = 0;
  for (const { name, data, stored } of entries) {
    const bytes = Buffer.from(data);
    const fileName = Buffer.from(name, 'utf8');
    const packed = stored ? bytes : deflateRawSync(bytes);
    const header = Buffer.alloc(30);
    header.writeUInt32LE(0x04034b50, 0);
    header.writeUInt16LE(20, 4);
    header.writeUInt16LE(stored ? 0 : 8, 8);
    header.writeUInt16LE(0x21, 12); // 1980-01-01
    header.writeUInt32LE(crc32(bytes), 14);
    header.writeUInt32LE(packed.length, 18);
    header.writeUInt32LE(bytes.length, 22);
    header.writeUInt16LE(fileName.length, 26);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0);
    central.writeUInt16LE(20, 4);
    header.copy(central, 6, 4, 30); // what both have, in the same order
    central.writeUInt32LE(offset, 42);
    parts.push(header, fileName, packed);
    directory.push(central, fileName);
    offset += header.length + fileName.length + packed.length;
  }
  const centralBytes = Buffer.concat(directory);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(centralBytes.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...parts, centralBytes, end]);
}

/** A picture of one grey, for the cover that every work has. */
function png(width, height) {
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type, 'latin1'), data]);
    const [length, check] = [Buffer.alloc(4), Buffer.alloc(4)];
    length.writeUInt32BE(data.length);
    check.writeUInt32BE(crc32(body));
    return Buffer.concat([length, body, check]);
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header[8] = 8; // bits of a pixel, which is one grey
  const rows = Buffer.alloc((width + 1) * height, 0x60);
  for (let row = 0; row < height; row++) rows[row * (width + 1)] = 0; // no filter
  return Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), chunk('IHDR', header), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]);
}

/** A small work as an .ayr file, the only thing Ayrport takes: one page that shows its title, and a cover. */
function ayrFile(title) {
  const files = [
    { path: 'index.html', type: 'text/html', data: Buffer.from(`<!doctype html><html lang="en"><meta charset="utf-8"><title>${title}</title><main><h1>${title}</h1></main></html>`) },
    { path: 'media/cover.png', type: 'image/png', data: png(1280, 720) },
  ];
  const contents = {
    format: '0.9', id: randomUUID(), version: '1.0.0', title, description: 'A work of the end-to-end test.', language: 'en',
    creators: [{ name: 'The end-to-end test' }], cover: { file: 'media/cover.png', alt: 'A plain grey picture' }, action: 'play', categories: ['game'],
    entry: 'index.html', content: { audience: 'everyone', notes: [] },
    accessibility: { features: ['none'], hazards: ['none'], controls: ['fullKeyboardControl', 'fullMouseControl', 'fullTouchControl'] },
    files: files.map(({ path: name, type, data }) => ({ path: name, type, size: data.length, sha256: createHash('sha256').update(data).digest('hex') })),
  };
  return zip([
    { name: 'mimetype', data: 'application/vnd.ayrport.ayr+zip', stored: true },
    { name: 'ayr.json', data: JSON.stringify(contents), stored: true },
    ...files.map(({ path: name, type, data }) => ({ name, data, stored: type === 'image/png' })),
  ]);
}

/** An app database's answer to `sql` (psql in the compose project's postgres container), or null without docker. */
function appSql(database, sql) {
  const id = container('postgres');
  if (!id) return null;
  try {
    return execFileSync('docker', ['exec', id, 'psql', '-U', 'postgres', '-d', database, '-tAc', sql], { encoding: 'utf8' }).trim();
  } catch {
    return null;
  }
}
const ayrportSql = (sql) => appSql('ayrport', sql);
/** The first of these columns that the app's table has: the apps move to the shared packages' names one by one. */
const column = (table, ...names) => `coalesce(${names.map((name) => `to_jsonb("${table}")->>'${name}'`).join(', ')})`;

// --- Stripe webhooks ---------------------------------------------------------------------------------------
/** Posts an event to the account center's public webhook, signed like Stripe (with the stack's secret by default). */
const deliver = (event, secret = WEBHOOK_SECRET) => deliverWebhook(ACCOUNTS, event, secret);

const stripeSample = async (objectPath) =>
  (await http('GET', `${STRIPE}${objectPath}`, { token: 'sk_test_stack' })).json;

// --- The test ----------------------------------------------------------------------------------------------
const ada = { email: `e2e-ada-${run}@example.com`, firstName: 'Ada', lastName: `Owner${run}`, password: `e2e-password-${run}` };
const ben = { email: `e2e-ben-${run}@example.com`, firstName: 'Ben', lastName: `Teammate${run}`, password: `e2e-password-${run}` };
const cyd = { email: `e2e-cyd-${run}@example.com`, firstName: 'Cyd', lastName: `Writer${run}`, password: `e2e-password-${run}` };
const fullName = (user) => `${user.firstName} ${user.lastName}`;
const teamName = `E2E Team ${run}`;
const state = {};

const browser = await chromium.launch({ executablePath: process.env.CHROME, headless: true });
const consoleErrors = [];
async function newUser(user) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  // Nothing may reach Stripe: Checkout URLs point at checkout.e2e.invalid, served here as a stand-in page.
  await context.route(/^https:\/\/([a-z0-9-]+\.)*stripe\.com\//, (route) => route.abort());
  await context.route(/^https:\/\/checkout\.e2e\.invalid\//, (route) =>
    route.fulfill({ status: 200, contentType: 'text/html', body: '<!doctype html><title>Stripe Checkout (e2e stand-in)</title><h1>Checkout</h1>' }));
  const pages = {};
  for (const key of Object.keys(apps)) {
    pages[key] = await context.newPage();
    pages[key].on('console', (m) => {
      // 402 (limits), 403 (a Viewer's writes) and 409 (setting up) are provoked on purpose.
      // Requests cut off by a navigation fail to fetch (status 0).
      if (m.type() === 'error' && !/\b(402|403|409)\b|status: 0\b|Failed to fetch/.test(m.text())) {
        consoleErrors.push(`${user.firstName}/${key}: ${m.text()}`);
      }
    });
    pages[key].on('dialog', (dialog) => dialog.accept());
  }
  return { ...user, context, pages };
}

try {
  const a = await newUser(ada);
  const b = await newUser(ben);
  const c = await newUser(cyd);

  // 1 ---------------------------------------------------------------------------------------------------------
  // A new user registers through Keycloak's form (Arxtic's theme), verifies the email through Mailpit and sets a
  // password. Arxtic shows "Setting up your account…" while the control plane is paused, then opens the Personal
  // workspace once the event poller has provisioned the account and written the claim (Arxtic Free with `ai`,
  // `public_pages`, `agents` and `source_hooks`). The other apps sign in with the same Keycloak session and show the
  // same Personal workspace (the same `ws_` ID; each token carries only its own product, and Ayrport's none:
  // it asks the entitlement API; Caxadia's also has `caxadia_actor: human`). Caxadia sends her to the account center to
  // choose her handle first, which becomes the workspace's address in every app. Each app refuses the next one's token.
  await scenario('1. Registration, email verification, the Personal workspace in every app', async () => {
    const page = a.pages.arxtic;
    await page.goto(`${ARXTIC}/`);
    await page.getByRole('button', { name: 'Sign in' }).click();
    // The control plane is paused while Ada registers, so Arxtic's first token has no claim and "Setting up
    // your account…" is shown until the event poller has written it (E2E_PAUSE=0: whichever comes first).
    const api = process.env.E2E_PAUSE === '0' ? null : container('accounts-api');
    const verifyPage = await register(page, ada, async () => {
      if (api) execFileSync('docker', ['pause', api]);
    });
    check('Keycloak registration (Arxtic theme) asks to verify the email', /verif/i.test(verifyPage) && page.url().startsWith(ISSUER));
    try {
      const mail = await verificationLink(ada.email);
      check('Keycloak sent the verification email through Mailpit', !!mail.link, mail.subject);
      await verifyAndSetPassword(page, ada);
      await page.waitForURL(`${ARXTIC}/**`, { timeout: 45000 });
      if (api) {
        const settingUp = await page.waitForSelector('[data-testid=setting-up]', { timeout: 30000 }).then(() => true, () => false);
        check('Arxtic shows "Setting up your account…" while the claim is missing', settingUp);
        await shot(page, '1-setting-up');
      }
    } finally {
      if (api) execFileSync('docker', ['unpause', api]);
    }
    const unpaused = Date.now();
    await page.waitForURL(new RegExp(`^${ARXTIC}/w/[a-z0-9-]+$`), { timeout: 60000 });
    const seconds = ((Date.now() - unpaused) / 1000).toFixed(1);
    check('…and resolves into the Personal workspace once the event poller wrote the claim', true, `${seconds} s, ${page.url()}`);
    await page.waitForSelector('[data-testid=current-workspace]');
    await shot(page, '1-arxtic-personal');

    const token = await storedToken(page, apps.arxtic);
    const tokenClaims = claims(token);
    const personal = ws(tokenClaims.workspaces, (w) => w.kind === 'personal');
    state.personal = personal;
    check('Arxtic token: aud arxtic, verified email', [].concat(tokenClaims.aud).includes('arxtic') && tokenClaims.email_verified === true);
    check('The claim has one Personal workspace (ws_ + ULID), Owner, Arxtic Free with ai, public_pages, agents and source_hooks',
      tokenClaims.workspaces.length === 1 && /^ws_[0-9a-z]{26}$/.test(personal?.id ?? '') && personal.role === 'owner' &&
        personal.products?.arxtic?.tier === 'free' &&
        ['ai', 'public_pages', 'agents', 'source_hooks'].every((f) => personal.products.arxtic.features.includes(f)) &&
        personal.products.arxtic.limits?.projects === limitsFor('arxtic', 'free').projects && Object.keys(personal.products).join() === 'arxtic',
      JSON.stringify(personal));
    check('Arxtic URL is the Personal workspace\'s slug', page.url() === `${ARXTIC}/w/${personal.slug}`);

    const bio = a.pages.biostox;
    await signInToApp(bio, apps.biostox);
    await bio.waitForURL(new RegExp(`^${BIOSTOX}/w/[a-z0-9-]+/(explore|today)(\\?.*)?$`), { timeout: 45000 });
    const bioClaims = claims(await storedToken(bio, apps.biostox));
    const bioPersonal = ws(bioClaims.workspaces, (w) => w.kind === 'personal');
    check('Biostox signs in with the same Keycloak session (shared account)', bioClaims.sub === tokenClaims.sub);
    check('Biostox shows the same Personal workspace', new URL(bio.url()).pathname.startsWith(`/w/${personal.slug}/`) && bioPersonal?.id === personal.id &&
      bioPersonal.products?.biostox?.tier === 'free' && Object.keys(bioPersonal.products).join() === 'biostox', bio.url());
    await shot(bio, '1-biostox-personal');

    const chaox = a.pages.chaox;
    await signInToApp(chaox, apps.chaox);
    await chaox.waitForURL(new RegExp(`^${CHAOX}/w/[a-z0-9-]+/simulations$`), { timeout: 45000 });
    const chaoxClaims = claims(await storedToken(chaox, apps.chaox));
    const chaoxPersonal = ws(chaoxClaims.workspaces, (w) => w.kind === 'personal');
    check('Chaox shows the same Personal workspace, Chaox Free with ai', chaoxClaims.sub === tokenClaims.sub &&
      chaox.url() === `${CHAOX}/w/${personal.slug}/simulations` && chaoxPersonal?.id === personal.id &&
      chaoxPersonal.products?.chaox?.tier === 'free' && chaoxPersonal.products.chaox.features.includes('ai') &&
      Object.keys(chaoxPersonal.products).join() === 'chaox', JSON.stringify(chaoxPersonal?.products));
    await chaox.waitForSelector('[data-testid=current-workspace]');
    await shot(chaox, '1-chaox-personal');

    const cax = a.pages.caxadia;
    await signInToApp(cax, apps.caxadia);
    const caxFound = await waitForClaim(cax, apps.caxadia, (list) => list.some((w) => w.kind === 'personal' && w.slug !== personal.slug));
    const caxClaims = claims(caxFound.token);
    const caxPersonal = ws(caxClaims.workspaces, (w) => w.kind === 'personal');
    check('Ada chooses her handle on the way, and it is her Personal workspace\'s address', /^e2e-/.test(caxPersonal?.slug ?? ''), caxPersonal?.slug);
    personal.slug = caxPersonal.slug;
    await cax.goto(`${CAXADIA}/`);
    await cax.waitForURL(`${CAXADIA}/w/${personal.slug}`, { timeout: 45000 }).catch(() => undefined);
    const caxList = await appApi(cax, apps.caxadia, 'GET', '/workspaces');
    check('Caxadia: the same account (aud caxadia, caxadia_actor human) and the same Personal workspace, Caxadia Free',
      caxClaims.sub === tokenClaims.sub && [].concat(caxClaims.aud).includes('caxadia') && caxClaims.caxadia_actor === 'human' &&
        caxPersonal?.id === personal.id && caxPersonal.products?.caxadia?.tier === 'free' &&
        caxPersonal.products.caxadia.features.join() === caxadiaFree && Object.keys(caxPersonal.products).join() === 'caxadia',
      JSON.stringify(caxPersonal?.products));
    check('…linked by its ID, at the person\'s handle', caxList.json?.length === 1 && caxList.json[0].externalId === personal.id &&
      caxList.json[0].kind === 'Personal' && caxList.json[0].slug === personal.slug && cax.url() === `${CAXADIA}/w/${personal.slug}`,
      `${cax.url()} ${caxList.json?.[0]?.externalId}`);
    await shot(cax, '1-caxadia-personal');

    const xyg = a.pages.xygnal;
    await signInToApp(xyg, apps.xygnal);
    await xyg.waitForURL(new RegExp(`^${XYGNAL}/w/[a-z0-9-]+/today$`), { timeout: 45000 });
    const xygClaims = claims(await storedToken(xyg, apps.xygnal));
    const xygPersonal = ws(xygClaims.workspaces, (w) => w.kind === 'personal');
    const xygWorkspace = (await appApi(xyg, apps.xygnal, 'GET', '/workspaces')).json?.find?.((w) => w.externalId === personal.id);
    check('Xygnal shows the same Personal workspace, Xygnal Free with the claim\'s limits', xygClaims.sub === tokenClaims.sub &&
      xyg.url() === `${XYGNAL}/w/${personal.slug}/today` && xygPersonal?.id === personal.id &&
      xygPersonal.products?.xygnal?.tier === 'free' && Object.keys(xygPersonal.products).join() === 'xygnal' &&
      xygWorkspace?.kind === 'Personal' && xygWorkspace.role === 'Owner' &&
      xygWorkspace.entitlements?.limits?.products === xygPersonal.products.xygnal.limits?.products,
      `${JSON.stringify(xygPersonal?.products)}; ${JSON.stringify(xygWorkspace?.entitlements)}`);
    await shot(xyg, '1-xygnal-personal');

    const star = a.pages.ayrport;
    await signInToApp(star, apps.ayrport);
    const starList = await appApi(star, apps.ayrport, 'GET', '/workspaces');
    check('Ayrport lists the same Personal workspace from the control plane', starList.json?.length === 1 &&
      starList.json[0].id === personal.id && starList.json[0].kind === 'Personal' && starList.json[0].role === 'Owner', problem(starList));
    await shot(star, '1-ayrport-personal');

    // Each token is for one app: every app refuses the next one's.
    const crossed = await Promise.all(products.map(async (app, i) => {
      const other = products[(i + 1) % products.length];
      const token = await storedToken(a.pages[other.client], other);
      return { app: app.name, other: other.name, status: (await http('GET', `${app.url}/api/workspaces`, { token })).status };
    }));
    check('Every app refuses another app\'s token (401)', crossed.every((c) => c.status === 401),
      crossed.map((c) => `${c.app} with ${c.other}'s ${c.status}`).join(', '));
  });

  // 2 ---------------------------------------------------------------------------------------------------------
  // Check the full invitation address and keyboard cancellation at 320px. In the account center: create a team; a
  // second user registers there (Jagveer theme); invite them (the email goes through Mailpit); they accept with their
  // verified email. After a token refresh both see the team, with their roles, in Arxtic, Biostox, Chaox and Xygnal, and
  // each app synced it. The Owner makes the second user a Viewer: after a refresh, Arxtic, Biostox and Chaox hide their create
  // buttons and refuse shared edits with 403. Filtered Explore and program links open in Biostox, and the Viewer’s
  // program follow stays private to that user and workspace.
  await scenario('2. Team, invitation, roles reach every app', async () => {
    const center = a.pages.accounts;
    // Ada opens the account center (Keycloak session: no sign-in form) and creates a team from Arxtic's link shape.
    const returnUrl = `${ARXTIC}/w/${state.personal.slug}`;
    await openCenter(center, `${ACCOUNTS}/teams/new?product=arxtic&workspace=${state.personal.id}&return=${encodeURIComponent(returnUrl)}`);
    await center.waitForSelector('#team-name', { timeout: 45000 });
    await center.fill('#team-name', teamName);
    await center.click('button[type=submit]');
    await center.waitForSelector('[data-testid=team-created]');
    const me = (await http('GET', `${ACCOUNTS}/api/me`, { token: await storedToken(center, apps.accounts) })).json;
    const team = me?.workspaces?.find((w) => w.name === teamName);
    state.team = team;
    check('The account center creates the team; Ada is its Owner', team?.kind === 'team' && team.role === 'owner', team?.id);

    // Ben registers from the account center (Jagveer theme) and verifies his email.
    const benCenter = b.pages.accounts;
    await benCenter.goto(`${ACCOUNTS}/`);
    const benVerify = await register(benCenter, ben);
    check('Ben registers from the account center (Jagveer theme)', /verif/i.test(benVerify));
    await verifyAndSetPassword(benCenter, ben);
    await benCenter.waitForURL(`${ACCOUNTS}/**`, { timeout: 45000 });
    await chooseHandle(benCenter);
    await benCenter.waitForSelector('[data-testid=workspace-name]', { timeout: 45000 });
    check("Ben lands in his Personal workspace in the account center", (await benCenter.textContent('[data-testid=workspace-name]')) === 'Personal');

    // Ada invites Ben; the control plane emails the link through Mailpit.
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/members`);
    await center.waitForSelector('#invite-email');
    await center.fill('#invite-email', ben.email);
    await center.selectOption('#invite-role', 'member');
    await center.click('form button[type=submit]');
    await center.waitForSelector('[data-testid=invitation-link]');
    check('The invitation is emailed', (await center.textContent('[data-testid=invitation-link]')).includes(`Invitation sent to ${ben.email}`));
    await checkInvitationOnPhone(center, ben.email);
    const invitation = await waitFor(async () => {
      const found = await http('GET', `${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${ben.email}" subject:"Join"`)}`);
      return found.json?.messages?.[0];
    });
    const invitationText = (await http('GET', `${MAILPIT}/api/v1/message/${invitation.ID}`)).json.Text;
    const acceptUrl = invitationText.match(new RegExp(`${ACCOUNTS}/invitations/accept\\?token=\\S+`))?.[0];
    check('Mailpit has the invitation with its accept link', !!acceptUrl && invitation.Subject === `Join ${teamName}`, invitation?.Subject);

    await benCenter.goto(acceptUrl);
    await benCenter.waitForSelector('[data-testid=join-team], button:has-text("Sign in to join")', { timeout: 30000 });
    if (await benCenter.locator('button:has-text("Sign in to join")').count()) await benCenter.click('button:has-text("Sign in to join")');
    await benCenter.waitForSelector('[data-testid=join-team]', { timeout: 30000 });
    await benCenter.click('[data-testid=join-team]');
    await benCenter.waitForSelector('[data-testid=joined-team]');
    check('Ben accepts with his verified email', (await benCenter.textContent('[data-testid=joined-team]')).includes(teamName));
    await shot(benCenter, '2-invitation-accepted');

    // Both see the team in both apps after a token refresh.
    for (const [user, label] of [[a, 'Ada'], [b, 'Ben']]) {
      for (const key of ['arxtic', 'biostox', 'chaox', 'xygnal']) {
        const app = apps[key];
        const page = user.pages[key];
        if (!page.url().startsWith(app.url)) await signInToApp(page, app);
        const role = user === a ? 'owner' : 'member';
        const found = await waitForClaim(page, app, (list) => list.some((w) => w.id === team.id && w.role === role));
        const entry = ws(found?.workspaces, (w) => w.id === team.id);
        check(`${label} sees the team in ${app.name} after a token refresh, as ${role}`, entry?.role === role && entry.kind === 'team' &&
          entry.products?.[key]?.tier === 'free', JSON.stringify(entry));
        const list = await appApi(page, app, 'GET', '/workspaces');
        check(`${label}: ${app.name} synced the team from the claim`, list.json?.some?.((w) => w.externalId === team.id && w.slug === team.slug),
          list.json?.map?.((w) => w.slug).join(', '));
      }
    }
    const switcher = a.pages.arxtic;
    await switcher.goto(`${ARXTIC}/w/${team.slug}`);
    await switcher.waitForSelector('[data-testid=workspace-switcher]');
    await switcher.click('[data-testid=workspace-switcher]');
    const teamOption = switcher.getByTestId(`switch-${team.slug}`);
    await teamOption.waitFor({ state: 'visible' });
    check("The team is in Arxtic's workspace switcher", (await teamOption.innerText()).includes(teamName));
    await switcher.keyboard.press('Escape');

    // Ada makes Ben a Viewer in the account center: both apps go read-only for him.
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/members`);
    const roleSelect = center.locator(`select[aria-label="Role of ${fullName(ben)}"]`);
    await roleSelect.waitFor();
    await roleSelect.selectOption('viewer');
    await waitFor(async () => (await toast(center)).includes('Viewer'), 10000, 500);
    const members = await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/members`, { token: await storedToken(center, apps.accounts) });
    check('The account center records Ben as Viewer (no seat)', members.json?.some?.((m) => m.email === ben.email && m.role === 'viewer' && !m.billable));

    const benArxtic = b.pages.arxtic;
    const viewerClaim = await waitForClaim(benArxtic, apps.arxtic, (list) => list.some((w) => w.id === team.id && w.role === 'viewer'));
    check("Ben's Arxtic token says viewer after a refresh", !!ws(viewerClaim?.workspaces, (w) => w.id === team.id && w.role === 'viewer'));
    await benArxtic.goto(`${ARXTIC}/w/${team.slug}/projects`);
    await benArxtic.waitForSelector('[data-testid=projects-summary]', { timeout: 30000 });
    await sleep(500);
    check('Arxtic is read-only for the Viewer: no Create Project',
      (await benArxtic.locator('[data-testid=create-project], [data-testid=sidebar-create-project]').count()) === 0);
    const viewerProject = await appApi(benArxtic, apps.arxtic, 'POST', `/workspaces/${team.slug}/projects`, { name: 'Viewer project' });
    check('Arxtic refuses the Viewer\'s write (403)', viewerProject.status === 403, `${viewerProject.status}`);
    await shot(benArxtic, '2-arxtic-viewer');

    const benBiostox = b.pages.biostox;
    const bioViewer = await waitForClaim(benBiostox, apps.biostox, (list) => list.some((w) => w.id === team.id && w.role === 'viewer'));
    const benPersonal = ws(bioViewer?.workspaces, (w) => w.kind === 'personal');
    const bioRoles = check('The Biostox claim has Viewer on the team and Owner on a separate Personal workspace',
      ws(bioViewer?.workspaces, (w) => w.id === team.id)?.role === 'viewer' && benPersonal?.role === 'owner' &&
        benPersonal.id !== state.personal.id && benPersonal.id !== team.id);
    await benBiostox.goto(`${BIOSTOX}/w/${team.slug}/explore`);
    await benBiostox.waitForSelector('[data-testid=discovery-result]', { timeout: 45000 });
    await benBiostox.waitForLoadState('networkidle');
    check('Biostox is read-only for the Viewer: no Save view', (await benBiostox.locator('[data-testid=save-view]').count()) === 0);
    const viewerView = await appApi(benBiostox, apps.biostox, 'POST', `/workspaces/${team.slug}/views`, { name: 'Viewer view', query: { lens: 'body' } });
    check('Biostox refuses the Viewer\'s write (403)', viewerView.status === 403, `${viewerView.status}`);
    await shot(benBiostox, '2-biostox-viewer');

    const benChaox = b.pages.chaox;
    await waitForClaim(benChaox, apps.chaox, (list) => list.some((w) => w.id === team.id && w.role === 'viewer'));
    await benChaox.goto(`${CHAOX}/w/${team.slug}/simulations`);
    await benChaox.waitForSelector('[data-testid=current-workspace]', { timeout: 30000 });
    await benChaox.waitForLoadState('networkidle');
    await sleep(1000);
    check('Chaox is read-only for the Viewer: no New simulation', (await benChaox.locator('[data-testid=create-simulation]').count()) === 0);
    const viewerSimulation = await appApi(benChaox, apps.chaox, 'POST', `/workspaces/${team.slug}/simulations`,
      { name: 'Viewer simulation', sourceCode: 'import chaox as cx\n\ndef setup(sim):\n    pass\n', isPublic: false });
    check('Chaox refuses the Viewer\'s write (403)', viewerSimulation.status === 403, `${viewerSimulation.status}`);
    await shot(benChaox, '2-chaox-viewer');

    if (bioRoles) {
      await biostoxLinks(benBiostox, team.slug);
      await biostoxFollows(a.pages.biostox, benBiostox, team.slug, state.personal.slug, benPersonal.slug);
    }
  });

  // 3 ---------------------------------------------------------------------------------------------------------
  /** Ada's account-center token; brings her account-center page back from elsewhere (Checkout) first. */
  async function centerToken() {
    const page = a.pages.accounts;
    if (!page.url().startsWith(`${ACCOUNTS}/`)) {
      await openCenter(page, `${ACCOUNTS}/`);
      await waitFor(() => storedToken(page, apps.accounts), 30000, 500);
    }
    return storedToken(page, apps.accounts);
  }
  const centerUsage = async (workspaceId) =>
    (await http('GET', `${ACCOUNTS}/api/workspaces/${workspaceId}/usage`, { token: await centerToken() })).json;
  const modelCalls = async () => (await http('GET', `${MODEL}/_calls`)).json ?? [];

  /** Arxtic's stub model's calls after `since` (its sequence number), oldest first. */
  const arxticModelCalls = async (since = 0) => (await http('GET', `${ARXTIC_MODEL}/_calls?since=${since}`)).json ?? [];
  const arxticModelSeq = async () => (await arxticModelCalls()).at(-1)?.seq ?? 0;

  /**
   * Through Arxtic's API: a project with a note source, and a document with one live section (Keep current, Ask
   * first, On change) that reads it, at the document's end. Creating the section queues its first fill, which the
   * worker runs: it reserves usage and calls the model. Returns the document's URL and the IDs.
   */
  async function arxticLiveDocument(page, slug, name) {
    const created = async (what, apiPath, body) => {
      const response = await appApi(page, apps.arxtic, 'POST', `/workspaces/${slug}${apiPath}`, body);
      // Projects answer 200, documents and sections 201.
      if (response.status < 200 || response.status > 201 || !response.json?.id) throw new Error(`Arxtic: no ${what} (${problem(response)})`);
      return response.json;
    };
    const project = await created('project', '/projects', { name, description: 'End-to-end test' });
    const source = await created('source', `/projects/${project.id}/sources`,
      { connectorType: 'Manual', name: 'Plan notes', connectionConfig: 'The launch is planned for the spring.' });
    const document = await created('document', '/documents',
      { projectId: project.id, title: `${name} brief`, content: { markdown: `# ${name} brief\n\nWritten by the end-to-end test.` } });
    const section = await created('live section', `/documents/${document.id}/sections`, {
      title: 'Status', instruction: 'Where the plan stands, from the notes.', mode: 'KeepCurrent', changes: 'AskFirst',
      rhythm: { kind: 'OnChange' }, inputs: [{ kind: 'Source', sourceId: source.id }], placement: {},
    });
    return { url: `${ARXTIC}/w/${slug}/d/${document.id}`, documentId: document.id, sectionId: section.id };
  }

  /** Waits until the section has run and isn't running (its first fill has ended); returns the section. */
  const arxticSectionSettled = (page, slug, sectionId) => waitFor(async () => {
    const section = (await appApi(page, apps.arxtic, 'GET', `/workspaces/${slug}/sections/${sectionId}`)).json;
    return section?.lastRunAt && section.state !== 'Running' ? section : null;
  }, 90000, 1000);

  /** Clicks the live section's Update now in the open document, once the editor (through collab) shows it. */
  async function arxticUpdateNow(page) {
    await page.waitForSelector('[data-testid=live-update-now]:not([disabled])', { timeout: 45000 });
    await page.click('[data-testid=live-update-now]');
  }

  /** Asks Biostox's assistant (Ask) one question through its API and waits for the run to end; returns the run. */
  async function biostoxAsk(page, slug) {
    const started = await appApi(page, apps.biostox, 'POST', `/workspaces/${slug}/assistant/turns`, { question: 'What is new in oncology?' });
    if (started.status !== 202 || !started.json?.runId) throw new Error(`Biostox: Ask didn't start (${started.status} ${started.text.slice(0, 200)})`);
    return waitFor(async () => {
      const run = (await appApi(page, apps.biostox, 'GET', `/workspaces/${slug}/assistant/runs/${started.json.runId}`)).json;
      return run && run.status !== 'Running' ? run : null;
    }, 60000);
  }

  /**
   * One turn of Chaox's AI agent from an empty editor (its API: server-sent events, `event: <name>` lines, ending with
   * `done`). The stub model hands a counter over with propose_code, which Chaox checks in the cloudrunner first.
   */
  const chaoxChat = (slug) => appApi(a.pages.chaox, apps.chaox, 'POST', `/workspaces/${slug}/ai/turns`, {
    messages: [{ role: 'user', content: 'A counter' }],
    context: { code: '' },
  });

  // In the Personal workspace: an Arxtic live section's first fill (a project, a note source, a document and a live
  // section reading it, through Arxtic's API; the worker runs it with Arxtic's stub model, 1,200 tokens a call), a
  // Biostox Ask question (through its API) and a Chaox AI agent turn (through its API: the stub model hands over a
  // simulation with `propose_code`, which Chaox checks in the cloudrunner first), each with a stub model. Each app
  // reserves and commits against the real control plane; the account center's Usage page shows each charge with its
  // product, meter, quantity, member and cost, and the hold is released. The document then opens in Arxtic's editor,
  // through the collab service, with its live section.
  await scenario('3. Usage: AI in Arxtic, Biostox and Chaox, charged by the real control plane', async () => {
    const personal = state.personal;
    const arxtic = a.pages.arxtic;
    await arxtic.goto(`${ARXTIC}/w/${personal.slug}/projects`);
    await arxtic.waitForSelector('[data-testid=projects-summary]');
    // A live section's first fill: Arxtic's worker reserves, calls its stub model and commits what it reported.
    const since = await arxticModelSeq();
    const live = await arxticLiveDocument(arxtic, personal.slug, `Personal ${run}`);
    const settled = await arxticSectionSettled(arxtic, personal.slug, live.sectionId);
    const calls = (await arxticModelCalls(since)).filter((c) => c.model === 'e2e-arxtic');
    const tokens = calls.length * ARXTIC_TOKENS_PER_CALL;
    check("Arxtic's live section ran its first fill with Arxtic's stub model", !!settled && settled.state !== 'Failing' &&
      calls.length >= 1 && calls.some((c) => c.section === live.sectionId), `${settled?.state}, ${calls.length} call(s)`);

    const ledger = await waitFor(async () => {
      const usage = await centerUsage(personal.id);
      return usage?.recent?.some((r) => r.meter === 'arxtic.ai_tokens') ? usage : null;
    }, 60000);
    const record = ledger?.recent?.find((r) => r.meter === 'arxtic.ai_tokens');
    check(`The control plane committed ${tokens} arxtic.ai_tokens for Ada in her Personal workspace`,
      tokens > 0 && record?.product === 'arxtic' && Number(record.quantity) === tokens && record.memberName === fullName(ada) &&
        record.usd === aiUsd(tokens).toFixed(6), JSON.stringify(record));
    const released = await waitFor(async () => {
      const pool = (await centerUsage(personal.id))?.pool;
      return pool?.reservedUsd === '0.000000' ? pool : null;
    }, 30000, 1000);
    check('…and released the rest of the hold', !!released, JSON.stringify(released ?? (await centerUsage(personal.id))?.pool));

    // The document in the editor: the browser loads it from the collab service through the frontend's /collab.
    await arxtic.goto(live.url);
    // The node view shows "Live section" until the page has loaded the section itself, so wait for its own title.
    const title = await arxtic.waitForFunction(() => {
      const text = document.querySelector('[data-testid=live-title]')?.textContent?.trim();
      return text && text !== 'Live section' ? text : null;
    }, null, { timeout: 45000 }).then(
      (handle) => handle.jsonValue(),
      () => arxtic.locator('[data-testid=live-title]').first().innerText({ timeout: 1000 }).catch(() => ''),
    );
    check('The document opens in the editor (through the collab service) with its live section', title.trim() === 'Status', title);
    await shot(arxtic, '3-arxtic-document');

    const biostox = a.pages.biostox;
    const bioCallsBefore = (await modelCalls()).length;
    const askRun = await biostoxAsk(biostox, personal.slug);
    check('Biostox answers an Ask question with the stub model', askRun?.status === 'Succeeded' &&
      askRun.answer === 'Answered by the end-to-end stub model.' &&
      (await modelCalls()).slice(bioCallsBefore).some((c) => c.model === 'e2e-biostox'), `${askRun?.status} ${askRun?.error ?? ''}`);
    const bioLedger = await waitFor(async () => {
      const usage = await centerUsage(personal.id);
      return usage?.recent?.some((r) => r.meter === 'biostox.ai_tokens') ? usage : null;
    }, 30000);
    const bioRecord = bioLedger?.recent?.find((r) => r.meter === 'biostox.ai_tokens');
    check('The control plane committed 1,250 biostox.ai_tokens for Ada',
      bioRecord?.product === 'biostox' && Number(bioRecord.quantity) === 1250 && bioRecord.memberName === fullName(ada) && bioRecord.usd === aiUsd(1250).toFixed(6),
      JSON.stringify(bioRecord));
    check('…and released the rest of its hold', bioLedger?.pool?.reservedUsd === '0.000000', bioLedger?.pool?.reservedUsd);

    await refreshToken(a.pages.chaox, apps.chaox);
    const chat = await chaoxChat(personal.slug);
    check("Chaox's AI agent hands over the stub model's simulation in one turn", chat.status === 200 &&
      chat.text.includes('event: code') && chat.text.includes('sim.counter') && /event: done\ndata: \{[^\n]*"reason":"code"/.test(chat.text),
      `${chat.status} ${chat.text.match(/event: (done|error)\ndata: .*/)?.[0] ?? chat.text.slice(0, 200)}`);
    const chaoxLedger = await waitFor(async () => {
      const usage = await centerUsage(personal.id);
      return usage?.recent?.some((r) => r.meter === 'chaox.ai_tokens') ? usage : null;
    }, 30000);
    const chaoxRecord = chaoxLedger?.recent?.find((r) => r.meter === 'chaox.ai_tokens');
    check('The control plane committed 2,000 chaox.ai_tokens for Ada',
      chaoxRecord?.product === 'chaox' && Number(chaoxRecord.quantity) === 2000 && chaoxRecord.memberName === fullName(ada) &&
        chaoxRecord.usd === aiUsd(2000).toFixed(6), JSON.stringify(chaoxRecord));

    const center = a.pages.accounts;
    await openCenter(center, `${ACCOUNTS}/usage?workspace=${personal.id}&product=arxtic`);
    await center.waitForSelector('[data-testid=pool-available]', { timeout: 30000 });
    const rows = await center.locator('[aria-labelledby=recent] table tbody tr').allInnerTexts();
    const listed = (product, quantity, usd) => {
      const row = rows.map((r) => r.replace(/\s+/g, ' ')).find((r) => r.includes(` ${product} `)) ?? '';
      const charge = ` ${product} AI tokens (input and output) ${quantity.toLocaleString('en-US')} tokens ${fullName(ada)} $${usd.toFixed(4)}`;
      check(`The Usage page lists the ${product} charge (product, meter, quantity, member, cost)`, row.trimEnd().endsWith(charge), row);
    };
    listed('Arxtic', tokens, aiUsd(tokens));
    listed('Biostox', 1250, aiUsd(1250));
    listed('Chaox', 2000, aiUsd(2000));
    const byProduct = (await center.locator('[aria-labelledby=by-product]').innerText()).replace(/\s+/g, ' ');
    check('By product: Arxtic, Biostox and Chaox', ['Arxtic', 'Biostox', 'Chaox'].every((p) => byProduct.includes(p)), byProduct);
    await shot(center, '3-usage');
  });

  // 4 ---------------------------------------------------------------------------------------------------------
  // A Free team has no included usage of its own: it is on that of whoever asks. While all of Ada's is held (by a
  // reservation), the same AI actions in the team answer 402 `usage-limit` in all three apps. Arxtic's live section's first fill reserves in its worker, so it stops there (the section is Failing, its run
  // says why); its Update now then reserves before queueing and answers 402 in the page. Biostox's Ask reserves
  // inside its run, so there the run fails with the control plane's message. Nothing is charged or held. Arxtic's
  // toast links to the account center with `product`, `workspace` and `return` (the document); the problem's
  // `links.upgrade` is the team's Plans page. Once the hold is released, Ask answers in the team, and the charge is in
  // Ada's Personal workspace.
  await scenario('4. Limits: a Free team is on its members\' own included usage', async () => {
    const team = state.team;
    const arxtic = a.pages.arxtic;
    const own = (await centerUsage(state.personal.id))?.pool;
    const arxticService = async (apiPath, body) => http('POST', `${ACCOUNTS_API}/v1/usage/reservations${apiPath}`, {
      token: await clientToken(`${ISSUER}/protocol/openid-connect/token`, 'arxtic-service', 'stackArxticServiceSecret'), body });
    const hold = await arxticService('', { workspaceId: state.personal.id, accountSub: claims(await storedToken(arxtic, apps.arxtic)).sub,
      meter: 'ai_tokens', quantity: Math.floor(Number(own?.availableUsd) / aiTokenUsd), idempotencyKey: `own-usage-${run}` });
    check('All of Ada\'s own included usage is held', hold.status === 201 && !!hold.json?.reservationId, problem(hold));
    const live = await arxticLiveDocument(arxtic, team.slug, `Team ${run}`);
    state.teamDocument = live;
    // The section's first fill reserves in the worker, so it stops there: a 402 never retried.
    const firstFill = await arxticSectionSettled(arxtic, team.slug, live.sectionId);
    const runs = (await appApi(arxtic, apps.arxtic, 'GET', `/workspaces/${team.slug}/sections/${live.sectionId}/runs`)).json;
    check("Arxtic's first fill in the Free team stops at the control plane's usage limit", firstFill?.state === 'Failing' &&
      Array.isArray(runs) && runs.some((r) => usageRefused.test(r.error ?? '')), `${firstFill?.state}: ${runs?.[0]?.error}`);

    // Update now reserves before it queues anything (nothing is running now), so the 402 comes back to the page.
    await arxtic.goto(live.url);
    await arxticUpdateNow(arxtic);
    const message = await toast(arxtic);
    const toastLink = arxtic.locator('[data-testid=toast-link]').first();
    const link = await toastLink.getAttribute('href').catch(() => null);
    check('Arxtic answers 402 usage-limit with the control plane\'s message', usageRefused.test(message), message.split('\n')[0]);
    // The toast offers one link: the problem's links.usage ("View usage"), else links.upgrade.
    const usageLink = link ? new URL(link) : null;
    check('The toast links ("View usage") to the account center: the team\'s Usage page',
      (await toastLink.innerText().catch(() => '')).includes('View usage') && usageLink?.origin === ACCOUNTS &&
        usageLink.pathname === `/w/${team.id}/usage`, link);
    const returned = usageLink?.searchParams.get('return') ? new URL(usageLink.searchParams.get('return')) : null;
    check('…with product, workspace and return (the document)', usageLink?.searchParams.get('product') === 'arxtic' &&
      usageLink.searchParams.get('workspace') === team.id && returned?.origin === ARXTIC &&
      returned.pathname === new URL(live.url).pathname, usageLink?.search);
    const direct = await appApi(arxtic, apps.arxtic, 'POST', `/workspaces/${team.slug}/sections/${live.sectionId}/run`);
    const upgrade = direct.json?.links?.upgrade ? new URL(direct.json.links.upgrade) : null;
    check("The API problem is 402 usage-limit; its upgrade link is the account center's Plans page of the team",
      direct.status === 402 && direct.json?.type === 'usage-limit' && upgrade?.origin === ACCOUNTS &&
        upgrade.pathname === `/w/${team.id}/plans` && upgrade.searchParams.get('product') === 'arxtic',
      `${direct.status} ${direct.json?.type} ${direct.json?.links?.upgrade}`);
    await shot(arxtic, '4-arxtic-usage-limit');
    state.toastLink = link;
    const arxticTeamLedger = await centerUsage(team.id);
    check('…and nothing is charged or held for Arxtic in the team', !arxticTeamLedger?.recent?.some((r) => r.meter === 'arxtic.ai_tokens') &&
      (arxticTeamLedger?.pool?.reservedUsd ?? '0.000000') === '0.000000', JSON.stringify(arxticTeamLedger?.pool));

    // Ask reserves inside the run (its turn starts with 202), so the refusal is the run's error.
    const biostox = a.pages.biostox;
    const refusedAsk = await biostoxAsk(biostox, team.slug);
    check("Biostox's Ask stops at the control plane's usage limit", refusedAsk?.status === 'Failed' && usageRefused.test(refusedAsk.error ?? '') &&
      !refusedAsk.answer, `${refusedAsk?.status} ${refusedAsk?.error}`);
    const teamLedger = await centerUsage(team.id);
    check('…and nothing is charged or held for Biostox in the team', !teamLedger?.recent?.some((r) => r.meter === 'biostox.ai_tokens') &&
      (teamLedger?.pool?.reservedUsd ?? '0.000000') === '0.000000', JSON.stringify(teamLedger?.pool));

    const chat = await chaoxChat(team.slug);
    const chaoxUpgrade = chat.json?.links?.upgrade ? new URL(chat.json.links.upgrade) : null;
    check("Chaox's AI agent answers 402 usage-limit in the Free team, with the account center's links", chat.status === 402 &&
      chat.json?.type === 'usage-limit' && chaoxUpgrade?.origin === ACCOUNTS && chaoxUpgrade.pathname === `/w/${team.id}/plans` &&
      !!chat.json?.links?.usage, `${chat.status} ${chat.json?.type} ${chat.json?.links?.upgrade}`);

    const freed = await arxticService(`/${hold.json?.reservationId}/release`);
    const answered = await biostoxAsk(biostox, team.slug);
    check('With the hold released, Biostox\'s Ask answers in the Free team', freed.status === 204 && answered?.status === 'Succeeded',
      `${freed.status}; ${answered?.status} ${answered?.error ?? ''}`);
    const charged = await waitFor(async () => {
      const usage = await centerUsage(state.personal.id);
      return usage?.recent?.filter((r) => r.meter === 'biostox.ai_tokens').length === 2 ? usage : null;
    }, 30000);
    check('…on Ada\'s own included usage: the charge is in her Personal workspace, and the team has none', !!charged &&
      (await centerUsage(team.id))?.recent?.length === 0, JSON.stringify(charged?.pool));
  });

  // 5 ---------------------------------------------------------------------------------------------------------
  // Checkout for Team · Arxtic on the team creates a Checkout Session in stripe-mock. Signed
  // `checkout.session.completed`, `customer.subscription.created` and `invoice.paid` events are delivered to the
  // account center's webhook: first with plain stripe-mock behind it (ignored, as they must be), then with
  // stripe-state (applied). The team becomes Team, the claim's `v` goes up, and after a token refresh Arxtic has
  // Team's limits and features, Biostox stays Free, and Arxtic's Update now that got 402 is charged to the team.
  // Redelivery is a duplicate and a bad signature is 400.
  await scenario('5. Billing: checkout for Team, signed webhooks, the claim and Arxtic follow', async () => {
    const team = state.team;
    const center = a.pages.accounts;
    const before = ws(claims(await refreshToken(a.pages.arxtic, apps.arxtic)).workspaces, (w) => w.id === team.id);

    const checkout = `${ACCOUNTS}/checkout?product=arxtic&tier=team&interval=monthly&workspace=`;
    await center.goto(checkout + 'retired-team');
    await center.waitForSelector('[data-testid=team-unavailable]', { timeout: 30000 });
    check('A stale checkout link requires a team selection before showing a payable total',
      (await center.inputValue('#checkout-team')) === '' &&
      !(await center.locator('[data-testid=checkout-total], [data-testid=checkout-continue]').count()));
    await center.selectOption('#checkout-team', team.id);
    await center.waitForSelector('[data-testid=checkout-team-summary]', { timeout: 30000 });
    check('The recovered checkout identifies the selected team',
      (await center.textContent('[data-testid=checkout-team-summary]')).includes(team.slug));

    await center.goto(checkout + team.id);
    await center.waitForSelector('[data-testid=checkout-continue]', { timeout: 30000 });
    check('Checkout confirms the team and the Team price', (await center.textContent('h1')).includes('Team · Arxtic · Monthly') &&
      (await center.textContent('[data-testid=checkout-total]')).includes('$30'), await center.textContent('[data-testid=checkout-total]'));
    await shot(center, '5-checkout');
    await center.click('[data-testid=checkout-continue]');
    await center.waitForURL(/^https:\/\/checkout\.e2e\.invalid\/pay\//, { timeout: 30000 });
    const sessionId = center.url().split('/pay/')[1];
    const recorded = (await http('GET', `${STRIPE}/_e2e/state`)).json;
    const session = recorded.sessions.find((s) => s.id === sessionId);
    const customer = recorded.customers.find((c) => c.workspaceId === team.id);
    check('stripe-mock created the Checkout Session: subscription mode, the team, 1 seat of arxtic_team_monthly',
      session?.mode === 'subscription' && session.client_reference_id === team.id && session.customer === customer?.id &&
        session.lineItems.length === 1 && session.lineItems[0].price === 'price_e2e_arxtic_team_monthly' && session.lineItems[0].quantity === 1,
      JSON.stringify(session?.lineItems));

    // 5a. Plain stripe-mock: the control plane re-reads every object from Stripe and gets stripe-mock's samples.
    await http('POST', `${STRIPE}/_e2e/mode`, { body: { stateful: false } });
    const sampleSubscription = await stripeSample(`/v1/subscriptions/sub_e2e_plain_${run}`);
    Object.assign(sampleSubscription, { customer: customer.id, metadata: { workspace_id: team.id } });
    const sampleInvoice = await stripeSample(`/v1/invoices/in_e2e_plain_${run}`);
    Object.assign(sampleInvoice, { customer: customer.id, status: 'paid', billing_reason: 'subscription_create',
      parent: { type: 'subscription_details', quote_details: null, subscription_details: { metadata: { workspace_id: team.id }, subscription: sampleSubscription.id } } });
    const plain = [];
    for (const [type, object] of [['checkout.session.completed', { ...session, lineItems: undefined, status: 'complete', payment_status: 'paid', subscription: sampleSubscription.id }],
      ['customer.subscription.created', sampleSubscription], ['invoice.paid', sampleInvoice]]) {
      plain.push((await deliver(stripeEvent(type, object))).json?.outcome);
    }
    check('Plain stripe-mock: signed events are accepted, but the re-read objects don\'t match the workspace',
      plain.join() === 'not-paid,customer-mismatch,customer-mismatch', plain.join(', '));
    // Back in the account center, as Stripe's cancel or success URL would bring the browser.
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/plans`);
    await center.waitForSelector('[data-testid=plan-label]');
    const stillFree = await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/billing`, { token: await storedToken(center, apps.accounts) });
    check('…so the team stays on Free (the payload is never trusted)', stillFree.status === 200 && stillFree.json.hasCustomer &&
      stillFree.json.subscription === null && (await center.textContent('[data-testid=plan-label]')).trim() === 'Free',
      `${stillFree.status} ${JSON.stringify(stillFree.json?.subscription ?? null)}`);

    // 5b. stripe-state keeps what was created: the customer pays, and the re-reads answer consistently.
    await http('POST', `${STRIPE}/_e2e/mode`, { body: { stateful: true } });
    const paid = await completeCheckout(STRIPE, sessionId);
    check('The session is completed with a subscription and a paid invoice', paid?.subscription?.status === 'active' && paid.invoice?.status === 'paid');
    const { events, outcomes } = await deliverCheckoutEvents(ACCOUNTS, paid, WEBHOOK_SECRET);
    check('Signed checkout.session.completed, customer.subscription.created and invoice.paid are applied',
      outcomes.join() === 'applied,applied,applied', outcomes.join(', '));
    const again = await deliver(events[1]);
    check('A redelivered event is a duplicate', again.status === 200 && again.json?.outcome === 'duplicate', again.json?.outcome);
    const forged = await deliver(stripeEvent('customer.subscription.updated', paid.subscription), 'whsec_wrong');
    check('A wrongly signed event is refused (400)', forged.status === 400, `${forged.status}`);

    const billing = (await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/billing`, { token: await storedToken(center, apps.accounts) })).json;
    check('The team is on Team · Arxtic · Monthly with 1 seat', billing?.subscription?.plan?.label === 'Team · Arxtic · Monthly' &&
      billing.subscription.plan.seats === 1 && billing.subscription.entitled === true && !billing.subscription.pastDue,
      `${billing?.subscription?.status} ${billing?.subscription?.plan?.label}`);
    // Stripe sends the browser to the session's success URL.
    check('The success URL is the team\'s Plans page with checkout=success',
      paid.session.success_url?.startsWith(`${ACCOUNTS}/w/${team.id}/plans?`) && paid.session.success_url.includes('checkout=success'),
      paid.session.success_url);
    await center.goto(paid.session.success_url);
    await center.waitForSelector('[data-testid=plan-label]');
    check('The Plans page shows the plan', (await center.textContent('[data-testid=plan-label]')).trim() === 'Team · Arxtic · Monthly');
    await shot(center, '5-billing-team');

    const after = await waitForClaim(a.pages.arxtic, apps.arxtic, (list) => list.some((w) => w.id === team.id && w.products?.arxtic?.tier === 'team'));
    const entry = ws(after?.workspaces, (w) => w.id === team.id);
    check("The team's claim: Arxtic tier team, no project limit, ai, public_pages, agents and source_hooks",
      entry?.products?.arxtic?.tier === 'team' && entry.products.arxtic.limits?.projects === undefined &&
        ['ai', 'public_pages', 'agents', 'source_hooks'].every((f) => entry.products.arxtic.features.includes(f)),
      JSON.stringify(entry?.products));
    check("The claim's v increased", Number.isInteger(before?.v) && entry?.v > before.v, `${before?.v} → ${entry?.v}`);

    const arxtic = a.pages.arxtic;
    const arxticTeams = await appApi(arxtic, apps.arxtic, 'GET', '/workspaces');
    const included = arxticTeams.json?.find?.((w) => w.externalId === team.id)?.entitlements;
    check("Arxtic answers with the Team tier's limits and features", included?.tier === 'team' && included.included === true &&
      included.limits?.projects == null && ['ai', 'agents'].every((f) => included.features?.includes(f)), JSON.stringify(included) ?? problem(arxticTeams));

    const bioEntry = ws(claims(await refreshToken(a.pages.biostox, apps.biostox)).workspaces, (w) => w.id === team.id);
    check('Biostox, not in the plan, stays Free for the team', bioEntry?.products?.biostox?.tier === 'free');

    // The team now has Team's included usage: Update now, refused with 402 in scenario 4, goes through. The section
    // still holds only placeholders, so its run is a first fill and calls the model.
    const live = state.teamDocument;
    await arxtic.goto(live.url);
    await arxticUpdateNow(arxtic);
    const charged = await waitFor(async () => {
      const usage = await centerUsage(team.id);
      return usage?.recent?.find((r) => r.meter === 'arxtic.ai_tokens') ?? null;
    }, 90000);
    check('With Team, the same Update now is charged to the team\'s included usage (1,200 tokens a model call)',
      Number(charged?.quantity) > 0 && Number(charged.quantity) % ARXTIC_TOKENS_PER_CALL === 0 && charged.memberName === fullName(ada),
      JSON.stringify(charged));
  });

  // 6 ---------------------------------------------------------------------------------------------------------
  // Keycloak returns to account settings, with Linked accounts hidden when Google is off. Arxtic's "Create team" link and
  // one from Biostox open the account center with `product`, `workspace` and `return`,
  // survive the redirect to `/w/{slug}/...`, and "Back to Arxtic/Biostox" leads to the app. Returns outside
  // `App:ReturnUrlOrigins` (another site, another local port, a look-alike host) get no link. `/v1` isn't served by
  // the account center, and the API refuses it without a service token.
  await scenario('6. Return links round-trip through the account center', async () => {
    const team = state.team;
    const arxtic = a.pages.arxtic;
    const center = a.pages.accounts;

    // Arxtic's "Create team" link (workspace switcher).
    await arxtic.goto(`${ARXTIC}/w/${state.personal.slug}`);
    await arxtic.waitForSelector('[data-testid=workspace-switcher]');
    await arxtic.click('[data-testid=workspace-switcher]');
    const createHref = await arxtic.locator('a[data-testid=create-team]').getAttribute('href');
    await arxtic.keyboard.press('Escape');
    const create = new URL(createHref);
    check('Arxtic\'s Create team link: /teams/new with product, workspace and return', create.origin === ACCOUNTS &&
      create.pathname === '/teams/new' && create.searchParams.get('product') === 'arxtic' &&
      create.searchParams.get('workspace') === state.personal.id && create.searchParams.get('return') === `${ARXTIC}/w/${state.personal.slug}`, createHref);
    await center.goto(createHref);
    await center.waitForSelector('#team-name', { timeout: 30000 });
    await center.fill('#team-name', `${teamName} two`);
    await center.click('button[type=submit]');
    await center.waitForSelector('[data-testid=team-created]');
    const done = center.locator('[data-testid=return-to-product]');
    check('After creating a team, the account center offers "Back to Arxtic" to the return URL',
      (await done.textContent()).trim() === 'Back to Arxtic' && (await done.getAttribute('href')) === create.searchParams.get('return'));
    await done.click();
    await center.waitForURL(`${ARXTIC}/w/${state.personal.slug}`, { timeout: 30000 });
    check('…and following it lands back in Arxtic', center.url() === `${ARXTIC}/w/${state.personal.slug}`);

    // A link from Biostox, through /members to /w/{slug}/members.
    const biostoxLink = new URL(`${ACCOUNTS}/members?product=biostox&workspace=${team.id}`);
    biostoxLink.searchParams.set('return', `${BIOSTOX}/w/${team.slug}`);
    await center.goto(biostoxLink.href);
    await center.waitForURL(`${ACCOUNTS}/w/${team.slug}/members`, { timeout: 30000 });
    // In the frame of every page: the browser's tab remembers it.
    const back = center.locator('[data-testid=back-to-product]');
    await back.waitFor();
    check('A link from Biostox opens the team\'s Members page, with "Back to Biostox"',
      (await back.textContent()).trim() === 'Back to Biostox' && (await back.getAttribute('href')) === `${BIOSTOX}/w/${team.slug}`, center.url());

    // The link in scenario 4's 402 toast (Usage of the team).
    if (state.toastLink) {
      await center.goto(state.toastLink);
      await center.waitForSelector('[data-testid=back-to-product]', { timeout: 30000 });
      check('The 402 toast\'s link opens the team\'s Usage page with "Back to Arxtic"',
        (await center.getAttribute('[data-testid=back-to-product]', 'href')) === new URL(state.toastLink).searchParams.get('return'));
    }

    // Returns outside App:ReturnUrlOrigins get no link.
    for (const evil of ['https://evil.example.com/w/acme', `${MODEL}/_calls`, `${ARXTIC}.evil.example.com/`]) {
      const refused = new URL(biostoxLink);
      refused.searchParams.set('return', evil);
      await center.goto(refused.toString());
      await center.waitForURL(`${ACCOUNTS}/w/${team.slug}/members`, { timeout: 30000 });
      await center.waitForSelector('#members-title');
      await sleep(500);
      check(`A return to ${evil} is refused: no "Back to" link`, (await center.locator('[data-testid=back-to-product]').count()) === 0 &&
        !(await center.content()).includes(evil.replace(/&/g, '&amp;') + '"'));
    }
    await shot(center, '6-refused-return');
    await checkSecurityReturn(center);

    // The usage API is not on the public host.
    const notRouted = await http('POST', `${ACCOUNTS}/v1/usage/reservations`, { body: {} });
    check('The usage API (/v1) is not routed through the account center', notRouted.status === 404, `${notRouted.status}`);
    const apiDirect = await http('POST', `${ACCOUNTS_API}/v1/usage/reservations`, { body: {} });
    check('…and refuses calls without a service token', apiDirect.status === 401, `${apiDirect.status}`);
  });

  // 7 ---------------------------------------------------------------------------------------------------------
  // Chaox's server run: a batch run of a Python simulation in the cloudrunner, through the API as Chaox's own
  // token-mode test drives it (POST /simulations/{id}/runs, then GET /runs/{id}).
  // Chaox's server runs, through its API as Chaox's own token-mode test drives them (`POST
  // /api/simulations/{id}/runs`, then `GET /api/runs/{id}`). Free's `max_run_minutes` refuses a batch run one minute over
  // in the Personal workspace (402 `limit-reached`). After Pro · Chaox (Checkout and webhooks as in 5) the claim
  // allows it: the 2-core run is held for its full time limit, runs in the cloudrunner (a counter that sleeps a little in
  // each step, so the hold can be seen), completes, and is charged in `cloud_cpu_seconds` for 2 cores × the seconds
  // it ran.
  await scenario('7. Chaox server run: Free\'s run-time limit, then Pro, metered in CPU seconds', async () => {
    const personal = state.personal;
    const center = a.pages.accounts;
    const chaox = a.pages.chaox;
    // 60 steps that sleep 0.1 s each: the run lasts several seconds, so its hold can be seen while it runs.
    const counter = await appApi(chaox, apps.chaox, 'POST', `/workspaces/${personal.slug}/simulations`, {
      name: `Counter ${run}`,
      sourceCode: ['import time', '', 'import chaox as cx', '', 'cx.settings(steps=60, dt=0.1)', '',
        'def setup(sim):', '    sim.counter = 0', '', 'def step(sim, dt):', '    time.sleep(0.1)',
        '    sim.counter += 1', '    cx.metric("counter", sim.counter)'].join('\n'),
      isPublic: false,
    });
    check('A Python simulation is created in the Personal workspace', [200, 201].includes(counter.status) && !!counter.json?.id,
      `${counter.status} ${counter.text.slice(0, 120)}`);
    const simulationId = counter.json?.id;
    const freeMinutes = limitsFor('chaox', 'free').max_run_minutes;
    const runMinutes = freeMinutes + 1;
    const runRequest = { kind: 'batch', timeLimitSeconds: runMinutes * 60, cpuMillicores: 2000 };
    const onFree = await appApi(chaox, apps.chaox, 'POST', `/simulations/${simulationId}/runs`, runRequest);
    check(`Free's max_run_minutes (${freeMinutes}) refuses a ${runMinutes}-minute run`, onFree.status === 402 && onFree.json?.type === 'limit-reached' &&
      onFree.json?.limit === 'max_run_minutes', `${onFree.status} ${onFree.json?.type} ${onFree.json?.limit}`);

    // Pro · Chaox for the Personal workspace, through Checkout and signed webhooks as in scenario 5.
    await openCenter(center, `${ACCOUNTS}/checkout?product=chaox&tier=pro&interval=monthly&workspace=${personal.id}`);
    await center.waitForSelector('[data-testid=checkout-continue]', { timeout: 30000 });
    await center.click('[data-testid=checkout-continue]');
    await center.waitForURL(/^https:\/\/checkout\.e2e\.invalid\/pay\//, { timeout: 30000 });
    const paid = await completeCheckout(STRIPE, center.url().split('/pay/')[1]);
    const { outcomes } = await deliverCheckoutEvents(ACCOUNTS, paid, WEBHOOK_SECRET);
    check('Pro · Chaox is bought for the Personal workspace', outcomes.join() === 'applied,applied,applied', outcomes.join(', '));
    await center.goto(paid.session.success_url);
    await center.waitForSelector('[data-testid=plan-label]');
    check('Its Plans page shows Pro · Chaox · Monthly', (await center.textContent('[data-testid=plan-label]')).trim() === 'Pro · Chaox · Monthly');
    const pro = await waitForClaim(chaox, apps.chaox, (list) => list.some((w) => w.id === personal.id && w.products?.chaox?.tier === 'pro'));
    const proEntry = ws(pro?.workspaces, (w) => w.id === personal.id)?.products?.chaox;
    check('The Chaox claim after a refresh: Pro, with cloud and the Pro run-time limit',
      proEntry?.features?.includes('cloud') && proEntry.limits?.max_run_minutes === limitsFor('chaox', 'pro').max_run_minutes,
      JSON.stringify(proEntry));

    const started = Date.now();
    const serverRun = await appApi(chaox, apps.chaox, 'POST', `/simulations/${simulationId}/runs`, runRequest);
    check('On Pro the same batch run is created', serverRun.status === 202 && !!serverRun.json?.id,
      `${serverRun.status} ${serverRun.text.slice(0, 120)}`);
    const reserved = (await centerUsage(personal.id))?.pool?.reservedUsd;
    const cpuRateUsd = catalog.Products.chaox.Meters['chaox.cloud_cpu_seconds'].UnitPriceUsd;
    check(`The control plane holds 2 cores × ${runRequest.timeLimitSeconds} s of cloud_cpu_seconds while it runs`,
      reserved === (2 * runRequest.timeLimitSeconds * cpuRateUsd).toFixed(6), reserved);
    // No build: the cloudrunner starts the Python worker at once. Statuses are lower case on the wire.
    let last = null;
    const status = await waitFor(async () => {
      last = (await appApi(chaox, apps.chaox, 'GET', `/runs/${serverRun.json?.id}`)).json;
      return ['completed', 'time_limit', 'failed', 'canceled', 'error'].includes(last?.status) ? last.status : null;
    }, 10 * 60_000, 2000);
    check('The run completes in the cloudrunner, all 60 steps', status === 'completed' && last?.stepsCompleted === 60,
      `${status ?? last?.status}, ${last?.stepsCompleted} steps, ${Math.round((Date.now() - started) / 1000)} s ${last?.error ? JSON.stringify(last.error) : ''}`);
    const record = await waitFor(async () => (await centerUsage(personal.id))?.recent?.find((r) => r.meter === 'chaox.cloud_cpu_seconds'), 120000, 3000);
    check('The control plane charged 2 cores × the seconds it ran', record?.product === 'chaox' && Number(record.quantity) >= 2 &&
      Number(record.quantity) % 2 === 0 && record.memberName === fullName(ada), JSON.stringify(record));
  });

  // 8–11: Caxadia ------------------------------------------------------------------------------------------------
  // Cyd is new: he registers from Caxadia, buys Pro for his Personal workspace and Team for a team of his own (one
  // subscription per workspace, so none of the teams above), with Ada as its second member.
  /** A user's account-center token; brings their account-center page back from elsewhere (Checkout) first. */
  async function accountToken(user) {
    const page = user.pages.accounts;
    if (!page.url().startsWith(`${ACCOUNTS}/`)) {
      await openCenter(page, `${ACCOUNTS}/`);
      await waitFor(() => storedToken(page, apps.accounts), 30000, 500);
    }
    return storedToken(page, apps.accounts);
  }
  const cax = (user, method, apiPath, body) => appApi(user.pages.caxadia, apps.caxadia, method, apiPath, body);
  /** What Caxadia itself says about somebody, next to the profile that every app has. */
  const caxProfile = async (user, handle) => (await cax(user, 'GET', `/profiles/${handle}/details`)).json?.profile;
  /** The words of the paid badge on the profile page that is open, or null without one. */
  const badgeWords = (page) => page.waitForSelector('.profile-more [data-testid=paid-badge]', { timeout: 30000 })
    .then((e) => e.textContent(), () => null).then((words) => words?.trim() ?? null);

  /** A badge that says only "Paid member", not where it comes from (D-H13: what everyone but the team's members sees). */
  const plainBadge = (badge) => badge !== null && typeof badge === 'object' && badge.source === null && badge.team === null;
  /** Gets `user` a fresh Caxadia token: signs in if their page is elsewhere, else refreshes (it may have expired). */
  async function caxViewer(user) {
    const page = user.pages.caxadia;
    if (page.url().startsWith(`${CAXADIA}/`) && await refreshToken(page, apps.caxadia).then(() => true, () => false)) return;
    await signInToApp(page, apps.caxadia);
  }
  /** Caxadia asks about a team's agents and plan at most every ten minutes. Restarted, it asks at the next call. */
  async function caxadiaAsksAgain() {
    const api = container('caxadia-backend');
    if (!api) return;
    execFileSync('docker', ['restart', api]);
    await waitFor(async () => (await fetch(`${CAXADIA}/api/config`).catch(() => null))?.ok || null, 120000, 1000);
  }
  /** Buys `plan` for `workspaceId` as `user`: Checkout in the account center, then Stripe's signed webhooks. */
  async function buy(user, { product, tier, workspaceId, seats }) {
    const center = user.pages.accounts;
    await openCenter(center, `${ACCOUNTS}/checkout?product=${product}&tier=${tier}&interval=monthly&workspace=${workspaceId}`);
    await center.waitForSelector('[data-testid=checkout-continue]', { timeout: 45000 });
    // The seats field appears with the workspace's billing, which sets it to the billable members first.
    if (seats) {
      await center.waitForSelector('#checkout-seats', { timeout: 30000 });
      await center.fill('#checkout-seats', String(seats));
    }
    const title = (await center.textContent('h1')).trim();
    const total = (await center.textContent('[data-testid=checkout-total]')).trim();
    await center.click('[data-testid=checkout-continue]');
    await center.waitForURL(/^https:\/\/checkout\.e2e\.invalid\/pay\//, { timeout: 30000 });
    const sessionId = center.url().split('/pay/')[1];
    const session = (await http('GET', `${STRIPE}/_e2e/state`)).json.sessions.find((x) => x.id === sessionId);
    const paid = await completeCheckout(STRIPE, sessionId);
    const { outcomes } = await deliverCheckoutEvents(ACCOUNTS, paid, WEBHOOK_SECRET);
    await center.goto(paid.session.success_url);
    await center.waitForSelector('[data-testid=plan-label]', { timeout: 30000 });
    return { title, total, session, paid, outcomes, label: (await center.textContent('[data-testid=plan-label]')).trim() };
  }

  // Cyd registers from Caxadia's sign-in (its login theme) while the control plane is paused: his token has no claim,
  // Caxadia shows "Setting up your account…", answers `account-not-ready` (with `links.account`), on `/api/me`
  // as well. Once the control plane has the account, Caxadia sends him to choose his handle and opens his Personal workspace
  // (linked by its `ws_` ID, at his handle), Caxadia Free with `ai`. The service client reserves 2,000 tokens and commits
  // 1,200. The workspace service API's `/v1/accounts/{sub}/workspaces` gives the same entries as the claim, with
  // `validUntil`
  await scenario('8. Caxadia: a new account through the shared login, account-not-ready until its claim', async () => {
    const page = c.pages.caxadia;
    await page.goto(`${CAXADIA}/signin`);
    await page.click('[data-testid=sign-in]');
    // As in scenario 1, the control plane is paused while Cyd registers, so his first token has no claim and the
    // control plane can't vouch for the account either (E2E_PAUSE=0: whichever comes first).
    const api = process.env.E2E_PAUSE === '0' ? null : container('accounts-api');
    const verifyPage = await register(page, cyd, async () => {
      if (api) execFileSync('docker', ['pause', api]);
    });
    const theme = await page.evaluate(() => [...document.querySelectorAll('link[rel=stylesheet]')].map((l) => l.href).join(' '));
    check('Keycloak registration from Caxadia (its login theme) asks to verify the email',
      /verif/i.test(verifyPage) && page.url().startsWith(ISSUER) && /\/caxadia\//.test(theme), theme.match(/resources\/[^ ]*?\/login\/[^/ ]+/)?.[0]);
    try {
      await verifyAndSetPassword(page, cyd);
      await page.waitForURL(`${CAXADIA}/**`, { timeout: 45000 });
      if (api) {
        const settingUp = await page.waitForSelector('[data-testid=setting-up]', { timeout: 60000 }).then(() => true, () => false);
        check('Caxadia shows "Setting up your account…" while the claim is missing', settingUp);
        await shot(page, '8-caxadia-setting-up');
        const tokenClaims = claims(await storedToken(page, apps.caxadia));
        const notReady = await cax(c, 'GET', '/workspaces');
        check('Its token has no workspaces claim, and Caxadia answers account-not-ready with links.account',
          tokenClaims.workspaces === undefined && notReady.status === 403 && notReady.json?.type === 'account-not-ready' &&
            notReady.json?.links?.account?.startsWith(`${ACCOUNTS}/`), problem(notReady));
        const me = await cax(c, 'GET', '/me');
        check('…and /api/me too: no profile is created before the control plane confirms the account',
          me.status === 403 && me.json?.type === 'account-not-ready', problem(me));
      }
    } finally {
      if (api) execFileSync('docker', ['unpause', api]);
    }
    // The page refreshes the token every 3 s for 30 s, then offers "Try again" (which asks the control plane again).
    const unpaused = Date.now();
    const landed = await waitFor(async () => {
      const retry = page.getByRole('button', { name: 'Try again' });
      if (await retry.count()) await retry.click();
      return withHandle(page, apps.caxadia);
    }, 120000, 2000);
    check('…and lets him choose his handle once the control plane has the account', landed,
      `${((Date.now() - unpaused) / 1000).toFixed(1)} s, ${page.url()}`);
    const found = await waitForClaim(page, apps.caxadia, (list) => list.some((w) => w.kind === 'personal' && w.slug.startsWith('e2e-')), 60000);
    const personal = ws(found?.workspaces, (w) => w.kind === 'personal');
    await page.goto(`${CAXADIA}/`);
    await page.waitForURL(`${CAXADIA}/w/${personal?.slug}`, { timeout: 45000 }).catch(() => undefined);
    check('…then opens his Personal workspace at that handle', page.url() === `${CAXADIA}/w/${personal?.slug}`, page.url());
    // A Personal workspace's claim carries no members limit (it is always 1).
    const { monthly_delivery_mb, spaces, storage_mb } = limitsFor('caxadia', 'free');
    check('The claim: one Personal workspace, Owner, Caxadia Free features and limits, only Caxadia',
      found?.workspaces?.length === 1 && /^ws_[0-9a-z]{26}$/.test(personal?.id ?? '') && personal.role === 'owner' &&
        personal.products?.caxadia?.tier === 'free' && personal.products.caxadia.features.join() === caxadiaFree &&
        JSON.stringify(personal.products.caxadia.limits) === JSON.stringify({ monthly_delivery_mb, spaces, storage_mb }) &&
        Object.keys(personal.products).join() === 'caxadia',
      JSON.stringify(personal));
    const list = (await cax(c, 'GET', '/workspaces')).json;
    check('Caxadia links its Personal workspace to it', list?.length === 1 && list[0].externalId === personal?.id &&
      list[0].kind === 'Personal' && list[0].role === 'Owner' && list[0].entitlements?.tier === 'free', JSON.stringify(list?.[0]));
    const sub = claims(found.token).sub;
    const account = await serviceApi('GET', `/accounts/${sub}/workspaces?product=caxadia`);
    const entry = account.json?.workspaces?.[0];
    check('The workspace service API gives Caxadia the same entries for the account (C19), with validUntil',
      account.status === 200 && account.json.sub === sub && account.json.workspaces.length === 1 && entry.id === personal?.id &&
        entry.v === personal.v && JSON.stringify(entry.products) === JSON.stringify(personal.products) && 'validUntil' in entry,
      problem(account));
    // Exercise the realm grant, service map and ledger without calling an AI provider.
    const hold = await serviceApi('POST', '/usage/reservations', {
      workspaceId: personal.id, accountSub: sub, product: 'caxadia', meter: 'ai_tokens',
      quantity: 2000, idempotencyKey: `chat-${run}`,
    });
    check('Caxadia can reserve Chat tokens from the Free Personal pool', hold.status === 201 && !!hold.json?.reservationId, problem(hold));
    if (hold.json?.reservationId) {
      const charged = await serviceApi('POST', `/usage/reservations/${hold.json.reservationId}/commit`, { quantity: 1200 });
      check('Caxadia records the price of 1,200 combined tokens', charged.status === 200 && charged.json?.chargedUsd === aiUsd(1200).toFixed(6), problem(charged));
    }
    state.cax = { personal, sub, handle: list?.[0]?.slug };
    await shot(page, '8-caxadia-personal');
  });

  // An article is published on Free. Pro · Caxadia for the Personal workspace (Checkout and webhooks as in 5): the claim
  // has `paid_badge` too, and the profile shows "Paid member" (`paidBadge.source` `personal` for Cyd;
  // anyone else, here Ada, gets `{source: null, team: null}`: decision D-H13)
  await scenario('9. Caxadia: an article on Free, and the paid badge with Pro', async () => {
    if (!state.cax?.handle) throw new Error('scenario 8 found no Caxadia account');
    const { personal, handle } = state.cax;
    const article = { authorId: personal.id, kind: 'article', title: `Field notes ${run}`, body: `# Field notes\n\nWritten on Free, ${run}.`, status: 'published' };
    const published = await cax(c, 'POST', '/posts', article);
    check('An article is published on Free', published.status === 201 && published.json?.status === 'published' && !!published.json?.slug,
      problem(published));
    state.cax.article = published.json;
    check('No paid badge on Free', (await caxProfile(c, handle))?.paidBadge === null);

    const bought = await buy(c, { product: 'caxadia', tier: 'pro', workspaceId: personal.id });
    check('Checkout: Pro · Caxadia · Monthly for $20 on the Personal workspace', bought.title.includes('Pro · Caxadia · Monthly') &&
      bought.total.includes('$20') && bought.session?.client_reference_id === personal.id &&
      bought.session.lineItems[0]?.price === 'price_e2e_caxadia_pro_monthly', `${bought.title}; ${bought.total}`);
    check('Signed checkout.session.completed, customer.subscription.created and invoice.paid are applied; Billing shows the plan',
      bought.outcomes.join() === 'applied,applied,applied' && bought.label === 'Pro · Caxadia · Monthly', `${bought.outcomes.join(', ')}; ${bought.label}`);

    const pro = await waitForClaim(c.pages.caxadia, apps.caxadia, (list) => list.some((w) => w.id === personal.id && w.products?.caxadia?.tier === 'pro'));
    const proEntry = ws(pro?.workspaces, (w) => w.id === personal.id)?.products?.caxadia;
    check('The Caxadia claim after a refresh: Pro, with every feature', proEntry?.tier === 'pro' &&
      proEntry.features.join() === 'agent_members,ai,long_form,paid_badge,team_publishing',
      JSON.stringify(proEntry));
    const badge = (await caxProfile(c, handle))?.paidBadge;
    check('Cyd\'s profile has the paid badge from his Personal workspace', badge?.source === 'personal' && badge.team === null, JSON.stringify(badge));
    // D-H13: only Cyd is told it is his own plan; Ada, signed in to Caxadia since scenario 1, sees just a paid member.
    await caxViewer(a);
    const seen = (await caxProfile(a, handle))?.paidBadge;
    check('…which anyone else sees as just "Paid member" ({source: null, team: null}, D-H13)', plainBadge(seen), JSON.stringify(seen));
    const page = c.pages.caxadia;
    await page.goto(`${CAXADIA}/u/${handle}`);
    const shown = await badgeWords(page);
    check('The profile page shows it as "Paid member", never "verified"', shown === 'Paid member' &&
      !/verified/i.test(await page.locator('body').innerText()), shown);
    await shot(page, '9-caxadia-paid-badge');
  });

  // Cyd creates a team in the account center and invites Ada there (Mailpit); Team · Caxadia with 3 seats. Caxadia
  // has the team at its address in the account center; Ada is a Member there. Cyd connects the agent Scout on Caxadia's People
  // & agents page: a Member with a seat, listed in the account center ("3 of 3 seats in use (1 agent)") and in the
  // workspace state by the ID its profile has. A second agent at the cap is 409 `seat-limit` with `links.manageWorkspace`,
  // and nothing is created. Until the team or its agent publishes, its profile exists only for its members
  // (decision D-H14): Ben, in no team of Cyd's, gets the same 404 as for an unknown handle, no search finds it, and
  // Ada has no badge for him. Scout posts and Cyd publishes articles as the team; then Ben sees the team. The team, Ada
  // and Scout show the badge: "Paid member via" the team to Cyd, a member, and just "Paid member" (`{source: null, team:
  // null}`) to Ben, on the API and on Ada's profile page (D-H13). Cyd removes Scout in the account center: once
  // Caxadia asks again, Scout's next write is 401 and Caxadia has removed it. Another agent then takes the free seat
  await scenario('10. Caxadia Team: seats, an invited member, agents up to the seat cap, removal in the account center', async () => {
    if (!state.cax?.article) throw new Error('scenario 9 didn\'t finish');
    const center = c.pages.accounts;
    // Cyd creates the team in the account center, from Caxadia's Create team link shape.
    const caxTeamName = `Cax Team ${run}`;
    await openCenter(center, `${ACCOUNTS}/teams/new?product=caxadia&workspace=${state.cax.personal.id}&return=${encodeURIComponent(`${CAXADIA}/w/${state.cax.handle}`)}`);
    await center.waitForSelector('#team-name', { timeout: 45000 });
    await center.fill('#team-name', caxTeamName);
    await center.click('button[type=submit]');
    await center.waitForSelector('[data-testid=team-created]');
    const team = (await http('GET', `${ACCOUNTS}/api/me`, { token: await accountToken(c) })).json?.workspaces?.find((w) => w.name === caxTeamName);
    check('Cyd creates a team in the account center', team?.kind === 'team' && team.role === 'owner', team?.id);

    // He invites Ada through the account center; she accepts from the email.
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/members`);
    await center.waitForSelector('#invite-email');
    await center.fill('#invite-email', ada.email);
    await center.selectOption('#invite-role', 'member');
    await center.click('form button[type=submit]');
    await center.waitForSelector('[data-testid=invitation-link]');
    const invitation = await waitFor(async () => (await http('GET',
      `${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${ada.email}" subject:"Join ${caxTeamName}"`)}`)).json?.messages?.[0]);
    const acceptUrl = (await http('GET', `${MAILPIT}/api/v1/message/${invitation?.ID}`)).json?.Text?.match(new RegExp(`${ACCOUNTS}/invitations/accept\\?token=\\S+`))?.[0];
    const adaCenter = a.pages.accounts;
    await adaCenter.goto(acceptUrl);
    await adaCenter.waitForSelector('[data-testid=join-team], button:has-text("Sign in to join")', { timeout: 30000 });
    if (await adaCenter.locator('button:has-text("Sign in to join")').count()) await adaCenter.click('button:has-text("Sign in to join")');
    await adaCenter.waitForSelector('[data-testid=join-team]', { timeout: 30000 });
    await adaCenter.click('[data-testid=join-team]');
    await adaCenter.waitForSelector('[data-testid=joined-team]');
    check('Ada is invited through the account center and accepts', (await adaCenter.textContent('[data-testid=joined-team]')).includes(caxTeamName));

    // Team · Caxadia with 3 seats: Cyd, Ada and one Member agent.
    const bought = await buy(c, { product: 'caxadia', tier: 'team', workspaceId: team.id, seats: 3 });
    check('Checkout: Team · Caxadia · Monthly, 3 seats for $90', bought.title.includes('Team · Caxadia · Monthly') && bought.total.includes('$90') &&
      bought.session?.lineItems[0]?.price === 'price_e2e_caxadia_team_monthly' && bought.session.lineItems[0].quantity === 3,
      `${bought.title}; ${bought.total}; ${JSON.stringify(bought.session?.lineItems)}`);
    check('…bought through the signed webhooks', bought.outcomes.join() === 'applied,applied,applied' &&
      bought.label === 'Team · Caxadia · Monthly', `${bought.outcomes.join(', ')}; ${bought.label}`);
    state.cax.team = team;
    state.cax.subscriptionId = bought.paid.subscription.id;

    const teamClaim = await waitForClaim(c.pages.caxadia, apps.caxadia, (list) => list.some((w) => w.id === team.id && w.products?.caxadia?.tier === 'team'));
    const teamEntry = ws(teamClaim?.workspaces, (w) => w.id === team.id)?.products?.caxadia;
    check('Cyd\'s Caxadia claim: the team on Team, with all five features', teamEntry?.tier === 'team' &&
      ['ai', 'paid_badge', 'long_form', 'team_publishing', 'agent_members'].every((f) => teamEntry.features.includes(f)), JSON.stringify(teamEntry));
    const caxTeam = (await cax(c, 'GET', '/workspaces')).json?.find?.((w) => w.externalId === team.id);
    check('Caxadia has the team at its address in the account center', caxTeam?.kind === 'Team' && caxTeam.role === 'Owner' &&
      caxTeam.slug === team.slug && caxTeam.name === caxTeamName, `${team.slug} → ${caxTeam?.slug}`);
    state.cax.caxTeam = caxTeam;
    if (!a.pages.caxadia.url().startsWith(`${CAXADIA}/`)) await signInToApp(a.pages.caxadia, apps.caxadia);
    await waitForClaim(a.pages.caxadia, apps.caxadia, (list) => list.some((w) => w.id === team.id && w.role === 'member' && w.products?.caxadia?.tier === 'team'));
    const adaWorkspace = (await cax(a, 'GET', '/workspaces')).json?.find?.((w) => w.externalId === team.id);
    check('Ada sees the team in Caxadia as a Member', adaWorkspace?.role === 'Member' && adaWorkspace.canPublish === true, JSON.stringify(adaWorkspace?.role));
    const adaProfile = (await cax(a, 'GET', '/me')).json?.profile;
    state.cax.adaHandle = adaProfile?.handle;
    // Somebody has a page only once they have something public.
    const adaPost = await cax(a, 'POST', '/posts', { authorId: adaProfile?.id, body: `Ada's first note, ${run}` });
    check('Ada posts as herself', adaPost.status === 201, problem(adaPost));

    // An Owner connects an agent in Caxadia (its People & agents page); the control plane gives it a seat.
    const page = c.pages.caxadia;
    const scout = { handle: `scout-${run}`, name: 'Scout' };
    await page.goto(`${CAXADIA}/w/${caxTeam.slug}/members`);
    await page.waitForSelector('#agent-name', { timeout: 30000 });
    await page.fill('#agent-name', scout.name);
    await page.fill('#agent-handle', scout.handle);
    await page.getByRole('button', { name: 'Create agent' }).click();
    const scoutMember = await waitFor(async () =>
      (await cax(c, 'GET', `/workspaces/${caxTeam.slug}`)).json?.members?.find((m) => m.profile.handle === scout.handle), 30000);
    check('Cyd connects the agent Scout from Caxadia: a Member of the team', scoutMember?.profile?.kind === 'agent' && scoutMember.role === 'Member',
      JSON.stringify(scoutMember?.role));
    await page.waitForSelector(`text=${scout.name}`, { timeout: 15000 }).catch(() => undefined);
    await shot(page, '10-caxadia-team-agents');

    const agents = await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/agents`, { token: await accountToken(c) });
    check('The account center lists it: Caxadia, Member, with a seat', agents.json?.length === 1 && agents.json[0].name === 'Scout' &&
      agents.json[0].product === 'caxadia' && agents.json[0].role === 'member' && agents.json[0].billable === true, problem(agents));
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/members`);
    await center.waitForSelector('[data-agent]', { timeout: 30000 });
    const seats = (await center.textContent('[data-testid=seats]').catch(() => '')).trim();
    check('…and its members page shows the seat the agent takes', /3 of 3 seats in use \(1 agent\)/.test(seats), seats);
    await shot(center, '10-account-center-agents');
    const teamState = await serviceApi('GET', `/workspaces/${team.id}?product=caxadia`);
    check('The workspace state (C19): Team, the agent by the ID its profile has, 3 of 3 seats', teamState.status === 200 && teamState.json.tier === 'team' &&
      teamState.json.kind === 'team' && teamState.json.agents.length === 1 && teamState.json.agents[0].agentId === scoutMember?.profile?.id &&
      teamState.json.agents[0].role === 'member' && teamState.json.seats?.used === 3 && teamState.json.seats.max === 3, problem(teamState));

    // Connecting another agent at the seat cap: the control plane's 409 seat-limit passes through.
    const second = await cax(c, 'POST', `/workspaces/${caxTeam.slug}/agents`, { handle: `scribe-${run}`, name: 'Scribe' });
    check('A second agent at the seat cap: 409 seat-limit, with links.manageWorkspace', second.status === 409 && second.json?.type === 'seat-limit' &&
      second.json?.links?.manageWorkspace?.startsWith(`${ACCOUNTS}/`), problem(second));
    const after = (await cax(c, 'GET', `/workspaces/${caxTeam.slug}`)).json?.members ?? [];
    check('…and nothing was created in Caxadia', !after.some((m) => m.profile.handle === `scribe-${run}`), after.map((m) => m.profile.handle).join(', '));

    // D-H14: until the team or one of its agents publishes, its profile exists only for its members. Ben, in none of Cyd's teams, gets the same 404 as for a handle nobody has; no search finds it and no badge names it.
    await caxViewer(b);
    const hidden = await cax(b, 'GET', `/profiles/${caxTeam.slug}`);
    const unknown = await cax(b, 'GET', `/profiles/nosuch-${run}`);
    const forMembers = await cax(a, 'GET', `/profiles/${caxTeam.slug}`);
    check('Before it publishes, the team exists only for its members (D-H14): Ada sees it, Ben gets 404 as for an unknown handle',
      forMembers.status === 200 && hidden.status === 404 && unknown.status === 404 && hidden.json?.type === unknown.json?.type &&
        hidden.json?.title === unknown.json?.title && hidden.json?.detail === unknown.json?.detail,
      `Ada ${forMembers.status} | Ben ${problem(hidden)} | unknown ${problem(unknown)}`);
    const benSearch = (await cax(b, 'GET', `/profiles?query=${encodeURIComponent(caxTeam.slug)}`)).json?.items;
    check('…Ben\'s search doesn\'t find it', Array.isArray(benSearch) && !benSearch.some((p) => p.handle === caxTeam.slug),
      JSON.stringify(benSearch?.map((p) => p.handle)));
    const unnamed = (await caxProfile(b, state.cax.adaHandle))?.paidBadge;
    check('…and no badge names it: to Ben, Ada is just a "Paid member"', plainBadge(unnamed), JSON.stringify(unnamed));

    // Scout gets a credential and works: a post as itself, while Cyd publishes as the team.
    const credential = await cax(c, 'POST', `/workspaces/${caxTeam.slug}/agents/${scoutMember?.profile?.id}/credentials`,
      { name: 'e2e', scopes: ['read', 'post', 'article'], expiresInDays: 1 });
    const scoutToken = credential.json?.secret;
    const scoutPost = await agentApi(scoutToken, 'POST', '/posts', { authorId: scoutMember?.profile?.id, body: `Scout's first note, ${run}` });
    check('Scout gets a credential (cax_, shown once) and posts with it', credential.status === 201 && /^cax_[\w-]{43}$/.test(scoutToken ?? '') &&
      scoutPost.status === 201, `${credential.status} | ${problem(scoutPost)}`);

    const teamArticles = [];
    for (const title of [`Team report ${run}`, `Team memo ${run}`]) {
      const created = await cax(c, 'POST', '/posts', { authorId: caxTeam.externalId, kind: 'article', title, body: `# ${title}\n\nPublished as the team.`, status: 'published' });
      teamArticles.push(created);
    }
    check('Cyd publishes two articles as the team (team_publishing and long_form)', teamArticles.every((r) => r.status === 201 && r.json?.status === 'published'),
      teamArticles.map(problem).join(' | '));
    state.cax.teamArticles = teamArticles.map((r) => r.json);
    state.cax.scoutPost = scoutPost.json;

    // Published to the instance as the team: from now on everyone may see it (D-H14).
    const shown = await cax(b, 'GET', `/profiles/${caxTeam.slug}`);
    const shownBadge = (await caxProfile(b, caxTeam.slug))?.paidBadge;
    check('Once it has published, Ben sees the team (D-H14), with its own plan\'s badge', shown.status === 200 &&
      shown.json?.kind === 'team' && shownBadge?.source === 'team' && shownBadge.team === null, `${problem(shown)} ${JSON.stringify(shownBadge)}`);

    // D-H13: the team behind a badge is named only to that team's members (Cyd here); Ben sees plain paid members.
    const badges = {
      team: (await caxProfile(c, caxTeam.slug))?.paidBadge,
      ada: (await caxProfile(c, state.cax.adaHandle))?.paidBadge,
      scout: (await caxProfile(c, scout.handle))?.paidBadge,
    };
    check('Badges for a member (Cyd): the team ("Paid member"), and Ada and Scout through it', badges.team?.source === 'team' &&
      badges.team.team === null && badges.ada?.source === 'team' && badges.ada.team?.handle === caxTeam.slug &&
      badges.scout?.source === 'team' && badges.scout.team?.handle === caxTeam.slug, JSON.stringify(badges));
    const outside = {
      ada: (await caxProfile(b, state.cax.adaHandle))?.paidBadge,
      scout: (await caxProfile(b, scout.handle))?.paidBadge,
      cyd: (await caxProfile(b, state.cax.handle))?.paidBadge,
    };
    check('Badges for Ben, outside the team: Ada, Scout and Cyd are just "Paid member" ({source: null, team: null}, D-H13)',
      plainBadge(outside.ada) && plainBadge(outside.scout) && plainBadge(outside.cyd), JSON.stringify(outside));
    await page.goto(`${CAXADIA}/u/${state.cax.adaHandle}`);
    const adaBadge = await badgeWords(page);
    check('Ada\'s profile page says "Paid member via" the team to Cyd', adaBadge === `Paid member via ${caxTeam.name}`, adaBadge);
    await shot(page, '10-caxadia-badge-via-team');
    const benPage = b.pages.caxadia;
    await benPage.goto(`${CAXADIA}/u/${state.cax.adaHandle}`);
    const benBadge = await badgeWords(benPage);
    const benSees = await benPage.locator('body').innerText();
    check('…and just "Paid member" to Ben, without the team', benBadge === 'Paid member' &&
      !benSees.includes(caxTeam.slug) && !benSees.includes(caxTeam.name), benBadge);
    await shot(benPage, '10-caxadia-badge-plain');

    // Cyd removes Scout in the account center. Caxadia learns it when it asks again, but goes on for a minute with an agent
    // that it just made and Accounts doesn't list, because the answer can be older than the agent.
    await sleep(Math.max(0, Date.parse(agents.json?.[0]?.createdAt) + 61000 - Date.now()));
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/members`);
    await center.locator('button[aria-label="Remove Scout"]').click();
    await center.locator('[role=alertdialog] [data-testid=confirm]').click();
    await center.locator('[data-agent]').first().waitFor({ state: 'detached', timeout: 30000 }).catch(() => undefined);
    const removed = Date.now();
    const left = await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/agents`, { token: await accountToken(c) });
    check('The account center removes Scout', left.status === 200 && left.json?.length === 0, problem(left));
    await caxadiaAsksAgain();
    const stopped = await waitFor(async () => {
      const like = await agentApi(scoutToken, 'PUT', `/posts/${scoutPost.json?.id}/like`);
      return like.status === 204 ? null : like;
    }, 150000, 5000);
    check('Once Caxadia asks again, Scout\'s next write is refused (401: its credential was revoked)', stopped?.status === 401,
      `${stopped ? problem(stopped) : 'still accepted'} after ${((Date.now() - removed) / 1000).toFixed(0)} s`);
    const members = (await cax(c, 'GET', `/workspaces/${caxTeam.slug}`)).json?.members ?? [];
    check('…and Caxadia removed Scout from the team', !members.some((m) => m.profile.handle === scout.handle), members.map((m) => m.profile.handle).join(', '));

    // The seat is free again: another agent can join, for the downgrade below.
    const scribe = await cax(c, 'POST', `/workspaces/${caxTeam.slug}/agents`, { handle: `scribe-${run}`, name: 'Scribe' });
    const scribeCredential = await cax(c, 'POST', `/workspaces/${caxTeam.slug}/agents/${scribe.json?.id}/credentials`,
      { name: 'e2e', scopes: ['read', 'post'], expiresInDays: 1 });
    const scribePost = await agentApi(scribeCredential.json?.secret, 'POST', '/posts', { authorId: scribe.json?.id, body: `Scribe checking in, ${run}` });
    check('With Scout\'s seat free, Scribe is connected and posts', scribe.status === 201 && scribePost.status === 201, `${problem(scribe)} | ${problem(scribePost)}`);
    state.cax.scribe = { id: scribe.json?.id, handle: `scribe-${run}`, token: scribeCredential.json?.secret, post: scribePost.json };
  });

  // Cyd cancels Team in the account center's Billing page (stripe-state applies `cancel_at_period_end`); the
  // workspace state's `validUntil` is the period end. stripe-state moves the period end 45 s ahead (as a test clock
  // would) and Stripe's `customer.subscription.updated` follows. After it, without a deletion event: the state is
  // Free at once, and the team's, Ada's and the agent's badges go while Cyd's own (Pro) stays (still plain to Ben,
  // who still sees the team). Nothing else stops: the agent and the team go on publishing, and articles stay readable
  // (by ID and by slug, the removed agent's post too) and can be edited. The account center agrees that the subscription is no
  // longer entitled; `customer.subscription.deleted` then makes it canceled, and the team stays on Free
  await scenario('11. Caxadia downgrade: Team cancelled to its period end; the badges go, everything else goes on', async () => {
    if (!state.cax?.scribe?.token) throw new Error('scenario 10 didn\'t finish');
    const { team, caxTeam, scribe, subscriptionId } = state.cax;
    const center = c.pages.accounts;
    // Cyd cancels in the account center: the plan stays until the period end.
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/billing`);
    await center.waitForSelector('[data-testid=cancel-subscription]', { timeout: 30000 });
    await center.click('[data-testid=cancel-subscription]');
    await center.locator('[role=alertdialog] [data-testid=confirm]').click();
    await center.waitForSelector('[data-testid=cancel-subscription]', { state: 'detached', timeout: 30000 }).catch(() => undefined);
    const billing = (await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/billing`, { token: await accountToken(c) })).json;
    const periodEnd = billing?.subscription?.currentPeriodEnd;
    check('Cancel in the account center: the plan ends at the period end (Stripe updated through stripe-state)',
      billing?.subscription?.cancelAtPeriodEnd === true && billing.subscription.entitled === true && !!periodEnd,
      JSON.stringify({ cancelAtPeriodEnd: billing?.subscription?.cancelAtPeriodEnd, periodEnd }));
    const cancelling = await serviceApi('GET', `/workspaces/${team.id}?product=caxadia`);
    check('The workspace state: still Team, validUntil the period end', cancelling.json?.tier === 'team' &&
      Date.parse(cancelling.json?.validUntil) === Date.parse(periodEnd), `validUntil ${cancelling.json?.validUntil}, period end ${periodEnd}`);

    // The period end comes: stripe-state moves it 45 s ahead, as a test clock would, and Stripe sends the update.
    const end = Math.floor(Date.now() / 1000) + 45;
    const moved = await http('POST', `${STRIPE}/_e2e/subscriptions/${subscriptionId}/period-end`, { body: { at: end } });
    const updated = await deliver(stripeEvent('customer.subscription.updated', moved.json));
    const soon = await serviceApi('GET', `/workspaces/${team.id}?product=caxadia`);
    check('customer.subscription.updated is applied; validUntil is the new period end', updated.json?.outcome === 'applied' &&
      Date.parse(soon.json?.validUntil) === end * 1000 && soon.json.tier === 'team', `${updated.json?.outcome}; ${soon.json?.validUntil}`);
    // Scribe works up to the end.
    const before = await agentApi(scribe.token, 'POST', '/posts', { authorId: scribe.id, body: `Before the period end, ${run}` });
    check('Before the period end Scribe still posts', before.status === 201, problem(before));
    await sleep(Math.max(0, end * 1000 - Date.now()) + 2000);

    const ended = await serviceApi('GET', `/workspaces/${team.id}?product=caxadia`);
    check('After the period end the workspace state is Free at once (no deletion event yet)', ended.json?.tier === 'free' &&
      ended.json.features.join() === caxadiaFree && ended.json.validUntil === null && ended.json.agents.length === 1, problem(ended));
    const lapsed = (await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/billing`, { token: await accountToken(c) })).json?.subscription;
    check('…and so is the account center: the subscription is no longer entitled', lapsed?.entitled === false,
      JSON.stringify({ status: lapsed?.status, entitled: lapsed?.entitled, cancelAtPeriodEnd: lapsed?.cancelAtPeriodEnd }));
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/plans`);
    await center.waitForSelector('[data-testid=plan-label]', { timeout: 30000 }).catch(() => undefined);
    await shot(center, '11-account-center-plans-lapsed');
    await caxadiaAsksAgain();
    const free = await waitForClaim(c.pages.caxadia, apps.caxadia, (list) => list.some((w) => w.id === team.id && w.products?.caxadia?.tier === 'free'), 150000);
    check('Cyd\'s claim follows: the team is Free', ws(free?.workspaces, (w) => w.id === team.id)?.products?.caxadia?.tier === 'free',
      JSON.stringify(ws(free?.workspaces, (w) => w.id === team.id)?.products));
    const asAgent = await agentApi(scribe.token, 'POST', '/posts', { authorId: scribe.id, body: `After the period end, ${run}` });
    check('Scribe goes on posting on Free', asAgent.status === 201, problem(asAgent));
    const asTeam = await cax(c, 'POST', '/posts', { authorId: caxTeam.externalId, body: `As the team after the end, ${run}` });
    check('…and Cyd as the team', asTeam.status === 201, problem(asTeam));

    const badges = await waitFor(async () => {
      const found = {
        team: (await caxProfile(c, caxTeam.slug))?.paidBadge,
        ada: (await caxProfile(c, state.cax.adaHandle))?.paidBadge,
        scribe: (await caxProfile(c, scribe.handle))?.paidBadge,
        cyd: (await caxProfile(c, state.cax.handle))?.paidBadge,
      };
      return found.team === null && found.ada === null && found.scribe === null ? found : null;
    }, 150000, 5000);
    check('The team\'s, Ada\'s and Scribe\'s badges are gone; Cyd keeps his own (Pro)', badges?.cyd?.source === 'personal', JSON.stringify(badges));
    await caxViewer(b);
    const benView = { team: await cax(b, 'GET', `/profiles/${caxTeam.slug}/details`), cyd: (await caxProfile(b, state.cax.handle))?.paidBadge };
    check('Ben still sees the team, which published once (D-H14), now without a badge; Cyd is still just "Paid member" to him',
      benView.team.status === 200 && benView.team.json?.profile?.paidBadge === null && plainBadge(benView.cyd),
      `${benView.team.status} ${JSON.stringify(benView.team.json?.profile?.paidBadge)} ${JSON.stringify(benView.cyd)}`);

    const [report, memo] = state.cax.teamArticles;
    const read = await cax(a, 'GET', `/posts/${report.id}`);
    const bySlug = await cax(a, 'GET', `/articles/by-slug/${caxTeam.slug}/${report.slug}`);
    const scoutPost = await cax(a, 'GET', `/posts/${state.cax.scoutPost.id}`);
    const personalArticle = await cax(a, 'GET', `/posts/${state.cax.article.id}`);
    check('The team\'s article stays readable, by ID and by slug', read.status === 200 && read.json?.post?.status === 'published' &&
      bySlug.status === 200 && bySlug.json?.post?.id === report.id, `${problem(read)} | ${bySlug.status}`);
    check('…and so do the removed agent\'s post and Cyd\'s Pro article', scoutPost.status === 200 && personalArticle.status === 200,
      `${scoutPost.status} ${personalArticle.status}`);
    const edit = await cax(c, 'PATCH', `/posts/${report.id}`, { title: report.title, body: `${report.body}\n\nAn edit.`, status: 'published' });
    check('A published team article can be edited on Free', edit.status === 200 && edit.json?.status === 'published', problem(edit));
    const unpublished = await cax(c, 'PATCH', `/posts/${memo.id}`, { title: memo.title, body: memo.body, status: 'draft' });
    check('…and another one unpublished (H10)', unpublished.status === 200 && unpublished.json?.status === 'draft', problem(unpublished));

    // Stripe's deletion event arrives later; the team stays on Free.
    const finished = await http('POST', `${STRIPE}/_e2e/subscriptions/${subscriptionId}/end`);
    const deleted = await deliver(stripeEvent('customer.subscription.deleted', finished.json));
    const after = (await http('GET', `${ACCOUNTS}/api/workspaces/${team.id}/billing`, { token: await accountToken(c) })).json?.subscription;
    const stillFree = await serviceApi('GET', `/workspaces/${team.id}?product=caxadia`);
    check('customer.subscription.deleted is applied: the subscription is canceled, the team stays Free', deleted.json?.outcome === 'applied' &&
      after?.status === 'canceled' && after.entitled === false && stillFree.json?.tier === 'free',
      `${deleted.json?.outcome}; ${after?.status}; ${stillFree.json?.tier}`);
    await openCenter(center, `${ACCOUNTS}/w/${team.slug}/plans`);
    await center.waitForSelector('[data-testid=plan-label]');
    await shot(center, '11-account-center-plans-ended');
    const page = c.pages.caxadia;
    await page.goto(`${CAXADIA}/w/${caxTeam.slug}/members`);
    await page.waitForSelector('#agent-name', { timeout: 30000 }).catch(() => undefined);
    await shot(page, '11-caxadia-team-after-expiry');
  });

  // 12–13: Ayrport ----------------------------------------------------------------------------------------------
  // Ayrport keeps no copy of workspaces or rights: it asks the entitlement API on every check and reads its
  // serving-loss feed (docs/api.md, "Entitlement API"). Dee is new, so these two need no other scenario.
  const dee = { email: `e2e-dee-${run}@example.com`, firstName: 'Dee', lastName: `Publisher${run}`, password: `e2e-password-${run}` };
  /** Dee's Ayrport token: the stored one, or a refreshed one when it ends within a minute. */
  async function ayrportToken(user) {
    const page = user.pages.ayrport;
    const token = await storedToken(page, apps.ayrport);
    if (token && claims(token).exp * 1000 - Date.now() > 60000) return token;
    return refreshToken(page, apps.ayrport);
  }
  const sp = async (user, method, apiPath, body) => http(method, `${AYRPORT}/api${apiPath}`, { token: await ayrportToken(user), body });
  /** Uploads a work, which makes its title, and publishes it to this audience: use the version, then the listing as it is after that. */
  async function publishAyrportWork(user, workspaceId, base, audience) {
    const posted = await fetch(`${AYRPORT}/api/workspaces/${workspaceId}/uploads`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${await ayrportToken(user)}`, 'Content-Type': 'application/vnd.ayrport.ayr+zip' },
      body: ayrFile(`${base} ${run}`),
    });
    let upload = await posted.json().catch(() => null);
    if (!posted.ok || !upload?.id) return { step: 'upload', response: { status: posted.status, text: JSON.stringify(upload) } };
    upload = await waitFor(async () => {
      const read = (await sp(user, 'GET', `/workspaces/${workspaceId}/uploads/${upload.id}`)).json;
      return read && !['Pending', 'Processing'].includes(read.status) ? read : null;
    }, 120000, 1000);
    if (upload?.status !== 'Ready') return { step: 'processing', response: { status: 0, text: JSON.stringify(upload) } };
    const route = `/workspaces/${workspaceId}/works/${upload.workId}`;
    const activated = await sp(user, 'PUT', `${route}/active-release`, { releaseId: upload.releaseId });
    if (activated.status !== 200) return { step: 'activate', response: activated };
    const current = await sp(user, 'GET', route);
    if (current.status !== 200 || !current.json?.stateToken || current.json.isPublished ||
        !upload.releaseId || current.json.activeReleaseId !== upload.releaseId) {
      return { step: 'validated listing', response: current };
    }
    const updated = await sp(user, 'PUT', route, { stateToken: current.json.stateToken, audience });
    if (updated.status !== 200 || updated.json?.audience !== audience ||
        updated.json.activeReleaseId !== upload.releaseId || updated.json.isPublished) {
      return { step: 'audience', response: updated };
    }
    const published = await sp(user, 'PUT', route + '/publication', { published: true, stateToken: updated.json.stateToken });
    if (published.status !== 200) return { step: 'publish', response: published };
    return { work: published.json, upload };
  }
  const studioLimits = ['games', 'published_games', 'retained_bytes_mb', 'upload_bytes_mb', 'monthly_delivery_mb'];
  const hasStudioLimits = (state, tier) => studioLimits.every((key) => state.limits?.[key] === limitsFor('ayrport', tier)[key]);
  async function checkStudioLimits(user, id, expected) {
    const usage = await sp(user, 'GET', `/workspaces/${id}/usage`);
    check('Studio usage agrees with Accounts for the same workspace', usage.status === 200 &&
      studioLimits.every((key) => usage.json?.limits?.[key] === expected.limits[key]), problem(usage));
  }
  /** Free's right to publish has no end. */
  const servesOnFree = (state) => state?.canServe === true && state.permanent === true && state.grantSource === 'free' &&
    state.validUntil === null && hasStudioLimits(state, 'free');
  const isPublishedInDb = (workId) => ayrportSql(`select "IsPublished" from "Works" where "Id" = '${workId}'`);

  // Dee registers from Ayrport's sign-in page (Keycloak's form, verified through Mailpit) and comes back signed
  // in. Ayrport lists her Personal workspace from the control plane once the account is provisioned: Owner,
  // `canPublish` on Free, never paid. The entitlement API as `ayrport-service` agrees (`workspaces`, `availability`
  // with Free's limits and no end, `resolve` as owner); an unknown workspace is 404 `workspace-not-found` and
  // `canServe: false` with `limits: {}`; no token is 401, `caxadia-service` 403, another product 403
  // `product-mismatch`, none 400 `product-required`. Pro · Ayrport (Checkout and webhooks as in 5): right away, with
  // the same token and no claim, `availability` serves through the period end with Pro's limits. She uploads a
  // small .ayr file, which Ayrport's processor checks and makes a title of, uses that version, publishes it for invited
  // players with the current listing token and exact build, launches it on its own origin, and plays it on the page that a
  // receipt links to. Signed-out requests return 404
  await scenario('12. Ayrport: a new account, its publishing right asked live, Pro · Ayrport, a game published', async () => {
    const d = await newUser(dee);
    state.sp = { user: d };
    const page = d.pages.ayrport;
    // Dee registers from Ayrport's sign-in page and lands back in Ayrport.
    await page.goto(`${AYRPORT}/signin`);
    await page.click('[data-testid=sign-in]');
    await register(page, dee);
    await verifyAndSetPassword(page, dee);
    await page.waitForURL((url) => url.pathname === '/welcome' || url.toString().startsWith(`${AYRPORT}/`) &&
      !url.pathname.startsWith('/auth/') && !url.pathname.startsWith('/signin'), { timeout: 45000 });
    await openWithHandle(page, apps.ayrport);
    const sub = claims(await ayrportToken(d)).sub;
    check('Dee registers from Ayrport\'s sign-in and comes back signed in (aud ayrport)', !!sub &&
      [].concat(claims(await ayrportToken(d)).aud).includes('ayrport'), page.url());

    // Ayrport asks the control plane for her workspaces: none until the account is provisioned, then her Personal.
    const listed = await waitFor(async () => {
      const list = await sp(d, 'GET', '/workspaces');
      return list.status === 200 && list.json?.length ? list.json : null;
    }, 60000, 2000);
    const personal = listed?.[0];
    check('Ayrport lists her Personal workspace from the control plane: Owner, publishing on Free', listed?.length === 1 &&
      personal.kind === 'Personal' && personal.role === 'Owner' && personal.canPublish === true && personal.paidThrough === null &&
      personal.id.startsWith('ws_'), JSON.stringify(listed));
    state.sp.personal = personal;
    await shot(page, '12-ayrport-free');

    // The entitlement API itself, as Ayrport calls it.
    const workspaces = await entitlementApi('POST', '/workspaces', { product: 'ayrport', accountSub: sub });
    check('Entitlement API workspaces: the same Personal workspace, owner, canPublish, never paid', workspaces.status === 200 &&
      workspaces.json?.length === 1 && workspaces.json[0].workspaceId === personal.id && workspaces.json[0].kind === 'personal' &&
      workspaces.json[0].role === 'owner' && workspaces.json[0].canPublish === true && workspaces.json[0].paidThrough === null,
      problem(workspaces));
    const free = await availability(personal.id);
    check('Availability on Free: canServe with Free limits, no paidThrough or validUntil', servesOnFree(free) &&
      free.paidThrough === null, JSON.stringify(free));
    const resolved = await entitlementApi('POST', '/resolve', { product: 'ayrport', workspaceId: personal.id, accountSub: sub, capability: 'publish_games' });
    check('Resolve: Dee is the Personal workspace\'s owner', resolved.status === 200 && resolved.json?.workspaceId === personal.id &&
      resolved.json?.role === 'owner', problem(resolved));
    const unknownId = `ws_e2e_unknown_${run}`;
    const stranger = await entitlementApi('POST', '/resolve', { product: 'ayrport', workspaceId: unknownId, accountSub: sub, capability: 'publish_games' });
    const unknown = await availability(unknownId);
    check('An unknown workspace: resolve is 404 workspace-not-found, availability canServe false with limits {}',
      stranger.status === 404 && stranger.json?.code === 'workspace-not-found' && unknown?.canServe === false &&
        unknown.paidThrough === null && unknown.validUntil === null && Object.keys(unknown.limits ?? { x: 1 }).length === 0,
      `${problem(stranger)} | ${JSON.stringify(unknown)}`);
    const anonymous = await entitlementApi('POST', '/availability', { product: 'ayrport', workspaceIds: [personal.id] }, null);
    const caxadiaClient = await entitlementApi('POST', '/availability', { product: 'ayrport', workspaceIds: [personal.id] },
      ['caxadia-service', 'stackCaxadiaServiceSecret']);
    const otherProduct = await entitlementApi('POST', '/availability', { product: 'arxtic', workspaceIds: [personal.id] });
    const noProduct = await entitlementApi('POST', '/availability', { workspaceIds: [personal.id] });
    check('Without a token 401; caxadia-service asking for Ayrport and Ayrport asking for Arxtic 403 product-mismatch; no product 400 product-required',
      anonymous.status === 401 && caxadiaClient.status === 403 && caxadiaClient.json?.code === 'product-mismatch' && otherProduct.status === 403 && otherProduct.json?.code === 'product-mismatch' &&
        noProduct.status === 400 && noProduct.json?.code === 'product-required',
      [anonymous.status, `${caxadiaClient.status} ${caxadiaClient.json?.code}`, `${otherProduct.status} ${otherProduct.json?.code}`, `${noProduct.status} ${noProduct.json?.code}`].join(', '));

    // Pro · Ayrport, through Checkout and Stripe's signed webhooks.
    const bought = await buy(d, { product: 'ayrport', tier: 'pro', workspaceId: personal.id });
    check('Checkout: Pro · Ayrport · Monthly for $20 on the Personal workspace; the webhooks are applied', bought.title.includes('Pro · Ayrport · Monthly') &&
      bought.total.includes('$20') && bought.session?.client_reference_id === personal.id &&
      bought.session.lineItems[0]?.price === 'price_e2e_ayrport_pro_monthly' && bought.outcomes.join() === 'applied,applied,applied' &&
      bought.label === 'Pro · Ayrport · Monthly', `${bought.title}; ${bought.total}; ${bought.outcomes.join(', ')}; ${bought.label}`);
    state.sp.subscriptionId = bought.paid.subscription.id;
    const periodEnd = (await http('GET', `${ACCOUNTS}/api/workspaces/${personal.id}/billing`, { token: await accountToken(d) })).json?.subscription?.currentPeriodEnd;

    // No token refresh and no claim: Ayrport's next request asks again.
    const pro = await availability(personal.id);
    check('Availability right after the webhooks: canServe, paid through the period end, Pro\'s limits', pro?.canServe === true &&
      Date.parse(pro.paidThrough) === Date.parse(periodEnd) && Date.parse(pro.validUntil) === Date.parse(periodEnd) &&
      hasStudioLimits(pro, 'pro'),
      `${JSON.stringify(pro)}; period end ${periodEnd}`);
    const now = (await sp(d, 'GET', '/workspaces')).json?.[0];
    check('Ayrport sees it on its next request, with the same token: paid through the period end',
      now?.canPublish === true && Date.parse(now.paidThrough) === Date.parse(periodEnd), JSON.stringify(now));

    await checkStudioLimits(d, personal.id, pro);
    const published = await publishAyrportWork(d, personal.id, 'pro-game', 'People');
    check('Dee publishes a Personal game for invited players with the checked version active',
      published.work?.isPublished === true && published.work.audience === 'People' && published.work.activeReleaseId === published.upload.releaseId,
      published.work ? JSON.stringify({ isPublished: published.work.isPublished, audience: published.work.audience }) :
        `${published.step}: ${problem(published.response)}`);
    state.sp.personalWork = published.work;
    const launch = await sp(d, 'POST', `/works/${published.work?.id}/launch`, {});
    check('She launches it, on an origin of its own under games.ayrport.localhost', launch.status === 200 &&
      /^http:\/\/g-l[0-9a-f]+\.games\.ayrport\.localhost:\d+\//.test(launch.json?.address ?? ''), problem(launch));
    const outsider = await http('GET', `${AYRPORT}/api/works/${published.work?.id}`);
    check('Signed out, the invitation-only game returns 404', outsider.status === 404, `${outsider.status}`);
    await page.goto(`${AYRPORT}/artifacts/${published.work?.id}`);
    await page.getByRole('link', { name: 'Play', exact: true }).click({ timeout: 15000 }).catch(() => undefined);
    // The frame's src names no address: Ayrport leads it on from a page of its own.
    const frame = await waitFor(async () => page.frames().find((f) => new URL(f.url(), AYRPORT).hostname.endsWith('.games.ayrport.localhost')), 30000);
    const heading = frame?.getByRole('heading', { name: `pro-game ${run}` });
    check('The address of a receipt opens its page, and it plays there', !!frame && await heading.waitFor({ timeout: 30000 }).then(() => true, () => false), page.url());
    await shot(page, '12-ayrport-work');
    await page.goto(`${AYRPORT}/w/${personal.slug}`);
    await page.waitForLoadState('networkidle').catch(() => undefined);
    await shot(page, '12-ayrport-pro');
  });

  // Dee creates a team in the account center. Ayrport lists it at once and grants publishing on Free.
  // She upgrades to Team · Ayrport and publishes a game there. She cancels Pro (to its period end;
  // stripe-state moves it 30 s ahead and `customer.subscription.updated` follows: `validUntil` is the new end). Deleting
  // the team is 409 `subscription-active` until its plan is set to cancel; then it is deleted, and at once the feed has
  // one `serving_lost` for it, `availability` answers it as deleted (no `paidThrough`, `limits: {}`), Ayrport no longer
  // lists it or launches its game, and its feed consumer unpublishes that game (checked in Ayrport's database). The Pro
  // game launches until the period end; after it the workspace is back on Free's right, the feed has one `serving_lost`
  // effective exactly at the period end (after the team's), and Ayrport unpublishes the game: it no longer launches
  // until she publishes it again. Reading the feed again adds nothing
  await scenario('13. Ayrport: serving losses: a cancelled plan at its period end, a deleted team', async () => {
    if (!state.sp?.personalWork) throw new Error('scenario 12 didn\'t finish');
    const { user: d, personal, personalWork, subscriptionId } = state.sp;
    const { cursor: start } = await servingLosses(0);

    // A team with Team · Ayrport and a game of its own.
    const teamName = `Ayrport Team ${run}`;
    const created = await http('POST', `${ACCOUNTS}/api/workspaces`, { token: await accountToken(d), body: { name: teamName } });
    const team = created.json;
    check('Dee creates a team in the account center', created.status === 201 && team?.kind === 'team', problem(created));
    const seen = (await sp(d, 'GET', '/workspaces')).json?.find?.((w) => w.id === team.id);
    check('Ayrport lists it on its next request: Owner, publishing on Free', seen?.kind === 'Team' && seen.role === 'Owner' &&
      seen.canPublish === true && seen.name === teamName && servesOnFree(await availability(team.id)), JSON.stringify(seen));
    const teamPlan = await buy(d, { product: 'ayrport', tier: 'team', workspaceId: team.id });
    check('Team · Ayrport for the team', teamPlan.outcomes.join() === 'applied,applied,applied' && teamPlan.label.startsWith('Team · Ayrport'),
      `${teamPlan.outcomes.join(', ')}; ${teamPlan.label}`);
    const teamAvailability = await availability(team.id);
    check('The team can serve, with Team\'s limits', teamAvailability?.canServe === true &&
      hasStudioLimits(teamAvailability, 'team'),
      JSON.stringify(teamAvailability));
    await checkStudioLimits(d, team.id, teamAvailability);
    const teamWork = await publishAyrportWork(d, team.id, 'team-game', 'Team');
    check('Dee publishes a game for team members', teamWork.work?.isPublished === true && teamWork.work.audience === 'Team',
      teamWork.work ? '' : `${teamWork.step}: ${problem(teamWork.response)}`);

    // Pro is cancelled to its period end, and the period end comes (stripe-state moves it 30 s ahead, as a test
    // clock would, and Stripe sends the update).
    const cancelled = await http('POST', `${ACCOUNTS}/api/workspaces/${personal.id}/billing/cancel`, { token: await accountToken(d) });
    const cancelling = await availability(personal.id);
    check('Pro cancelled in the account center: still serving until the period end', [200, 204].includes(cancelled.status) &&
      cancelling?.canServe === true && cancelling.validUntil === cancelling.paidThrough, `${cancelled.status}; ${JSON.stringify(cancelling)}`);
    const end = Math.floor(Date.now() / 1000) + 30;
    const moved = await http('POST', `${STRIPE}/_e2e/subscriptions/${subscriptionId}/period-end`, { body: { at: end } });
    const updated = await deliver(stripeEvent('customer.subscription.updated', moved.json));
    const soon = await availability(personal.id);
    check('customer.subscription.updated is applied; validUntil is the new period end', updated.json?.outcome === 'applied' &&
      soon?.canServe === true && Date.parse(soon.validUntil) === end * 1000, `${updated.json?.outcome}; ${JSON.stringify(soon)}`);

    // Meanwhile the team is deleted: its plan must be set to cancel first.
    const blocked = await http('DELETE', `${ACCOUNTS}/api/workspaces/${team.id}`, { token: await accountToken(d) });
    check('Deleting the team with a live subscription is 409 subscription-active', blocked.status === 409 &&
      blocked.json?.code === 'subscription-active', problem(blocked));
    await http('POST', `${ACCOUNTS}/api/workspaces/${team.id}/billing/cancel`, { token: await accountToken(d) });
    const deletedAt = Date.now();
    const deleted = await http('DELETE', `${ACCOUNTS}/api/workspaces/${team.id}`, { token: await accountToken(d) });
    check('With its plan set to cancel, the team is deleted', deleted.status === 204, problem(deleted));
    const teamLoss = (await servingLosses(start)).events.filter((e) => e.workspaceId === team.id);
    check('The feed has one serving_lost event for the deleted team, at once', teamLoss.length === 1 && teamLoss[0].product === 'ayrport' &&
      teamLoss[0].kind === 'serving_lost' && Math.abs(Date.parse(teamLoss[0].effectiveAt) - deletedAt) < 10000, JSON.stringify(teamLoss));
    const gone = await availability(team.id);
    check('Availability answers the team as deleted: canServe false, no paidThrough, limits {}', gone?.canServe === false &&
      gone.workspaceState === 'deleted' && gone.paidThrough === null && gone.validUntil === null && Object.keys(gone.limits ?? { x: 1 }).length === 0, JSON.stringify(gone));
    const list = (await sp(d, 'GET', '/workspaces')).json;
    const launchTeam = await sp(d, 'POST', `/works/${teamWork.work?.id}/launch`, {});
    check('Ayrport no longer lists the team, and its game doesn\'t launch (404)', Array.isArray(list) && !list.some((w) => w.id === team.id) &&
      launchTeam.status === 404, `${JSON.stringify(list?.map?.((w) => w.slug))}; ${launchTeam.status}`);
    const teamUnpublished = await waitFor(async () => (isPublishedInDb(teamWork.work?.id) === 'f' ? true : null), 30000, 2000);
    const dbAnswer = isPublishedInDb(teamWork.work?.id);
    check('Ayrport\'s feed consumer unpublishes the deleted team\'s game', teamUnpublished === true || dbAnswer === null,
      dbAnswer === null ? 'not checked: no docker' : `IsPublished ${dbAnswer}`);

    // The period end passes: serving stops at that instant, and the loss is in the feed at the period end.
    const before = await sp(d, 'POST', `/works/${personalWork.id}/launch`, {});
    check('Before the period end the Pro game still launches', before.status === 200, problem(before));
    await sleep(Math.max(0, end * 1000 - Date.now()) + 2000);
    const lapsed = await availability(personal.id);
    check('After the period end the workspace is on Free\'s right again', servesOnFree(lapsed), JSON.stringify(lapsed));
    const personalLoss = await waitFor(async () => {
      const found = (await servingLosses(start)).events.filter((e) => e.workspaceId === personal.id);
      return found.length ? found : null;
    }, 30000, 2000);
    check('The feed has one serving_lost event for the Personal workspace, effective at the period end', personalLoss?.length === 1 &&
      Date.parse(personalLoss[0].effectiveAt) === end * 1000 && personalLoss[0].id > teamLoss[0]?.id, JSON.stringify(personalLoss));
    const offline = await waitFor(async () => {
      const work = (await sp(d, 'GET', `/workspaces/${personal.id}/works/${personalWork.id}`)).json;
      return work?.isPublished === false ? work : null;
    }, 30000, 2000);
    const launchLapsed = await sp(d, 'POST', `/works/${personalWork.id}/launch`, {});
    check('Ayrport\'s feed consumer unpublishes the game (the studio shows it unpublished), and it doesn\'t launch',
      offline?.isPublished === false && launchLapsed.status === 404, `${offline?.isPublished}; ${launchLapsed.status}`);
    const again = (await servingLosses(start)).events.filter((e) => [personal.id, team.id].includes(e.workspaceId));
    check('Reading the feed again adds nothing: one event each', again.length === 2, JSON.stringify(again.map((e) => e.id)));
    await d.pages.ayrport.goto(`${AYRPORT}/w/${personal.slug}`);
    await d.pages.ayrport.waitForLoadState('networkidle').catch(() => undefined);
    await shot(d.pages.ayrport, '13-ayrport-lapsed');
  });

  // 14: Account deletion -----------------------------------------------------------------------------------------
  // Eve deletes her account in the account center (saas-design.md 12.16; docs/api.md, "Account-deletion feed"). Every
  // product reads the control plane's feed, refuses her old tokens with 403 account-deleted and erases her Personal
  // workspace's content; a team she leaves keeps what she made there. Eve and Fay are new, so this needs no other
  // scenario. The products read the feed once a minute (Ayrport every 10 s, then waits 30 s before erasing).
  const eve = { email: `e2e-eve-${run}@example.com`, firstName: 'Eve', lastName: `Leaving${run}`, password: `e2e-password-${run}` };
  const fay = { email: `e2e-fay-${run}@example.com`, firstName: 'Fay', lastName: `Staying${run}`, password: `e2e-password-${run}` };
  /** Registers `user` from the account center (Jagveer theme) and waits for their Personal workspace there. */
  async function registerInAccountCenter(user, since = 0) {
    const page = user.pages.accounts;
    await page.goto(`${ACCOUNTS}/`);
    await register(page, user);
    await verifyAndSetPassword(page, user, since);
    await page.waitForURL(`${ACCOUNTS}/**`, { timeout: 45000 });
    await chooseHandle(page);
    await page.waitForSelector('[data-testid=workspace-name]', { timeout: 60000 });
    return claims(await storedToken(page, apps.accounts)).sub;
  }
  /** A problem's code, whichever field the app puts it in (`type` in RFC 9457 problems, `code` in the others). */
  const problemCode = (response) => response.json?.code ?? response.json?.type ?? null;

  /** Fresh access tokens of every product's page, by client ID (they last five minutes). */
  async function freshTokens(user) {
    const tokens = {};
    for (const app of products) tokens[app.client] = await refreshToken(user.pages[app.client], app);
    return tokens;
  }

  /**
   * Signs `user` in to every product with their Keycloak session and makes something named `marker` in `workspace`
   * where a Free workspace can hold something. Returns Chaox's simulation ID, whose routes don't name the workspace.
   */
  async function makeSomething(user, workspace, marker) {
    const post = (app, apiPath, body) => appApi(user.pages[app.client], app, 'POST', apiPath, body);
    const inWorkspace = `/workspaces/${workspace.slug}`;
    for (const app of products) {
      await signInToApp(user.pages[app.client], app);
      if (app !== apps.ayrport) {
        await waitForClaim(user.pages[app.client], app, (list) => list.some((w) => w.id === workspace.id), 60000);
      }
    }
    const project = await post(apps.arxtic, `${inWorkspace}/projects`, { name: marker, description: 'Goes with the workspace' });
    const document = await post(apps.arxtic, `${inWorkspace}/documents`,
      { projectId: project.json?.id, title: `${marker} notes`, content: { markdown: `# ${marker} notes\n\nGoes with the workspace.` } });
    check('Arxtic: a project and a document', project.status === 200 && document.status === 201, `${problem(project)} | ${problem(document)}`);
    const view = await post(apps.biostox, `${inWorkspace}/views`, { name: marker, query: {} });
    check('Biostox: a saved view', view.status === 201 && view.json?.name === marker, problem(view));
    const simulation = await post(apps.chaox, `${inWorkspace}/simulations`, {
      name: marker,
      sourceCode: ['import chaox as cx', '', 'def setup(sim):', '    sim.counter = 0', '', 'def step(sim, dt):',
        '    sim.counter += 1'].join('\n'),
      isPublic: false,
    });
    check('Chaox: a simulation', [200, 201].includes(simulation.status) && !!simulation.json?.id, problem(simulation));
    const product = await post(apps.xygnal, `${inWorkspace}/products`,
      { name: marker, audience: 'End-to-end tests', problem: 'Nothing to test with', goal: 'Go with the workspace' });
    check('Xygnal: a product', product.status === 200 && product.json?.name === marker, problem(product));
    const listed = await waitFor(async () => {
      const list = await appApi(user.pages.ayrport, apps.ayrport, 'GET', '/workspaces');
      return list.json?.some?.((w) => w.id === workspace.id) ? true : null;
    }, 60000, 2000);
    check('Ayrport lists the workspace from the control plane', listed === true);
    return simulation.json?.id;
  }

  /** `text` as an SQL literal. */
  const sql = (text) => `'${text.replace(/'/g, "''")}'`;
  /**
   * Waits until each product's database answers as wanted: `databases` are [name, database, [[what, query, answer]]].
   * The products erase in their own rounds, of up to five minutes.
   */
  async function checkDatabases(what, since, databases) {
    const outcomes = await Promise.all(databases.map(async ([name, database, rows]) => {
      if (appSql(database, 'select 1') === null) return { name, checked: false };
      let answers = [];
      const done = await waitFor(async () => {
        answers = rows.map(([label, query, want]) => ({ label, want, got: appSql(database, query) }));
        return answers.every((a) => a.got === a.want) ? true : null;
      }, 420000, 5000);
      return { name, checked: true, done: done === true, answers, seconds: ((Date.now() - since) / 1000).toFixed(0) };
    }));
    for (const { name, checked, done, answers, seconds } of outcomes) {
      if (!checked) check(`${name} ${what} (not checked: no docker)`, true);
      else check(`${name} ${what}: ${answers.map((a) => `${a.label} ${a.got}`).join(', ')}`, done,
        done ? `within ${seconds} s` : answers.map((a) => `${a.label}: ${a.got} (want ${a.want})`).join('; '));
    }
  }

  // Eve and Fay register from the account center. Eve creates two teams, invites Fay to one (she accepts from the
  // email), and makes something in her Personal workspace in every product: an Arxtic project and document, a Biostox
  // saved view, a Chaox simulation and a Caxadia post (Ayrport lists the workspace), plus an Arxtic project in the
  // shared team. On her account page she is blocked as the shared team's only Owner (`sole-owner`, Delete account
  // disabled); once Fay is an Owner too, the preview deletes her Personal workspace and the solo team and leaves the
  // shared team. She deletes the account with her email typed in and lands on "Your account was deleted". Her
  // account-center token is 403 `account-deleted`; the feed has her subject; the workspace service API answers the
  // Personal workspace and the solo team `deleted: true`, the shared team with Fay alone, and her account as not
  // found; her Keycloak user is gone. Each product then refuses her earlier token (403 `account-deleted`), and its
  // database has her tombstone erased, no user, none of her Personal workspace's content, and the team project she
  // made kept: Fay still sees it in Arxtic. The same email then registers a new account (a new subject and Personal
  // workspace) that Arxtic takes
  await scenario('14. Account deletion: blocked while she is a team\'s only Owner, then erased in every product; the team keeps its content', async () => {
    const e = await newUser(eve);
    const f = await newUser(fay);
    const eveSub = await registerInAccountCenter(e);
    await registerInAccountCenter(f);
    const center = e.pages.accounts;
    const me = (await http('GET', `${ACCOUNTS}/api/me`, { token: await accountToken(e) })).json;
    const personal = me?.workspaces?.find((w) => w.kind === 'personal');
    check('Eve and Fay register from the account center; Eve has her Personal workspace', !!eveSub && !!personal?.id, personal?.id);

    // Her teams: one she shares with Fay, one only she is in.
    const sharedName = `Eve Shared ${run}`;
    const soloName = `Eve Solo ${run}`;
    const shared = (await http('POST', `${ACCOUNTS}/api/workspaces`, { token: await accountToken(e), body: { name: sharedName } })).json;
    const solo = (await http('POST', `${ACCOUNTS}/api/workspaces`, { token: await accountToken(e), body: { name: soloName } })).json;
    const invited = await http('POST', `${ACCOUNTS}/api/workspaces/${shared?.id}/invitations`, { token: await accountToken(e), body: { email: fay.email, role: 'member' } });
    const invitation = await waitFor(async () => (await http('GET',
      `${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${fay.email}" subject:"Join ${sharedName}"`)}`)).json?.messages?.[0]);
    const invitationToken = (await http('GET', `${MAILPIT}/api/v1/message/${invitation?.ID}`)).json?.Text
      ?.match(new RegExp(`${ACCOUNTS}/invitations/accept\\?token=(\\S+)`))?.[1];
    const accepted = await http('POST', `${ACCOUNTS}/api/invitations/accept`, { token: await accountToken(f), body: { token: invitationToken } });
    check('Eve creates two teams and invites Fay to one; Fay accepts', shared?.kind === 'team' && solo?.kind === 'team' &&
      [200, 201].includes(invited.status) && [200, 201, 204].includes(accepted.status),
      `${shared?.slug} ${solo?.slug}; invite ${invited.status}; accept ${problem(accepted)}`);

    // Eve signs in to every product (the Keycloak session from her registration) and makes something in each, plus an
    // Arxtic project in the shared team and a Caxadia post.
    const marker = `Eve ${run}`;
    await makeSomething(e, personal, marker);
    const { arxtic, caxadia } = e.pages;
    const arxticClaim = await waitForClaim(arxtic, apps.arxtic, (list) => [personal.id, shared.id, solo.id]
      .every((id) => list.some((w) => w.id === id)), 60000);
    check('Arxtic: her token has the Personal workspace and both teams', [personal.id, shared.id, solo.id]
      .every((id) => arxticClaim?.workspaces?.some((w) => w.id === id)), JSON.stringify(arxticClaim?.workspaces?.map((w) => w.slug)));
    const teamProject = await appApi(arxtic, apps.arxtic, 'POST', `/workspaces/${shared.slug}/projects`,
      { name: `${marker} for the team`, description: 'Stays with the team' });
    const caxMe = await appApi(caxadia, apps.caxadia, 'GET', '/me');
    const post = await appApi(caxadia, apps.caxadia, 'POST', '/posts', { authorId: caxMe.json?.profile?.id, body: `${marker} says goodbye` });
    check('Arxtic has a project of hers in the shared team, and Caxadia a post', teamProject.status === 200 && post.status === 201,
      `${problem(teamProject)} | ${problem(post)}`);

    // The account center: as the shared team's only Owner, she can't delete her account yet.
    await openCenter(center, `${ACCOUNTS}/account`);
    await center.waitForSelector('[data-testid=deletion-blockers]', { timeout: 30000 });
    const blockers = await center.locator('[data-testid=deletion-blockers] [data-blocker]').evaluateAll((items) =>
      items.map((item) => `${item.getAttribute('data-blocker')}: ${item.textContent.trim()}`));
    const disabled = await center.locator('[data-testid=delete-account]').isDisabled();
    check('The account page: blocked as the only Owner of a team with other people; Delete account is disabled',
      blockers.length === 1 && blockers[0].startsWith('sole-owner') && blockers[0].includes(sharedName) && disabled, blockers.join(' | '));
    await shot(center, '14-account-blocked');

    // She makes Fay an Owner too: now the shared team is left, and her Personal workspace and solo team go.
    const members = (await http('GET', `${ACCOUNTS}/api/workspaces/${shared.id}/members`, { token: await accountToken(e) })).json;
    const fayMember = members?.find?.((m) => m.email === fay.email);
    const promoted = await http('PATCH', `${ACCOUNTS}/api/workspaces/${shared.id}/members/${fayMember?.accountId}`,
      { token: await accountToken(e), body: { role: 'owner' } });
    check('Eve makes Fay an Owner of the shared team', promoted.status === 200, problem(promoted));
    const preview = await http('GET', `${ACCOUNTS}/api/account/deletion`, { token: await accountToken(e) });
    check('The preview: her Personal workspace and the solo team are deleted, the shared team is left; she may delete',
      preview.json?.canDelete === true && preview.json.blockers?.length === 0 && preview.json.confirmation === eve.email &&
        JSON.stringify(preview.json.deleted?.map((w) => w.id).sort()) === JSON.stringify([personal.id, solo.id].sort()) &&
        preview.json.left?.length === 1 && preview.json.left[0].id === shared.id && preview.json.left[0].role === 'owner',
      problem(preview));
    await openCenter(center, `${ACCOUNTS}/account`);
    await center.waitForSelector('[data-testid=deleted-workspaces] li', { timeout: 30000 });
    const deletedList = (await center.locator('[data-testid=deleted-workspaces]').innerText()).replace(/\s+/g, ' ');
    const leftList = (await center.locator('[data-testid=left-workspaces]').innerText()).replace(/\s+/g, ' ');
    check('The page lists what goes and the team she leaves', deletedList.includes('Your Personal workspace') && deletedList.includes(soloName) &&
      leftList.includes(sharedName), `${deletedList} | ${leftList}`);
    await shot(center, '14-account-preview');

    // Every product's token, fresh (they last five minutes), to see each one refused once the product has caught up.
    const old = await freshTokens(e);
    const centerToken = await accountToken(e);
    // Leave the apps, so nothing in them keeps calling with a session that is about to go.
    for (const app of products) await e.pages[app.client].goto('about:blank');

    // Delete account: a sign-in within 15 minutes (she has one; if not, sign in again), and her email typed in.
    await center.click('[data-testid=delete-account]');
    await center.waitForSelector('#delete-confirm, [data-testid=sign-in-again]', { timeout: 15000 });
    if (await center.locator('[data-testid=sign-in-again]').count()) {
      await center.click('[data-testid=sign-in-again]');
      await center.waitForSelector('#password', { timeout: 30000 });
      if (await center.locator('#username:not([type=hidden])').count()) await center.fill('#username', eve.email);
      await center.fill('#password', eve.password);
      await center.click('#kc-login');
      await center.waitForSelector('#delete-confirm', { timeout: 45000 });
    }
    await center.fill('#delete-confirm', eve.email);
    const deletedAt = Date.now();
    await center.click('[data-testid=confirm-delete-account]');
    await center.waitForURL(`${ACCOUNTS}/account-deleted`, { timeout: 30000 });
    await center.waitForSelector('[data-testid=account-deleted]');
    check('Eve deletes her account: signed out, on "Your account was deleted"', true, center.url());
    await shot(center, '14-account-deleted');

    // The control plane: a tombstone, the feed, the workspaces.
    const meAfter = await http('GET', `${ACCOUNTS}/api/me`, { token: centerToken });
    check('Her account-center token is refused: 403 account-deleted', meAfter.status === 403 && problemCode(meAfter) === 'account-deleted', problem(meAfter));
    const feedClient = await clientToken(`${ISSUER}/protocol/openid-connect/token`, 'arxtic-service', 'stackArxticServiceSecret');
    let event = null;
    for (let after = 0; ;) {
      const page = await http('GET', `${ACCOUNTS_API}/v1/account-deletions?after=${after}&limit=100`, { token: feedClient });
      if (page.status !== 200) throw new Error(`the account-deletion feed answered ${problem(page)}`);
      event = page.json.events.find((x) => x.sub === eveSub) ?? event;
      if (page.json.events.length < 100) break;
      after = page.json.nextCursor;
    }
    check('The account-deletion feed has her subject, once deleted', event?.kind === 'account_deleted' &&
      Math.abs(Date.parse(event.deletedAt) - deletedAt) < 15000, JSON.stringify(event));
    const states = Object.fromEntries(await Promise.all([['personal', personal.id], ['solo', solo.id], ['shared', shared.id]]
      .map(async ([key, id]) => [key, (await serviceApi('GET', `/workspaces/${id}?product=caxadia`)).json])));
    const account = await serviceApi('GET', `/accounts/${encodeURIComponent(eveSub)}/workspaces?product=caxadia`);
    check('The workspace service API: Personal and solo team deleted, the shared team kept with Fay alone; her account is not found',
      states.personal?.deleted === true && states.solo?.deleted === true && states.shared?.deleted === false &&
        states.shared.members?.count === 1 && account.status === 404,
      `${states.personal?.deleted} ${states.solo?.deleted} ${states.shared?.deleted} ${states.shared?.members?.count}; ${account.status}`);
    const fayTeams = (await http('GET', `${ACCOUNTS}/api/me`, { token: await accountToken(f) })).json?.workspaces;
    check('Fay still has the shared team, as its Owner', fayTeams?.some?.((w) => w.id === shared.id && w.role === 'owner'), JSON.stringify(fayTeams?.map?.((w) => w.name)));
    const admin = await clientToken(`${KC}/realms/master/protocol/openid-connect/token`, 'bootstrap-admin', 'stackBootstrapAdminSecret');
    const keycloakGone = await waitFor(async () => {
      const users = await http('GET', `${KC}/admin/realms/jagveer/users?email=${encodeURIComponent(eve.email)}&exact=true`, { token: admin });
      return users.status === 200 && users.json.length === 0 ? true : null;
    }, 60000, 2000);
    check('Her Keycloak user is deleted (the control plane\'s outbox)', keycloakGone === true);

    // Every product refuses her old token once it has read the feed, and erases her.
    const refused = await Promise.all(products.map(async (app) => {
      let last = null;
      const ok = await waitFor(async () => {
        last = await http('GET', `${app.url}/api/workspaces`, { token: old[app.client] });
        return last.status === 403 && problemCode(last) === 'account-deleted' ? true : null;
      }, app === apps.xygnal ? 420000 : 150000, 3000);
      return [app.name, ok === true, `${((Date.now() - deletedAt) / 1000).toFixed(0)} s`, last];
    }));
    for (const [name, ok, seconds, last] of refused) {
      check(`${name} refuses her token (issued before the deletion): 403 account-deleted`, ok, ok ? `within ${seconds}` : problem(last));
    }

    // What each product kept about her (its database).
    const herTombstone = ['her tombstone', `select count(*) from "DeletedAccounts" where ${column('DeletedAccounts', 'Subject', 'Sub')} = ${sql(eveSub)}
      and ${column('DeletedAccounts', 'ErasedAt', 'ErasedAtUtc')} is not null`, '1'];
    const herUser = (table) => ['her user', `select count(*) from "${table}" where "Sub" = ${sql(eveSub)}`, '0'];
    await checkDatabases('erased her', deletedAt, [
      ['Arxtic', 'arxtic', [
        herTombstone,
        herUser('Users'),
        ['her Personal project', `select count(*) from "Projects" where "Name" = ${sql(marker)}`, '0'],
        ['her Personal document', `select count(*) from documents where title = ${sql(`${marker} notes`)}`, '0'],
        ['the team project she made (kept)', `select count(*) from "Projects" where "Name" = ${sql(`${marker} for the team`)}`, '1'],
      ]],
      ['Biostox', 'biostox', [
        herTombstone,
        herUser('Users'),
        ['her saved view', `select count(*) from "SavedViews" where "Name" = ${sql(marker)}`, '0'],
      ]],
      ['Chaox', 'chaox', [
        herTombstone,
        herUser('Users'),
        ['her simulation', `select count(*) from "Simulations" where "Name" = ${sql(marker)}`, '0'],
      ]],
      ['Caxadia', 'caxadia', [
        herTombstone,
        ['her post', `select count(*) from "Posts" where "Body" = ${sql(`${marker} says goodbye`)}`, '0'],
      ]],
      ['Ayrport', 'ayrport', [herTombstone]],
      ['Xygnal', 'xygnal', [
        herUser('Accounts'),
        ['her product', `select count(*) from "Products" where "Name" = ${sql(marker)}`, '0'],
      ]],
    ]);

    // Fay still sees the project Eve made in the shared team.
    const fayArxtic = f.pages.arxtic;
    await signInToApp(fayArxtic, apps.arxtic);
    await waitForClaim(fayArxtic, apps.arxtic, (list) => list.some((w) => w.id === shared.id && w.role === 'owner'), 60000);
    const teamProjects = await appApi(fayArxtic, apps.arxtic, 'GET', `/workspaces/${shared.slug}/projects`);
    check('Fay, now the shared team\'s Owner, still has the project Eve made there in Arxtic', teamProjects.status === 200 &&
      JSON.stringify(teamProjects.json).includes(`${marker} for the team`), problem(teamProjects));

    // The same email makes a new account: a new subject and a new Personal workspace, welcome in every product.
    const again = await newUser(eve);
    const since = Date.now();
    const newSub = await registerInAccountCenter(again, since);
    const newPersonal = (await http('GET', `${ACCOUNTS}/api/me`, { token: await accountToken(again) })).json?.workspaces?.find((w) => w.kind === 'personal');
    check('Eve registers again with the same email: a new account and a new Personal workspace', !!newSub && newSub !== eveSub &&
      !!newPersonal && newPersonal.id !== personal.id, `${newSub} ${newPersonal?.id}`);
    await signInToApp(again.pages.arxtic, apps.arxtic);
    const fresh = await waitForClaim(again.pages.arxtic, apps.arxtic, (list) => list.some((w) => w.id === newPersonal?.id), 60000);
    const arxticAgain = await http('GET', `${ARXTIC}/api/workspaces`, { token: fresh?.token });
    check('…and Arxtic takes her new account', arxticAgain.status === 200 && arxticAgain.json?.some?.((w) => w.externalId === newPersonal?.id),
      problem(arxticAgain));
    await again.context.close();
    await e.context.close();
    await f.context.close();
  });

  // 15: Team deletion -------------------------------------------------------------------------------------------
  // Gus deletes a Team in the account center. Nothing is sent to the products: Arxtic, Biostox, Caxadia, Chaox and Xygnal
  // ask the workspace service API about their linked teams every five minutes and erase those it answers `deleted: true`
  // (Caxadia before 3.0.0 hides them and purges them later); Ayrport asks the entitlement API on every request
  // (scenario 13 has its serving-loss feed). Gus is new, so this needs no other scenario.
  const gus = { email: `e2e-gus-${run}@example.com`, firstName: 'Gus', lastName: `Disbanding${run}`, password: `e2e-password-${run}` };
  // Gus registers from the account center, creates a Free team and makes something of it in every product: an Arxtic
  // project and document, a Biostox saved view, a Chaox simulation; Caxadia shows the team's profile to its members
  // (a Free team with no posts of its own) and Ayrport lists it. He deletes the team in the account center: the
  // workspace service API answers it `deleted: true` and Ayrport stops listing it at once. Within the products' next
  // sweep (five minutes) no app has an open workspace for it, nor its members and content. With refreshed tokens, which
  // no longer carry the team, its projects, saved views, simulation and profile answer 404
  await scenario('15. Team deletion: a Team with content in every product, deleted in the account center, is hidden and erased everywhere', async () => {
    const g = await newUser(gus);
    await registerInAccountCenter(g);
    const teamName = `Gus Team ${run}`;
    const created = await http('POST', `${ACCOUNTS}/api/workspaces`, { token: await accountToken(g), body: { name: teamName } });
    const team = created.json;
    check('Gus registers and creates a team (Free) in the account center', created.status === 201 && team?.kind === 'team', problem(created));

    // Something of the team's in every product. A Free team can't publish on Caxadia, which shows its profile to its
    // members, or on Ayrport, which lists it.
    const marker = `Gus ${run}`;
    const simulationId = await makeSomething(g, team, marker);
    const { caxadia, ayrport } = g.pages;
    const caxTeam = (await appApi(caxadia, apps.caxadia, 'GET', '/workspaces')).json?.find?.((w) => w.externalId === team.id);
    const teamProfile = await appApi(caxadia, apps.caxadia, 'GET', `/profiles/${caxTeam?.slug}`);
    check('Caxadia: the team\'s profile, which its members see', caxTeam?.role === 'Owner' && teamProfile.status === 200,
      `${caxTeam?.slug}; ${problem(teamProfile)}`);

    // The team is deleted in the account center (a Free team has no subscription to cancel first).
    const deletedAt = Date.now();
    const deleted = await http('DELETE', `${ACCOUNTS}/api/workspaces/${team.id}`, { token: await accountToken(g) });
    check('Gus deletes the team in the account center', deleted.status === 204, problem(deleted));
    const teamState = (await serviceApi('GET', `/workspaces/${team.id}?product=caxadia`)).json;
    check('The workspace service API answers it deleted: true', teamState?.deleted === true, JSON.stringify(teamState));
    const listed = (await appApi(ayrport, apps.ayrport, 'GET', '/workspaces')).json;
    check('Ayrport no longer lists it, at once', Array.isArray(listed) && !listed.some((w) => w.id === team.id),
      JSON.stringify(listed?.map?.((w) => w.slug)));

    // Each product's database: the team's row erased or marked deleted, and its content gone. The five-minute sweeps decide
    // how long.
    const itsRow = ['still open', `select count(*) from "Workspaces" where ${column('Workspaces', 'ExternalId', 'ProfileId')} = ${sql(team.id)}
      and ${column('Workspaces', 'ClosedAt', 'DeletedAt', 'DeletedAtUtc')} is null`, '0'];
    const named = (table) => `select count(*) from "${table}" where "Name" = ${sql(marker)}`;
    const itsMembers = ['its members', `select count(*) from "WorkspaceMembers" m join "Workspaces" w on w."Id" = m."WorkspaceId"
      where w."ExternalId" = ${sql(team.id)}`, '0'];
    await checkDatabases('erased the team', deletedAt, [
      ['Arxtic', 'arxtic', [
        itsRow,
        ['its project', named('Projects'), '0'],
        ['its document', `select count(*) from documents where title = ${sql(`${marker} notes`)}`, '0'],
        itsMembers,
      ]],
      ['Biostox', 'biostox', [itsRow, ['its saved view', named('SavedViews'), '0'], itsMembers]],
      ['Chaox', 'chaox', [itsRow, ['its simulation', named('Simulations'), '0'], itsMembers]],
      ['Caxadia', 'caxadia', [itsRow]],
      ['Xygnal', 'xygnal', [
        itsRow,
        ['its product', named('Products'), '0'],
        ['its members', `select count(*) from "Memberships" m join "Workspaces" w on w."Id" = m."WorkspaceId"
          where w."ExternalId" = ${sql(team.id)}`, '0'],
      ]],
    ]);

    // The apps agree, with fresh tokens (the claim no longer has the team).
    const fresh = await freshTokens(g);
    check('Gus\'s refreshed tokens no longer carry the team', Object.values(fresh).every((token) =>
      !claims(token).workspaces?.some?.((w) => w.id === team.id)));
    const answers = await Promise.all([
      ['Arxtic: the team\'s projects', () => http('GET', `${ARXTIC}/api/workspaces/${team.slug}/projects`, { token: fresh.arxtic })],
      ['Biostox: the team\'s saved views', () => http('GET', `${BIOSTOX}/api/workspaces/${team.slug}/views`, { token: fresh.biostox })],
      ['Chaox: the team\'s simulation', () => http('GET', `${CHAOX}/api/simulations/${simulationId}`, { token: fresh.chaox })],
      ['Caxadia: the team\'s profile, even for Gus', () => http('GET', `${CAXADIA}/api/profiles/${caxTeam?.slug}`, { token: fresh.caxadia })],
      ['Xygnal: the team\'s products', () => http('GET', `${XYGNAL}/api/workspaces/${team.slug}/products`, { token: fresh.xygnal })],
    ].map(async ([what, call]) => {
      let last = null;
      const ok = await waitFor(async () => {
        last = await call();
        return last.status === 404 ? true : null;
      }, 120000, 3000);
      return [what, ok === true, last];
    }));
    for (const [what, ok, last] of answers) check(`${what}: 404`, ok, ok ? '' : problem(last));
    await g.context.close();
  });

  // 16: People in every app -------------------------------------------------------------------------------------
  // Profiles, follows, blocks, reports and appeals are kept in Accounts, and an app reads what changed every 30 s. Seen here
  // from Caxadia, with two new people (Hal writes, Ivy reads) and the stack's moderator (Operator:Subjects in
  // stack/compose.saas.yaml), whose account is made in Keycloak because its ID has to be known when Accounts starts.
  const hal = { email: `e2e-hal-${run}@example.com`, firstName: 'Hal', lastName: `Reported${run}`, password: `e2e-password-${run}` };
  const ivy = { email: `e2e-ivy-${run}@example.com`, firstName: 'Ivy', lastName: `Reader${run}`, password: `e2e-password-${run}` };
  const moderator = { id: '0be2a702-0000-4000-8000-000000000001', email: 'e2e-moderator@example.com', firstName: 'Mo', lastName: 'Derator', password: 'e2e-password-moderator' };
  /** Signs the moderator in to the account center, making the account first if this stack doesn't have it. */
  async function signInModerator() {
    const user = await newUser(moderator);
    const admin = await clientToken(`${KC}/realms/master/protocol/openid-connect/token`, 'bootstrap-admin', 'stackBootstrapAdminSecret');
    const { id, email, firstName, lastName, password } = moderator;
    const imported = await http('POST', `${KC}/admin/realms/jagveer/partialImport`, {
      token: admin,
      body: { ifResourceExists: 'SKIP', users: [{
        id, username: email, email, firstName, lastName, emailVerified: true, enabled: true,
        credentials: [{ type: 'password', value: password, temporary: false }],
      }] },
    });
    if (imported.status !== 200) throw new Error(`Keycloak didn't take the moderator: ${problem(imported)}`);
    const page = user.pages.accounts;
    await page.goto(`${ACCOUNTS}/`);
    await page.waitForURL(`${ISSUER}/protocol/openid-connect/auth**`, { timeout: 30000 });
    await page.fill('#username', email);
    await page.fill('#password', password);
    await page.click('#kc-login');
    await page.waitForURL(`${ACCOUNTS}/**`, { timeout: 45000 });
    await chooseHandle(page);
    await page.waitForSelector('[data-testid=workspace-name]', { timeout: 60000 });
    return user;
  }
  // Hal changes his name in the account center and Ivy sees it in Caxadia. She reports a post of his there; the moderator finds
  // the copy in the queue and hides it, so Ivy gets a 404 and Hal, who gets an email, still reads it. He appeals, the
  // moderator brings the post back and Ivy reads it again. Then she blocks him in Caxadia: he no longer finds her post or
  // her page there, and the account center lists the block. She ends it in the account center, and he reads her post again
  await scenario('16. Reports, blocks and profiles: what is decided in Accounts reaches an app, and the other way round', async () => {
    const h = await newUser(hal);
    const i = await newUser(ivy);
    await registerInAccountCenter(h);
    await registerInAccountCenter(i);
    const center = async (user, method, apiPath, body) => http(method, `${ACCOUNTS}/api${apiPath}`, { token: await accountToken(user), body });
    const personalOf = async (user) => (await center(user, 'GET', '/me')).json?.workspaces?.find((w) => w.kind === 'personal');
    const [halProfile, ivyProfile] = [await personalOf(h), await personalOf(i)];
    for (const user of [h, i]) await signInToApp(user.pages.caxadia, apps.caxadia);
    const text = `Hal's note, ${run}`;
    const post = await cax(h, 'POST', '/posts', { authorId: halProfile?.id, body: text });
    const reply = await cax(i, 'POST', '/posts', { authorId: ivyProfile?.id, body: `Ivy's note, ${run}` });
    check('Hal and Ivy register, choose a handle and post in Caxadia', post.status === 201 && reply.status === 201,
      `${post.status}, ${reply.status}`);
    /** Caxadia answers `status` to `user` within a few of its rounds. */
    const answers = async (user, apiPath, status) => {
      let last = null;
      const ok = await waitFor(async () => {
        last = await cax(user, 'GET', apiPath);
        return last.status === status ? true : null;
      }, 120000, 2000);
      return { ok: ok === true, last };
    };

    const shownName = `Hal of ${run}`;
    const edited = await center(h, 'PUT', `/profiles/${halProfile.id}`, { name: shownName, bio: 'Writes notes.', links: [] });
    const seen = await waitFor(async () => {
      const profile = (await cax(i, 'GET', `/profiles/${halProfile.slug}`)).json;
      return profile?.name === shownName ? profile : null;
    }, 120000, 2000);
    check('A profile changed in the account center is what Ivy sees in Caxadia', edited.status === 200 && seen?.bio === 'Writes notes.',
      `${edited.status} ${JSON.stringify(seen)}`);

    const report = await cax(i, 'POST', '/reports', { kind: 'post', id: post.json?.id, category: 'spam', reason: `Seen before, ${run}` });
    check('Ivy reports Hal\'s post in Caxadia', report.status === 204, problem(report));
    const m = await signInModerator();
    const queue = m.pages.accounts;
    await openCenter(queue, `${ACCOUNTS}/moderation`);
    await queue.waitForSelector('[data-testid=cases] a', { timeout: 30000 });
    const waiting = async () => (await center(m, 'GET', '/moderation/cases?limit=100')).json?.items?.find((c) => c.author?.workspaceId === halProfile.id);
    const reported = await waiting();
    const opened = (await center(m, 'GET', `/moderation/cases/${reported?.id}`)).json;
    check('The moderator finds it in the queue, with the copy and the reason', reported?.product === 'caxadia' && reported.kind === 'post' &&
      opened?.text === text && opened.reports?.[0]?.reason === `Seen before, ${run}`, JSON.stringify(reported));
    await queue.goto(`${ACCOUNTS}/moderation/${reported?.id}`);
    await queue.waitForSelector('#item-title', { timeout: 30000 });
    await shot(queue, '16-reported-post');
    const decide = (version, hidden, reason) => center(m, 'PUT', `/moderation/cases/${reported?.id}`, { version, hidden, reason });
    const hidden = await decide(opened?.version, true, `The same note everywhere, ${run}`);
    const gone = await answers(i, `/posts/${post.json?.id}`, 404);
    const own = await cax(h, 'GET', `/posts/${post.json?.id}`);
    check('Hidden: Ivy no longer finds the post in Caxadia, Hal still reads his own', hidden.status === 200 && gone.ok && own.status === 200,
      `${hidden.status}; Ivy ${gone.last?.status}; Hal ${own.status}`);
    const mail = await waitFor(async () => (await http('GET',
      `${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${hal.email}" "The same note everywhere"`)}`)).json?.messages?.[0]);
    check('…and Hal gets an email with the reason', !!mail, mail?.Subject);

    const decision = (await center(h, 'GET', '/decisions')).json?.items?.[0];
    const appeal = await center(h, 'POST', `/decisions/${decision?.id}/appeal`, { text: `It is my own note, ${run}` });
    const appealed = (await center(m, 'GET', `/moderation/cases/${reported?.id}`)).json;
    check('Hal appeals in the account center, and the case waits for the moderator again', appeal.status === 204 && appealed?.state === 'appealed' &&
      appealed.decisions?.some((d) => d.appeal?.text === `It is my own note, ${run}`), `${problem(appeal)} | ${appealed?.state}`);
    const shown = await decide(appealed?.version, false, 'It is his own note.');
    const back = await answers(i, `/posts/${post.json?.id}`, 200);
    check('The moderator brings it back: Ivy reads the post again', shown.status === 200 && back.ok, `${shown.status}; ${back.last?.status}`);

    const block = await cax(i, 'PUT', `/profiles/${halProfile.slug}/block`);
    const blockedPost = await answers(h, `/posts/${reply.json?.id}`, 404);
    const blockedPage = await cax(h, 'GET', `/profiles/${ivyProfile.slug}`);
    const listed = (await center(i, 'GET', `/profiles/${ivyProfile.id}/blocked`)).json?.items;
    check('Ivy blocks Hal in Caxadia: he finds neither her post nor her page, and the account center lists the block', block.status === 204 &&
      blockedPost.ok && blockedPage.status === 404 && JSON.stringify(listed ?? []).includes(halProfile.id),
      `${problem(block)}; ${blockedPost.last?.status}; ${blockedPage.status}; ${JSON.stringify(listed)}`);
    const ended = await center(i, 'DELETE', `/profiles/${ivyProfile.id}/blocked/${halProfile.id}`);
    const readable = await answers(h, `/posts/${reply.json?.id}`, 200);
    check('She ends it in the account center: he reads her post again', ended.status === 204 && readable.ok, `${ended.status}; ${readable.last?.status}`);
    for (const user of [h, i, m]) await user.context.close();
  });

  // 17: Settings in every app -----------------------------------------------------------------------------------
  // What somebody chooses on an app's Settings page is kept in Accounts. Kay takes the light theme in the account center, and
  // every app opens with it. What she turns off in Ayrport is off in a second browser too, and no other app hears of it.
  const kay = { email: `e2e-kay-${run}@example.com`, firstName: 'Kay', lastName: `Settings${run}`, password: `e2e-password-${run}` };
  await scenario('17. Settings: a choice follows the person to every app, and to another browser', async () => {
    const k = await newUser(kay);
    await registerInAccountCenter(k);
    /** Opens a page of an app's settings, and answers its setting `key`. */
    const setting = async (page, app, key, path = '/settings') => {
      await page.goto(`${app.url}${path}`);
      const control = page.locator(`[data-testid="setting-${key}"]`);
      await control.waitFor({ timeout: 30000 });
      return control;
    };
    const shown = (select) => select.evaluate((element) => element.selectedOptions[0]?.label);
    const saved = (page) => page.waitForResponse((r) => r.request().method() === 'PUT' && r.url().includes('/api/settings/'));

    const center = k.pages.accounts;
    const theme = await setting(center, apps.accounts, 'theme');
    const [chosen] = await Promise.all([saved(center), theme.selectOption({ label: 'Light' })]);
    check('Kay takes the light theme in the account center', chosen.status() === 204 &&
      await center.evaluate(() => document.documentElement.dataset.theme) === 'light', `${chosen.status()}`);
    await shot(center, '17-account-center');

    for (const app of products) {
      const page = k.pages[app.client];
      await signInToApp(page, app);
      const own = await setting(page, app, 'theme');
      const light = await waitFor(async () =>
        await shown(own) === 'Light' && await page.evaluate(() => document.documentElement.dataset.theme) === 'light', 15000, 300);
      check(`${app.name} opens its settings with it`, !!light, await shown(own));
      await shot(page, `17-${app.client}`);
    }

    const sound = await setting(k.pages.ayrport, apps.ayrport, 'explore.sound', '/settings/explore');
    const [off] = await Promise.all([saved(k.pages.ayrport), sound.click()]);
    const second = await newUser(kay);
    const elsewhere = second.pages.ayrport;
    await elsewhere.goto(`${AYRPORT}/signin`);
    await elsewhere.locator('[data-testid=sign-in]').first().click();
    await elsewhere.fill('#username', kay.email);
    await elsewhere.fill('#password', kay.password);
    await elsewhere.click('#kc-login');
    await elsewhere.waitForURL(`${AYRPORT}/**`, { timeout: 45000 });
    await openWithHandle(elsewhere, apps.ayrport);
    const there = await setting(elsewhere, apps.ayrport, 'explore.sound', '/settings/explore');
    const quiet = await waitFor(async () => !(await there.isChecked()), 15000, 300);
    check('What she turns off in Ayrport is off in her second browser', off.status() === 204 && !!quiet, `${off.status()}`);
    const others = await appApi(k.pages.chaox, apps.chaox, 'GET', '/settings');
    check('…and Chaox hears only of what is the same in every app', others.json?.theme === 'light' && !('explore.sound' in others.json),
      JSON.stringify(others.json));
    for (const user of [k, second]) await user.context.close();
  });

  // 18: Report a bug ----------------------------------------------------------------------------------------------
  // The installation has one address for the reports of every app (BugReports__Email). Lou reports one from the account center and
  // from each app, and leaves the logs out of the first.
  const lou = { email: `e2e-lou-${run}@example.com`, firstName: 'Lou', lastName: `Reports${run}`, password: `e2e-password-${run}` };
  await scenario('18. Bug reports: every app sends them to the installation\'s address, with a screenshot and the browser\'s logs', async () => {
    const l = await newUser(lou);
    await registerInAccountCenter(l);
    for (const app of [apps.accounts, ...products]) {
      const page = app === apps.accounts ? l.pages.accounts : l.pages[app.client];
      if (app !== apps.accounts) await signInToApp(page, app);
      const text = `Nothing happens in ${app.name} ${run}`;
      await page.evaluate(() => console.warn('Something for the logs'));
      await page.locator('[data-testid=user-menu]').first().click();
      await page.locator('[data-testid=user-menu-bug-report]').click();
      const dialog = page.locator('[data-testid=bug-report]');
      await dialog.locator('textarea').fill(text);
      const picture = await dialog.locator('img').waitFor({ timeout: 20000 }).then(() => true, () => false);
      if (app === apps.accounts) await dialog.locator('[data-testid=bug-report-log]').click();
      await shot(page, `18-${app.client}`);
      const [sent] = await Promise.all([
        page.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/api/bug-reports')),
        dialog.getByRole('button', { name: 'Send report' }).click(),
      ]);
      const mail = await waitFor(async () => (await http('GET',
        `${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"bugs@example.com" "${text}"`)}`)).json?.messages?.[0], 30000, 1000);
      const message = mail && (await http('GET', `${MAILPIT}/api/v1/message/${mail.ID}`)).json;
      const files = (message?.Attachments ?? []).map((file) => file.FileName).sort().join(', ');
      check(`${app.name} sends Lou's report, and an answer goes to her`, picture && sent.status() === 204 &&
        files === (app === apps.accounts ? 'screenshot.jpg' : 'browser-log.txt, screenshot.jpg') &&
        message.ReplyTo?.[0]?.Address === lou.email, `${sent.status()}, picture ${picture}, ${files}, ${message?.ReplyTo?.[0]?.Address}`);
    }
    await l.context.close();
  });
} finally {
  await browser.close();
}

// --- Report ------------------------------------------------------------------------------------------------
console.log(`\nConsole errors in the apps: ${consoleErrors.length}`);
for (const error of consoleErrors.slice(0, 20)) console.log(`  ${error}`);
console.log('\n| Scenario | Result | Checks |\n|---|---|---|');
let failed = 0;
for (const s of scenarios) {
  const bad = s.checks.filter((c) => !c.ok).length + (s.error ? 1 : 0);
  failed += bad;
  console.log(`| ${s.title} | ${bad ? 'FAIL' : 'pass'} | ${s.checks.length - s.checks.filter((c) => !c.ok).length}/${s.checks.length}${s.error ? ', stopped early' : ''} |`);
}
console.log(`\nScreenshots: ${OUT}`);
process.exit(failed ? 1 : 0);
