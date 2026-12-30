import { HttpTestingController } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { MarketplaceOperator } from './marketplace-operator';
import { ActivatedRoute, convertToParamMap, Params, provideRouter, Router } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { provideTestAppConfig, testProduct } from '@/core/config/app-config.testing';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe } from '@/core/services/workspace.testing';
import { MarketplacePage, MARKETPLACE_REDIRECT, stripeDestination } from './marketplace.page';

const base = '/api/marketplace';
const offer = {
  id: 'read',
  product: 'ayrport',
  resource: 'story',
  revision: 2,
  kind: 'sale',
  amount: 1500,
  fee: 200,
  currency: 'usd',
  label: 'A short story',
};
const purchase = {
  id: '18a8805a-1d92-4a7c-a05f-84e234bc36cc',
  buyer: true,
  kind: 'monthly',
  label: 'Membership',
  recurring: true,
  closed: false,
  gross: 1000,
  refunded: 0,
  entitled: true,
  currency: 'usd',
};
const data = {
  offers: [offer, { ...offer, id: 'tip', label: 'A tip', kind: 'tip' }],
  countries: ['US', 'CA'],
  creator: false,
  admin: false,
  orders: [],
  acceptOrders: true,
  refundDays: 10,
};

const program = {
  terms: 'creator-v1',
  termsUrl: 'https://accounts.example/terms',
  policy: {
    basisPoints: 1000,
    minimumCents: 99,
    maximumCents: 19999,
    payoutCents: 2500,
    holdDays: 14,
    refundDays: 14,
    revision: 1,
  },
  application: null,
};
const pending = {
  status: 'pending',
  revision: 1,
  terms: program.terms,
  submittedAt: '2026-12-18T13:22:14Z',
};
const approved = { ...program, application: { ...pending, status: 'approved' } };

/** The tabs, with a star at the one that is open. */
const tabs = (el: HTMLElement) =>
  [...el.querySelectorAll('nav a')].map(
    (a) => a.textContent!.trim() + (a.hasAttribute('aria-current') ? ' *' : '')
  );

function setup(params: Params = {}, enabled = true, marketplaceDelegated = false) {
  const query = new BehaviorSubject(convertToParamMap(params));
  const redirect = vi.fn();
  const auth = new StubAuthProvider().signIn();
  const login = vi.spyOn(auth, 'login');
  TestBed.configureTestingModule({
    imports: [MarketplacePage],
    providers: [
      provideTestApi(),
      provideRouter([]),
      provideTestAppConfig({
        marketplace: enabled,
        marketplaceDelegated,
        products: [testProduct('ayrport', 'Ayrport', { appUrl: 'https://read.example.org/' })],
      }),
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: query.value }, queryParamMap: query },
      },
      { provide: WorkspaceStore, useValue: { me: signal(testMe()) } },
      provideStubAuth(auth),
      { provide: MARKETPLACE_REDIRECT, useValue: redirect },
    ],
  });
  const fixture = TestBed.createComponent(MarketplacePage);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  const ready = async (overrides: Record<string, unknown> = {}) => {
    http.expectOne(base).flush({ ...data, ...overrides });
    await settle();
  };
  /** The Sales tab asks for the months, too. */
  const sales = async (overrides: Record<string, unknown>) => {
    const shown = ready(overrides);
    await vi.waitFor(() => http.expectOne(base + '/statement').flush([]));
    await shown;
  };
  return {
    page: fixture.componentInstance,
    el,
    sales,
    query,
    http,
    redirect,
    login,
    ready,
    fixture,
    settle,
  };
}

afterEach(() => {
  TestBed.inject(HttpTestingController).verify();
  sessionStorage.removeItem('market.attempt.acc_ada.read.2');
  vi.unstubAllGlobals();
});

it('does not load a disabled marketplace', () => {
  const { el, http } = setup({}, false);
  expect(el.textContent).toContain('unavailable');
  http.expectNone(base);
});

it('filters reused links exactly and refreshes the order pause before selling', async () => {
  const { page, el, query, ready } = setup({
    product: 'ayrport',
    resource: 'story',
    offer: 'read',
  });
  await ready({ acceptOrders: false });
  expect(el.querySelector<HTMLButtonElement>('[data-offer="read"]')?.disabled).toBe(true);
  expect(page.offers().map((x) => x.id)).toEqual(['read']);
  const old = page.offers()[0];
  await page.checkout(old);
  query.next(convertToParamMap({ offer: ['tip', 'read'] }));
  expect(page.offers()).toHaveLength(0);
  query.next(convertToParamMap({ offer: 'tip' }));
  void page.refresh();
  await ready();
  expect(el.textContent).toContain('A tip gives you no additional access');
  expect(el.textContent).not.toContain('plus tax');
  expect(page.offers().map((x) => x.id)).toEqual(['tip']);
  await page.checkout(old);
});

it('reuses an uncertain attempt, blocks duplicate clicks and only navigates to Stripe Checkout', async () => {
  const { page, ready, http, redirect } = setup();
  await ready();
  const item = page.offers()[0];
  const first = page.checkout(item);
  await page.checkout(item);
  const pending = http.expectOne(base + '/checkout');
  expect(pending.request.body).toMatchObject({
    attempt: expect.any(String),
    offer: 'read',
    revision: 2,
  });
  pending.flush({ url: 'https://checkout.stripe.com.other.invalid/' });
  await first;
  expect(redirect).not.toHaveBeenCalled();
  const retry = page.checkout(item);
  const next = http.expectOne(base + '/checkout');
  expect(next.request.body).toEqual(pending.request.body);
  next.flush({ url: 'https://checkout.stripe.com/c/pay/test' });
  await retry;
  expect(redirect).toHaveBeenCalledExactlyOnceWith('https://checkout.stripe.com/c/pay/test');
  expect(sessionStorage.getItem('market.attempt.acc_ada.read.2')).toBe(
    pending.request.body.attempt
  );
  const resumed = page.checkout(item);
  const back = http.expectOne(base + '/checkout');
  expect(back.request.body).toEqual(pending.request.body);
  back.flush({ url: 'https://checkout.stripe.com/c/pay/test' });
  await resumed;
  void page.refresh();
  await ready({ orders: [{ ...purchase, id: pending.request.body.attempt, closed: true }] });
  const fresh = page.checkout(page.offers()[0]);
  const replacement = http.expectOne(base + '/checkout');
  expect(replacement.request.body.attempt).not.toBe(pending.request.body.attempt);
  replacement.flush({ url: 'https://checkout.stripe.com/c/pay/replacement' });
  await fresh;
});

