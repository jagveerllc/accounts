import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { HttpErrorResponse } from '@angular/common/http';
import { of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { formatDate } from '@jagveerllc/platform/i18n';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  Billing,
  Plan,
  PlanChangePreview,
  Subscription,
  Workspace,
  WorkspaceRole,
} from '@/core/services/api.types';
import { testPrice, testPricing } from '@/core/services/pricing.testing';
import { BillingPage } from './billing.page';
import { OfferPicker } from '../billing/offer-picker';
import { CurrentWorkspace } from './current-workspace';

const PERIOD_END = '2026-12-01T00:00:00Z';

const workspace = (role: WorkspaceRole): Workspace => ({
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role,
  memberCount: 2,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: role === 'owner',
    canManageMembers: role === 'owner',
    canDelete: role === 'owner',
    canTransferOwnership: role === 'owner',
    canLeave: true,
  },
});

const plan: Plan = {
  label: 'Team · Chaox · Monthly',
  tier: 'team',
  allApps: false,
  products: ['chaox'],
  interval: 'monthly',
  seats: 2,
  items: [],
  includedUsageUsd: '20.000000',
};

/** A Team subscription set to cancel at its period end: running until then. */
const cancelling: Subscription = {
  status: 'active',
  entitled: true,
  plan,
  currentPeriodStart: '2026-11-01T00:00:00Z',
  currentPeriodEnd: PERIOD_END,
  cancelAtPeriodEnd: true,
  pastDue: false,
  graceEndsAt: null,
  pending: null,
  pendingEffectiveAt: null,
  retained: null,
  retainedUntil: null,
  ended: false,
  endedAt: null,
};

/** Past the period end, before Stripe's deletion event: Stripe's status still says active. */
const lapsed: Subscription = { ...cancelling, entitled: false, ended: true, endedAt: PERIOD_END };

/** After Stripe's deletion event. */
const deleted: Subscription = { ...lapsed, status: 'canceled' };

const billing = (subscription: Subscription | null, role: WorkspaceRole = 'owner'): Billing => {
  const running = !!subscription?.entitled;
  const owner = role === 'owner';
  return {
    workspaceId: 'ws_1',
    kind: 'team',
    enabled: true,
    tier: 'team',
    permissions: {
      canManage: owner,
      canAddSeats: owner || role === 'admin',
      canViewInvoices: owner || role === 'admin',
      canBuyCredit: running && (owner || role === 'admin'),
      canSetSpendLimit: running && (owner || role === 'admin'),
    },
    subscription,
    onDemand: {
      available: running,
      enabled: false,
      spendLimitUsd: '0.000000',
      billedUsd: '0.000000',
    },
    creditUsd: '0.000000',
    includedUsageUsd: running ? '20.000000' : '0.000000',
    billableMembers: 2,
    hasCustomer: true,
    contactUrl: null,
    duplicateSubscription: null,
  };
};

const pricing = testPricing({
  products: [
    { key: 'chaox', name: 'Chaox' },
    { key: 'arxtic', name: 'Arxtic' },
  ],
  plans: ['chaox', 'arxtic'].map((product) =>
    testPrice({ product, tier: 'team', unitAmount: '30.00' })
  ),
});

const invoices = [
  {
    id: 'in_2',
    number: 'INV-0002',
    status: 'open',
    total: '30.00',
    amountDue: '30.00',
    amountPaid: '0.00',
    currency: 'usd',
    created: '2026-11-01T00:00:00Z',
    hostedUrl: 'https://invoice.stripe.com/i/2',
    pdfUrl: null,
  },
  {
    id: 'in_1',
    number: 'INV-0001',
    status: 'paid',
    total: '60.00',
    amountDue: '60.00',
    amountPaid: '60.00',
    currency: 'usd',
    created: '2026-10-01T00:00:00Z',
    hostedUrl: 'https://invoice.stripe.com/i/1',
    pdfUrl: 'https://pay.stripe.com/1.pdf',
  },
];

/** The test page itself: jsdom follows only a changed fragment. */
const STRIPE = `${location.origin}${location.pathname}#stripe`;

