import { HttpTestingController } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, Params, provideRouter, Router } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { CONFIRMATION_WAITS_MS } from '@/core/billing/confirmation-waits';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { provideTestAppConfig, testProduct } from '@/core/config/app-config.testing';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe, testPersonal } from '@/core/services/workspace.testing';
import {
  MarketplacePage,
  MARKETPLACE_REDIRECT,
  RECEIPT_TAB,
  stripeDestination,
} from './marketplace.page';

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
  purchases: [],
  memberships: [],
  sales: [],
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

function setup(
  params: Params = {},
  { enabled = true, selling = false, marketplaceDelegated = false, supportOrigin = '' } = {}
) {
  const query = new BehaviorSubject(convertToParamMap(params));
  const redirect = vi.fn();
  const show = vi.fn();
  const openTab = vi.fn(() => show);
  const auth = new StubAuthProvider().signIn();
  const login = vi.spyOn(auth, 'login');
  TestBed.configureTestingModule({
    imports: [MarketplacePage],
    providers: [
      provideTestApi(),
      provideRouter([]),
      provideTestAppConfig({
        marketplace: enabled,
        billing: true,
        marketplaceDelegated,
        supportOrigin,
        products: [testProduct('ayrport', 'Ayrport', { appUrl: 'https://read.example.org/' })],
      }),
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: query.value }, queryParamMap: query },
      },
      {
        provide: WorkspaceStore,
        useValue: { me: signal(testMe()), personal: signal(testPersonal()) },
      },
      provideStubAuth(auth),
      { provide: MARKETPLACE_REDIRECT, useValue: redirect },
      { provide: RECEIPT_TAB, useValue: openTab },
    ],
  });
  const fixture = TestBed.createComponent(MarketplacePage);
  fixture.componentRef.setInput('selling', selling);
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
  /** The page reads one order again after something was asked for it. */
  const again = async (...payments: object[]) => {
    http.expectOne(base + '/orders/' + purchase.id).flush(payments);
    await settle();
  };
  /** Clicks the button with these words, wherever it is on the page. */
  const click = async (label: string) => {
    [...el.querySelectorAll('button')].find((b) => b.textContent!.trim() === label)!.click();
    await settle();
  };
  const buttons = () => [...el.querySelectorAll('button')].map((b) => b.textContent!.trim());
  return {
    page: fixture.componentInstance,
    el,
    again,
    click,
    buttons,
    query,
    http,
    redirect,
    openTab,
    show,
    login,
    ready,
    fixture,
    settle,
  };
}

/** The page of a seller, with the tab that a link names. */
const sellerPage = (view?: string) => setup(view ? { view } : {}, { selling: true });

afterEach(() => {
  TestBed.inject(HttpTestingController).verify();
  sessionStorage.removeItem('market.attempt.acc_ada.read.2');
  vi.unstubAllGlobals();
});

it('does not load a disabled marketplace', () => {
  const { el, http } = setup({}, { enabled: false });
  expect(el.textContent).toContain('unavailable');
  http.expectNone(base);
});

