// A stateful layer in front of stripe-mock, for the hosted stack in compose only (stack/compose.saas.yaml: the
// end-to-end test and local development). No dependencies, never shipped, never in front of real Stripe.
//
// Why: the control plane never trusts a webhook payload. Every event makes it re-read the Checkout Session,
// subscription or invoice from Stripe. stripe-mock is stateless: it answers every read with the same sample
// object (a subscription of customer cus_QXg1o8vcGmoR32 whose price has no lookup key), so a re-read can never
// match the workspace's own customer, and a workspace can't become Team. This layer forwards every request to
// stripe-mock and keeps what the control plane created, so that the re-reads answer consistently:
//
//   GET  /v1/prices?lookup_keys[0]=K    stripe-mock's sample price, as price_e2e_K with lookup_key K, the catalog's
//                                       amount and interval (stripe-mock answers every key with one price ID)
//   POST /v1/customers                  forwarded; the new ID is remembered with metadata[workspace_id]
//   POST /v1/checkout/sessions          forwarded; the session is remembered with the request's customer,
//                                       client_reference_id, mode, metadata and line items, and its `url`
//                                       becomes https://checkout.e2e.invalid/pay/{id} (never a stripe.com URL)
//   GET  /v1/checkout/sessions          the remembered sessions of ?customer= with ?status=, on one page (stripe-mock's
//                                       sample belongs to no customer, which the control plane refuses)
//   GET  /v1/checkout/sessions/{id}     the remembered session (in stateful mode)
//   POST /v1/checkout/sessions/{id}/expire  the remembered session, expired
//   GET  /v1/subscriptions/{id}         a subscription made by /_e2e/.../complete (in stateful mode)
//   POST /v1/subscriptions/{id}         for such a subscription, cancel_at_period_end (the account center's Cancel and
//                                       Resume) is applied to it and it is returned; other updates go to stripe-mock
//   GET  /v1/invoices/{id}              its first invoice (in stateful mode)
//   anything else                       stripe-mock's answer, unchanged
//
// Objects it makes start from stripe-mock's own sample of the same type, so their shape is Stripe's.
//
// Test controls (published on localhost for e2e/run.mjs and dev/seed.mjs; nothing else uses them):
//   GET  /_e2e/state                    customers, sessions, subscriptions
//   POST /_e2e/mode {"stateful": bool}  false: reads of sessions, subscriptions and invoices go to stripe-mock
//                                       (plain stripe-mock behaviour); creations are still remembered
//   POST /_e2e/checkout/sessions/{id}/complete
//                                       what Stripe does when the customer pays: the session becomes complete and
//                                       paid, with an active subscription (one item per line item, this month or
//                                       year as its period) and a paid subscription_create invoice. Returns
//                                       {session, subscription, invoice} for the test to put in webhook events.
//   POST /_e2e/subscriptions/{id}/period-end {"at": unix seconds}
//                                       what a test clock does: the current period now ends at `at` (and a
//                                       subscription set to cancel cancels then). Returns the subscription, for a
//                                       customer.subscription.updated event
//   POST /_e2e/subscriptions/{id}/end   what Stripe does when a subscription set to cancel reaches its period end:
//                                       status canceled, ended_at the period end. Returns the subscription, for a
//                                       customer.subscription.deleted event
//
// Environment: PORT (12111), STRIPE_MOCK_URL (http://stripe-mock:12111), CATALOG (/catalog.json, optional).
import fs from 'node:fs';
import http from 'node:http';

const port = Number(process.env.PORT ?? 12111);
const upstream = (process.env.STRIPE_MOCK_URL ?? 'http://stripe-mock:12111').replace(/\/$/, '');
const catalogItems = (() => {
  try {
    return JSON.parse(fs.readFileSync(process.env.CATALOG ?? '/catalog.json', 'utf8')).Billing?.Items ?? {};
  } catch {
    return {};
  }
})();

let stateful = true;
let counter = 0;
const prices = new Map(); // id -> price object
const customers = new Map(); // id -> {id, workspaceId}
const sessions = new Map(); // id -> {object, lineItems}
const subscriptions = new Map(); // id -> object
const invoices = new Map(); // id -> object