it('blocks a stale offer until the new price has been fetched', async () => {
  const { page, ready, http } = setup();
  await ready();
  const item = page.offers()[0];
  const first = page.checkout(item);
  http
    .expectOne(base + '/checkout')
    .flush({ code: 'offer-changed' }, { status: 409, statusText: 'Conflict' });
  await first;
  expect(page.store()).toBeNull();
  await page.checkout(item);
  void page.refresh();
  await ready({ offers: [{ ...offer, revision: 3 }] });
  expect(page.offers()[0].revision).toBe(3);
});

it('requests a refund for each renewal independently', async () => {
  const { page, ready, http } = setup();
  await ready({
    orders: ['latest', 'older'].map((receipt) => ({ ...purchase, receipt })),
  });
  for (const order of page.store()!.orders) {
    expect(page.canAct(order, 'refund-request')).toBe(true);
    const sent = page.action(order, 'refund-request');
    http
      .expectOne(base + '/orders/' + order.id + '/refund-request?receipt=' + order.receipt)
      .flush({});
    await sent;
    http.expectOne(base).flush({ ...data, orders: page.store()!.orders });
    expect(page.canAct(order, 'refund-request')).toBe(false);
  }
});

it('submits once for a single receipt, with explicit confirmation for cancellation', async () => {
  const { page, ready, http } = setup();
  await ready({
    orders: [
      purchase,
      { ...purchase },
      { ...purchase, id: 'seller', buyer: false, transferred: 200, payable: 200 },
    ],
  });
  const [order, previous, sale] = page.store()!.orders;
  // What somebody sold isn't among what they bought.
  expect(page.listed()).toEqual([order, previous]);
  expect(page.canAct(previous, 'cancel')).toBe(false);
  expect(page.canAct(sale, 'refund-request')).toBe(false);
  await page.action(order, 'cancel');
  http.expectNone(base + '/orders/' + order.id + '/cancel');
  page.confirming.set(order);
  for (const name of ['cancel', 'refund-request'] as const) {
    const sent = page.action(order, name);
    http.expectOne({ url: base + '/orders/' + order.id + '/' + name, method: 'POST' }).flush({});
    await sent;
    http.expectOne(base).flush({ ...data, orders: page.store()!.orders });
    expect(page.canAct(order, name)).toBe(false);
    await page.action(order, name);
  }
});

it('allows only cancellation when a mapped subscription is awaiting its first receipt', async () => {
  const { ready, settle, http, el } = setup();
  await ready();
  const button = (label: string) =>
    [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === label)!;
  button('Manage memberships').click();
  http
    .expectOne(base + '/memberships')
    .flush([{ ...purchase, gross: null, entitled: null, refunded: null }]);
  await settle();
  expect(el.textContent).toContain('Awaiting payment confirmation');
  expect(el.textContent).not.toContain('Request a refund');
  expect(el.textContent).not.toContain('Access active');
  button('Cancel at period end').click();
  await settle();
  button('Confirm cancellation').click();
  http.expectOne({ url: base + '/orders/' + purchase.id + '/cancel', method: 'POST' }).flush({});
  await settle();
  http.expectOne(base).flush(data);
  expect(el.textContent).toContain('Cancellation scheduled.');
});

it('pages through open memberships separately from recent receipts and offers cancellation', async () => {
  const { page, ready, settle, http, el } = setup();
  await ready();
  const button = (label: string) =>
    [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === label)!;
  button('Manage memberships').click();
  http
    .expectOne(base + '/memberships')
    .flush(Array.from({ length: 100 }, (_, i) => ({ ...purchase, id: String(i) })));
  await settle();
  button('Next memberships').click();
  http.expectOne(base + '/memberships?after=99').flush([purchase]);
  await settle();
  expect(page.memberships()).toHaveLength(1);
  expect(page.store()?.orders).toEqual([]);
  button('Cancel at period end').click();
  await settle();
  button('Confirm cancellation').click();
  http.expectOne({ url: base + '/orders/' + purchase.id + '/cancel', method: 'POST' }).flush({});
  await settle();
  http.expectOne(base).flush(data);
  button('Recent purchases').click();
  expect(page.memberships()).toBeNull();
});

it('requires an eligible country and fresh sign-in, then opens the creator dashboard', async () => {
  const { page, ready, http, login, redirect } = setup();
  await ready();
  await page.enroll('XX');
  await page.dashboard();
  const unverified = page.enroll('CA');
  http
    .expectOne(base + '/enroll')
    .flush({ code: 'verification-required' }, { status: 403, statusText: 'Forbidden' });
  await unverified;
  expect(page.message()).toContain('Verify your email address');
  const attempt = page.enroll('CA');
  const enroll = http.expectOne(base + '/enroll');
  expect(enroll.request.body).toEqual({ country: 'CA' });
  enroll.flush({ code: 'sign-in-needed' }, { status: 403, statusText: 'Forbidden' });
  await attempt;
  expect(page.signInNeeded()).toBe(true);
  const address = '/marketplace?product=ayrport&offer=read';
  vi.spyOn(TestBed.inject(Router), 'url', 'get').mockReturnValue(address);
  page.signIn();
  expect(login).toHaveBeenCalledWith(address, { reauthenticate: true });
  void page.refresh();
  await ready({ creator: true });
  const opened = page.dashboard();
  http.expectOne(base + '/dashboard').flush({ url: 'https://connect.stripe.com/express/test' });
  await opened;
  expect(redirect).toHaveBeenCalledWith('https://connect.stripe.com/express/test');
  expect(() => stripeDestination('https://fake.stripe.com/express', false)).toThrow();
  expect(() => stripeDestination('https://anything@connect.stripe.com/', false)).toThrow();
});