it('shows exactly the offer of a link, and none while buying is paused', async () => {
  const { page, el, query, ready } = setup({
    product: 'ayrport',
    resource: 'story',
    offer: 'read',
  });
  await ready({ acceptOrders: false, offers: [] });
  expect(el.textContent).toContain('Buying is paused');
  void page.refresh();
  await ready();
  expect(page.offers().map((x) => x.id)).toEqual(['read']);
  // Nothing else is on the page then.
  expect(el.querySelector('nav')).toBeNull();
  expect(el.querySelector('h1')!.textContent).toBe('Marketplace');
  expect(el.querySelector('#titles')).toBeNull();
  const old = page.offers()[0];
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

it('keeps what was bought and what was sold apart', async () => {
  const { el, query, ready } = setup();
  await ready({ creator: true, purchases: [purchase], sales: [sold], creatorProgram: approved });
  expect(el.querySelector('h1')!.textContent).toBe('Purchases');
  expect(el.querySelector('nav')).toBeNull();
  expect(el.querySelector('app-seller-steps')).toBeNull();
  expect(el.querySelectorAll('app-purchase-card')).toHaveLength(1);
  // People look for a plan's invoices here too.
  expect(el.querySelector('a[href="/w/ada/billing"]')!.textContent).toBe('Billing');
  // An app that leads here names itself, which is no title to buy.
  query.next(convertToParamMap({ product: 'ayrport', workspace: 'ws_ada' }));
  expect(el.querySelectorAll('app-purchase-card')).toHaveLength(1);
});

it('offers what the operator sells beside the purchases, not the prices of titles seen in an app', async () => {
  const { page, el, ready } = setup();
  await ready({ offers: [offer, listed], acceptOrders: false });
  expect(page.offers().map((x) => x.id)).toEqual(['read']);
  expect(el.querySelector<HTMLButtonElement>('[data-offer="read"]')?.disabled).toBe(true);
  await page.checkout(page.offers()[0]);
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
  // The order may exist by now. An open one is taken up again.
  const known = async (...payments: object[]) => {
    http.expectOne(base + '/orders/' + pending.request.body.attempt).flush(payments);
    await Promise.resolve();
    await new Promise((resolve) => setTimeout(resolve));
  };
  const retry = page.checkout(item);
  http
    .expectOne(base + '/orders/' + pending.request.body.attempt)
    .flush({}, { status: 404, statusText: 'Not Found' });
  await new Promise((resolve) => setTimeout(resolve));
  const next = http.expectOne(base + '/checkout');
  expect(next.request.body).toEqual(pending.request.body);
  next.flush({ url: 'https://checkout.stripe.com/c/pay/test' });
  await retry;
  expect(redirect).toHaveBeenCalledExactlyOnceWith('https://checkout.stripe.com/c/pay/test');
  expect(sessionStorage.getItem('market.attempt.acc_ada.read.2')).toBe(
    pending.request.body.attempt
  );
  const resumed = page.checkout(item);
  await known({ ...purchase, gross: null });
  const back = http.expectOne(base + '/checkout');
  expect(back.request.body).toEqual(pending.request.body);
  back.flush({ url: 'https://checkout.stripe.com/c/pay/test' });
  await resumed;
  const fresh = page.checkout(item);
  await known({ ...purchase, gross: null, closed: true });
  const replacement = http.expectOne(base + '/checkout');
  expect(replacement.request.body.attempt).not.toBe(pending.request.body.attempt);
  replacement.flush({ url: 'https://checkout.stripe.com/c/pay/replacement' });
  await fresh;
});

it('replaces a stale offer with the new price', async () => {
  const { page, el, ready, http, settle } = setup();
  await ready();
  const item = page.offers()[0];
  const first = page.checkout(item);
  http
    .expectOne(base + '/checkout')
    .flush({ code: 'offer-changed' }, { status: 409, statusText: 'Conflict' });
  await settle();
  expect(page.store()).toBeNull();
  await ready({ offers: [{ ...offer, revision: 3 }] });
  await first;
  expect(page.offers()[0].revision).toBe(3);
  expect(el.textContent).toContain('The price or the terms have changed.');
  await page.checkout(item);
});

it('opens the receipt of the payment that was meant in a tab of its own, and closes that without one', async () => {
  const { el, ready, http, click, openTab, show, settle } = setup();
  await ready({ purchases: ['latest', 'older'].map((receipt) => ({ ...purchase, receipt })) });
  const label = 'Receipt for Membership, opens in a new tab';
  await click(label);
  // Before the answer, or the browser would block it.
  expect(openTab).toHaveBeenCalledOnce();
  expect(show).not.toHaveBeenCalled();
  const url = 'https://pay.stripe.com/receipts/payment/test';
  http.expectOne(base + '/receipts/latest').flush({ url });
  await settle();
  expect(show).toHaveBeenLastCalledWith(url);

  await click(label);
  http.expectOne(base + '/receipts/latest').flush({ url: 'https://pay.stripe.com.other.invalid/' });
  await settle();
  expect(show).toHaveBeenLastCalledWith(null);
  expect(el.textContent).toContain('That didn’t work.');
});

it('has no receipt for a checkout that nobody paid', async () => {
  const { el, ready, http, settle } = setup({ order: purchase.id });
  await ready();
  http
    .expectOne(base + '/orders/' + purchase.id)
    .flush([{ ...purchase, gross: null, receipt: null, closed: true }]);
  await settle();
  expect(el.textContent).toContain('This checkout ended without a payment.');
  expect(el.textContent).not.toContain('Receipt');
});

it('asks once before it requests a refund, for the one payment of a membership that was meant', async () => {
  const { el, ready, http, click, again, buttons, settle } = setup();
  const [latest, older] = ['latest', 'older'].map((receipt) => ({ ...purchase, receipt }));
  await ready({ purchases: [latest, older] });
  await click('Request a refund');
  expect(el.textContent).toContain('Ask for your $10.00 back?');
  await click('Keep it');
  await click('Request a refund');
  await click('Send the request');
  http.expectOne(base + '/orders/' + purchase.id + '/refund-request?receipt=latest').flush({});
  await settle();
  await again({ ...latest, refund_requested_at: '2026-12-19T13:22:14Z' }, older);
  expect(el.textContent).toContain('We got your refund request.');
  expect(el.textContent).toContain('You asked for a refund on Dec 19, 2026.');
  expect(buttons().filter((label) => label === 'Request a refund')).toHaveLength(1);
});

it('says that a request arrived even when its new state can’t be read', async () => {
  const { el, ready, http, click, settle } = setup();
  await ready({ purchases: [{ ...purchase, kind: 'sale', receipt: 'one' }] });
  await click('Request a refund');
  await click('Send the request');
  http.expectOne(base + '/orders/' + purchase.id + '/refund-request?receipt=one').flush({});
  await settle();
  http
    .expectOne(base + '/orders/' + purchase.id)
    .flush({}, { status: 403, statusText: 'Forbidden' });
  await settle();
  expect(el.textContent).toContain('We got your refund request. Reload the page');
});

it('shows memberships only to somebody who has one, and cancels after a second yes', async () => {
  const { page, el, ready, http, click, again, buttons } = setup();
  await ready();
  expect(el.textContent).not.toMatch(/membership/i);
  void page.refresh();
  // Its first payment can still be on the way.
  const member = { ...purchase, gross: null, entitled: null, refunded: null };
  await ready({ memberships: [member] });
  expect(el.textContent).toContain('Stripe hasn’t confirmed the first payment yet');
  expect(buttons()).not.toContain('Request a refund');
  await click('Cancel membership');
  http.expectNone(base + '/orders/' + purchase.id + '/cancel');
  await click('Yes, cancel it');
  http.expectOne({ url: base + '/orders/' + purchase.id + '/cancel', method: 'POST' }).flush({});
  await new Promise((resolve) => setTimeout(resolve));
  await again({ ...purchase, ending: true, valid_until: '2027-01-30T10:00:00Z' });
  expect(el.textContent).toContain('Your membership is cancelled.');
  expect(el.textContent).toContain('You have it until Jan 30, 2027.');
  expect(buttons()).not.toContain('Cancel membership');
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
  expect(() => stripeDestination('https://fake.stripe.com/express', 'account')).toThrow();
  expect(() => stripeDestination('https://anything@connect.stripe.com/', 'account')).toThrow();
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
  const { ready, http, el, query, settle, fixture } = sellerPage('payouts');
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'needs-attention' });
  await settle();
  const options = stripe.init.mock.calls[0][0];
  const read = options.fetchClientSecret();
  http.expectOne(base + '/session').flush({ clientSecret: 'test-only' });
  expect(await read).toBe('test-only');
  expect(options.appearance).toHaveProperty('variables.colorText');
  expect(stripe.shown()).toEqual(['account-onboarding']);
  expect(tabs(el)).toEqual(['Sales', 'Payouts *', 'Tax forms', 'Application']);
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
  expect(tabs(el)).toEqual(['Sales', 'Payouts', 'Account details', 'Tax forms', 'Application *']);
  // One sign-in at Stripe for all of them.
  expect(stripe.init).toHaveBeenCalledTimes(1);
  expect(stripe.logout).not.toHaveBeenCalled();
  fixture.destroy();
  expect(stripe.logout).toHaveBeenCalledTimes(1);
});

