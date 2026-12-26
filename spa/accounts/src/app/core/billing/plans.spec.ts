import { Plan, Pricing } from '@/core/services/api.types';
import { testPrice, testPricing } from '@/core/services/pricing.testing';
import {
  coverage,
  usesOfferPicker,
  formatPrice,
  listPrice,
  priceUnit,
  renewalPlan,
  requestOf,
  resolveCheckout,
  resolveOffer,
  selectionProblem,
  runningSubscription,
  withAllApps,
  withProduct,
  withoutProduct,
} from './plans';

const price = (
  product: string,
  tier: 'pro' | 'team',
  interval: 'monthly' | 'yearly',
  amount: string,
  available = true
) => testPrice({ product, tier, interval, unitAmount: amount, available });

const pricing = testPricing({
  plans: [
    price('chaox', 'pro', 'monthly', '20.00'),
    price('chaox', 'team', 'monthly', '30.00'),
    price('arxtic', 'team', 'monthly', '25.00'),
    { ...price('all-apps', 'team', 'yearly', '700.00'), profiles: { chaox: 'team' } },
    price('biostox', 'pro', 'monthly', '20.00', false),
  ],
});

describe('resolveCheckout', () => {
  it('finds sold combinations, ignoring case', () => {
    expect(resolveCheckout(pricing, 'chaox', 'team', 'monthly')?.lookupKey).toBe(
      'chaox_team_monthly'
    );
    expect(resolveCheckout(pricing, 'ALL-APPS', 'Team', 'yearly')?.unitAmount).toBe('700.00');
  });

  it.each([
    ['an unknown product', 'nope', 'pro', 'monthly'],
    ['Enterprise', 'chaox', 'enterprise', 'monthly'],
    ['Free', 'chaox', 'free', 'monthly'],
    ['an unknown interval', 'chaox', 'pro', 'weekly'],
    ['a combination not sold', 'chaox', 'pro', 'yearly'],
    ['a price Stripe lacks', 'biostox', 'pro', 'monthly'],
    ['missing parameters', null, 'pro', 'monthly'],
  ])('is null for %s', (_, product, tier, interval) => {
    expect(resolveCheckout(pricing, product, tier, interval)).toBeNull();
  });
});

describe('plan requests', () => {
  const plan: Plan = {
    label: 'Team · Chaox · Monthly',
    tier: 'team',
    allApps: false,
    products: ['chaox'],
    interval: 'monthly',
    seats: 3,
    items: [],
    includedUsageUsd: '30.000000',
  };

  it('composes changes from the renewal plan', () => {
    const request = requestOf(plan);
    expect(withProduct(request, 'arxtic')).toEqual({
      products: ['arxtic', 'chaox'],
      interval: 'monthly',
      seats: 3,
    });
    expect(withoutProduct(withProduct(request, 'arxtic'), 'chaox').products).toEqual(['arxtic']);
    expect(withProduct(withAllApps(request), 'chaox').products).toEqual(['all-apps']);
    expect(requestOf({ ...plan, allApps: true, products: ['arxtic', 'chaox'] }).products).toEqual([
      'all-apps',
    ]);
  });

  it('prefers the pending plan', () => {
    const pending = { ...plan, seats: 2 };
    expect(renewalPlan({ plan, pending } as never)?.seats).toBe(2);
    expect(renewalPlan({ plan, pending: null } as never)?.seats).toBe(3);
    expect(renewalPlan(null)).toBeNull();
  });

  it("treats an ended subscription as none, whatever Stripe's status says", () => {
    const subscription = (status: string, ended: boolean) => ({ status, ended, plan }) as never;
    expect(runningSubscription(subscription('active', false))).not.toBeNull();
    expect(runningSubscription(subscription('past_due', false))).not.toBeNull();
    // Set to cancel and past its period end, before Stripe's deletion event: Stripe still says active.
    expect(runningSubscription(subscription('active', true))).toBeNull();
    expect(runningSubscription(subscription('canceled', true))).toBeNull();
    expect(runningSubscription(subscription('incomplete_expired', true))).toBeNull();
    expect(runningSubscription(subscription('none', false))).toBeNull();
    expect(runningSubscription(null)).toBeNull();
  });

  it('prices a request from Stripe prices', () => {
    expect(
      listPrice(pricing, 'team', { products: ['chaox', 'arxtic'], interval: 'monthly', seats: 2 })
    ).toBe(110);
    expect(
      listPrice(pricing, 'team', { products: ['biostox'], interval: 'monthly', seats: 2 })
    ).toBeNull();
  });
});

