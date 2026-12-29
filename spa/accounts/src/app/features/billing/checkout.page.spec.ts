import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject, Observable, Subject, of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { rememberLastWorkspace } from '@/core/navigation/entry';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing, Pricing, Subscription, Workspace } from '@/core/services/api.types';
import { testPrice, testPricing } from '@/core/services/pricing.testing';
import { testMe, testPersonal, testWorkspace } from '@/core/services/workspace.testing';
import { CheckoutPage } from './checkout.page';

const pricing = (enabled = true): Pricing =>
  testPricing({
    enabled,
    plans: [
      testPrice(),
      testPrice({ tier: 'team', unitAmount: '30.00', includedUsageUsd: '20.000000' }),
      testPrice({ tier: 'team', interval: 'yearly', unitAmount: '300.00', available: false }),
    ],
  });

const personal = testPersonal();
const acme = testWorkspace({ id: 'ws_acme', slug: 'acme', name: 'Acme' });
const globex = testWorkspace({ id: 'ws_globex', slug: 'globex', name: 'Globex' });
const initech = testWorkspace({
  id: 'ws_initech',
  slug: 'initech',
  name: 'Initech',
  role: 'admin',
});

const running: Subscription = {
  status: 'active',
  entitled: true,
  plan: {
    label: 'Team · Chaox · Monthly',
    tier: 'team',
    allApps: false,
    products: ['chaox'],
    interval: 'monthly',
    seats: 2,
    items: [],
    includedUsageUsd: '20.000000',
  },
  currentPeriodStart: '2026-12-01T00:00:00Z',
  currentPeriodEnd: '2027-01-01T00:00:00Z',
  cancelAtPeriodEnd: false,
  pastDue: false,
  graceEndsAt: null,
  pending: null,
  pendingEffectiveAt: null,
  retained: null,
  retainedUntil: null,
  ended: false,
  endedAt: null,
};

const billing = (workspace: Workspace, overrides: Partial<Billing> = {}): Billing => ({
  workspaceId: workspace.id,
  kind: workspace.kind,
  enabled: true,
  tier: workspace.kind === 'personal' ? 'pro' : 'team',
  permissions: {
    canManage: true,
    canAddSeats: true,
    canBuyCredit: false,
    canSetSpendLimit: false,
    canViewInvoices: false,
  },
  subscription: null,
  onDemand: { available: false, enabled: false, spendLimitUsd: '0.000000', billedUsd: '0.000000' },
  creditUsd: '0.000000',
  includedUsageUsd: '0.000000',
  billableMembers: 3,
  hasCustomer: false,
  contactUrl: null,
  duplicateSubscription: null,
  ...overrides,
});

interface Options {
  query?: Record<string, string>;
  workspaces?: Workspace[];
  pricing?: Pricing;
  billing?: (ref: string) => Observable<Billing>;
  checkout?: () => Observable<{ url: string }>;
}

/** Same-document fragment navigation: jsdom can follow it, unlike a navigation to Stripe. */
const STRIPE = `${location.origin}${location.pathname}#stripe-checkout`;

async function render(options: Options = {}) {
  const query = new BehaviorSubject(convertToParamMap(options.query ?? {}));
  const workspaces = options.workspaces ?? [personal, acme, globex, initech];
  const api = {
    me: vi.fn(() => of(testMe(workspaces))),
    pricing: vi.fn(() => of(options.pricing ?? pricing())),
    billing: vi.fn(
      options.billing ?? ((ref: string) => of(billing(workspaces.find((w) => w.id === ref)!)))
    ),
    checkout: vi.fn(options.checkout ?? (() => of({ url: STRIPE }))),
  };
  TestBed.configureTestingModule({
    imports: [CheckoutPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig({ billing: true }),
      { provide: AccountsApi, useValue: api },
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: query.value }, queryParamMap: query },
      },
    ],
  });
  const fixture = TestBed.createComponent(CheckoutPage);
  /** Lets the page's promise chains (account, pricing, plan) finish, then renders. */
  const settle = async () => {
    for (let i = 0; i < 3; i++) {
      fixture.detectChanges();
      await new Promise((resolve) => setTimeout(resolve));
    }
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  const testId = (id: string) => el.querySelector<HTMLElement>(`[data-testid=${id}]`);
  const text = (id: string) => testId(id)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const set = async (selector: string, value: string, event: 'input' | 'change') => {
    const control = el.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
    control.value = value;
    control.dispatchEvent(new Event(event));
    await settle();
  };
  return { fixture, el, api, testId, text, set, settle, query };
}