it('says why a part of Stripe stays empty, and loads it again on refresh', async () => {
  const stripe = stubStripe();
  const { page, ready, http, el, settle } = sellerPage('payouts');
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'ready' });
  await settle();
  const read = stripe.init.mock.calls[0][0].fetchClientSecret();
  http
    .expectOne(base + '/session')
    .flush({ code: 'sign-in-needed' }, { status: 403, statusText: 'Forbidden' });
  await expect(read).rejects.toBeTruthy();
  await settle();
  expect(el.querySelector('[role=status]')!.textContent).toContain('sign in again');
  expect(page.signInNeeded()).toBe(true);
  expect(stripe.logout).toHaveBeenCalledTimes(1);
  stripe.shown();
  void page.refresh();
  await ready({ ...seller, creatorProgram: approved, payoutStatus: 'ready' });
  await settle();
  expect(stripe.shown()).toEqual(['notification-banner', 'payouts']);
});

it('sends a seller to the first thing that is still missing', async () => {
  const { page, el, ready } = sellerPage();
  await ready({ creatorProgram: program, countries: ['US'] });
  // There is nothing to pay out to somebody who never applied.
  // One part needs no tabs.
  expect(tabs(el)).toEqual([]);
  expect(el.querySelector('[data-testid=apply]')).not.toBeNull();
  const steps = [
    [{ creatorProgram: program }, 'application'],
    [{ creatorProgram: approved, payoutStatus: 'not-started' }, 'payouts'],
    [{ creatorProgram: approved, creator: true, payoutStatus: 'needs-attention' }, 'payouts'],
    [{ creatorProgram: approved, creator: true, payoutStatus: 'ready' }, 'sales'],
  ] as const;
  for (const [state, tab] of steps) {
    void page.refresh();
    await ready(state);
    expect(page.tab()).toBe(tab);
  }
});