function fakeApi(state: Billing) {
  return {
    invoices: vi.fn(() =>
      of({ invoices, customer: { name: 'Acme Labs', email: 'billing@acme.test' } })
    ),
    billing: vi.fn(() => of(state)),
    pricing: vi.fn(() => of(pricing)),
    upcomingInvoice: vi.fn(() =>
      of({ exists: false, amountDue: null, currency: 'usd', nextPaymentAt: null, lines: [] })
    ),
    resumeSubscription: vi.fn(() => of(state)),
    cancelSubscription: vi.fn(() => of(state)),
    setOnDemand: vi.fn(() => of(state)),
    portal: vi.fn(() => of({ url: STRIPE })),
    changePlan: vi.fn(() => of(state)),
    previewPlanChange: vi.fn(() =>
      of<PlanChangePreview>({
        when: 'none',
        target: null,
        amountDueNow: null,
        nextInvoice: null,
        currency: 'usd',
        effectiveAt: null,
        proration: null,
        previewRevision: 'quote',
      })
    ),
  };
}

async function render(
  state: Billing,
  role: WorkspaceRole = 'owner',
  query: Record<string, string> = {}
) {
  const api = fakeApi(state);
  TestBed.configureTestingModule({
    imports: [BillingPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig({ billing: true }),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: convertToParamMap(query) } },
      },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(workspace(role));
  const fixture = TestBed.createComponent(BillingPage);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const testId = (id: string) => el.querySelector<HTMLElement>(`[data-testid=${id}]`);
  const text = (id: string) => testId(id)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  /** Presses the button with these words. */
  const press = async (words: string) => {
    const button = [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === words);
    expect(button, words).toBeDefined();
    button!.click();
    await settle();
  };
  return { fixture, el, api, testId, text, settle, press };
}

describe('BillingPage, a cancelled plan', () => {
  it('before the period end: the plan runs, ends on that date, and Owners can resume it', async () => {
    const { el, api, testId, text } = await render(billing(cancelling));

    expect(text('plan-label')).toBe('Team · Chaox · Monthly');
    expect(text('status')).toBe('Active');
    expect(el.textContent).toContain('Ends on');
    expect(text('cancelling')).toContain(
      `The subscription ends on ${formatDate(PERIOD_END)}; then this workspace is on Free.`
    );
    expect(testId('ended')).toBeNull();
    expect(testId('pricing-table')).toBeNull();
    expect(el.querySelector('#change-title')).not.toBeNull();

    testId('resume')!.click();
    expect(api.resumeSubscription).toHaveBeenCalledWith('ws_1');
  });

  for (const [name, subscription] of [
    ['after the period end, before Stripe deletes it', lapsed],
    ['once Stripe has deleted it', deleted],
  ] as const) {
    it(`${name}: says it ended and the workspace is on Free, with no Resume, and offers the plans`, async () => {
      const { el, testId, text } = await render(billing(subscription));

      expect(text('plan-label')).toBe('Free');
      expect(text('status')).toBe('Ended');
      expect(text('ended')).toBe(
        `The subscription to Team · Chaox · Monthly ended on ${formatDate(PERIOD_END)}; this workspace is on Free.`
      );
      expect(el.textContent).toContain('No included usage. Choose a plan below.');
      expect(testId('resume')).toBeNull();
      expect(testId('cancelling')).toBeNull();
      expect(el.textContent).not.toContain('Active');
      expect(el.textContent).not.toContain('Ends on');
      expect(el.textContent).not.toContain('then this workspace is on Free');
      // Subscribing again is a new checkout; nothing changes or cancels the old subscription.
      expect(testId('pricing-table')).not.toBeNull();
      expect(el.querySelector('#choose-title')).not.toBeNull();
      expect(el.querySelector('#change-title')).toBeNull();
      expect(testId('cancel-subscription')).toBeNull();
    });
  }

  it('after the period end, tells Members to ask an Owner, with neither Resume nor the plans', async () => {
    const { el, testId, text } = await render(billing(lapsed, 'member'), 'member');

    expect(text('plan-label')).toBe('Free');
    expect(text('ended')).toContain('ended on');
    expect(el.textContent).toContain('No included usage. Ask an Owner to choose a plan.');
    expect(testId('resume')).toBeNull();
    expect(testId('pricing-table')).toBeNull();
  });

  it('before the period end shows on-demand usage; after it, says nothing of it, even if it was on', async () => {
    const withOnDemand = (subscription: Subscription): Billing => {
      const state = billing(subscription);
      return {
        ...state,
        onDemand: { ...state.onDemand, enabled: true, spendLimitUsd: '50.000000' },
      };
    };
    const running = await render(withOnDemand(cancelling));
    expect(running.testId('on-demand')).not.toBeNull();

    for (const subscription of [lapsed, deleted]) {
      TestBed.resetTestingModule();
      const { el, testId } = await render(withOnDemand(subscription));
      expect(testId('on-demand')).toBeNull();
      expect(el.textContent).not.toContain('Spend limit');
    }
  });

  it('after the period end, drops the past-due notice: paying no longer brings the plan back', async () => {
    const { testId, text } = await render(
      billing({ ...lapsed, pastDue: true, graceEndsAt: '2026-11-20T00:00:00Z' })
    );

    expect(testId('past-due')).toBeNull();
    expect(text('plan-label')).toBe('Free');
  });

  it('after the period end, opens no plan change for ?add= (a new checkout is the way back)', async () => {
    const { api, testId } = await render(billing(lapsed), 'owner', { add: 'arxtic' });

    expect(api.previewPlanChange).not.toHaveBeenCalled();
    expect(testId('proposal')).toBeNull();
  });
});