const proMonthly = { product: 'chaox', tier: 'pro', interval: 'monthly' };
const teamMonthly = { product: 'chaox', tier: 'team', interval: 'monthly' };

describe('CheckoutPage', () => {
  afterEach(() => history.replaceState(null, '', location.pathname));

  it('buys a flat Team bundle with its exact lookup key and revision, without guessing a product or tier', async () => {
    const custom = testPrice({
      lookupKey: 'Duo1',
      product: 'duo',
      custom: true,
      name: 'Creator Duo',
      tier: 'creative',
      workspaceKind: 'team',
      perSeat: false,
      profiles: { chaox: 'builder', arxtic: 'editor' },
    });
    const offers = { ...pricing(), catalogRevision: 'r2', plans: [custom] };
    const { api, el, fixture, query, settle } = await render({
      query: { lookupKey: 'Duo1', workspace: 'ws_globex' },
      pricing: offers,
    });
    expect(el.querySelector('h1')?.textContent).toContain('Creator Duo');
    expect(el.querySelector('#checkout-seats')).toBeNull();
    query.next(convertToParamMap({ lookupKey: 'Duo1', ...proMonthly }));
    await settle();
    expect(fixture.componentInstance.choice()).toBeNull();
    query.next(convertToParamMap({ lookupKey: 'Duo1', workspace: 'ws_globex' }));
    await settle();
    await fixture.componentInstance.buy(fixture.componentInstance.choice()!);
    expect(api.checkout).toHaveBeenCalledWith('ws_globex', {
      lookupKey: 'Duo1',
      catalogRevision: 'r2',
      seats: undefined,
    });
  });

  it("says there are no plans when billing isn't set up", async () => {
    const { api, testId } = await render({ query: proMonthly, pricing: pricing(false) });

    expect(testId('billing-off')?.textContent).toContain('There are no plans here');
    expect(api.billing).not.toHaveBeenCalled();
  });

  it('keeps the manually selected team on a catalog refresh and submits an exact key unchanged', async () => {
    const { fixture, set, settle, api } = await render({
      query: { lookupKey: 'chaox_team_monthly' },
      pricing: { ...pricing(), catalogRevision: 'r2' },
      checkout: () =>
        throwError(() => new HttpErrorResponse({ status: 409, error: { code: 'stale-catalog' } })),
    });
    await set('#checkout-team', globex.id, 'change');
    const page = fixture.componentInstance;
    await page.buy(page.choice()!);
    await settle();
    expect(api.checkout).toHaveBeenCalledWith(
      globex.id,
      expect.objectContaining({
        lookupKey: 'chaox_team_monthly',
        catalogRevision: 'r2',
      })
    );
    expect(api.pricing).toHaveBeenCalledTimes(2);
    expect(page.workspace()?.id).toBe(globex.id);
    expect(api.checkout).toHaveBeenCalledTimes(1);
  });

  it("without a plan, shows the plans, and warns only when the asked-for plan isn't offered", async () => {
    const plain = await render();
    expect(plain.el.querySelector('h1')?.textContent).toContain('Choose a plan');
    expect(plain.testId('pricing-table')).not.toBeNull();
    expect(plain.testId('unknown-plan')).toBeNull();

    const queries: Record<string, string>[] = [
      { product: 'chaox', tier: 'enterprise', interval: 'monthly' },
      { product: 'nope', tier: 'pro', interval: 'monthly' },
      { product: 'chaox', tier: 'team', interval: 'yearly' },
      { product: 'chaox' },
    ];
    for (const query of queries) {
      TestBed.resetTestingModule();
      const { testId } = await render({ query });
      expect(testId('unknown-plan')?.textContent).toContain("That plan isn't offered.");
      expect(testId('pricing-table')).not.toBeNull();
    }
  });

  it('Pro: buys for the Personal workspace at the flat price and goes to Stripe', async () => {
    const { el, api, testId, text, settle } = await render({ query: proMonthly });

    expect(el.querySelector('h1')?.textContent?.replace(/\s+/g, ' ')).toContain(
      'Pro · Chaox · Monthly'
    );
    expect(el.textContent).toContain('Pro is for your Personal workspace: Ada Lovelace.');
    expect(api.billing).toHaveBeenCalledWith('ws_personal');
    expect(el.querySelector('#checkout-seats')).toBeNull();
    expect(text('checkout-total')).toBe('$20.00 per month');
    expect(el.textContent).toContain('Renews each month until an Owner cancels it');

    testId('checkout-continue')!.click();
    await settle();

    expect(api.checkout).toHaveBeenCalledWith('ws_personal', {
      lookupKey: 'chaox_pro_monthly',
      catalogRevision: 'r1',
      seats: undefined,
    });
    expect(location.hash).toBe('#stripe-checkout');
    // Stays busy until the browser leaves for Stripe.
    expect((testId('checkout-continue') as HTMLButtonElement).disabled).toBe(true);
  });

  it('Team: picks the requested team the account owns, with a seat per billable member, priced per seat', async () => {
    const { el, api, testId, text, set } = await render({
      query: { ...teamMonthly, workspace: 'globex' },
    });

    const select = el.querySelector<HTMLSelectElement>('#checkout-team')!;
    // Only teams the account owns (not Initech, where it is an Admin).
    expect([...select.options].map((o) => o.textContent!.trim())).toEqual(['Acme', 'Globex']);
    expect(api.billing).toHaveBeenCalledWith('ws_globex');
    expect(el.querySelector<HTMLInputElement>('#checkout-seats')!.min).toBe('3');
    expect(text('checkout-total')).toBe('$90.00 per month');

    await set('#checkout-seats', '5', 'input');
    expect(text('checkout-total')).toBe('$150.00 per month');

    testId('checkout-continue')!.click();
    expect(api.checkout).toHaveBeenCalledWith(
      'ws_globex',
      expect.objectContaining({ lookupKey: 'chaox_team_monthly', catalogRevision: 'r1', seats: 5 })
    );
  });

  it('identifies same-name teams in the selector and repeats the selected slug beside the price', async () => {
    const other = { ...acme, id: 'ws_other', slug: 'acme-west' };
    const { el, text, set, api, testId } = await render({
      query: teamMonthly,
      workspaces: [acme, other],
    });
    const select = el.querySelector<HTMLSelectElement>('#checkout-team')!;
    expect([...select.options].map((option) => option.text)).toEqual([
      'acme · Acme',
      'acme-west · Acme',
    ]);
    expect(text('checkout-team-summary')).toBe('Acme · acme');
    await set('#checkout-team', other.id, 'change');
    expect(text('checkout-team-summary')).toBe('Acme · acme-west');
    testId('checkout-continue')!.click();
    expect(api.checkout).toHaveBeenCalledWith(other.id, expect.objectContaining({ seats: 3 }));
  });

  it('omits the usage sentence when the plan includes none', async () => {
    const data = pricing();
    data.plans[1].includedUsageUsd = '0.000000';
    const { el, text } = await render({ query: teamMonthly, pricing: data });
    expect(el.querySelector('.page-subtitle')?.textContent?.trim()).toBe(
      '$30.00 per seat per month.'
    );
    expect(text('checkout-total')).toBe('$90.00 per month');
  });

  it('Team: reloads the plan when another team is chosen, and defaults to the first team it owns', async () => {
    const { el, api, set } = await render({ query: teamMonthly });
    expect(api.billing).toHaveBeenLastCalledWith('ws_acme');

    await set('#checkout-team', 'ws_globex', 'change');

    expect(api.billing).toHaveBeenLastCalledWith('ws_globex');
    expect(el.querySelector<HTMLSelectElement>('#checkout-team')!.value).toBe('ws_globex');
  });

  it('Team: starts with the team opened last', async () => {
    rememberLastWorkspace(testMe().sub, globex.id);
    const { api } = await render({ query: teamMonthly });
    expect(api.billing).toHaveBeenCalledExactlyOnceWith(globex.id);
    localStorage.removeItem(`accounts.lastWorkspace:${testMe().sub}`);
  });

  it.each(['retired-team', initech.slug, initech.id, personal.id, ''])(
    'Team: requires an explicit choice for unavailable workspace "%s"',
    async (workspace) => {
      const { api, el, fixture, set, testId } = await render({
        query: { ...teamMonthly, workspace },
      });
      const page = fixture.componentInstance;
      const picker = el.querySelector<HTMLSelectElement>('#checkout-team')!;
      expect(picker.value).toBe('');
      expect(picker.selectedOptions[0].text).toBe('Choose a team');
      expect(testId('team-unavailable')?.getAttribute('role')).toBe('alert');
      expect(api.billing).not.toHaveBeenCalled();
      expect(testId('checkout-total')).toBeNull();
      expect(testId('checkout-continue')).toBeNull();
      await page.buy(page.choice()!);
      expect(api.checkout).not.toHaveBeenCalled();
      await set('#checkout-team', globex.id, 'change');
      expect(testId('team-unavailable')).toBeNull();
      expect(api.billing).toHaveBeenCalledWith(globex.id);
      expect(el.querySelector('.breadcrumb a')?.getAttribute('href')).toContain(
        'workspace=ws_globex'
      );
      testId('checkout-continue')!.click();
      expect(api.checkout).toHaveBeenCalledWith(
        globex.id,
        expect.objectContaining({ lookupKey: 'chaox_team_monthly', catalogRevision: 'r1' })
      );
    }
  );

  it('Team: cancels a stale quote on a reused route and preserves the Pro flow', async () => {
    const delayed = new Subject<Billing>();
    const { api, query, testId, settle } = await render({
      query: { ...teamMonthly, workspace: globex.id },
      billing: (id) => (id === globex.id ? delayed : of(billing(personal))),
    });
    query.next(convertToParamMap({ ...teamMonthly, workspace: 'missing' }));
    await settle();
    delayed.next(billing(globex));
    await settle();
    expect(api.billing).toHaveBeenCalledTimes(1);
    expect(testId('team-unavailable')).not.toBeNull();
    expect(testId('checkout-total')).toBeNull();
    query.next(convertToParamMap({ ...proMonthly, workspace: 'missing' }));
    await settle();
    expect(api.billing).toHaveBeenLastCalledWith(personal.id);
    expect(testId('team-unavailable')).toBeNull();
    expect(testId('checkout-continue')).not.toBeNull();
  });

  it('Team: clears an expired selection on lost ownership, even without a link target', async () => {
    const { api, fixture, testId, settle } = await render({ query: teamMonthly });
    const page = fixture.componentInstance;
    expect(page.workspace()).toBe(acme);
    api.me.mockReturnValue(of(testMe([personal, globex])));
    await page.store.refresh();
    await settle();
    expect(page.selectedId()).toBeNull();
    expect(page.plan()).toBeNull();
    expect(testId('team-unavailable')).not.toBeNull();
    expect(testId('checkout-continue')).toBeNull();
    expect(api.billing).toHaveBeenCalledTimes(1);
  });

  it('Team: clears the price if the final owner check fails', async () => {
    const { api, testId, settle } = await render({
      query: { ...teamMonthly, workspace: globex.id },
      checkout: () =>
        throwError(() => new HttpErrorResponse({ status: 403, error: { code: 'owner-only' } })),
    });
    testId('checkout-continue')!.click();
    await settle();
    expect(api.checkout).toHaveBeenCalledWith(globex.id, expect.anything());
    expect(testId('team-unavailable')).not.toBeNull();
    expect(testId('checkout-total')).toBeNull();
    expect(testId('checkout-continue')).toBeNull();
  });

  it('Team: a newer billing permission takes precedence over cached ownership', async () => {
    const quote = billing(globex);
    quote.permissions.canManage = false;
    const { api, el, testId } = await render({
      query: { ...teamMonthly, workspace: globex.id },
      billing: () => of(quote),
    });
    expect(api.me).toHaveBeenCalledTimes(2);
    expect(api.billing).toHaveBeenCalledTimes(1);
    expect(testId('team-unavailable')).not.toBeNull();
    expect(el.querySelector('#checkout-seats')).toBeNull();
    expect(testId('checkout-total')).toBeNull();
    expect(testId('checkout-continue')).toBeNull();
  });

  it('Team: creating a team from a stale link drops the old target before adding the new ID', async () => {
    const { el, testId } = await render({
      query: { ...teamMonthly, workspace: 'retired' },
      workspaces: [personal, initech],
    });
    expect(testId('team-unavailable')).not.toBeNull();
    const create = el.querySelector<HTMLAnchorElement>('a[href^="/teams/new"]')!;
    expect(new URL(create.href).searchParams.get('next')).toBe(
      '/checkout?product=chaox&tier=team&interval=monthly'
    );
  });

  it('Team: without a team the account owns, links to creating one that comes back here', async () => {
    const { el, api, testId } = await render({
      query: teamMonthly,
      workspaces: [personal, initech],
    });

    expect(el.textContent).toContain('Team plans are for teams you own. Create a team first');
    const next = '/checkout?product=chaox&tier=team&interval=monthly';
    expect(el.querySelector('a[href^="/teams/new"]')?.getAttribute('href')).toBe(
      `/teams/new?next=${encodeURIComponent(next)}`
    );
    expect(api.billing).not.toHaveBeenCalled();
    expect(testId('checkout-continue')).toBeNull();
  });

  it('a workspace with a running plan is changed on its Billing page instead', async () => {
    const { el, api, testId } = await render({
      query: teamMonthly,
      billing: (ref) => of(billing(acme, { workspaceId: ref, subscription: running })),
    });

    expect(testId('has-subscription')?.textContent).toContain(
      'This workspace already has a plan: Team · Chaox · Monthly.'
    );
    expect(el.querySelector('#checkout-seats')).toBeNull();
    expect(testId('checkout-continue')).toBeNull();
    expect(testId('has-subscription')!.querySelector('a')?.getAttribute('href')).toBe(
      '/w/ws_acme/billing?add=chaox'
    );
    expect(api.checkout).not.toHaveBeenCalled();
  });

  it('an ended plan is bought again here', async () => {
    const { testId } = await render({
      query: teamMonthly,
      billing: (ref) =>
        of(
          billing(acme, {
            workspaceId: ref,
            subscription: { ...running, ended: true, entitled: false },
          })
        ),
    });

    expect(testId('has-subscription')).toBeNull();
    expect(testId('checkout-continue')).not.toBeNull();
  });

  it("offers no payment to someone who can't manage the workspace's plan", async () => {
    const { testId } = await render({
      query: proMonthly,
      billing: (ref) =>
        of(
          billing(personal, {
            workspaceId: ref,
            permissions: {
              canManage: false,
              canAddSeats: false,
              canBuyCredit: false,
              canSetSpendLimit: false,
              canViewInvoices: false,
            },
          })
        ),
    });

    expect(testId('checkout-continue')).toBeNull();
  });

  it("shows the problem when the workspace's plan can't be loaded", async () => {
    const { el, testId } = await render({
      query: proMonthly,
      billing: () =>
        throwError(
          () =>
            new HttpErrorResponse({
              status: 503,
              error: { code: 'busy', detail: 'Try again in a moment.' },
            })
        ),
    });

    expect(el.querySelector('[role=alert]')?.textContent).toContain('Try again in a moment.');
    expect(testId('checkout-continue')).toBeNull();
  });

  for (const [code, detail, shown] of [
    [
      'subscription-exists',
      'A subscription exists.',
      'This workspace already has a plan. Change it on its Billing page.',
    ],
    ['busy', 'Try again in a moment.', 'Try again in a moment.'],
  ] as const) {
    it(`when checkout is refused with ${code}, says so and lets the person try again`, async () => {
      const { el, testId, settle } = await render({
        query: proMonthly,
        checkout: () =>
          throwError(() => new HttpErrorResponse({ status: 409, error: { code, detail } })),
      });

      testId('checkout-continue')!.click();
      await settle();

      expect(el.querySelector('[role=alert]')?.textContent).toContain(shown);
      expect((testId('checkout-continue') as HTMLButtonElement).disabled).toBe(false);
      expect(location.hash).toBe('');
    });
  }

  it('back from Stripe through the back/forward cache, "Continue to payment" works again', async () => {
    const { testId, settle } = await render({ query: proMonthly });
    testId('checkout-continue')!.click();
    await settle();
    expect((testId('checkout-continue') as HTMLButtonElement).disabled).toBe(true);

    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: false }));
    await settle();
    expect((testId('checkout-continue') as HTMLButtonElement).disabled).toBe(true);

    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
    await settle();
    expect((testId('checkout-continue') as HTMLButtonElement).disabled).toBe(false);
  });
});