it('shows the one order of a link, and says so when the account has no such order', async () => {
  const { page, el, http, ready } = setup({ order: purchase.id.replaceAll('-', '') });
  expect(page.returned()).toBe(purchase.id);
  const order = { ...purchase, kind: 'sale', entitled: false, receipt: 'one' };
  http.expectOne(base + '/orders/' + purchase.id).flush([order]);
  await ready({ purchases: [order, { ...order, id: 'another', label: 'Another' }] });
  expect(el.textContent).toContain('You can’t open this any more.');
  expect(el.textContent).not.toContain('Another');
  void page.refresh();
  http
    .expectOne(base + '/orders/' + purchase.id)
    .flush({}, { status: 404, statusText: 'Not Found' });
  await ready();
  expect(el.textContent).toContain('This account has no such order.');
  expect(page.money(1200, 'jpy')).toBe(
    new Intl.NumberFormat(undefined, { style: 'currency', currency: 'JPY' }).format(1200)
  );
  expect(page.money(1200, 'usd')).toBe(
    new Intl.NumberFormat(undefined, { style: 'currency', currency: 'USD' }).format(12)
  );
});

it('shows only the purchase after a payment, and looks again until it is confirmed', async () => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  try {
    const { http, el, fixture } = setup({ order: purchase.id.replaceAll('-', '') });
    const wait = async (ms: number) => {
      await vi.advanceTimersByTimeAsync(ms);
      fixture.detectChanges();
    };
    const order = () => http.expectOne(base + '/orders/' + purchase.id);
    order().flush([{ ...purchase, gross: null, entitled: false }]);
    http.expectOne(base).flush(data);
    await wait(0);
    expect(el.querySelector('#offers')).toBeNull();
    expect(el.textContent).toContain('Stripe is confirming your payment');
    await wait(2000);
    order().flush(null, { status: 429, statusText: 'Too Many Requests' });
    http.expectOne(base).flush(data);
    await wait(1);
    expect(el.textContent).toContain('Stripe is confirming your payment');
    await wait(2000);
    order().flush([{ ...purchase, paid_at: new Date().toISOString() }]);
    http.expectOne(base).flush(data);
    await wait(1);
    expect(el.textContent).toContain('Payment received.');
    await wait(600_000);
    http.expectNone(base);
  } finally {
    vi.useRealTimers();
  }
});