/** Stripe's script, with what the page asked it to show. */
function stubStripe() {
  let leave = () => {};
  const create = vi.fn((name: string) =>
    Object.assign(
      document.createElement('div'),
      name === 'account-onboarding' ? { setOnExit: (left: () => void) => (leave = left) } : {}
    )
  );
  const session = { create, update: vi.fn(), logout: vi.fn(() => Promise.resolve()) };
  const init = vi.fn(
    (_options: { fetchClientSecret: () => Promise<string>; appearance: object }) => session
  );
  vi.stubGlobal('StripeConnect', { init });
  const shown = () => {
    const names = create.mock.calls.map(([name]) => name);
    create.mockClear();
    return names;
  };
  return { ...session, init, shown, leave: () => leave() };
}

const seller = { creator: true, publishableKey: 'pk_test_example' };

it('shows a creator the setup form alone, then one part of their account under each tab', async () => {
  const stripe = stubStripe();
  const { ready, http, el, query, settle, fixture } = setup({ view: 'payouts' });
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'needs-attention' });
  await settle();
  const options = stripe.init.mock.calls[0][0];
  const read = options.fetchClientSecret();
  http.expectOne(base + '/session').flush({ clientSecret: 'test-only' });
  expect(await read).toBe('test-only');
  expect(options.appearance).toHaveProperty('variables.colorText');
  expect(stripe.shown()).toEqual(['account-onboarding']);
  expect(tabs(el)).toEqual(['Purchases', 'Sales', 'Payouts *', 'Tax forms', 'Application']);
  document.documentElement.dataset['theme'] = 'light';
  await vi.waitFor(() => expect(stripe.update).toHaveBeenCalledTimes(1));
  delete document.documentElement.dataset['theme'];

  stripe.leave();
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'ready' });
  await settle();
  expect(stripe.shown()).toEqual(['notification-banner', 'payouts']);
  for (const [view, parts] of [
    ['account', ['notification-banner', 'account-management']],
    ['tax', ['documents']],
    ['application', []],
  ] as const) {
    query.next(convertToParamMap({ view }));
    await settle();
    expect(stripe.shown()).toEqual(parts);
  }
  expect(tabs(el)).toEqual([
    'Purchases',
    'Sales',
    'Payouts',
    'Account details',
    'Tax forms',
    'Application *',
  ]);
  // One sign-in at Stripe for all of them.
  expect(stripe.init).toHaveBeenCalledTimes(1);
  expect(stripe.logout).not.toHaveBeenCalled();
  fixture.destroy();
  expect(stripe.logout).toHaveBeenCalledTimes(1);
});

it('says why a part of Stripe stays empty, and loads it again on refresh', async () => {
  const stripe = stubStripe();
  const { page, ready, http, el, settle } = setup({ view: 'payouts' });
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'ready' });
  await settle();
  const read = stripe.init.mock.calls[0][0].fetchClientSecret();
  http
    .expectOne(base + '/session')
    .flush({ code: 'sign-in-needed' }, { status: 403, statusText: 'Forbidden' });
  await expect(read).rejects.toBeTruthy();
  await settle();
  expect(el.querySelector('[role=status]')!.textContent).toContain('Sign in again');
  expect(page.signInNeeded()).toBe(true);
  expect(stripe.logout).toHaveBeenCalledTimes(1);
  stripe.shown();
  void page.refresh();
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'ready' });
  await settle();
  expect(stripe.shown()).toEqual(['notification-banner', 'payouts']);
});

it('sends a seller to the first thing that is still missing', async () => {
  const { page, ready, sales } = setup({ view: 'sell' });
  await ready();
  const steps = [
    [{ creatorProgram: program }, 'application'],
    [{ creatorProgram: approved, payoutStatus: 'not-started' }, 'payouts'],
    [{ creatorProgram: approved, creator: true, payoutStatus: 'needs-attention' }, 'payouts'],
    [{ creatorProgram: approved, creator: true, payoutStatus: 'ready' }, 'sales'],
  ] as const;
  for (const [state, tab] of steps) {
    void page.refresh();
    await (tab === 'sales' ? sales : ready)(state);
    expect(page.tab()).toBe(tab);
  }
});

it('treats a return URL as untrusted and formats zero-decimal amounts', async () => {
  const { page, ready, el } = setup({ order: purchase.id.replaceAll('-', '') });
  expect(page.returned()).toBe(purchase.id);
  await ready({ orders: [{ ...purchase, entitled: false }] });
  expect(el.textContent).toContain('Access inactive');
  expect(page.money(1200, 'jpy')).toBe(
    new Intl.NumberFormat(undefined, { style: 'currency', currency: 'JPY' }).format(1200)
  );
  expect(page.money(1200, 'usd')).toBe(
    new Intl.NumberFormat(undefined, { style: 'currency', currency: 'USD' }).format(12)
  );
});

it('shows the receipt instead of the offers after a payment, and looks again until it is confirmed', async () => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  try {
    const { http, el, fixture } = setup({ order: purchase.id.replaceAll('-', '') });
    const wait = async (ms: number) => {
      await vi.advanceTimersByTimeAsync(ms);
      fixture.detectChanges();
    };
    const pending = { ...data, orders: [{ ...purchase, gross: null, entitled: false }] };
    http.expectOne(base).flush(pending);
    await wait(0);
    expect(el.querySelector('#offers')).toBeNull();
    expect(el.textContent).toContain('Stripe is confirming your payment');
    await wait(2000);
    http.expectOne(base).flush(null, { status: 429, statusText: 'Too Many Requests' });
    await wait(1);
    expect(el.textContent).toContain('Stripe is confirming your payment');
    await wait(2000);
    const paid = { ...purchase, paid_at: new Date().toISOString() };
    http.expectOne(base).flush({ ...data, orders: [paid] });
    await wait(1);
    expect(el.textContent).toContain('Payment received.');
    expect(el.textContent).toContain('Access active');
    await wait(600_000);
    http.expectNone(base);
  } finally {
    vi.useRealTimers();
  }
});

it('keeps commerce available but drops a stale operator flag on delegated installations', async () => {
  const { el, ready, http } = setup({}, true, true);
  await ready({ admin: true });
  expect(el.querySelector('app-marketplace-operator')).toBeNull();
  expect(el.textContent).toContain('A short story');
  http.expectNone(base + '/operator');
});

