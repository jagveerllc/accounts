import { Component, computed, input, model, output } from '@angular/core';
import { RouterLink } from '@angular/router';
import {
  BillingInterval,
  PaidTier,
  PlanPrice,
  Pricing,
  WorkspaceKind,
} from '@/core/services/api.types';
import { PlanChange, PlanChoice } from '@/core/billing/plan-choices';
import {
  ALL_APPS,
  canCheckout,
  coverage,
  formatPrice,
  offerName,
  partialBundle,
  priceUnit,
  tierName,
  usageAllowance,
} from '@/core/billing/plans';

/** The plan that a workspace has: its column says so in each row, and changes it there instead of buying another. */
export interface OwnPlan {
  tier: PaidTier;
  choices: Record<string, PlanChoice>;
  /** Whether it can be changed in the rows now. */
  changes: boolean;
}

/**
 * Plans with Stripe's prices (no hard-coded amounts): one row per product and All Apps, Pro and Team, Monthly or
 * Yearly, and Enterprise by contact. "Choose" opens `/checkout?product=&tier=&interval=`.
 */
@Component({
  selector: 'app-pricing-table',
  imports: [RouterLink],
  template: `
    <div class="mb-4 flex flex-wrap items-center justify-between gap-3">
      <div class="segmented" role="group" aria-label="Billing interval">
        @for (option of intervals; track option.value) {
          <button
            type="button"
            class="segment"
            [class.segment-active]="interval() === option.value"
            [attr.aria-pressed]="interval() === option.value"
            (click)="interval.set(option.value)"
          >
            {{ option.label }}
          </button>
        }
      </div>
      <p class="text-xs text-fg-3">Prices in {{ pricing().currency.toUpperCase() }}, plus tax.</p>
    </div>

    <div class="card-flush" data-testid="pricing-table">
      @for (offer of offers(); track offer.lookupKey) {
        <div
          class="flex flex-wrap items-center justify-between gap-4 border-b border-line px-5 py-4"
          [attr.data-offer]="offer.lookupKey"
        >
          <div class="min-w-0 flex-1 basis-52">
            <p class="eyebrow">
              {{ offer.workspaceKind === 'personal' ? 'Personal' : 'Team' }} workspace{{
                offer.addOn ? ' · Add-on' : ''
              }}
            </p>
            <p class="mt-1 font-display text-base font-semibold wrap-anywhere text-fg">
              {{ name(offer) }}
            </p>
            @if (coverage(pricing(), offer); as includes) {
              <p class="mt-1 text-sm wrap-anywhere text-fg-2">{{ includes }}</p>
            }
          </div>
          <div>
            <p class="text-sm text-fg-2">
              <strong class="text-fg tabular-nums">{{ money(offer) }}</strong> {{ unit(offer) }}
            </p>
            @if (usageAllowance(offer); as allowance) {
              <p class="hint">{{ allowance }}</p>
            }
          </div>
          @if (!buys()) {
            <!-- Only an Owner chooses a plan. The page says so. -->
          } @else if (canCheckout(offer)) {
            <a
              [routerLink]="['/checkout']"
              [queryParams]="checkoutParams(offer)"
              class="btn btn-sm btn-secondary"
              [attr.aria-label]="'Choose ' + name(offer)"
              [attr.data-testid]="'choose-' + offer.lookupKey"
              >Choose</a
            >
          } @else if (offer.addOn && offer.available) {
            <span class="hint">Add it to a plan you have</span>
          } @else {
            <span class="hint">Not available</span>
          }
        </div>
      }
      @if (!offers().length && !rows().length) {
        <p class="p-5 text-sm text-fg-2">No plans for this billing interval.</p>
      }
      @if (rows().length) {
        <div
          class="hidden border-b border-line px-5 py-2.5 text-xs font-medium text-fg-3 sm:grid sm:gap-x-4"
          [class]="columns()"
          aria-hidden="true"
        >
          <span>App</span>
          @for (tier of tiers(); track tier) {
            <span>{{ tierLabel(tier) }}</span>
          }
        </div>
      }
      @for (row of rows(); track row.product) {
        <div
          class="grid gap-x-4 gap-y-3 border-t border-line px-4 py-4 sm:items-center sm:px-5 [&:nth-child(2)]:border-t-0"
          [class]="columns()"
          [attr.data-product]="row.product"
        >
          <div class="col-span-full min-w-0 sm:col-span-1">
            <p class="font-display text-[15px] font-semibold text-fg">{{ row.name }}</p>
          </div>
          @for (tier of tiers(); track tier) {
            <div
              class="flex min-w-0 flex-col items-start lg:grid lg:grid-cols-[minmax(0,1fr)_auto] lg:items-center lg:gap-3"
            >
              <p class="eyebrow mb-1 sm:hidden">{{ tierLabel(tier) }}</p>
              @if (row.prices[tier]; as price) {
                <div class="flex-1 pb-3 text-xs text-fg-3 lg:pb-0">
                  <p>
                    <span
                      class="block font-display text-lg leading-6 font-semibold text-fg tabular-nums lg:inline"
                      >{{ money(price) }}</span
                    >
                    {{ unit(price) }}
                  </p>
                  @if (coverage(pricing(), price); as includes) {
                    <p class="mt-1">{{ includes }}</p>
                  }
                  @if (usageAllowance(price); as allowance) {
                    <p class="mt-1">{{ allowance }}</p>
                  }
                </div>
                @if (own()?.tier === tier) {
                  @let choice = own()!.choices[row.product];
                  <div class="flex flex-wrap items-center gap-2 lg:justify-end">
                    @if (choice.note; as note) {
                      <span class="badge" [class.badge-accent]="note === 'Your plan'">{{
                        note
                      }}</span>
                    }
                    @if (own()!.changes && choice.change; as change) {
                      <button
                        type="button"
                        class="btn btn-sm"
                        [class]="choice.note ? 'btn-ghost' : 'btn-secondary'"
                        [attr.data-testid]="'change-' + row.product"
                        (click)="proposed.emit(change)"
                      >
                        {{ choice.button }}
                        @if (!choice.button!.includes(row.name)) {
                          <span class="sr-only"> {{ row.name }}</span>
                        }
                      </button>
                    }
                  </div>
                } @else if (!buys()) {
                  <!-- Only an Owner chooses a plan. The page says so. -->
                } @else if (canCheckout(price)) {
                  <a
                    [routerLink]="['/checkout']"
                    [queryParams]="checkoutParams(price)"
                    class="btn btn-sm btn-secondary max-sm:w-full"
                    [attr.aria-label]="'Choose ' + tierLabel(tier) + ' for ' + row.name"
                    [attr.data-testid]="'choose-' + price.lookupKey"
                    >Choose {{ tierLabel(tier) }}</a
                  >
                } @else {
                  <p class="text-xs text-fg-3">Not available</p>
                }
              } @else {
                <p class="text-fg-4">—</p>
              }
            </div>
          }
        </div>
      }
      @if (showEnterprise() && pricing().contactUrl; as contact) {
        <div
          class="flex flex-wrap items-center justify-between gap-3 border-t border-line bg-surface-2/50 px-5 py-4"
        >
          <div>
            <p class="font-display text-[15px] font-semibold text-fg">Enterprise</p>
            <p class="mt-0.5 text-xs text-fg-3">Custom contracts for larger teams.</p>
          </div>
          <a [href]="contact" class="btn btn-sm btn-ghost" rel="noopener">Contact us</a>
        </div>
      }
    </div>
    <p class="hint mt-3">
      Additional usage draws on prepaid credit first. Once credit runs out, on-demand charges apply
      only if an Owner or Admin has enabled them.
    </p>
  `,
})
export class PricingTableComponent {
  readonly pricing = input.required<Pricing>();
  /** Show only what this kind of workspace can have: Pro is for Personal ones, Team and Enterprise for teams. */
  readonly kind = input<WorkspaceKind | null>(null);
  /** The workspace that the checkout links are for. Empty: one that the link before named isn't the person's. */
  readonly workspace = input<string | null>();
  readonly name = offerName;
  readonly coverage = coverage;
  readonly canCheckout = canCheckout;
  readonly offers = computed(() =>
    this.pricing().plans.filter(
      (p) =>
        (p.custom || p.addOn) &&
        !p.retired &&
        p.interval === this.interval() &&
        (!this.kind() || p.workspaceKind === this.kind())
    )
  );
  readonly interval = model<BillingInterval>('monthly');
  /** Whether the person may choose a plan, or only compares them. */
  readonly buys = input(true);
  /** The plan that the workspace already has. */
  readonly own = input<OwnPlan | null>(null);
  readonly proposed = output<PlanChange>();

