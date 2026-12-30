import { HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { MarketplaceReviewPage } from './marketplace-review.page';

const base = '/api/marketplace';
const order = '18a8805a-1d92-4a7c-a05f-84e234bc36cc';

function setup() {
  const auth = new StubAuthProvider().signIn();
  const login = vi.spyOn(auth, 'login');
  TestBed.configureTestingModule({
    imports: [MarketplaceReviewPage],
    providers: [provideTestAppConfig(), provideTestApi(), provideRouter([]), provideStubAuth(auth)],
  });
  const fixture = TestBed.createComponent(MarketplaceReviewPage);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  return {
    page: fixture.componentInstance,
    el,
    fixture,
    http: TestBed.inject(HttpTestingController),
    login,
    settle,
  };
}

/** The page with this queue loaded. */
async function review(queue: object[]) {
  const context = setup();
  const answer = async (entries: object[], requests: object[] = []) => {
    context.http.expectOne(base + '/operator').flush({ queue: entries, orders: [], requests });
    await context.settle();
  };
  void context.page.load();
  await answer(queue);
  const button = (label: string) =>
    [...context.el.querySelectorAll('button')].find((b) => b.textContent?.trim() === label);
  const press = async (label: string) => {
    button(label)!.click();
    await context.settle();
  };
  return { ...context, answer, button, press };
}

afterEach(() => TestBed.inject(HttpTestingController).verify());

it('reads the private records only on demand, and asks for a fresh sign-in', async () => {
  const { page, el, http, login, settle } = setup();
  http.expectNone(base + '/operator');
  void page.load();
  http
    .expectOne(base + '/operator')
    .flush({ code: 'sign-in-needed' }, { status: 403, statusText: 'Forbidden' });
  await settle();
  expect(page.review()).toBeNull();
  el.querySelector<HTMLButtonElement>('.btn-primary')!.click();
  expect(login).toHaveBeenCalledExactlyOnceWith(TestBed.inject(Router).url, {
    reauthenticate: true,
  });
});

it('requires a recorded decision to close a refund request without moving money', async () => {
  const { press, button, page, http, settle, answer, el, fixture } = await review([
    {
      kind: 'refund-request',
      reference: 'ch_1',
      order_id: order,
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
  expect(page.review()!.queue).toEqual([]);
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
  order_id: order,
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
    'orders/' + order + '/recover',
    'unmatched',
    'cs_example',
  ],
])(
  'checks %s against the loaded queue and refreshes the audit log',
  async (kind, open, confirm, endpoint, reference, id) => {
    const { page, press, button, answer, settle, http, el, fixture } = await review([
      { kind, reference, order_id: order, since: '2026-12-01T00:00:00Z', attempts: 3 },
    ]);
    await page.submit(page.review()!.queue[0]);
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
    expect(page.providerId).toBe('');
    expect(page.selected()).toBeNull();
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
  const { page, button, el, fixture } = await review([payment({ reason: 'pending' })]);
  expect(el.textContent).toContain('still open at Stripe');
  expect(button('Release')).toBeUndefined();
  expect(button('Refund buyer')).toBeUndefined();
  const refunded = payment({ reason: 'recovery', refunded: 1500 }) as unknown as Parameters<
    typeof page.actions
  >[0];
  expect(page.actions(refunded)).toEqual(['release']);
  fixture.destroy();
});

it('says what a refused decision means and what a missing transfer leads to', async () => {
  const { page, press, answer, settle, http, el, fixture } = await review([
    {
      kind: 'movement',
      reference: move,
      order_id: order,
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
  page.note = 'Send it';
  void page.submit(page.review()!.queue[0]);
  http
    .expectOne(base + '/operator/payments/ch_1/release')
    .flush(
      { code: 'payment-changed', detail: 'This payment changed since you loaded it.' },
      { status: 409, statusText: 'Conflict' }
    );
  await settle();
  expect(page.message()).toBe('This payment changed since you loaded it.');
  expect(page.review()).toBeNull();
  fixture.destroy();
});