it('never exposes operator records to buyers and asks operators for a fresh login on demand', async () => {
  const { page, ready, fixture, http, el, login } = setup({ view: 'review' });
  await ready();
  expect(el.querySelector('app-marketplace-operator')).toBeNull();
  void page.refresh();
  await ready({ admin: true });
  const panel: MarketplaceOperator = fixture.debugElement.query(
    By.directive(MarketplaceOperator)
  ).componentInstance;
  http.expectNone(base + '/operator');
  const loading = panel.load();
  http
    .expectOne(base + '/operator')
    .flush({ code: 'sign-in-needed' }, { status: 403, statusText: 'Forbidden' });
  await loading;
  fixture.detectChanges();
  expect(panel.review()).toBeNull();
  el.querySelector<HTMLButtonElement>('app-marketplace-operator .btn-primary')!.click();
  expect(login).toHaveBeenCalledExactlyOnceWith(TestBed.inject(Router).url, {
    reauthenticate: true,
  });
});

/** The operator's panel with this queue loaded. */
async function review(queue: object[]) {
  const context = setup({ view: 'review' });
  await context.ready({ admin: true });
  const panel: MarketplaceOperator = context.fixture.debugElement.query(
    By.directive(MarketplaceOperator)
  ).componentInstance;
  const answer = async (entries: object[], requests: object[] = []) => {
    context.http.expectOne(base + '/operator').flush({ queue: entries, orders: [], requests });
    await context.settle();
  };
  void panel.load();
  await answer(queue);
  const button = (label: string) =>
    [...context.el.querySelectorAll('button')].find((b) => b.textContent?.trim() === label);
  const press = async (label: string) => {
    button(label)!.click();
    await context.settle();
  };
  return { ...context, panel, answer, button, press };
}

it('requires a recorded decision to close a refund request without moving money', async () => {
  const { press, button, panel, http, settle, answer, el, fixture } = await review([
    {
      kind: 'refund-request',
      reference: 'ch_1',
      order_id: purchase.id,
      since: '2026-12-01T00:00:00Z',
    },
  ]);
  await press('Close request');
  expect(button('Confirm closure')!.disabled).toBe(true);
  expect(el.textContent).toContain('No money moves');
  const reason = el.querySelector<HTMLInputElement>('#decision-reason')!;
  reason.value = '  Reviewed in Stripe  ';
  reason.dispatchEvent(new Event('input'));
  await settle();
  button('Confirm closure')!.click();
  const request = http.expectOne(base + '/operator/refund-requests/ch_1/resolve');
  expect(request.request.body).toEqual({ reason: 'Reviewed in Stripe' });
  request.flush({});
  await new Promise((resolve) => setTimeout(resolve));
  await answer([]);
  expect(panel.review()!.queue).toEqual([]);
  fixture.destroy();
});

const move = '65bbb1bf-ea91-422d-8d0a-48628853789e';
const held = {
  label: 'Membership',
  reason: 'overlap',
  currency: 'usd',
  gross: 1500,
  refunded: 0,
  disputed: 0,
  creatorShare: 1300,
  transferred: 0,
  revision: 4,
};
const payment = (overrides: object = {}) => ({
  kind: 'payment',
  reference: 'ch_1',
  order_id: purchase.id,
  since: '2026-12-01T00:00:00Z',
  attempts: 0,
  payment: { ...held, ...overrides },
});

it.each([
  ['event', 'Retry event', 'Confirm retry', 'events/evt_1/retry', 'evt_1', ''],
  ['movement', 'Match by ID', 'Verify and match', 'moves/' + move + '/confirm', move, 'tr_example'],
  [
    'checkout',
    'Recover checkout',
    'Verify and match',
    'orders/' + purchase.id + '/recover',
    'unmatched',
    'cs_example',
  ],
])(
  'checks %s against the loaded queue and refreshes the audit log',
  async (kind, open, confirm, endpoint, reference, id) => {
    const { panel, press, button, answer, settle, http, el, fixture } = await review([
      { kind, reference, order_id: purchase.id, since: '2026-12-01T00:00:00Z', attempts: 3 },
    ]);
    await panel.submit(panel.review()!.queue[0]);
    await press(open);
    if (id) {
      expect(button(confirm)!.disabled).toBe(true);
      const input = el.querySelector<HTMLInputElement>('#provider-id')!;
      input.value = id;
      input.dispatchEvent(new Event('input'));
      await settle();
    }
    button(confirm)!.click();
    button(confirm)!.click();
    const request = http.expectOne({ method: 'POST', url: base + '/operator/' + endpoint });
    expect(request.request.body).toEqual(id ? { providerId: id } : {});
    request.flush({});
    await new Promise((resolve) => setTimeout(resolve));
    await answer(
      [],
      [
        {
          seq: 1,
          actor: 'operator',
          reference,
          action: 'verified-record',
          note: 'Checked by hand',
          created_at: '2026-12-01T00:00:00Z',
        },
      ]
    );
    expect(el.textContent).toContain('verified-record');
    expect(el.textContent).toContain('Checked by hand');
    expect(panel.providerId).toBe('');
    expect(panel.selected()).toBeNull();
    fixture.destroy();
  }
);

it.each([
  ['Release', 'Release payment', 'release', 'The creator gets $13.00', 'Payment released.'],
  [
    'Refund buyer',
    'Refund buyer',
    'refund',
    'The buyer gets $15.00 back',
    'Refund sent to Stripe.',
  ],
])(
  'sends the decision to %s a held payment with its reason and revision',
  async (open, confirm, path, effect, receipt) => {
    const { press, button, answer, settle, http, el, fixture } = await review([payment()]);
    expect(el.textContent).toContain('The buyer paid twice for the same access.');
    await press(open);
    expect(el.textContent).toContain(effect);
    expect(button(confirm)!.disabled).toBe(true);
    const reason = el.querySelector<HTMLInputElement>('#decision-reason')!;
    reason.value = ' Agreed with the buyer ';
    reason.dispatchEvent(new Event('input'));
    await settle();
    await press(confirm);
    const request = http.expectOne({
      method: 'POST',
      url: base + '/operator/payments/ch_1/' + path,
    });
    expect(request.request.body).toEqual({ revision: 4, reason: 'Agreed with the buyer' });
    request.flush(null);
    await new Promise((resolve) => setTimeout(resolve));
    await answer([]);
    expect(el.textContent).toContain(receipt);
    fixture.destroy();
  }
);

