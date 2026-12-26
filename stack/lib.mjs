// Helpers for the scripts that drive the hosted stack in compose (stack/compose.saas.yaml): the end-to-end test
// (e2e/run.mjs) and the development seed (dev/seed.mjs). No dependencies: Node 22's fetch and crypto.
import { createHash, createHmac, randomBytes } from 'node:crypto';

/** The webhook and event API version the control plane expects (StripeApi.Version), stamped on webhook events. */
export const STRIPE_API_VERSION = '2026-10-28.endive';

export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A JWT's payload (no verification). */
export const claims = (token) => JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString('utf8'));

/** Polls `probe` until it returns a truthy value or `timeoutMs` passes; returns the last value. */
export async function waitFor(probe, timeoutMs = 30000, intervalMs = 1000) {
  const started = Date.now();
  for (;;) {
    const value = await probe().catch(() => null);
    if (value || Date.now() - started > timeoutMs) return value;
    await sleep(intervalMs);
  }
}

/** One HTTP call with an optional bearer token and JSON body; returns {status, json, text}. */
export async function http(method, url, { token, body, headers = {} } = {}) {
  const response = await fetch(url, {
    method,
    headers: {
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      ...headers,
    },
    body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body),
  });
  const text = await response.text();
  let json = null;
  try {
    json = text ? JSON.parse(text) : null;
  } catch {
    // not JSON
  }
  return { status: response.status, json, text };
}

// --- Keycloak --------------------------------------------------------------------------------------------------

/**
 * Signs in through Keycloak's login form the way a browser does (authorization code with PKCE; the redirect URI
 * isn't called) and returns the token response. Like identity/scripts/user-token.sh, it needs no extra client.
 */
export async function signIn({ issuer, clientId, redirectUri, username, password }) {
  const cookies = new Map();
  const keep = (response) => {
    for (const cookie of response.headers.getSetCookie()) {
      const [pair] = cookie.split(';');
      const at = pair.indexOf('=');
      cookies.set(pair.slice(0, at).trim(), pair.slice(at + 1));
    }
  };
  const cookieHeader = () => [...cookies].map(([name, value]) => `${name}=${value}`).join('; ');

  const verifier = randomBytes(32).toString('base64url');
  const authorize = new URL(`${issuer}/protocol/openid-connect/auth`);
  authorize.search = new URLSearchParams({
    client_id: clientId,
    redirect_uri: redirectUri,
    response_type: 'code',
    scope: 'openid profile email',
    state: randomBytes(12).toString('base64url'),
    code_challenge: createHash('sha256').update(verifier).digest('base64url'),
    code_challenge_method: 'S256',
  }).toString();
  const page = await fetch(authorize, { redirect: 'manual' });
  keep(page);
  const html = await page.text();
  const form = html.match(/<form\b[^>]*\bid="kc-form-login"[^>]*>/)?.[0];
  const action = form?.match(/\baction="([^"]+)"/)?.[1]?.replace(/&amp;/g, '&');
  if (!action) throw new Error(`Keycloak showed no sign-in form for ${clientId} (${page.status})`);

  const submitted = await fetch(action, {
    method: 'POST',
    redirect: 'manual',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded', Cookie: cookieHeader() },
    body: new URLSearchParams({ username, password, credentialId: '' }),
  });
  const location = submitted.headers.get('location') ?? '';
  if (!location.startsWith(redirectUri)) {
    const feedback = (await submitted.text()).match(/kc-feedback-text">([^<]*)/)?.[1]?.trim();
    throw new Error(`signing in as ${username} to ${clientId} failed${feedback ? `: ${feedback}` : ` (${submitted.status})`}`);
  }
  const code = new URL(location).searchParams.get('code');
  const tokens = await fetch(`${issuer}/protocol/openid-connect/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ grant_type: 'authorization_code', client_id: clientId, code, redirect_uri: redirectUri, code_verifier: verifier }),
  });
  if (!tokens.ok) throw new Error(`the token exchange for ${username} failed (${tokens.status}): ${await tokens.text()}`);
  return tokens.json();
}

/** An access token from the client credentials grant. */
export async function clientToken(tokenUrl, clientId, clientSecret) {
  const response = await fetch(tokenUrl, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ grant_type: 'client_credentials', client_id: clientId, client_secret: clientSecret }),
  });
  if (!response.ok) throw new Error(`no token for ${clientId} (${response.status}): ${await response.text()}`);
  return (await response.json()).access_token;
}

// --- Stripe (stripe-state and signed webhooks) -----------------------------------------------------------------
const eventRun = Date.now().toString(36);
let eventCounter = 0;

/** A Stripe event around `object`, with an ID unique to this process. */
export function stripeEvent(type, object) {
  return {
    id: `evt_e2e_${eventRun}_${++eventCounter}`,
    object: 'event',
    api_version: STRIPE_API_VERSION,
    created: Math.floor(Date.now() / 1000),
    data: { object },
    livemode: false,
    pending_webhooks: 1,
    request: { id: null, idempotency_key: null },
    type,
  };
}

/** Posts an event to the account center's public webhook, signed like Stripe (HMAC-SHA256 of "t.payload"). */
export async function deliverWebhook(accountsUrl, event, secret) {
  const payload = JSON.stringify(event);
  const timestamp = Math.floor(Date.now() / 1000);
  const signature = createHmac('sha256', secret).update(`${timestamp}.${payload}`).digest('hex');
  return http('POST', `${accountsUrl}/api/stripe/webhook`, {
    body: payload,
    headers: { 'Stripe-Signature': `t=${timestamp},v1=${signature}` },
  });
}

/** The Checkout Session ID in a Checkout URL that stripe-state made (https://checkout.e2e.invalid/pay/{id}). */
export const checkoutSessionId = (url) => new URL(url).pathname.split('/pay/')[1];

/**
 * What Stripe does when the customer pays (stripe-state's /_e2e/checkout/sessions/{id}/complete): returns
 * {session, subscription, invoice}. A session that is already complete is read back instead, so a seed that was
 * interrupted between paying and the webhooks can deliver them again.
 */
export async function completeCheckout(stripeStateUrl, sessionId) {
  const completed = await http('POST', `${stripeStateUrl}/_e2e/checkout/sessions/${sessionId}/complete`);
  if (completed.status === 200) return completed.json;
  const read = async (path) => (await http('GET', `${stripeStateUrl}${path}`, { token: 'sk_test_stack' })).json;
  const session = completed.status === 409 ? await read(`/v1/checkout/sessions/${sessionId}`) : null;
  if (session?.status !== 'complete' || !session.subscription) {
    throw new Error(`stripe-state couldn't complete ${sessionId} (${completed.status}): ${completed.text.slice(0, 200)}`);
  }
  return { session, subscription: await read(`/v1/subscriptions/${session.subscription}`), invoice: await read(`/v1/invoices/${session.invoice}`) };
}

/**
 * Delivers what Stripe sends after a paid Checkout: checkout.session.completed, customer.subscription.created and
 * invoice.paid, signed. Returns {events, outcomes} (the webhook's `outcome` for each, e.g. "applied").
 */
export async function deliverCheckoutEvents(accountsUrl, paid, secret) {
  const events = [
    stripeEvent('checkout.session.completed', paid.session),
    stripeEvent('customer.subscription.created', paid.subscription),
    stripeEvent('invoice.paid', paid.invoice),
  ];
  const outcomes = [];
  for (const event of events) outcomes.push((await deliverWebhook(accountsUrl, event, secret)).json?.outcome);
  return { events, outcomes };
}