const nextId = (prefix) => `${prefix}_e2e${Date.now().toString(36)}${(++counter).toString(36)}`;
const now = () => Math.floor(Date.now() / 1000);
const clone = (value) => JSON.parse(JSON.stringify(value));

function send(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json', 'Request-Id': `req_e2e_${++counter}` });
  res.end(typeof body === 'string' ? body : JSON.stringify(body));
}

async function forward(req, body, path = req.url) {
  const headers = {};
  for (const [name, value] of Object.entries(req.headers)) {
    if (!['host', 'content-length', 'connection'].includes(name)) headers[name] = value;
  }
  const response = await fetch(upstream + path, {
    method: req.method,
    headers,
    body: ['GET', 'HEAD'].includes(req.method) ? undefined : body,
  });
  return { status: response.status, text: await response.text() };
}

/** stripe-mock's sample object at `path` (stripe-mock puts the ID from the path in it). */
async function sample(path) {
  const response = await fetch(upstream + path, { headers: { Authorization: 'Bearer sk_test_stack' } });
  if (!response.ok) throw new Error(`stripe-mock answered ${response.status} to GET ${path}`);
  return response.json();
}

/** Form fields (Stripe's application/x-www-form-urlencoded) as a nested object: a[b][0][c]=x. */
function parseForm(text) {
  const root = {};
  for (const [key, value] of new URLSearchParams(text ?? '')) {
    const parts = key.replace(/\]/g, '').split('[');
    let node = root;
    parts.forEach((part, i) => {
      if (i === parts.length - 1) node[part] = value;
      else node = node[part] ??= {};
    });
  }
  return root;
}

const list = (indexed) => Object.keys(indexed ?? {}).sort((a, b) => a - b).map((k) => indexed[k]);

function priceFor(sampled, key) {
  const item = catalogItems[key];
  const yearly = item ? item.Interval === 'yearly' : /yearly$/.test(key);
  const price = {
    ...sampled,
    id: `price_e2e_${key}`,
    lookup_key: key,
    active: true,
    metadata: { catalog_item: key },
  };
  if (item) {
    price.unit_amount = Math.round(item.UnitAmountUsd * 100);
    price.unit_amount_decimal = String(price.unit_amount);
  }
  if (price.recurring) {
    price.recurring = { ...price.recurring, interval: yearly ? 'year' : 'month', interval_count: 1, meter: null, usage_type: 'licensed' };
  }
  prices.set(price.id, price);
  return price;
}

async function complete(id) {
  const stored = sessions.get(id);
  if (!stored) return [404, { error: { message: `No session ${id} was created through this layer` } }];
  const session = stored.object;
  if (session.mode !== 'subscription') return [400, { error: { message: 'Only subscription sessions can be completed here' } }];
  if (session.status !== 'open') return [409, { error: { message: `The session is ${session.status}` } }];

  const subscriptionId = nextId('sub');
  const invoiceId = nextId('in');
  const start = now();
  const yearly = stored.lineItems.some((l) => prices.get(l.price)?.recurring?.interval === 'year');
  const endDate = new Date(start * 1000);
  if (yearly) endDate.setUTCFullYear(endDate.getUTCFullYear() + 1);
  else endDate.setUTCMonth(endDate.getUTCMonth() + 1);
  const end = Math.floor(endDate.getTime() / 1000);
  const metadata = { ...(stored.subscriptionMetadata ?? {}) };

  const subscription = await sample(`/v1/subscriptions/${subscriptionId}`);
  const itemSample = subscription.items.data[0];
  Object.assign(subscription, {
    customer: session.customer,
    status: 'active',
    cancel_at: null,
    cancel_at_period_end: false,
    canceled_at: null,
    ended_at: null,
    cancellation_details: { comment: null, feedback: null, reason: null },
    created: start,
    start_date: start,
    billing_cycle_anchor: start,
    trial_start: null,
    trial_end: null,
    pause_collection: null,
    schedule: null,
    latest_invoice: invoiceId,
    metadata,
  });
  subscription.items = {
    ...subscription.items,
    url: `/v1/subscription_items?subscription=${subscriptionId}`,
    data: stored.lineItems.map((line) => ({
      ...clone(itemSample),
      id: nextId('si'),
      created: start,
      current_period_start: start,
      current_period_end: end,
      metadata: {},
      price: prices.get(line.price) ?? { ...itemSample.price, id: line.price },
      quantity: line.quantity,
      subscription: subscriptionId,
    })),
  };

  const invoice = await sample(`/v1/invoices/${invoiceId}`);
  const lineSample = invoice.lines.data[0];
  const lines = subscription.items.data.map((item) => ({
    ...clone(lineSample),
    id: nextId('il'),
    invoice: invoiceId,
    amount: (item.price.unit_amount ?? 0) * item.quantity,
    quantity: item.quantity,
    period: { start, end },
    metadata: {},
    parent: {
      type: 'subscription_item_details',
      invoice_item_details: null,
      subscription_item_details: {
        invoice_item: null,
        proration: false,
        proration_details: null,
        subscription: subscriptionId,
        subscription_item: item.id,
      },
    },
  }));
  const total = lines.reduce((sum, l) => sum + l.amount, 0);
  Object.assign(invoice, {
    customer: session.customer,
    status: 'paid',
    billing_reason: 'subscription_create',
    collection_method: 'charge_automatically',
    created: start,
    period_start: start,
    period_end: start,
    amount_due: total,
    amount_paid: total,
    amount_remaining: 0,
    subtotal: total,
    total,
    metadata: {},
    parent: {
      type: 'subscription_details',
      quote_details: null,
      subscription_details: { metadata, subscription: subscriptionId },
    },
  });
  invoice.lines = { ...invoice.lines, url: `/v1/invoices/${invoiceId}/lines`, has_more: false, data: lines };

  Object.assign(session, { status: 'complete', payment_status: 'paid', subscription: subscriptionId, invoice: invoiceId });
  subscriptions.set(subscriptionId, subscription);
  invoices.set(invoiceId, invoice);
  return [200, { session, subscription, invoice }];
}