describe('BillingPage plan changes', () => {
  const quote: PlanChangePreview = {
    when: 'now',
    target: null,
    amountDueNow: '285.00',
    proration: '-15.00',
    nextInvoice: null,
    currency: 'usd',
    effectiveAt: null,
    previewRevision: 'invoice-quote',
  };

  const active = billing({ ...cancelling, cancelAtPeriodEnd: false });
  const refusal = (code: string, status = 409) =>
    throwError(
      () => new HttpErrorResponse({ status, error: { code, detail: `Refused: ${code}.` } })
    );

  it('identifies the team by slug before cancellation, and says why it was refused', async () => {
    const { el, api, press, settle } = await render(active);
    api.cancelSubscription.mockReturnValueOnce(refusal('billing-busy'));
    await press('Cancel at the period end');
    const dialog = () => el.querySelector('[role=alertdialog]');
    expect(dialog()?.textContent).toContain('Acme (acme)');

    const confirm = () =>
      [...dialog()!.querySelectorAll('button')].find((b) =>
        b.textContent?.includes('Cancel at the period end')
      )!;
    confirm().click();
    await settle();
    expect(dialog()?.textContent).toContain('Refused: billing-busy.');
    await press('Keep the plan');
    expect(api.cancelSubscription).toHaveBeenCalledWith('ws_1');
    expect(dialog()).toBeNull();
  });

  it('distinguishes the invoice total from the proration and applies exactly that quote', async () => {
    const { api, testId, text, press } = await render(active);
    api.previewPlanChange.mockReturnValue(of(quote));
    api.changePlan.mockReturnValue(of({ ...active, billableMembers: 3 }));
    await press('Add Arxtic');
    expect(text('due-now')).toBe('$285.00');
    expect(text('prorated')).toContain('15.00');
    expect(text('proposal')).toContain('Acme (acme)');

    await press('Confirm');
    const request = { products: ['arxtic', 'chaox'], interval: 'monthly', seats: 2 };
    expect(api.changePlan).toHaveBeenCalledExactlyOnceWith('ws_1', request, 'invoice-quote');
    expect(testId('proposal')).toBeNull();
    // The answer is the billing the page shows: only what follows from it is read again.
    expect(text('seats')).toBe('3 of 2 used');
    expect(api.billing).toHaveBeenCalledTimes(1);
    expect(api.invoices).toHaveBeenCalledTimes(2);
  });

  it.each(['stale-preview', 'stale-catalog', 'payment-failed'])(
    'quotes a change again after %s, and accepts only the new quote',
    async (code) => {
      const { api, text, press } = await render(active);
      api.previewPlanChange.mockReturnValueOnce(of(quote));
      api.previewPlanChange.mockReturnValue(
        of({ ...quote, amountDueNow: '290.00', previewRevision: 'new-quote' })
      );
      api.changePlan.mockReturnValueOnce(refusal(code));
      await press('Add Arxtic');
      await press('Confirm');
      expect(text('proposal')).toContain(`Refused: ${code}.`);
      expect(text('due-now')).toBe('$290.00');
      expect(api.pricing).toHaveBeenCalledTimes(2);
      expect(api.billing).toHaveBeenCalledTimes(2);

      await press('Confirm');
      expect(api.changePlan).toHaveBeenCalledTimes(2);
      expect(api.changePlan).toHaveBeenLastCalledWith('ws_1', expect.anything(), 'new-quote');
    }
  );

  it('says why a change has no price, and asks again on request', async () => {
    const { api, testId, text, press } = await render(active);
    api.previewPlanChange.mockReturnValueOnce(refusal('stale-catalog'));
    api.previewPlanChange.mockReturnValue(of(quote));
    await press('Add Arxtic');
    expect(text('proposal')).toContain('Refused: stale-catalog.');
    expect(testId('confirm-change')).toBeNull();
    await press('Try again');
    expect(text('due-now')).toBe('$285.00');
  });

  it('blocks an immediate purchase without a total', async () => {
    const { api, testId, text, press } = await render(active);
    api.previewPlanChange.mockReturnValue(of({ ...quote, amountDueNow: null }));
    await press('Add Arxtic');
    expect(text('proposal')).toContain('The price could not be confirmed.');
    expect(testId('confirm-change')).toBeNull();
  });

  it("opens the review an app's link asks for, once", async () => {
    const { api, testId, press } = await render(active, 'owner', { add: 'arxtic' });
    expect(testId('proposal')?.textContent).toContain('Add Arxtic');
    await press('Cancel');
    expect(testId('proposal')).toBeNull();
    expect(api.previewPlanChange).toHaveBeenCalledTimes(1);
  });

  it('takes only seats this person can ask for', async () => {
    const { el, settle } = await render(
      {
        ...active,
        permissions: { ...active.permissions, canManage: false },
      },
      'admin'
    );
    const input = el.querySelector<HTMLInputElement>('#seats-input')!;
    const button = input.closest('form')!.querySelector('button')!;
    for (const [seats, allowed] of [
      ['2', false],
      ['1', false],
      ['2.5', false],
      ['', false],
      ['3', true],
    ] as const) {
      input.value = seats;
      input.dispatchEvent(new Event('input'));
      await settle();
      expect(button.disabled, seats).toBe(!allowed);
    }
  });

  it('keeps retired prices visible until the owner chooses an explicit replacement', async () => {
    const old = { ...pricing.plans[0], lookupKey: 'old', retired: true, available: false };
    const { fixture, el, api, settle } = await render({
      ...active,
      subscription: {
        ...active.subscription!,
        plan: { ...plan, items: [{ ...old, quantity: 2 }] },
      },
    });
    const page = fixture.componentInstance;
    page.pricing.set({ ...pricing, plans: [old, ...pricing.plans], catalogRevision: 'r3' });
    await settle();
    expect(el.textContent).toContain('no longer sold');
    el.querySelector<HTMLInputElement>('[data-offer="chaox_team_monthly"]')!.click();
    await settle();
    const review = el.querySelector<HTMLButtonElement>('[data-testid="review-offers"]')!;
    expect(review.disabled).toBe(true);
    el.querySelector<HTMLButtonElement>('app-offer-picker .notice button')!.click();
    await settle();
    review.click();
    await settle();
    expect(api.previewPlanChange).toHaveBeenCalledWith('ws_1', {
      lookupKeys: ['chaox_team_monthly'],
      catalogRevision: 'r3',
      interval: 'monthly',
      seats: 2,
    });
  });
});