it('says when Stripe takes too long, and that a checkout ended without a payment', async () => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  try {
    const { page, http, el, fixture } = setup({ order: purchase.id });
    const answer = async (payment: object) => {
      http.expectOne(base + '/orders/' + purchase.id).flush([payment]);
      http.expectOne(base).flush(data);
      await vi.advanceTimersByTimeAsync(1);
      fixture.detectChanges();
    };
    const open = { ...purchase, gross: null, entitled: false };
    await answer(open);
    for (const wait of CONFIRMATION_WAITS_MS) {
      await vi.advanceTimersByTimeAsync(wait);
      await answer(open);
    }
    expect(el.textContent).toContain('You don’t need to pay again.');
    void page.refresh();
    await answer({ ...open, closed: true });
    expect(el.textContent).toContain('This checkout ended without a payment.');
  } finally {
    vi.useRealTimers();
  }
});

it('sends the buyer back to the app when it has to check something first', async () => {
  const { page, ready, http, redirect, el, settle } = setup();
  await ready();
  const checkout = page.checkout(page.offers()[0]);
  http
    .expectOne(base + '/checkout')
    .flush(
      { code: 'product-check-required', link: 'https://other.example.org/' },
      { status: 403, statusText: 'Forbidden' }
    );
  await settle();
  await ready();
  await checkout;
  await settle();
  expect(el.textContent).toContain('Ayrport has to check this first.');
  expect(el.textContent).toContain('within 15 minutes');
  expect(el.querySelector('a[href="https://read.example.org/"]')).not.toBeNull();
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
  const { el, ready, http, settle } = sellerPage();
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
  const { page, el, ready, settle } = sellerPage();
  await ready({ creatorProgram: program, test: true });
  expect(el.textContent).toContain('no real payments or payouts');
  void page.refresh();
  await settle();
  await ready({ creatorProgram: program, test: false });
  expect(el.textContent).not.toContain('no real payments or payouts');
});

const sold = {
  ...purchase,
  kind: 'sale',
  recurring: false,
  buyer: false,
  creator: true,
  paid_at: '2026-12-18T13:22:14Z',
  processing_fee: 59,
  platform_fee: 100,
  payable: 841,
  transferred: 0,
  release_at: '2027-01-02T18:20:04Z',
};