it('offers no decision on an open refund, and no second refund of a refunded payment', async () => {
  const { panel, button, el, fixture } = await review([payment({ reason: 'pending' })]);
  expect(el.textContent).toContain('still open at Stripe');
  expect(button('Release')).toBeUndefined();
  expect(button('Refund buyer')).toBeUndefined();
  const refunded = payment({ reason: 'recovery', refunded: 1500 }) as unknown as Parameters<
    typeof panel.actions
  >[0];
  expect(panel.actions(refunded)).toEqual(['release']);
  fixture.destroy();
});

it('says what a refused decision means and what a missing transfer leads to', async () => {
  const { panel, press, answer, settle, http, el, fixture } = await review([
    {
      kind: 'movement',
      reference: move,
      order_id: purchase.id,
      since: '2026-12-01T00:00:00Z',
      attempts: 0,
    },
  ]);
  await press('Look it up in Stripe');
  await press('Look it up');
  http.expectOne(base + '/operator/moves/' + move + '/check').flush({ found: false });
  await new Promise((resolve) => setTimeout(resolve));
  await answer([payment({ reason: 'refused' })]);
  expect(el.textContent).toContain('The transfer isn’t in Stripe.');
  await press('Release');
  panel.note = 'Send it';
  void panel.submit(panel.review()!.queue[0]);
  http
    .expectOne(base + '/operator/payments/ch_1/release')
    .flush(
      { code: 'payment-changed', detail: 'This payment changed since you loaded it.' },
      { status: 409, statusText: 'Conflict' }
    );
  await settle();
  expect(panel.message()).toBe('This payment changed since you loaded it.');
  expect(panel.review()).toBeNull();
  fixture.destroy();
});

it('returns the buyer to the configured product prompt on an expired check without redirecting a tip', async () => {
  const { page, ready, http, redirect, fixture, el } = setup();
  await ready();
  for (const item of page.offers()) {
    const checkout = page.checkout(item);
    http
      .expectOne(base + '/checkout')
      .flush(
        { code: 'product-check-required', link: 'https://other.example.org/' },
        { status: 403, statusText: 'Forbidden' }
      );
    await checkout;
    fixture.detectChanges();
    if (item.kind === 'tip') {
      expect(page.reopen()).toBeNull();
      expect(page.message()).not.toContain('15 minutes');
    } else {
      expect(el.textContent).toContain('Reopen Ayrport');
      expect(el.textContent).toContain('15 minutes');
      expect(el.querySelector('a[href="https://read.example.org/"]')).not.toBeNull();
    }
    sessionStorage.removeItem('market.attempt.acc_ada.' + item.id + '.' + item.revision);
  }
  expect(redirect).not.toHaveBeenCalled();
});

const listed = {
  ...offer,
  id: 'listing-c',
  termsVersion: 'hosted-v1',
  license: 'Personal license. Request a refund within 14 days.',
};

/** Which steps of a seller are done, and which is next. */
const steps = (el: Element) =>
  [...el.querySelectorAll('app-seller-steps li')].map((step) =>
    step.querySelector('.sr-only') ? 'done' : (step.getAttribute('aria-current') ?? '')
  );

it('accepts a US seller application without an invitation and waits for operator approval before enrollment', async () => {
  const { el, ready, http, settle } = setup({ view: 'sell' });
  await ready({ creatorProgram: program, countries: [] });
  expect(steps(el)).toEqual(['step', '', '']);
  expect(el.textContent).toContain('$0.99 to $199.99 USD');
  expect(el.textContent).toContain('10% platform fee');
  expect(el.textContent).toContain('$25.00');
  expect(el.textContent).not.toContain('Set up payouts');
  const apply = el.querySelector<HTMLButtonElement>('[data-testid=apply]')!;
  expect(apply.disabled).toBe(true);
  const details = el.querySelector('textarea')!;
  details.value = '  We write original poetry.  ';
  details.dispatchEvent(new Event('input'));
  const checks = el.querySelectorAll<HTMLInputElement>('input[type=checkbox]');
  checks[0].click();
  checks[1].click();
  await settle();
  expect(apply.disabled).toBe(true);
  checks[2].click();
  await settle();
  expect(apply.disabled).toBe(false);
  apply.click();
  apply.click();
  const request = http.expectOne(base + '/apply');
  expect(request.request.body).toEqual({
    terms: program.terms,
    termsUrl: program.termsUrl,
    policyRevision: program.policy.revision,
    revision: 0,
    adult: true,
    country: 'US',
    ownsRights: true,
    acceptsTerms: true,
    description: 'We write original poetry.',
  });
  request.flush({ submitted: true });
  await settle();
  await ready({ creatorProgram: { ...program, application: pending }, countries: [] });
  expect(el.textContent).toContain('You get an email once it is decided');
  expect(steps(el)).toEqual(['done', 'step', '']);
  expect(el.querySelector('textarea')).toBeNull();
  expect(el.textContent).not.toContain('Set up payouts');
});

it('says that no real money moves only in test mode', async () => {
  const { page, el, ready, settle } = setup({ view: 'sell' });
  await ready({ creatorProgram: program, test: true });
  expect(el.textContent).toContain('No real payments or payouts');
  void page.refresh();
  await settle();
  await ready({ creatorProgram: program, test: false });
  expect(el.textContent).not.toContain('No real payments or payouts');
});

it('shows a creator their sales by month', async () => {
  const { el, ready, http, settle } = setup({ view: 'sales' });
  await ready({
    creatorProgram: { ...program, application: { ...pending, status: 'approved' } },
    creator: true,
    test: false,
  });
  const month = {
    month: '2026-12',
    kind: 'sale',
    region: 'US-WA',
    currency: 'usd',
    payments: 2,
    net: 4000,
    tax: 422,
    returned: 0,
    share: 3424,
  };
  http
    .expectOne(base + '/statement')
    .flush([month, { ...month, kind: 'tip', region: null, payments: 1, net: 500, tax: 0 }]);
  await settle();
  const rows = [...el.querySelectorAll('app-seller-statement tbody tr')].map((row) =>
    [...row.querySelectorAll('td')].map((cell) => cell.textContent!.trim())
  );
  expect(rows).toEqual([
    ['December 2026', 'Sales', 'US-WA', '2', '$40.00', '$4.22', '$0.00', '$34.24'],
    ['December 2026', 'Tips', 'None due', '1', '$5.00', '$0.00', '$0.00', '$34.24'],
  ]);
});