describe('Checkout team changes', () => {
  it('ignores stale plan and seat details from a previous team selection', async () => {
    const late = new Subject<Billing>();
    const { fixture, settle } = await render({
      query: teamMonthly,
      billing: (ref) => (ref === acme.id ? late : of(billing(globex))),
    });
    const page = fixture.componentInstance;
    page.selectedId.set(globex.id);
    await settle();
    page.seats.set(5);
    late.next(billing(acme, { subscription: running }));
    await Promise.resolve();
    expect(page.plan()?.workspaceId).toBe(globex.id);
    expect(page.canBuy()).toBe(true);
    expect(page.seats()).toBe(5);
  });

  it('requires an integer seat count within the quoted range before charging', async () => {
    const { fixture, el, api, testId } = await render({ query: teamMonthly });
    const page = fixture.componentInstance;
    for (const seats of [2, 3.5, 10001]) {
      page.seats.set(seats);
      fixture.detectChanges();
      const input = el.querySelector('#checkout-seats')!;
      expect(input.getAttribute('aria-invalid')).toBe('true');
      expect(input.getAttribute('aria-describedby')).toContain('checkout-seats-error');
      expect(el.querySelector('#checkout-seats-error')).not.toBeNull();
      expect((testId('checkout-continue') as HTMLButtonElement).disabled).toBe(true);
      await page.buy(page.choice()!);
      expect(api.checkout).not.toHaveBeenCalled();
    }
  });
});

