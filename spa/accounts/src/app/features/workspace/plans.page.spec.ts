import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { formatDate } from '@jagveerllc/platform/i18n';
import {
  Billing,
  BillingInterval,
  Plan,
  PlanChangePreview,
  WorkspaceRole,
} from '@/core/services/api.types';
import { testPrice, testPricing } from '@/core/services/pricing.testing';
import { OfferPicker } from '../billing/offer-picker';
import {
  PERIOD_END,
  active,
  billing,
  cancelling,
  deleted,
  lapsed,
  plan,
  pricing,
  refusal,
  renderPage,
} from './billing.testing';
import { PlansPage } from './plans.page';

const open = (state: Billing, role?: WorkspaceRole, query?: Record<string, string>) =>
  renderPage(PlansPage, state, role, query);

/** The rows of the table: what each says of the plan, and its button. */
const rows = (el: HTMLElement) =>
  Object.fromEntries(
    [...el.querySelectorAll<HTMLElement>('[data-product]')].map((row) => [
      row.dataset['product'],
      [...row.querySelectorAll('.badge, button, a')].map((e) =>
        e.textContent!.replace(/\s+/g, ' ').trim()
      ),
    ])
  );

describe('PlansPage, a cancelled plan', () => {
  it('before the period end: the plan runs, ends on that date, and Billing resumes it', async () => {
    const { el, testId, text } = await open(billing(cancelling));

    expect(text('plan-label')).toBe('Team · Chaox · Monthly');
    expect(text('status')).toBe('Active');
    expect(el.textContent).toContain(`Ends on${formatDate(PERIOD_END)}`);
    expect(testId('ended')).toBeNull();
    expect(rows(el)).toEqual({ chaox: ['Your plan'], arxtic: [] });
    expect(el.textContent).toContain('The subscription is cancelled.');
    expect(el.querySelector('#seats-input')).toBeNull();
  });

  for (const [name, subscription] of [
    ['after the period end, before Stripe deletes it', lapsed],
    ['once Stripe has deleted it', deleted],
  ] as const) {
    it(`${name}: says it ended and the workspace is on Free, and offers the plans`, async () => {
      const { el, text } = await open(billing(subscription));

      expect(text('plan-label')).toBe('Free');
      expect(text('status')).toBe('Ended');
      expect(text('ended')).toBe(
        `The subscription to Team · Chaox · Monthly ended on ${formatDate(PERIOD_END)}; this workspace is on Free.`
      );
      expect(el.textContent).toContain('No included usage. Choose a plan below.');
      expect(el.textContent).not.toContain('Active');
      expect(el.textContent).not.toContain('Ends on');
      // Subscribing again is a new checkout; nothing changes the old subscription.
      expect(rows(el)).toEqual({ chaox: ['Choose Team'], arxtic: ['Choose Team'] });
      expect(el.querySelector('[data-product=chaox] a')?.getAttribute('href')).toBe(
        '/checkout?workspace=ws_1&product=chaox&tier=team&interval=monthly'
      );
    });
  }

  it('lets Members compare, and tells them to ask an Owner', async () => {
    const { el, text } = await open(billing(lapsed, 'member'), 'member');

    expect(text('plan-label')).toBe('Free');
    expect(el.textContent).toContain('No included usage. Ask an Owner to choose a plan.');
    expect(rows(el)).toEqual({ chaox: [], arxtic: [] });

    TestBed.resetTestingModule();
    const running = await open(billing(active.subscription, 'member'), 'member');
    expect(running.text('plan-label')).toBe('Team · Chaox · Monthly');
    expect(running.el.querySelector('#compare-title')!.textContent!.trim()).toBe('Compare plans');
    expect(running.el.textContent).toContain('Ask an Owner to change the plan.');
  });

  it('after the period end, opens no plan change for ?add= (a new checkout is the way back)', async () => {
    const { api, testId } = await open(billing(lapsed), 'owner', { add: 'arxtic' });

    expect(api.previewPlanChange).not.toHaveBeenCalled();
    expect(testId('proposal')).toBeNull();
  });
});