it('requires the current policy and agreement address before submitting', async () => {
  const { page, http, ready } = setup({ view: 'sell' });
  await ready({ creatorProgram: program });
  const application = {
    terms: program.terms,
    termsUrl: program.termsUrl,
    policyRevision: program.policy.revision,
    revision: 0,
    country: 'US' as const,
    adult: true,
    ownsRights: true,
    acceptsTerms: true,
    description: 'We write original poetry.',
  };
  await page.apply({ ...application, termsUrl: 'https://accounts.example/old' });
  await page.apply({ ...application, policyRevision: 0 });
  http.expectNone(base + '/apply');
});

it('offers revised applications after a decline or stale terms, never after a suspension', async () => {
  const { page, el, ready } = setup({ view: 'sell' });
  const answer = async (status: string, terms = program.terms) => {
    await ready({
      creatorProgram: {
        ...program,
        application: { ...pending, status, terms, reason: 'Review required.' },
      },
      countries: status === 'approved' && terms === program.terms ? ['US'] : [],
    });
  };
  await answer('declined');
  expect(el.textContent).toContain('Review required.');
  expect(el.querySelector('textarea')).toBeTruthy();
  void page.refresh();
  await answer('approved', 'older');
  expect(el.querySelector('textarea')).toBeTruthy();
  void page.refresh();
  await answer('suspended', 'older');
  expect(el.querySelector('textarea')).toBeNull();
  expect(el.textContent).toContain('Selling suspended');
  void page.refresh();
  await answer('approved');
  expect(el.querySelector('textarea')).toBeNull();
  expect(el.textContent).toContain('Set up payouts');
});

it('returns expired creator tips and changed sales to a trusted title for a fresh quote', async () => {
  const resource = 'title-' + purchase.id.replaceAll('-', '');
  const { page, ready, http, fixture, el, query, redirect } = setup({
    product: 'ayrport',
    resource,
    artifact: 'story',
  });
  const expected = 'https://read.example.org/stories/' + purchase.id;
  await ready({ offers: [] });
  expect(el.querySelector<HTMLAnchorElement>('a[href*="/stories/"]')?.href).toBe(expected);
  query.next(convertToParamMap({ product: 'ayrport', resource, artifact: '//other.example.org' }));
  expect(page.requestedTitle()).toBeNull();
  for (const [kind, code] of [
    ['tip', 'product-check-required'],
    ['sale', 'offer-changed'],
  ]) {
    void page.refresh();
    await ready({ offers: [{ ...listed, kind, resource, artifactType: 'story' }] });
    const item = page.offers()[0];
    page.accepted.set(item);
    page.licensed.set(item);
    const checkout = page.checkout(item);
    http
      .expectOne(base + '/checkout')
      .flush({ code, link: 'https://other.example.org/' }, { status: 409, statusText: 'Conflict' });
    await checkout;
    fixture.detectChanges();
    expect(page.reopen()).toBe(expected);
    expect(page.accepted()).toBeNull();
    expect(page.store()).toBeNull();
    expect(page.message()).toContain('15 minutes');
    sessionStorage.removeItem('market.attempt.acc_ada.listing-c.2.' + listed.termsVersion);
  }
  expect(redirect).not.toHaveBeenCalled();
});

it('binds adult consent to the displayed offer and terms version, clearing it on refresh', async () => {
  const { el, ready, http, settle, page } = setup({ offer: listed.id });
  await ready({ offers: [listed] });
  const button = () => el.querySelector<HTMLButtonElement>('[data-offer]')!;
  expect(button().disabled).toBe(true);
  expect(el.textContent).toMatch(/\$15\.00\s+plus tax/);
  expect(el.textContent).toContain(listed.license);
  await page.checkout(page.offers()[0]);
  http.expectNone(base + '/checkout');
  const [license, adult] = el.querySelectorAll<HTMLInputElement>('input[type=checkbox]');
  expect(license.closest('label')?.textContent).toContain('license to use this work');
  license.click();
  await settle();
  expect(button().disabled).toBe(true);
  adult.click();
  await settle();
  expect(button().disabled).toBe(false);
  button().click();
  const checkout = http.expectOne(base + '/checkout');
  expect(checkout.request.body).toMatchObject({
    offer: listed.id,
    revision: listed.revision,
    adult: true,
    country: 'US',
    termsVersion: listed.termsVersion,
  });
  checkout.flush({ url: 'https://checkout.stripe.com/c/pay/test' });
  await settle();
  void page.refresh();
  await ready({ offers: [{ ...listed, termsVersion: 'hosted-v2' }] });
  expect(button().disabled).toBe(true);
  sessionStorage.removeItem('market.attempt.acc_ada.listing-c.2.' + listed.termsVersion);
});

it('opens active licenses from paged library receipts and tracks requests by receipt', async () => {
  const { page, el, ready, http, settle } = setup();
  await ready();
  const book = {
    ...purchase,
    kind: 'sale',
    label: 'Midnight',
    recurring: false,
    license: listed.license,
    terms_version: listed.termsVersion,
    resource: 'title-' + purchase.id.replaceAll('-', ''),
    product: 'ayrport',
    artifact_type: 'poem',
    paid_at: '2026-12-18T13:22:14Z',
    refund_days: 14,
    receipt: 'unique',
  };
  const first = page.loadLibrary();
  http
    .expectOne(base + '/library?includeTips=true')
    .flush(Array.from({ length: 50 }, (_, i) => ({ ...book, id: 'order' + i, entitled: i === 0 })));
  await first;
  await settle();
  expect(el.querySelectorAll('#orders + div ~ article a')).toHaveLength(1);
  expect(el.querySelector('article a')?.getAttribute('href')).toBe(
    'https://read.example.org/poetry/' + purchase.id
  );
  expect(el.textContent).toContain('Full refund request deadline');
  const order = page.library()![0];
  expect(page.titleUrl({ ...order, resource: 'title-../../admin' })).toBeNull();
  expect(page.titleUrl({ ...order, product: 'other' })).toBeNull();
  const button = [...el.querySelectorAll('button')].find(
    (b) => b.textContent.trim() === 'Older purchases and tips'
  )!;
  button.click();
  http
    .expectOne(base + '/library?after=order49&includeTips=true')
    .flush([{ ...book, refund_requested_at: '2026-12-19T13:22:14Z' }]);
  await settle();
  expect(el.textContent).toContain('Refund requested');
  expect(page.canAct(page.library()![0], 'refund-request')).toBe(false);
});