it('accepts a plan from the pricing table on the same checkout route and refreshes billing on back', async () => {
  const { fixture, query, settle, testId, api } = await render({
    query: { ...teamMonthly, interval: 'yearly' },
  });
  expect(testId('unknown-plan')).not.toBeNull();
  query.next(convertToParamMap({ ...teamMonthly, workspace: 'globex' }));
  await settle();
  expect(testId('checkout-continue')).not.toBeNull();
  expect(fixture.componentInstance.workspace()).toBe(globex);
  expect(api.billing).toHaveBeenCalledWith(globex.id);

  query.next(convertToParamMap(proMonthly));
  await settle();
  expect(api.billing).toHaveBeenLastCalledWith(personal.id);
  expect(fixture.componentInstance.plan()?.workspaceId).toBe(personal.id);
  query.next(convertToParamMap({}));
  await settle();
  expect(testId('pricing-table')).not.toBeNull();
  expect(fixture.componentInstance.plan()).toBeNull();
});

it('ignores a checkout session for a superseded plan', async () => {
  const redirect = new Subject<{ url: string }>();
  const { fixture, query, settle } = await render({ query: teamMonthly, checkout: () => redirect });
  const page = fixture.componentInstance;
  const request = page.buy(page.choice()!);
  query.next(convertToParamMap({ ...teamMonthly, workspace: 'globex' }));
  await settle();
  const original = location.href;
  redirect.next({ url: STRIPE });
  await request;
  expect(location.href).toBe(original);
  expect(page.stripe.busy()).toBe(false);
  expect(page.workspace()).toBe(globex);
});