describe('PlansPage plan changes', () => {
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

  /** Every app and All Apps, by the month and by the year. */
  const catalog = testPricing({
    products: pricing.products,
    plans: (['monthly', 'yearly'] as BillingInterval[]).flatMap((interval) =>
      ['chaox', 'arxtic', 'all-apps'].map((product) =>
        testPrice({
          product,
          tier: 'team',
          interval,
          unitAmount: '30.00',
          ...(product === 'all-apps' && { profiles: { chaox: 'team', arxtic: 'team' } }),
        })
      )
    ),
  });
  const having = (change: Partial<Plan>, pending: Partial<Plan> | null = null): Billing => ({
    ...active,
    subscription: {
      ...active.subscription!,
      plan: { ...plan, ...change },
      pending: pending && { ...plan, ...pending },
      pendingEffectiveAt: pending && PERIOD_END,
    },
  });
  const allApps = { allApps: true, products: ['arxtic', 'chaox'] };

  it.each<[string, Billing, Record<string, string[]>]>([
    [
      'one app',
      having({}),
      {
        chaox: ['Your plan'],
        arxtic: ['Add Arxtic'],
        'all-apps': ['Switch to All Apps'],
      },
    ],
    [
      'two apps',
      having({ products: ['arxtic', 'chaox'] }),
      {
        chaox: ['Your plan', 'Remove Chaox'],
        arxtic: ['Your plan', 'Remove Arxtic'],
        'all-apps': ['Switch to All Apps'],
      },
    ],
    [
      'All Apps',
      having(allApps),
      {
        chaox: ['In your plan', 'Only Chaox'],
        arxtic: ['In your plan', 'Only Arxtic'],
        'all-apps': ['Your plan'],
      },
    ],
    [
      'All Apps until the renewal',
      having(allApps, {}),
      {
        chaox: ['From the renewal'],
        arxtic: ['Add Arxtic'],
        'all-apps': ['Until the renewal', 'Switch to All Apps'],
      },
    ],
  ])('offers in each row the one change it stands for, with %s', async (_, state, expected) => {
    const { el, fixture, settle } = await open(state);
    fixture.componentInstance.pricing.set(catalog);
    await settle();
    expect(rows(el)).toEqual(expected);
  });

  it('changes the interval beside the prices of the other one', async () => {
    const { api, el, fixture, press, settle, testId } = await open(active);
    fixture.componentInstance.pricing.set(catalog);
    await settle();
    expect(testId('interval-change')).toBeNull();
    await press('Yearly');
    expect(rows(el)).toEqual({ chaox: ['Your plan'], arxtic: [], 'all-apps': [] });
    await press('Switch to Yearly');
    expect(api.previewPlanChange).toHaveBeenCalledExactlyOnceWith('ws_1', {
      products: ['chaox'],
      interval: 'yearly',
      seats: 2,
    });
  });

  it('waits for an open invoice', async () => {
    const { el } = await open(
      billing({ ...cancelling, cancelAtPeriodEnd: false, status: 'past_due', pastDue: true })
    );
    expect(el.textContent).toContain('Pay the open invoice');
    expect(rows(el)).toEqual({ chaox: ['Your plan'], arxtic: [] });
  });

  it('drops the change that waits for the renewal', async () => {
    const { api, press, text } = await open(having(allApps, {}));
    expect(text('pending-change')).toContain('Team · Chaox · Monthly');
    await press('Keep the current plan');
    expect(api.discardPendingChange).toHaveBeenCalledWith('ws_1');
  });

  it('distinguishes the invoice total from the proration and applies exactly that quote', async () => {
    const { api, testId, text, press } = await open(active);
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
    // The answer is the billing the page shows.
    expect(text('seats')).toBe('3 of 2 used');
    expect(api.billing).toHaveBeenCalledTimes(1);
  });

  it.each(['stale-preview', 'stale-catalog', 'payment-failed'])(
    'quotes a change again after %s, and accepts only the new quote',
    async (code) => {
      const { api, text, press } = await open(active);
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
    const { api, testId, text, press } = await open(active);
    api.previewPlanChange.mockReturnValueOnce(refusal('stale-catalog'));
    api.previewPlanChange.mockReturnValue(of(quote));
    await press('Add Arxtic');
    expect(text('proposal')).toContain('Refused: stale-catalog.');
    expect(testId('confirm-change')).toBeNull();
    await press('Try again');
    expect(text('due-now')).toBe('$285.00');
  });

  it('blocks an immediate purchase without a total', async () => {
    const { api, testId, text, press } = await open(active);
    api.previewPlanChange.mockReturnValue(of({ ...quote, amountDueNow: null }));
    await press('Add Arxtic');
    expect(text('proposal')).toContain('The price could not be confirmed.');
    expect(testId('confirm-change')).toBeNull();
  });

  it("opens the review an app's link asks for, once", async () => {
    const { api, testId, press } = await open(active, 'owner', { add: 'arxtic' });
    expect(testId('proposal')?.textContent).toContain('Add Arxtic');
    await press('Cancel');
    expect(testId('proposal')).toBeNull();
    expect(api.previewPlanChange).toHaveBeenCalledTimes(1);
  });

  it('takes only seats this person can ask for', async () => {
    const { el, settle } = await open(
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
    const { fixture, el, api, settle } = await open({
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

describe('PlansPage after a payment', () => {
  beforeEach(() => void vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] }));
  afterEach(() => void vi.useRealTimers());

  it('says when the plan is active, and stops asking after five minutes', async () => {
    const { fixture, api, text } = await open(billing(null), 'owner', { checkout: 'success' });
    expect(text('checkout-notice')).toContain('as soon as Stripe confirms it');
    api.billing.mockReturnValue(of(active));
    await vi.advanceTimersByTimeAsync(2000);
    fixture.detectChanges();
    expect(text('checkout-notice')).toBe('Payment received. The plan is active.');

    TestBed.resetTestingModule();
    const late = await open(billing(null), 'owner', { checkout: 'success' });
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

  it('says that nothing was charged after going back', async () => {
    const { api, text } = await open(billing(null), 'owner', { checkout: 'cancelled' });
    expect(text('checkout-notice')).toBe('Payment cancelled. Nothing was charged.');
    await vi.advanceTimersByTimeAsync(20_000);
    expect(api.billing).toHaveBeenCalledTimes(1);
  });
});

it('shows what could not be loaded, and loads it again', async () => {
  const { el, fixture, api, press, settle } = await open(active);
  api.pricing.mockReturnValueOnce(refusal('busy', 503) as never);
  fixture.componentInstance.pricing.reload();
  await settle();
  expect(el.textContent).toContain('We couldn’t load the prices.');
  await press('Try again');
  expect(el.querySelector('[data-testid=pricing-table]')).not.toBeNull();

  api.billing.mockReturnValueOnce(refusal('busy', 503) as never);
  fixture.componentInstance.billing.reload();
  await settle();
  expect(el.textContent).toContain('We couldn’t load this workspace’s plan.');
  await press('Try again');
  expect(el.querySelector('[data-testid=plan-label]')).not.toBeNull();
});

it('says what Free includes in a Personal workspace', async () => {
  const { text } = await open({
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
  fixture.componentRef.setInput('billing', active);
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
