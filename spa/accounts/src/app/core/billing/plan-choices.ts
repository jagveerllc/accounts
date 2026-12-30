import {
  Billing,
  BillingInterval,
  OfferRequest,
  Plan,
  PlanRequest,
  Pricing,
} from '@/core/services/api.types';
import {
  ALL_APPS,
  findPrice,
  intervalLabel,
  renewalPlan,
  requestOf,
  runningSubscription,
  withAllApps,
  withInterval,
  withProduct,
  withProducts,
  withoutProduct,
} from './plans';

/** A plan change to review, and what the dialog calls it. */
export interface PlanChange {
  title: string;
  request: PlanRequest | OfferRequest;
}

/** What one row of the table of plans is to a workspace that has a plan. */
export interface PlanChoice {
  /** How it relates to the plan the workspace has. */
  note: string | null;
  /** The words on the button, and what an Owner proposes with it. */
  button: string | null;
  change: PlanChange | null;
}

/**
 * Every app and All Apps, for a workspace whose plan is running: what it has, and the one change its row offers. Changes
 * start from what the subscription renews into, because that is what the server changes.
 */
export function planChoices(billing: Billing, pricing: Pricing): Record<string, PlanChoice> {
  const subscription = runningSubscription(billing.subscription)!;
  const now = subscription.plan!;
  const next = renewalPlan(subscription)!;
  const base = requestOf(next);
  const choices: Record<string, PlanChoice> = {};
  for (const { key, name } of [...pricing.products, { key: ALL_APPS, name: 'All Apps' }]) {
    const sold = isSold(billing, pricing, key, next.interval);
    let button: string | null = null;
    let change: PlanChange | null = null;
    if (key === ALL_APPS) {
      if (sold && !next.allApps) {
        button = 'Switch to All Apps';
        change = addition(next, pricing, key);
      }
    } else if (next.allApps) {
      if (sold) {
        button = `Only ${name}`;
        change = { title: `Switch to ${name} only`, request: withProducts(base, [key]) };
      }
    } else if (!next.products.includes(key)) {
      if (sold) {
        button = 'Add';
        change = addition(next, pricing, key);
      }
    } else if (next.products.length > 1) {
      button = 'Remove';
      change = { title: `Remove ${name}`, request: withoutProduct(base, key) };
    }
    choices[key] = { note: noteOf(key, now, next), button, change };
  }
  return choices;
}

/** One more app in the plan, or All Apps instead of it. */
export function addition(plan: Plan, pricing: Pricing, product: string): PlanChange {
  const base = requestOf(plan);
  const name = pricing.products.find((p) => p.key === product)?.name ?? product;
  return product === ALL_APPS
    ? { title: 'Switch to All Apps', request: withAllApps(base) }
    : { title: `Add ${name}`, request: withProduct(base, product) };
}

/** The change to the other billing interval, when everything in the plan is sold in it. */
export function intervalChange(billing: Billing, pricing: Pricing): PlanChange | null {
  const plan = renewalPlan(runningSubscription(billing.subscription));
  if (!plan) return null;
  const request = withInterval(requestOf(plan), plan.interval === 'yearly' ? 'monthly' : 'yearly');
  return request.products.every((product) => isSold(billing, pricing, product, request.interval))
    ? { title: `Switch to ${intervalLabel(request.interval)}`, request }
    : null;
}

export function isSold(
  billing: Billing,
  pricing: Pricing,
  product: string,
  interval: BillingInterval
): boolean {
  return !!findPrice(pricing, product, billing.tier, interval)?.available;
}

function noteOf(key: string, now: Plan, next: Plan): string | null {
  const has = (plan: Plan) =>
    key === ALL_APPS ? plan.allApps : !plan.allApps && plan.products.includes(key);
  if (has(next)) return has(now) ? 'Your plan' : 'From the renewal';
  if (has(now)) return 'Until the renewal';
  return next.allApps && next.products.includes(key) ? 'In your plan' : null;
}