describe('buyer order support', () => {
  const paid = {
    ...purchase,
    kind: 'sale',
    recurring: false,
    artifact_type: 'game',
    receipt: 'receipt',
    paid_at: '2026-12-18T13:22:14Z',
    entitled: false,
  };
  const support = {
    status: 'open',
    reason: 'delivery',
    revision: 1,
    response: null,
    due_at: '2027-01-03T10:00:00Z',
  };
  const route = { url: base + '/orders/' + paid.id + '/support', method: 'POST' };
  function enterMessage(el: HTMLElement, value: string) {
    const note = el.querySelector<HTMLInputElement>('app-order-support input')!;
    note.value = value;
    note.dispatchEvent(new Event('input'));
  }

  it('opens a delivery case from a historical receipt and refreshes the same library page', async () => {
    const { el, page, http, ready, settle } = setup();
    await ready({ acceptOrders: false });
    void page.loadLibrary('old');
    http.expectOne(base + '/library?after=old&includeTips=true').flush([paid]);
    await settle();
    el.querySelector<HTMLButtonElement>('app-order-support button')!.click();
    await settle();
    const topic = el.querySelector<HTMLSelectElement>('app-order-support select')!;
    topic.value = 'delivery';
    topic.dispatchEvent(new Event('change'));
    const submit = el.querySelector<HTMLButtonElement>('app-order-support .btn-primary')!;
    for (const invalid of ['         short', 'x'.repeat(501), 'access\tdenied']) {
      enterMessage(el, invalid);
      await settle();
      expect(submit.disabled).toBe(true);
    }
    enterMessage(el, '  My game is locked.  ');
    await settle();
    submit.click();
    submit.click();
    const request = http.expectOne(route);
    expect(request.request.body).toEqual({
      reason: 'delivery',
      message: 'My game is locked.',
      revision: 0,
    });
    request.flush(null, { status: 202, statusText: 'Accepted' });
    await settle();
    await ready({ acceptOrders: false });
    http.expectOne(base + '/library?after=old&includeTips=true').flush([{ ...paid, support }]);
    await settle();
    expect(el.textContent).toContain('Your request is under review');
    expect(el.textContent).toContain('Response due');
    expect(el.textContent).toContain('Request a refund');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });

  it('only offers payment help for tips and handles stale requests without resending', async () => {
    const { el, page, http, ready, settle } = setup();
    await ready();
    void page.loadLibrary('older');
    http
      .expectOne(base + '/library?after=older&includeTips=true')
      .flush([{ ...paid, kind: 'tip' }]);
    await settle();
    expect(el.textContent).toContain('All purchases and tips');
    expect(el.textContent).toContain('Tip sent');
    el.querySelector<HTMLButtonElement>('app-order-support button')!.click();
    await settle();
    expect(el.querySelector('app-order-support select')).toBeNull();
    enterMessage(el, 'I was charged twice.');
    await settle();
    el.querySelector<HTMLButtonElement>('app-order-support .btn-primary')!.click();
    const request = http.expectOne(route);
    expect(request.request.body).toEqual({
      reason: 'purchase',
      message: 'I was charged twice.',
      revision: 0,
    });
    request.flush({ code: 'support-changed' }, { status: 409, statusText: 'Conflict' });
    await settle();
    expect(el.textContent).toContain('Your support request changed');
    expect(el.textContent).not.toContain('Support request submitted');
  });

  it('confirms acceptance even when the order refresh fails', async () => {
    const { page, el, http, ready, settle } = setup();
    await ready({ orders: [paid] });
    const done = page.requestSupport(page.store()!.orders[0], {
      reason: 'purchase',
      message: 'I was charged twice.',
      revision: 0,
    });
    http.expectOne(route).flush(null, { status: 202, statusText: 'Accepted' });
    await settle();
    http.expectOne(base).flush({}, { status: 403, statusText: 'Forbidden' });
    await done;
    await settle();
    expect(el.textContent).toContain('Support request submitted.');
    expect(el.textContent).toContain('Refresh to see the latest status.');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });

  it.each(['open', 'escalated'])(
    'lets a buyer add details once to an automatic %s case',
    async (status) => {
      const { el, http, ready, settle } = setup();
      const issue = { ...support, status, revision: 3, can_add_details: true };
      await ready({ orders: [{ ...paid, support: issue }] });
      const add = el.querySelector<HTMLButtonElement>('app-order-support button')!;
      expect(add.textContent).toContain('Add details');
      add.click();
      await settle();
      expect(el.textContent).toContain('original response deadline stays the same');
      expect(el.querySelector('app-order-support select')).toBeNull();
      enterMessage(el, 'The game stopped loading after checkout.');
      await settle();
      el.querySelector<HTMLButtonElement>('app-order-support .btn-primary')!.click();
      const request = http.expectOne(route);
      expect(request.request.body).toEqual({
        reason: 'details',
        message: 'The game stopped loading after checkout.',
        revision: 3,
      });
      request.flush(null, { status: 202, statusText: 'Accepted' });
      await settle();
      await ready({
        orders: [{ ...paid, support: { ...issue, revision: 4, can_add_details: false } }],
      });
      expect(el.textContent).toContain('Details submitted.');
      expect(el.textContent).toContain('Response due');
      expect(el.querySelector('app-order-support button')).toBeNull();
    }
  );

  it('shows the buyer response as text and sends one appeal at the resolved revision', async () => {
    const { el, http, ready, settle } = setup();
    const decision = {
      ...support,
      due_at: null,
      response: '<b>Access restored</b>',
      revision: 4,
      status: 'resolved',
    };
    await ready({ orders: [{ ...paid, support: decision }] });
    expect(el.textContent).toContain(decision.response);
    expect(el.querySelector('app-order-support b')).toBeNull();
    expect(el.textContent).not.toContain('Response due');
    const appeal = el.querySelector<HTMLButtonElement>('app-order-support button')!;
    expect(appeal.textContent).toContain('Appeal decision');
    appeal.click();
    await settle();
    enterMessage(el, 'Access is still missing.');
    await settle();
    el.querySelector<HTMLButtonElement>('app-order-support .btn-primary')!.click();
    const request = http.expectOne(route);
    expect(request.request.body).toEqual({
      reason: 'appeal',
      message: 'Access is still missing.',
      revision: 4,
    });
    request.flush(null, { status: 202, statusText: 'Accepted' });
    await settle();
    await ready({
      orders: [{ ...paid, support: { ...decision, revision: 5, status: 'appealed' } }],
    });
    expect(el.textContent).toContain('Your appeal is under review');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });

  it('shows only a generic open or closed notice to the seller of that order', async () => {
    const { el, sales, query, settle } = setup({ view: 'sales' });
    const sale = {
      ...paid,
      buyer: false,
      creator: true,
      payable: 0,
      transferred: 0,
      support: { ...support, status: 'escalated', response: 'Private buyer response' },
    };
    await sales({
      orders: [
        { ...sale, support_notice: 'open' },
        { ...sale, id: 'tip', kind: 'tip', support_notice: 'closed' },
        { ...sale, id: 'other', creator: false, support_notice: 'open' },
        { ...sale, id: 'none', support_notice: null },
        { ...paid, id: 'bought', creator: true, support_notice: 'closed' },
      ],
    });
    const orders = el.querySelectorAll('article');
    expect(orders[0].textContent).toContain('A support case is open for this order.');
    expect(orders[1].textContent).toContain('The support case for this order is closed.');
    expect(orders).toHaveLength(4);
    for (const row of [...orders].slice(2)) expect(row.textContent).not.toContain('support case');
    expect(el.querySelector('app-order-support')).toBeNull();
    expect(el.textContent).not.toContain('Private buyer response');
    expect(el.textContent).not.toContain('escalated');
    expect(el.textContent).not.toContain('Response due');
    query.next(convertToParamMap({}));
    await settle();
    expect(el.textContent).not.toContain('support case');
    expect(el.querySelectorAll('app-order-support')).toHaveLength(1);
  });

  it('keeps cases private to paid creator buyers and prevents repeat appeals', async () => {
    const { el, ready } = setup();
    await ready({
      orders: [
        {
          ...paid,
          buyer: false,
          payable: 0,
          transferred: 0,
          support: { ...support, response: 'Buyer only' },
        },
        { ...paid, id: 'legacy', artifact_type: null },
        { ...paid, id: 'no-receipt', receipt: null },
        { ...paid, id: 'pending', paid_at: null },
        { ...paid, id: 'escalated', support: { ...support, status: 'escalated' } },
        {
          ...paid,
          id: 'final',
          support: { ...support, status: 'final', due_at: null, can_add_details: true },
        },
      ],
    });
    expect(el.querySelectorAll('app-order-support')).toHaveLength(2);
    expect(el.textContent).not.toContain('Buyer only');
    expect(el.textContent).toContain('escalated for further review');
    expect(el.textContent).toContain('support decision is final');
    expect(el.textContent).toContain('For a new problem, contact');
    expect(el.textContent).toContain('operator support');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });
});