it('shows a creator their sales by month', async () => {
  const { el, ready, http, settle } = sellerPage('sales');
  await ready({
    creatorProgram: { ...program, application: { ...pending, status: 'approved' } },
    creator: true,
    sales: [sold],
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

it('offers revised applications after a decline or stale terms, never after a suspension', async () => {
  const { page, el, ready } = sellerPage();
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

it('sends the buyer of a price that is no longer current back to the title', async () => {
  const resource = 'title-' + purchase.id.replaceAll('-', '');
  const { page, ready, http, el, query, redirect, settle } = setup({
    product: 'ayrport',
    resource,
    artifact: 'story',
  });
  const expected = 'https://read.example.org/stories/' + purchase.id;
  const back = () =>
    [...el.querySelectorAll<HTMLAnchorElement>('a.btn')].find(
      (a) => a.textContent!.trim() === 'Back to the title'
    )?.href;
  await ready({ offers: [] });
  expect(back()).toBe(expected);
  query.next(convertToParamMap({ product: 'ayrport', resource, artifact: '//other.example.org' }));
  expect(page.title()).toBeNull();
  query.next(convertToParamMap({ product: 'ayrport', resource, artifact: 'story' }));
  for (const kind of ['tip', 'sale']) {
    void page.refresh();
    await ready({ offers: [{ ...listed, kind, resource, artifactType: 'story' }] });
    const checkout = page.checkout(page.offers()[0]);
    http
      .expectOne(base + '/checkout')
      .flush(
        { code: 'offer-changed', link: 'https://other.example.org/' },
        { status: 409, statusText: 'Conflict' }
      );
    await settle();
    await ready({ offers: [] });
    await checkout;
    await settle();
    expect(el.textContent).toContain('This price is no longer current.');
    expect(back()).toBe(expected);
    sessionStorage.removeItem('market.attempt.acc_ada.listing-c.2.' + listed.termsVersion);
  }
  expect(redirect).not.toHaveBeenCalled();
});

it('says that a title is theirs already instead of offering nothing', async () => {
  const resource = 'title-' + purchase.id.replaceAll('-', '');
  const { ready, el } = setup({ product: 'ayrport', resource });
  const book = { ...purchase, kind: 'sale', label: 'Midnight', product: 'ayrport', resource };
  await ready({ offers: [], purchases: [{ ...book, artifact_type: 'poem', receipt: 'one' }] });
  expect(el.textContent).toContain('You already have Midnight');
  expect(el.querySelector<HTMLAnchorElement>('a.btn-primary')?.href).toBe(
    'https://read.example.org/poetry/' + purchase.id
  );
});

it('binds adult consent to the displayed offer and terms version, clearing it on refresh', async () => {
  const { el, ready, http, settle, page } = setup({ offer: listed.id });
  await ready({ offers: [listed] });
  const button = () => el.querySelector<HTMLButtonElement>('[data-offer]')!;
  expect(button().disabled).toBe(true);
  expect(el.textContent).toMatch(/\$15\.00\s+plus tax/);
  expect(el.textContent).toContain(listed.license);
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

it('opens active titles and adds older purchases to the same list', async () => {
  const { page, el, ready, http, click, buttons } = setup();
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
    paid_at: new Date(Date.now() - 86_400_000).toISOString(),
    refund_days: 14,
  };
  await ready({
    purchases: Array.from({ length: 50 }, (_, i) => ({
      ...book,
      id: 'order' + i,
      receipt: 'receipt' + i,
      entitled: i === 0,
    })),
  });
  expect(el.querySelectorAll('article a')).toHaveLength(1);
  expect(el.querySelector('article a')?.getAttribute('href')).toBe(
    'https://read.example.org/poetry/' + purchase.id
  );
  expect(el.textContent).toContain('Poem on Ayrport');
  expect(el.textContent).toContain('You can get a full refund until');
  await click('Show older purchases');
  http
    .expectOne(base + '/purchases?after=receipt49')
    .flush([{ ...book, receipt: 'last', paid_at: '2026-01-02T13:22:14Z' }]);
  await new Promise((resolve) => setTimeout(resolve));
  expect(page.purchases()).toHaveLength(51);
  await click('Request a refund');
  expect(buttons()).not.toContain('Show older purchases');
  // The guarantee of the last one is over. It can still be asked for.
  expect([...el.querySelectorAll('app-purchase-card')].at(-1)!.textContent).not.toContain(
    'full refund until'
  );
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
    const note = el.querySelector<HTMLTextAreaElement>('app-order-support textarea')!;
    note.value = value;
    note.dispatchEvent(new Event('input'));
  }

  it('sends one request for help and shows it with the order', async () => {
    const { el, http, ready, settle, again } = setup();
    await ready({ acceptOrders: false, purchases: [paid] });
    el.querySelector<HTMLButtonElement>('app-order-support button')!.click();
    await settle();
    const topic = el.querySelector<HTMLSelectElement>('app-order-support select')!;
    topic.value = 'delivery';
    topic.dispatchEvent(new Event('change'));
    const submit = el.querySelector<HTMLButtonElement>('app-order-support .btn-primary')!;
    for (const invalid of ['         short', 'x'.repeat(501), '\n\n\n\n\n\n\n\n\n\n']) {
      enterMessage(el, invalid);
      await settle();
      expect(submit.disabled).toBe(true);
    }
    enterMessage(el, '  My game\n\nis locked.  ');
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
    await again({ ...paid, support });
    expect(el.textContent).toContain('We got your message.');
    expect(el.textContent).toContain('We are looking at it.');
    expect(el.textContent).toContain('You hear from us by');
    expect(el.textContent).toContain('Request a refund');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });

  it('only offers payment help for tips, and shows what is new after a stale request', async () => {
    const { el, http, ready, settle } = setup();
    await ready({ purchases: [{ ...paid, kind: 'tip' }] });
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
    await ready({ purchases: [{ ...paid, kind: 'tip', support }] });
    expect(el.textContent).toContain('There was news about your request');
    expect(el.textContent).toContain('We are looking at it.');
    expect(el.textContent).not.toContain('We got your message');
  });

  it.each(['open', 'escalated'])(
    'lets a buyer add details once to an automatic %s case',
    async (status) => {
      const { el, http, ready, settle, again } = setup();
      const issue = { ...support, status, revision: 3, can_add_details: true };
      await ready({ purchases: [{ ...paid, support: issue }] });
      const add = el.querySelector<HTMLButtonElement>('app-order-support button')!;
      expect(add.textContent).toContain('Add something');
      add.click();
      await settle();
      expect(el.textContent).toContain('doesn’t change when you hear from us');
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
      await again({ ...paid, support: { ...issue, revision: 4, can_add_details: false } });
      expect(el.textContent).toContain('We got your message.');
      expect(el.textContent).toContain('You hear from us by');
      expect(el.querySelector('app-order-support button')).toBeNull();
    }
  );

  it('shows the buyer response as text and sends one appeal at the resolved revision', async () => {
    const { el, http, ready, settle, again } = setup();
    const decision = {
      ...support,
      due_at: null,
      response: '<b>Access restored</b>',
      revision: 4,
      status: 'resolved',
    };
    await ready({ purchases: [{ ...paid, support: decision }] });
    expect(el.textContent).toContain(decision.response);
    expect(el.querySelector('app-order-support b')).toBeNull();
    expect(el.textContent).not.toContain('You hear from us by');
    const appeal = el.querySelector<HTMLButtonElement>('app-order-support button')!;
    expect(appeal.textContent).toContain('Ask for a second look');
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
    await again({ ...paid, support: { ...decision, revision: 5, status: 'appealed' } });
    expect(el.textContent).toContain('We are taking a second look.');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });

  it('tells the seller of an order only that there was a request for help', async () => {
    const { el, ready, http, settle } = sellerPage('sales');
    const sale = { ...sold, support: { ...support, response: 'Private buyer response' } };
    await ready({
      sales: [
        { ...sale, support_notice: 'open' },
        { ...sale, kind: 'tip', support_notice: 'closed' },
        { ...sale, support_notice: null },
      ],
      purchases: [paid],
    });
    http.expectOne(base + '/statement').flush([]);
    await settle();
    const orders = [...el.querySelectorAll('article')].map((row) => row.textContent);
    expect(orders).toHaveLength(3);
    expect(orders[0]).toContain('The buyer has asked us for help');
    expect(orders[1]).toContain('That is settled.');
    expect(orders[2]).not.toContain('help');
    expect(el.querySelector('app-order-support')).toBeNull();
    expect(el.textContent).not.toContain('Private buyer response');
  });

  it('offers help only with a paid order of a creator, and no second appeal', async () => {
    const { el, ready } = setup(
      {},
      { marketplaceDelegated: true, supportOrigin: 'https://support.example' }
    );
    await ready({
      purchases: [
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
    expect(el.textContent).toContain('We are looking into it further.');
    expect(el.textContent).toContain('This answer is final.');
    const contact = el.querySelectorAll('app-order-support a')[1];
    expect(contact.getAttribute('href')).toBe('https://support.example');
    expect(contact.parentElement?.textContent).toContain('lost access');
    expect(contact.parentElement?.querySelector('code')?.textContent).toBe('final');
    expect(el.querySelector('app-order-support button')).toBeNull();
  });
});

it('hides the refund action and deadline after a final chargeback or combined remedy', async () => {
  const { el, ready, buttons } = setup();
  const sale = {
    ...purchase,
    kind: 'sale',
    recurring: false,
    license: listed.license,
    paid_at: new Date().toISOString(),
    refund_days: 14,
  };
  await ready({
    purchases: [
      { ...sale, receipt: 'one', refund_status: 'chargeback' },
      { ...sale, receipt: 'two', refund_status: 'reconciled', refunded: 700, remedy_total: 1000 },
    ],
  });
  expect(el.textContent).toContain('Your bank took the full amount back for you');
  expect(el.textContent).toContain('The refund and your bank’s dispute together');
  expect(buttons()).not.toContain('Request a refund');
  expect(el.textContent).not.toContain('full refund until');
});

it('lets a buyer file once during a dispute while an amount is outstanding', async () => {
  const { el, ready, buttons, click } = setup();
  await ready({
    purchases: [
      { ...purchase, receipt: 'one', refund_status: 'pending' },
      { ...purchase, receipt: 'two', refund_status: 'disputed', refunded: 200 },
      {
        ...purchase,
        receipt: 'three',
        refund_status: 'disputed',
        refund_requested_at: '2026-12-19T13:22:14Z',
      },
      { ...purchase, receipt: 'four', refund_status: 'disputed', refunded: purchase.gross },
    ],
  });
  expect(el.textContent).toContain('Your refund is pending.');
  expect(el.textContent).toContain('There is a dispute on this payment.');
  expect(el.textContent).not.toContain('You got the full amount back.');
  expect(buttons().filter((text) => text === 'Request a refund')).toHaveLength(1);
  await click('Request a refund');
  expect(el.textContent).toContain('Ask for your $8.00 back?');
});

it('shows a reopened refund with its original guarantee and no duplicate request', async () => {
  const { el, ready, buttons } = setup();
  await ready({
    purchases: [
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
  expect(el.textContent).toContain('We are looking at your refund again.');
  expect(el.textContent).toContain('You still get the full amount back');
  expect(buttons()).not.toContain('Request a refund');
});

it('shows a creator what they earn from a sale, what was taken off and when it is paid', async () => {
  const { page, el, ready, http, settle } = sellerPage('sales');
  await ready({
    creator: true,
    sales: [sold, { ...sold, payable: 0, platform_fee: 0, processing_fee: 0, refunded: 1000 }],
  });
  http.expectOne(base + '/statement').flush([]);
  await settle();
  const [paid, refunded] = [...el.querySelectorAll('article')].map((row) =>
    row.textContent!.replace(/\s+/g, ' ')
  );
  expect(paid).toContain('You earn $8.41');
  expect(paid).toContain('$10.00 paid − $1.00 platform fee − $0.59 card fee');
  expect(paid).toContain('Ready for your payout account on Jan 2, 2027.');
  expect(refunded).toContain('The buyer got a full refund.');
  expect(el.textContent).not.toContain('Request a refund');
  // Nothing to add up while there are no sales.
  void page.refresh();
  await ready({ creator: true });
  expect(el.textContent).toContain('No sales yet.');
  expect(el.querySelector('app-seller-statement')).toBeNull();
});

it('shows payout recovery steps for an approved creator and refreshes readiness', async () => {
  const { page, el, ready, click } = sellerPage('payouts');
  await ready({ creatorProgram: approved, creator: true, payoutStatus: 'needs-attention' });
  expect(el.textContent).toContain('Your payout setup isn’t finished');
  expect(steps(el)).toEqual(['done', 'done', 'step']);
  void page.refresh();
  await ready({ creatorProgram: approved, creator: true, payoutStatus: 'unavailable' });
  expect(el.textContent).toContain('Stripe isn’t answering');
  expect(steps(el)).toEqual([]);
  await click('Check again');
  await ready({ creatorProgram: approved, creator: true, payoutStatus: 'ready' });
  expect(steps(el)).toEqual([]);
  expect(el.textContent).toContain('Your payouts are set up.');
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