describe('formatting', () => {
  it('formats prices and units', () => {
    expect(formatPrice('30.00', 'usd')).toBe('$30.00');
    expect(formatPrice(null)).toBe('—');
    expect(priceUnit({ perSeat: true, interval: 'yearly' })).toBe('per seat per year');
    expect(priceUnit({ perSeat: false, interval: 'monthly' })).toBe('per month');
  });
});

describe('catalog offers', () => {
  const bundle = {
    ...price('duo', 'pro', 'monthly', '21'),
    tier: 'atelier',
    lookupKey: 'Duo1',
    custom: true,
    name: 'Creator Duo',
    workspaceKind: 'team' as const,
    profiles: { chaox: 'builder', arxtic: 'editor' },
  };
  const extra = {
    ...bundle,
    lookupKey: 'Storage1',
    name: 'Storage',
    profiles: {},
    addOn: true,
    compatibleWith: ['Duo1'],
  };
  const catalog: Pricing = {
    ...pricing,
    catalogRevision: 'catalog-7',
    plans: [...pricing.plans, bundle, extra, { ...bundle, retired: true, lookupKey: 'Duo0' }],
  };

  it('resolves an exact active price and explicit workspace independently of name or seat billing', () => {
    expect(resolveOffer(catalog, 'Duo1')?.workspaceKind).toBe('team');
    for (const key of ['duo1', 'Duo0', 'Storage1', ''])
      expect(resolveOffer(catalog, key)).toBeNull();
    expect(resolveCheckout(catalog, 'duo', 'atelier', 'monthly')).toBeNull();
  });

  it('says what a plan covers only when its name does not', () => {
    const plan = (key: string) => pricing.plans.find((p) => p.lookupKey === key)!;
    expect(coverage(pricing, plan('chaox_pro_monthly'))).toBe('');
    expect(coverage(pricing, plan('all-apps_team_yearly'))).toBe('Every app');
    expect(coverage(catalog, { ...bundle, profiles: { chaox: 'maker' } })).toBe('Chaox · maker');
  });

  it('rejects overlaps, incompatible additions, workspace leaks and mixed intervals before requesting a quote', () => {
    expect(coverage(catalog, { ...extra, limitIncreases: { 'chaox.compute_hours': 20 } })).toBe(
      '+20 Chaox compute hours · Add to Creator Duo'
    );
    expect(
      selectionProblem(
        catalog,
        'team',
        Array.from({ length: 21 }, (_, i) => String(i))
      )
    ).toContain('20');
    expect(selectionProblem(catalog, 'team', ['Storage1', 'Duo1'])).toBeNull();
    for (const keys of [
      ['Storage1'],
      ['Storage1', 'chaox_team_monthly'],
      ['Duo1', 'chaox_team_monthly'],
      ['Duo0'],
      ['Duo1', 'Duo1'],
      ['Duo1', 'all-apps_team_yearly'],
      ['chaox_pro_monthly'],
    ])
      expect(selectionProblem(catalog, 'team', keys)).not.toBeNull();
  });
});

it('combines an All Apps plan that keeps its list with a new app, without expanding it', () => {
  const bundle = { ...price('all-apps', 'team', 'yearly', '700.00'), profiles: { chaox: 'team' } };
  const studio = price('studio', 'team', 'yearly', '300.00');
  const covered = price('chaox', 'team', 'yearly', '300.00');
  const before = { ...pricing, plans: [bundle, covered] };
  const expanded = {
    ...before,
    products: [...pricing.products, { key: 'studio', name: 'Studio' }],
    plans: [bundle, covered, studio],
  };
  expect(usesOfferPicker(before)).toBe(false);
  expect(usesOfferPicker(expanded)).toBe(true);
  expect(resolveCheckout(expanded, 'all-apps', 'team', 'yearly')).toBe(bundle);
  expect(selectionProblem(expanded, 'team', [bundle.lookupKey, studio.lookupKey])).toBeNull();
  expect(selectionProblem(expanded, 'team', [bundle.lookupKey, covered.lookupKey])).toContain(
    'Two plans'
  );
});
