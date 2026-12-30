import { region } from '@jagveerllc/platform/i18n';
import { formatUsd } from '@/core/format';
import {
  Billing,
  BillingInterval,
  PaidTier,
  Plan,
  PlanPrice,
  PlanRequest,
  Pricing,
  Subscription,
  SubscriptionStatus,
  WorkspaceKind,
} from '@/core/services/api.types';

/** The bundle's product key (`/checkout?product=all-apps`). */
export const ALL_APPS = 'all-apps';

const INTERVALS: readonly BillingInterval[] = ['monthly', 'yearly'];

/** Only an omitted workspace allows a default. Empty or conflicting targets require a choice. */
export function checkoutWorkspace(values: string[]): string | undefined {
  return values.length > 1 ? '' : values[0]?.toLowerCase();
}

/**
 * The plan `/checkout?product=&tier=&interval=` asks for (saas-design.md 12.6), or null when the combination isn't sold
 * (the page then shows the pricing choices instead of an error).
 */
export function resolveCheckout(
  pricing: Pricing,
  product: string | null | undefined,
  tier: string | null | undefined,
  interval: string | null | undefined
): PlanPrice | null {
  const p = product?.trim().toLowerCase();
  const t = tier?.trim().toLowerCase() as PaidTier | undefined;
  const i = interval?.trim().toLowerCase() as BillingInterval | undefined;
  if (!p || !t || !i || !INTERVALS.includes(i)) {
    return null;
  }
  // A product's link must never silently select a custom offer with a similar name.
  const matches = pricing.plans.filter(
    (plan) =>
      !plan.custom &&
      plan.product === p &&
      plan.tier === t &&
      plan.interval === i &&
      canCheckout(plan)
  );
  return matches.length === 1 ? matches[0] : null;
}

export function findPrice(
  pricing: Pricing | null,
  product: string,
  tier: PaidTier,
  interval: BillingInterval
): PlanPrice | null {
  return (
    pricing?.plans.find(
      (p) =>
        !p.retired &&
        !p.custom &&
        !p.addOn &&
        p.product === product &&
        p.tier === tier &&
        p.interval === interval
    ) ?? null
  );
}

/** "30.00" in USD -> "$30.00". */
export function formatPrice(amount: string | null | undefined, currency = 'usd'): string {
  if (amount === null || amount === undefined || amount === '') {
    return '—';
  }
  const value = Number(amount);
  if (!Number.isFinite(value)) {
    return '—';
  }
  try {
    return value.toLocaleString(region().locale ?? 'en-US', {
      style: 'currency',
      currency: currency.toUpperCase(),
    });
  } catch {
    return `${value.toFixed(2)} ${currency.toUpperCase()}`;
  }
}

export function intervalUnit(interval: BillingInterval): string {
  return interval === 'yearly' ? 'year' : 'month';
}

export function intervalLabel(interval: BillingInterval): string {
  return interval === 'yearly' ? 'Yearly' : 'Monthly';
}

export function tierName(tier: string): string {
  return tier === 'team'
    ? 'Team'
    : tier === 'pro'
      ? 'Pro'
      : tier === 'enterprise'
        ? 'Enterprise'
        : tier === 'free'
          ? 'Free'
          : tier;
}

/** "per seat per month" or "per month". */
export function priceUnit(price: Pick<PlanPrice, 'perSeat' | 'interval'>): string {
  return `${price.perSeat ? 'per seat ' : ''}per ${intervalUnit(price.interval)}`;
}

/** What a plan includes each period, or nothing. Credit is something else: it is bought, and carries over. */
export function usageAllowance(price: PlanPrice): string | null {
  const amount = Number(price.includedUsageUsd);
  if (!Number.isFinite(amount) || amount <= 0) return null;
  return `Includes ${formatUsd(price.includedUsageUsd)} of usage${price.perSeat ? ' per seat' : ''}`;
}

/** Statuses of a subscription that still exists in Stripe. */
const LIVE: readonly SubscriptionStatus[] = [
  'incomplete',
  'trialing',
  'active',
  'past_due',
  'unpaid',
  'paused',
];

/**
 * The subscription while it runs, or null: without one, and once it has ended (`ended`: set to cancel and past its
 * period end, also before Stripe's deletion event arrives, or ended by Stripe). An ended plan can't be resumed or
 * changed: the workspace is on Free, and a new checkout subscribes again.
 */
export function runningSubscription(
  subscription: Subscription | null | undefined
): Subscription | null {
  return subscription && !subscription.ended && LIVE.includes(subscription.status)
    ? subscription
    : null;
}

/** Whether a plan can't be changed for now: it is cancelled, or an invoice is unpaid. */
export function planBlocked(running: Subscription | null): boolean {
  return (
    !!running && (running.cancelAtPeriodEnd || !['active', 'trialing'].includes(running.status))
  );
}

/** The words on a link to the Plans page. */
export function plansLink({ permissions, subscription }: Billing): string {
  const running = runningSubscription(subscription);
  if (!permissions.canManage || planBlocked(running)) return 'See the plan';
  return running?.plan ? 'Change the plan' : 'Compare plans';
}

/** The plan a subscription renews into: the pending change, else the current plan. */
export function renewalPlan(subscription: Subscription | null | undefined): Plan | null {
  return subscription?.pending ?? subscription?.plan ?? null;
}

export function requestOf(plan: Plan): PlanRequest {
  return {
    products: plan.allApps ? [ALL_APPS] : [...plan.products].sort(),
    interval: plan.interval,
    seats: plan.seats,
  };
}