describe('BillingPage on-demand usage', () => {
  const active = billing({ ...cancelling, cancelAtPeriodEnd: false });

  async function edit(el: HTMLElement, settle: () => Promise<void>, limit: string) {
    const toggle = el.querySelector<HTMLInputElement>('#on-demand')!;
    if (!toggle.checked) toggle.click();
    await settle();
    const input = el.querySelector<HTMLInputElement>('#spend-limit')!;
    input.value = limit;
    input.dispatchEvent(new Event('input'));
    await settle();
  }

  it('says whether the limit is for a month or a year', async () => {
    const label = (el: HTMLElement) => el.querySelector('label[for="spend-limit"]')?.textContent;
    expect(label((await render(active)).el)).toBe('Spend limit per month (USD)');
    TestBed.resetTestingModule();
    const yearly = { ...cancelling, plan: { ...plan, interval: 'yearly' as const } };
    expect(label((await render(billing(yearly))).el)).toBe('Spend limit per year (USD)');
  });

  it('needs a limit above $0', async () => {
    const { el, api, settle, press } = await render(active);
    await edit(el, settle, '0');
    expect(el.textContent).toContain('Enter a limit from $1 to $100,000.');
    await press('Save');
    expect(api.setOnDemand).not.toHaveBeenCalled();
    await edit(el, settle, '25');
    await press('Save');
    expect(api.setOnDemand).toHaveBeenCalledExactlyOnceWith('ws_1', true, 25);
  });

  it('keeps the edits, and says why, when they are refused', async () => {
    const { el, api, settle, press, testId } = await render(active);
    api.setOnDemand.mockReturnValue(
      throwError(() => new HttpErrorResponse({ status: 409, error: { detail: 'Pay first.' } }))
    );
    await edit(el, settle, '25');
    await press('Save');
    expect(testId('on-demand')?.textContent).toContain('Pay first.');
    expect(el.querySelector<HTMLInputElement>('#spend-limit')!.value).toBe('25');
  });
});