  readonly intervals: { value: BillingInterval; label: string }[] = [
    { value: 'monthly', label: 'Monthly' },
    { value: 'yearly', label: 'Yearly' },
  ];
  readonly tiers = computed<PaidTier[]>(() => {
    const kind = this.kind();
    return kind ? [kind === 'personal' ? 'pro' : 'team'] : ['pro', 'team'];
  });
  /** Enterprise is for teams, by contract (contact only). */
  readonly showEnterprise = computed(() => this.kind() !== 'personal');
  /** Product, then one column per tier (sm and up); on phones the tiers sit side by side under the product. */
  readonly columns = computed(() =>
    this.tiers().length === 1
      ? 'grid-cols-1 sm:grid-cols-[minmax(0,1.4fr)_minmax(0,1fr)]'
      : 'grid-cols-2 sm:grid-cols-[minmax(0,0.7fr)_minmax(0,1fr)_minmax(0,1fr)]'
  );

  readonly rows = computed(() => {
    const pricing = this.pricing();
    const keys = [...pricing.products.map((p) => p.key), ALL_APPS];
    return keys
      .map((product) => {
        const prices: Partial<Record<PaidTier, PlanPrice>> = {};
        for (const p of pricing.plans.filter(
          (x) =>
            !x.custom &&
            !x.addOn &&
            !x.retired &&
            x.product === product &&
            x.interval === this.interval()
        )) {
          prices[p.tier] = p;
        }
        const name =
          product === ALL_APPS
            ? 'All Apps'
            : (pricing.products.find((p) => p.key === product)?.name ?? product);
        return { product, name, prices };
      })
      .filter((row) => this.tiers().some((tier) => row.prices[tier]));
  });

  checkoutParams(price: PlanPrice): Record<string, string> {
    const workspace = this.workspace();
    return {
      ...(workspace == null ? {} : { workspace }),
      ...(price.custom || partialBundle(this.pricing(), price)
        ? { lookupKey: price.lookupKey }
        : { product: price.product, tier: price.tier, interval: price.interval }),
    };
  }

  tierLabel(tier: string): string {
    return tierName(tier);
  }

  money(price: PlanPrice): string {
    return formatPrice(price.unitAmount, price.currency);
  }

  unit(price: PlanPrice): string {
    return priceUnit(price);
  }

  readonly usageAllowance = usageAllowance;
}