export function withProduct(request: PlanRequest, product: string): PlanRequest {
  if (request.products.includes(ALL_APPS) || request.products.includes(product)) {
    return request;
  }
  return { ...request, products: [...request.products, product].sort() };
}

export function withoutProduct(request: PlanRequest, product: string): PlanRequest {
  return { ...request, products: request.products.filter((p) => p !== product) };
}

export function withAllApps(request: PlanRequest): PlanRequest {
  return { ...request, products: [ALL_APPS] };
}

export function withProducts(request: PlanRequest, products: string[]): PlanRequest {
  return { ...request, products: [...products].sort() };
}

export function withInterval(request: PlanRequest, interval: BillingInterval): PlanRequest {
  return { ...request, interval };
}

export function withSeats(request: PlanRequest, seats: number): PlanRequest {
  return { ...request, seats };
}

/** The list price of a request per interval, from Stripe's prices (null when one is missing). */
export function listPrice(
  pricing: Pricing | null,
  tier: PaidTier,
  request: PlanRequest
): number | null {
  let total = 0;
  for (const product of request.products) {
    const price = findPrice(pricing, product, tier, request.interval);
    if (!price?.unitAmount) {
      return null;
    }
    total += Number(price.unitAmount) * (price.perSeat ? (request.seats ?? 1) : 1);
  }
  return total;
}

/**
 * An All Apps plan that covers fewer apps than there are: it keeps its list when the operator adds one. The form with
 * one row per product can't express both that plan and a separate one for the new app.
 */
export function partialBundle(pricing: Pricing, price: PlanPrice): boolean {
  if (price.product !== ALL_APPS || price.custom) return false;
  const coverage = Object.keys(price.profiles);
  return (
    coverage.length !== pricing.products.length ||
    pricing.products.some((item) => !coverage.includes(item.key))
  );
}

export function usesOfferPicker(pricing: Pricing | null): boolean {
  return !!pricing?.plans.some(
    (p) => p.custom || p.addOn || p.retired || partialBundle(pricing, p)
  );
}

/** Whether a Team's plan has seats. Every plan of the plain catalog does; of the others, those with a price per seat. */
export function countsSeats(pricing: Pricing | null, plan: Plan): boolean {
  return (
    !usesOfferPicker(pricing) ||
    plan.items.some(
      (item) => pricing?.plans.find((price) => price.lookupKey === item.lookupKey)?.perSeat
    )
  );
}

export function canCheckout(price: PlanPrice): boolean {
  return (
    price.available &&
    !price.retired &&
    !price.addOn &&
    !!price.unitAmount &&
    Number.isFinite(Number(price.unitAmount))
  );
}

/** Lookup keys are immutable, case-sensitive price IDs. Never fall back to a different price. */
export function resolveOffer(pricing: Pricing, key: string): PlanPrice | null {
  const matches = pricing.plans.filter((p) => key && p.lookupKey === key);
  return matches.length === 1 && canCheckout(matches[0]) ? matches[0] : null;
}

export function offerName(price: PlanPrice): string {
  return price.custom ? price.name : tierName(price.tier) + ' · ' + price.productName;
}

export function coverage(pricing: Pricing, price: PlanPrice): string {
  if (price.addOn) {
    const names = pricing.plans
      .filter((p) => !p.retired && price.compatibleWith.includes(p.lookupKey))
      .map(offerName);
    const increases = Object.entries(price.limitIncreases).map(([target, amount]) => {
      const [product, limit] = target.split('.', 2);
      const name = pricing.products.find((p) => p.key === product)?.name ?? product;
      return '+' + amount + ' ' + name + ' ' + (limit ?? '').replaceAll('_', ' ');
    });
    const eligible = names.length
      ? 'Add to ' + names.join(' or ')
      : 'Requires a compatible subscription';
    return [...increases, eligible].join(' · ');
  }
  // One app's plan covers that app, as its name says.
  if (!price.custom && !partialBundle(pricing, price)) {
    return price.product === ALL_APPS ? 'Every app' : '';
  }
  return Object.entries(price.profiles)
    .map(
      ([product, profile]) =>
        (pricing.products.find((p) => p.key === product)?.name ?? product) + ' · ' + profile
    )
    .join(', ');
}

/** Mirrors catalog exclusions for immediate feedback. The server still quotes and authorizes every change. */
export function selectionProblem(
  pricing: Pricing,
  kind: WorkspaceKind,
  keys: string[]
): string | null {
  if (!keys.length) return 'Select a plan for this workspace.';
  if (keys.length > 20) return 'Choose up to 20 plans and add-ons.';
  const selected = pricing.plans.filter((p) => keys.includes(p.lookupKey));
  if (
    selected.length !== keys.length ||
    new Set(keys).size !== keys.length ||
    selected.some((p) => !p.available || p.retired || p.workspaceKind !== kind)
  ) {
    return 'Choose a replacement for each unavailable plan before continuing.';
  }
  const covered = new Set<string>();
  for (const price of selected) {
    if (price.interval !== selected[0].interval || price.currency !== selected[0].currency) {
      return 'Choose plans with the same billing interval and currency.';
    }
    if (price.addOn) {
      if (!selected.some((base) => !base.addOn && price.compatibleWith.includes(base.lookupKey))) {
        return 'Select a compatible plan for ' + offerName(price) + ' or remove the add-on.';
      }
      continue;
    }
    for (const product of Object.keys(price.profiles)) {
      if (covered.has(product)) return 'Two plans cover ' + product + '. Choose one of them.';
      covered.add(product);
    }
  }
  return null;
}