it('hides the refund action and deadline after a final chargeback or combined remedy', async () => {
  const { el, ready } = setup();
  const sale = {
    ...purchase,
    kind: 'sale',
    recurring: false,
    license: listed.license,
    paid_at: '2026-12-18T13:22:14Z',
    refund_days: 14,
    receipt: 'receipt',
  };
  await ready({
    orders: [
      { ...sale, refund_status: 'chargeback' },
      { ...sale, id: 'combined', refund_status: 'reconciled', refunded: 700, remedy_total: 1000 },
    ],
  });
  expect(el.textContent).toContain('returned in full through a dispute');
  expect(el.textContent).toContain('refund and dispute together covered the full payment');
  expect(
    Array.from(el.querySelectorAll('button')).map((button) => button.textContent?.trim())
  ).not.toContain('Request a refund');
  expect(el.textContent).not.toContain('Full refund request deadline');
});

it('shows a reopened refund with its original guarantee and no duplicate request', async () => {
  const { el, ready } = setup();
  await ready({
    orders: [
      {
        ...purchase,
        kind: 'sale',
        recurring: false,
        refund_requested_at: '2026-12-19T13:22:14Z',
        refund_status: 'reopened',
        refund_guaranteed: true,
      },
    ],
  });
  expect(el.textContent).toContain('under review again');
  expect(el.textContent).toContain('original full refund guarantee still applies');
  expect(el.textContent).not.toContain('Request a refund');
});

it('shows a creator the separate deductions, earnings and transfer timing', async () => {
  const { el, sales } = setup({ view: 'sales' });
  await sales({
    orders: [
      {
        ...purchase,
        kind: 'sale',
        recurring: false,
        buyer: false,
        processing_fee: 59,
        platform_fee: 100,
        payable: 841,
        transferred: 0,
        release_at: '2027-01-02T18:20:04Z',
      },
    ],
  });
  expect(el.textContent).toContain('Platform fee $1.00');
  expect(el.textContent).toContain('Processing fee $0.59');
  expect(el.textContent).toContain('Creator share $8.41');
  expect(el.textContent).toContain('Eligible for release');
  expect(el.textContent).not.toContain('Request a refund');
});

it('shows payout recovery steps for an approved creator and refreshes readiness', async () => {
  const { page, el, ready } = setup({ view: 'payouts' });
  await ready({ creatorProgram: approved, creator: true, payoutStatus: 'needs-attention' });
  expect(el.textContent).toContain('Your payout setup isn’t finished');
  expect(steps(el)).toEqual(['done', 'done', 'step']);
  // Stripe has no Express page for a seller who hasn't finished.
  expect(el.textContent).not.toContain('Open Stripe Express');
  void page.refresh();
  await ready({ creatorProgram: approved, creator: true, payoutStatus: 'unavailable' });
  expect(el.textContent).toContain('Refresh to check again before selling');
  void page.refresh();
  await ready({ creatorProgram: approved, creator: true, payoutStatus: 'ready' });
  expect(steps(el)).toEqual([]);
  expect(el.textContent).toContain('Your payout account is ready.');
  expect(el.textContent).toContain('Open Stripe Express');
  expect(el.textContent).not.toContain('isn’t finished');
  void page.refresh();
  await ready({
    creatorProgram: { ...program, application: { ...pending, status: 'suspended' } },
    payoutStatus: 'suspended',
    countries: [],
  });
  expect(steps(el)).toEqual([]);
  expect(el.textContent).toContain('Your payouts are on hold.');
  expect(el.textContent).not.toContain('Set up payouts');
});