describe('BillingPage invoices', () => {
  it('lists invoices with their status and links for Owners and Admins', async () => {
    const { el, api } = await render(billing(cancelling));
    expect(api.invoices).toHaveBeenCalledWith('ws_1');
    const rows = [...el.querySelectorAll<HTMLElement>('[data-invoice]')];
    expect(rows.map((r) => r.querySelector('.mono')?.textContent?.trim())).toEqual([
      'INV-0002',
      'INV-0001',
    ]);
    expect(rows[0].textContent).toContain('Due');
    expect(rows[0].querySelector('a')?.textContent?.trim()).toBe('Pay invoice INV-0002');
    expect([...rows[1].querySelectorAll('a')].map((a) => a.getAttribute('href'))).toEqual([
      'https://invoice.stripe.com/i/1',
      'https://pay.stripe.com/1.pdf',
    ]);
    expect(rows[1].querySelector('a')?.getAttribute('rel')).toBe('noopener noreferrer');
  });

  it('says who invoices and receipts go to, and where Owners change it', async () => {
    const owner = await render(billing(cancelling));
    expect(
      owner.el
        .querySelector('[data-testid="billing-email"]')
        ?.textContent?.replace(/\s+/g, ' ')
        .trim()
    ).toBe('Invoices and receipts go to billing@acme.test, for Acme Labs.');
    expect(owner.el.textContent).toContain(
      'Change the billing name and email under Manage payments.'
    );
    expect(owner.el.querySelector('[data-testid="portal"]')).not.toBeNull();

    TestBed.resetTestingModule();
    const admin = await render(billing(cancelling, 'admin'), 'admin');
    expect(admin.el.querySelector('[data-testid="billing-email"]')).not.toBeNull();
    expect(admin.el.querySelector('[data-testid="portal"]')).toBeNull();
    expect(admin.el.textContent).not.toContain('Change the billing name');
  });

  it.each([deleted, lapsed, { ...cancelling, status: 'unpaid', entitled: false }])(
    'keeps Admin invoice links even when paid access ends',
    async (subscription) => {
      const { el, api } = await render(billing(subscription as Subscription, 'admin'), 'admin');
      expect(api.invoices).toHaveBeenCalledWith('ws_1');
      expect(el.querySelectorAll('[data-invoice]')).toHaveLength(2);
      expect(el.querySelector('[data-testid="portal"]')).toBeNull();
    }
  );

  it('is not asked for by Members', async () => {
    const { api } = await render(billing(cancelling, 'member'), 'member');
    expect(api.invoices).not.toHaveBeenCalled();
  });
});

describe('BillingPage after a payment', () => {
  const active = billing({ ...cancelling, cancelAtPeriodEnd: false });

  beforeEach(() => void vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] }));
  afterEach(() => void vi.useRealTimers());

  it('waits for the credit without losing form edits', async () => {
    const { fixture, el, api, text } = await render(active, 'owner', { credit: 'success' });
    const seats = el.querySelector<HTMLInputElement>('#seats-input')!;
    seats.value = '9';
    seats.dispatchEvent(new Event('input'));
    api.billing.mockReturnValue(of({ ...active, creditUsd: '15.00' }));
    await vi.advanceTimersByTimeAsync(2000);
    fixture.detectChanges();
    expect(text('credit')).toBe('$15.00');
    expect(seats.value).toBe('9');
    await vi.advanceTimersByTimeAsync(20_000);
    expect(api.billing).toHaveBeenCalledTimes(2);
  });

  it('says when the plan is active, with its first invoice, and stops asking after five minutes', async () => {
    const { fixture, api, text } = await render(billing(null), 'owner', { checkout: 'success' });
    expect(text('billing-notice')).toContain('as soon as Stripe confirms it');
    api.billing.mockReturnValue(of(active));
    await vi.advanceTimersByTimeAsync(2000);
    fixture.detectChanges();
    expect(text('billing-notice')).toBe('Payment received. The plan is active.');
    expect(api.invoices).toHaveBeenCalledTimes(2);

    TestBed.resetTestingModule();
    const late = await render(billing(null), 'owner', { checkout: 'success' });
    const pass = async (seconds: number) => {
      for (let i = 0; i < seconds; i++) {
        await vi.advanceTimersByTimeAsync(1000);
        late.fixture.detectChanges();
      }
    };
    await pass(12);
    expect(late.api.billing).toHaveBeenCalledTimes(6);
    await pass(600);
    expect(late.api.billing).toHaveBeenCalledTimes(16);
  });
});