/** The period end of a subscription: its items' earliest current_period_end. */
const periodEnd = (subscription) => Math.min(...subscription.items.data.map((i) => i.current_period_end));

/** The account center's Cancel (cancel_at_period_end=true) and Resume (false), as Stripe applies them. */
function updateSubscription(subscription, form) {
  const cancel = form.cancel_at_period_end === 'true';
  Object.assign(subscription, {
    cancel_at_period_end: cancel,
    cancel_at: cancel ? periodEnd(subscription) : null,
    canceled_at: cancel ? now() : null,
    cancellation_details: { comment: null, feedback: null, reason: cancel ? 'cancellation_requested' : null },
  });
  return subscription;
}

function movePeriodEnd(subscription, at) {
  for (const item of subscription.items.data) item.current_period_end = at;
  if (subscription.cancel_at_period_end) subscription.cancel_at = at;
  return subscription;
}

function endSubscription(subscription) {
  const end = Math.min(periodEnd(subscription), now());
  Object.assign(subscription, { status: 'canceled', ended_at: end, canceled_at: subscription.canceled_at ?? end });
  return subscription;
}

http
  .createServer((req, res) => {
    let body = '';
    req.on('data', (chunk) => (body += chunk));
    req.on('end', async () => {
      try {
        const url = new URL(req.url, 'http://stripe');
        const path = url.pathname;

        // --- Test controls ---------------------------------------------------
        if (path === '/_e2e/state') {
          return send(res, 200, {
            stateful,
            customers: [...customers.values()],
            sessions: [...sessions.values()].map((s) => ({ ...s.object, lineItems: s.lineItems })),
            subscriptions: [...subscriptions.keys()],
          });
        }
        if (path === '/_e2e/mode' && req.method === 'POST') {
          stateful = JSON.parse(body || '{}').stateful !== false;
          return send(res, 200, { stateful });
        }
        let match = path.match(/^\/_e2e\/checkout\/sessions\/([^/]+)\/complete$/);
        if (match && req.method === 'POST') {
          const [status, result] = await complete(match[1]);
          return send(res, status, result);
        }
        match = path.match(/^\/_e2e\/subscriptions\/([^/]+)\/(period-end|end)$/);
        if (match && req.method === 'POST') {
          const subscription = subscriptions.get(match[1]);
          if (!subscription) return send(res, 404, { error: { message: `No subscription ${match[1]} was made through this layer` } });
          if (match[2] === 'end') return send(res, 200, endSubscription(subscription));
          const at = Number(JSON.parse(body || '{}').at);
          if (!Number.isInteger(at) || at <= 0) return send(res, 400, { error: { message: 'at must be unix seconds' } });
          return send(res, 200, movePeriodEnd(subscription, at));
        }
        if (path === '/health') return send(res, 200, { ok: true });

        // --- Stripe API ------------------------------------------------------
        if (req.method === 'GET' && path === '/v1/prices' && url.searchParams.get('lookup_keys[0]')) {
          const key = url.searchParams.get('lookup_keys[0]');
          const response = await forward(req, body);
          if (response.status !== 200) return send(res, response.status, response.text);
          const page = JSON.parse(response.text);
          page.data = page.data.slice(0, 1).map((p) => priceFor(p, key));
          return send(res, 200, page);
        }
        if (req.method === 'POST' && path === '/v1/customers') {
          const response = await forward(req, body);
          if (response.status === 200) {
            const customer = JSON.parse(response.text);
            const form = parseForm(body);
            customers.set(customer.id, { id: customer.id, workspaceId: form.metadata?.workspace_id ?? null });
          }
          return send(res, response.status, response.text);
        }
        if (req.method === 'POST' && path === '/v1/checkout/sessions') {
          const response = await forward(req, body);
          if (response.status !== 200) return send(res, response.status, response.text);
          const session = JSON.parse(response.text);
          const form = parseForm(body);
          Object.assign(session, {
            mode: form.mode ?? session.mode,
            status: 'open',
            payment_status: 'unpaid',
            customer: form.customer ?? null,
            client_reference_id: form.client_reference_id ?? null,
            metadata: form.metadata ?? {},
            success_url: form.success_url ?? null,
            cancel_url: form.cancel_url ?? null,
            expires_at: form.expires_at ? Number(form.expires_at) : now() + 1800,
            subscription: null,
            payment_intent: null,
            invoice: null,
            url: `https://checkout.e2e.invalid/pay/${session.id}`,
          });
          sessions.set(session.id, {
            object: session,
            lineItems: list(form.line_items).map((l) => ({ price: l.price, quantity: Number(l.quantity ?? 1) })),
            subscriptionMetadata: form.subscription_data?.metadata ?? null,
          });
          return send(res, 200, session);
        }
        if (req.method === 'GET' && path === '/v1/checkout/sessions') {
          const [customer, status] = ['customer', 'status'].map((name) => url.searchParams.get(name));
          const data = [...sessions.values()].map((s) => s.object)
            .filter((s) => (!customer || s.customer === customer) && (!status || s.status === status));
          return send(res, 200, { object: 'list', url: path, has_more: false, data });
        }
        match = path.match(/^\/v1\/checkout\/sessions\/([^/]+)(\/expire)?$/);
        if (match && sessions.has(match[1]) && (stateful || match[2])) {
          const session = sessions.get(match[1]).object;
          if (match[2] && req.method === 'POST') {
            if (session.status !== 'open') {
              return send(res, 400, { error: { type: 'invalid_request_error', message: `The session is ${session.status}` } });
            }
            session.status = 'expired';
          }
          return send(res, 200, session);
        }
        match = path.match(/^\/v1\/subscriptions\/([^/]+)$/);
        if (req.method === 'GET' && match && stateful && subscriptions.has(match[1])) return send(res, 200, subscriptions.get(match[1]));
        if (req.method === 'POST' && match && stateful && subscriptions.has(match[1])) {
          const form = parseForm(body);
          if (form.cancel_at_period_end !== undefined && form.items === undefined) {
            return send(res, 200, updateSubscription(subscriptions.get(match[1]), form));
          }
        }
        match = path.match(/^\/v1\/invoices\/([^/]+)$/);
        if (req.method === 'GET' && match && stateful && invoices.has(match[1])) return send(res, 200, invoices.get(match[1]));

        const response = await forward(req, body);
        return send(res, response.status, response.text);
      } catch (error) {
        console.error(error);
        return send(res, 502, { error: { type: 'api_error', message: `stripe-state: ${error.message}` } });
      }
    });
  })
  .listen(port, () => console.log(`stripe-state on :${port}, in front of ${upstream}`));
