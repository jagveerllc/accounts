/**
 * Test data for prices. Not imported by application code.
 */
import { PlanPrice, Pricing } from './api.types';

/** One product's plan as the plain catalog sells it: Chaox Pro monthly unless `overrides` say otherwise. */
export function testPrice(overrides: Partial<PlanPrice> = {}): PlanPrice {
  const { product = 'chaox', tier = 'pro', interval = 'monthly' } = overrides;
  const name = overrides.productName ?? product[0].toUpperCase() + product.slice(1);
  return {
    lookupKey: `${product}_${tier}_${interval}`,
    product,
    productName: name,
    name,
    tier,
    interval,
    perSeat: tier === 'team',
    unitAmount: '20.00',
    currency: 'usd',
    includedUsageUsd: '10.000000',
    available: true,
    workspaceKind: tier === 'team' ? 'team' : 'personal',
    profiles: { [product]: tier },
    version: 1,
    custom: false,
    addOn: false,
    retired: false,
    compatibleWith: [],
    limitIncreases: {},
    ...overrides,
  };
}

export function testPricing(overrides: Partial<Pricing> = {}): Pricing {
  return {
    enabled: true,
    currency: 'usd',
    contactUrl: null,
    products: [{ key: 'chaox', name: 'Chaox' }],
    plans: [],
    creditPacks: [],
    catalogRevision: 'r1',
    ...overrides,
  };
}