it('goes to Stripe for payment methods, and says so when Stripe can’t be reached', async () => {
  const { el, api, testId, settle } = await render(
    billing({ ...cancelling, status: 'past_due', pastDue: true, graceEndsAt: PERIOD_END })
  );
  api.portal.mockReturnValueOnce(
    throwError(() => new HttpErrorResponse({ status: 409, error: { detail: 'Try later.' } }))
  );
  testId('past-due')!.querySelector('button')!.click();
  await settle();
  expect(testId('past-due')?.textContent).toContain('Try later.');

  testId('portal')!.click();
  await settle();
  expect(api.portal).toHaveBeenLastCalledWith('ws_1');
  expect(location.hash).toBe('#stripe');
  expect(testId('portal')).toHaveProperty('disabled', true);
  window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
  await settle();
  expect(testId('portal')).toHaveProperty('disabled', false);
  history.replaceState(null, '', location.pathname);
  expect(el.querySelector('app-payments-section [role=alert]')).toBeNull();
});

it('shows what could not be loaded, and loads it again', async () => {
  const broken = throwError(() => new HttpErrorResponse({ status: 429 }));
  const { el, fixture, api, settle, press } = await render(billing(cancelling));
  api.invoices.mockReturnValue(broken as never);
  fixture.componentInstance.invoices.reload();
  await settle();
  expect(el.textContent).toContain('We couldn’t load the invoices.');
  expect(el.querySelector('[data-testid=plan-label]')).not.toBeNull();

  api.billing.mockReturnValueOnce(broken as never);
  fixture.componentInstance.billing.reload();
  await settle();
  expect(el.textContent).toContain('We couldn’t load this workspace’s billing.');
  await press('Try again');
  expect(el.querySelector('[data-testid=plan-label]')).not.toBeNull();
});

it('says what Free includes in a Personal workspace', async () => {
  const { text } = await render({
    ...billing(null),
    kind: 'personal',
    tier: 'pro',
    includedUsageUsd: '5.000000',
  });
  expect(text('included')).toBe(
    '$5.00 of usage is included each period. Choose a plan below for more.'
  );
});

it('reviews the exact replacement price set and its revision before applying an add-on', () => {
  TestBed.configureTestingModule({ imports: [OfferPicker] });
  const fixture = TestBed.createComponent(OfferPicker);
  const base = {
    ...pricing.plans[0],
    lookupKey: 'duo',
    name: 'Studio',
    workspaceKind: 'team',
    custom: true,
    profiles: { chaox: 'lab', arxtic: 'editor' },
  };
  fixture.componentRef.setInput('pricing', {
    ...pricing,
    catalogRevision: 'r6',
    plans: [
      base,
      {
        ...base,
        lookupKey: 'capacity',
        name: 'More capacity',
        profiles: {},
        addOn: true,
        compatibleWith: ['duo'],
      },
    ],
  });
  fixture.componentRef.setInput('billing', billing({ ...cancelling, cancelAtPeriodEnd: false }));
  fixture.componentRef.setInput('renewal', { ...plan, items: [{ ...base, quantity: 2 }] });
  fixture.detectChanges();
  const proposed = vi.fn();
  const page = fixture.componentInstance;
  page.proposal.subscribe(proposed);
  page.toggle('capacity');
  page.toggle('duo');
  page.review();
  expect(proposed).not.toHaveBeenCalled();
  page.toggle('duo');
  page.review();
  expect(proposed).toHaveBeenCalledWith({
    lookupKeys: ['capacity', 'duo'],
    interval: 'monthly',
    seats: 2,
    catalogRevision: 'r6',
  });
});
