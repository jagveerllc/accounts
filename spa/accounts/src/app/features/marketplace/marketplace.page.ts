import {
  Component,
  computed,
  effect,
  ElementRef,
  inject,
  InjectionToken,
  linkedSignal,
  OnDestroy,
  signal,
  viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { problemCode } from '@jagveerllc/platform/http';
import { AuthService } from '@/core/auth';
import { CONFIRMATION_WAITS_MS } from '@/core/billing/confirmation-waits';
import { APP_CONFIG } from '@/core/config/app-config';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import { scrollBehavior } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import {
  MarketplaceApi,
  MarketplaceOffer,
  MarketplaceOrder,
  MarketplaceStore,
  OrderAction,
  OrderSupportRequest,
  SellerApplication,
} from '@/core/services/marketplace-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { CreatorApplication, canApply } from './creator-application';
import { MarketplaceOperator } from './marketplace-operator';
import { canViewSupport, OrderSupport, supportAction } from './order-support';
import { SellerStatement } from './seller-statement';
import { SellerSteps } from './seller-steps';
import { StripePartName, StripeView } from './stripe-view';

type Tab = 'purchases' | 'sales' | 'payouts' | 'account' | 'tax' | 'application' | 'review';

function orderId(input: string | null): string | null {
  if (!input || !/^(?:[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})$/i.test(input))
    return null;
  return input
    .toLowerCase()
    .replaceAll('-', '')
    .replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5');
}

export const MARKETPLACE_REDIRECT = new InjectionToken<(url: string) => void>(
  'Marketplace redirect',
  {
    providedIn: 'root',
    factory: () => (url) => window.location.assign(url),
  }
);

/** Never hand an arbitrary return link, userinfo, port or lookalike domain to the browser. */
export function stripeDestination(link: string, checkout: boolean): string {
  const url = new URL(link);
  const hosts = checkout ? ['checkout.stripe.com'] : ['connect.stripe.com', 'dashboard.stripe.com'];
  if (
    url.protocol !== 'https:' ||
    url.port ||
    url.username ||
    url.password ||
    !hosts.includes(url.hostname)
  ) {
    throw new Error('Invalid payment destination.');
  }
  return url.href;
}

@Component({
  selector: 'app-marketplace-page',
  imports: [
    RouterLink,
    CreatorApplication,
    MarketplaceOperator,
    OrderSupport,
    SellerStatement,
    SellerSteps,
    StripeView,
  ],
  template: `
    <div class="page page-narrow">
      <header class="page-header">
        <div>
          <h1 class="page-title">Marketplace</h1>
          <p class="page-subtitle">Manage purchases, subscriptions and creator earnings.</p>
        </div>
        @if (enabled) {
          <button class="btn btn-secondary" type="button" [disabled]="busy()" (click)="refresh()">
            Refresh
          </button>
        }
      </header>
      @if (!enabled) {
        <p class="notice notice-info">The marketplace is unavailable.</p>
      }
      <p
        #status
        role="status"
        class="scroll-mt-20"
        [class.mb-4]="!!message()"
        [class.hint]="!message()"
      >
        {{ message() || (busy() ? 'Working…' : '') }}
      </p>
      @if (reopen(); as url) {
        <a class="btn btn-secondary mt-3" [href]="url">Reopen product</a>
      }
      @if (signInNeeded()) {
        <button class="btn btn-secondary mt-3" type="button" (click)="signIn()">
          Sign in again
        </button>
      }
      @if (store(); as data) {
        @if (data.creatorProgram && data.test) {
          <p class="notice notice-info">
            Creator marketplace test mode. No real payments or payouts. Use test information only.
          </p>
        }
        <nav class="tabs mt-4 mb-6" aria-label="Marketplace">
          @for (item of tabs(); track item.key) {
            <a
              class="tab"
              [class.tab-active]="tab() === item.key"
              [attr.aria-current]="tab() === item.key ? 'page' : null"
              routerLink="/marketplace"
              queryParamsHandling="merge"
              [queryParams]="{ view: item.key === 'purchases' ? null : item.key, order: null }"
              >{{ item.label }}</a
            >
          }
        </nav>
        @if (data.creatorProgram && (tab() === 'application' || tab() === 'payouts')) {
          <app-seller-steps [program]="data.creatorProgram" [payouts]="data.payoutStatus" />
        }
        @if (tab() === 'application' && data.creatorProgram; as program) {
          <app-creator-application
            class="block"
            [program]="program"
            [payouts]="data.payoutStatus"
            [busy]="busy()"
            (apply)="apply($event)"
          />
        }
        @if (tab() === 'purchases' && !receipt() && (filtered() || offers().length)) {
          <section class="section" aria-labelledby="offers">
            <div class="section-header">
              <h2 id="offers" class="section-title">Offers</h2>
              @if (filtered()) {
                <a routerLink="/marketplace" class="link text-sm">Show all offers</a>
              }
            </div>
            @if (!data.acceptOrders) {
              <p class="notice notice-info mb-3">New orders are paused.</p>
            }
            <div class="grid gap-4 md:grid-cols-2">
              @for (offer of offers(); track offer.id) {
                <article class="card min-w-0 wrap-anywhere">
                  <h3 class="card-title">{{ offer.label }}</h3>
                  @if (offer.termsVersion) {
                    <p class="hint">
                      {{ productName(offer.product) }} ·
                      {{ offer.kind === 'tip' ? 'Optional tip' : 'Personal license' }}
                    </p>
                  } @else {
                    <p class="hint">{{ offer.product }} · {{ offer.resource }}</p>
                  }
                  <p class="mt-3 font-medium">
                    {{ money(offer.amount, offer.currency) }}
                    @if (offer.kind === 'monthly') {
                      per month
                    } @else if (offer.kind === 'yearly') {
                      per year
                    }
                    @if (offer.kind !== 'tip') {
                      plus tax
                    }
                  </p>
                  @if (offer.termsVersion) {
                    <p class="hint">
                      The platform retains {{ money(offer.fee, offer.currency) }}. The creator also
                      pays processing fees.
                    </p>
                    <p class="mt-3 text-sm">{{ offer.license }}</p>
                    @if (offer.kind !== 'tip') {
                      <p class="hint mt-2">
                        Stripe shows the final total including any applicable tax before payment.
                      </p>
                      <!-- Some states want this apart from every other term. -->
                      <div class="mt-4 text-sm">
                        <label class="flex items-start gap-2">
                          <input
                            type="checkbox"
                            class="mt-1"
                            #license
                            [disabled]="busy() || !data.acceptOrders || !offer.license"
                            [checked]="licensed() === offer"
                            (change)="licensed.set(license.checked ? offer : null)"
                          />
                          I am buying a license to use this work here, not the work itself. It ends
                          with a refund, and can end if I break the terms or the title has to be
                          taken down.
                        </label>
                        @if (terms) {
                          <a class="link" target="_blank" rel="noopener noreferrer" [href]="terms"
                            >Read the full license terms (opens in a new tab)</a
                          >
                        }
                      </div>
                    }
                    <label class="mt-4 flex items-start gap-2 text-sm">
                      <input
                        type="checkbox"
                        class="mt-1"
                        #consent
                        [disabled]="busy() || !data.acceptOrders || !offer.license"
                        [checked]="accepted() === offer"
                        (change)="accepted.set(consent.checked ? offer : null)"
                      />
                      I live in the United States, am legally an adult and am authorized to pay. I
                      agree to these terms ({{ offer.termsVersion }}).
                    </label>
                  } @else {
                    <p class="hint">
                      The operator retains {{ money(offer.fee, offer.currency) }}. Creator funds are
                      held for {{ data.refundDays }} days before transfer.
                    </p>
                    @if (offer.kind === 'tip') {
                      <p class="mt-2 text-sm">A tip gives you no additional access.</p>
                    }
                  }
                  @if (offer.kind === 'monthly' || offer.kind === 'yearly') {
                    <p class="mt-2 text-sm">
                      This subscription renews automatically until cancelled.
                    </p>
                  }
                  <button
                    type="button"
                    class="btn btn-primary mt-4"
                    [disabled]="busy() || !data.acceptOrders || !agreed(offer)"
                    [attr.data-offer]="offer.id"
                    (click)="checkout(offer)"
                  >
                    Continue to checkout
                  </button>
                </article>
              } @empty {
                <p class="hint">
                  No matching offers are available. Open a title in the product to check access and
                  see the latest price.
                </p>
                @if (requestedTitle(); as title) {
                  <a class="btn btn-secondary" [href]="title">Reopen title</a>
                }
              }
            </div>
          </section>
        }
        @if (tab() === 'sales') {
          <app-seller-statement />
        }
        @if (tab() === 'purchases' || tab() === 'sales') {
          <section class="section" aria-labelledby="orders">
            <h2 id="orders" class="section-title mb-4">
              {{
                tab() === 'sales'
                  ? 'Recent sales and tips'
                  : library()
                    ? 'All purchases and tips'
                    : memberships()
                      ? 'Your open memberships'
                      : 'Recent purchases'
              }}
            </h2>
            @if (tab() === 'purchases') {
              <div class="page-actions mb-3">
                @if (memberships() || library()) {
                  <button
                    type="button"
                    class="btn btn-secondary"
                    [disabled]="busy()"
                    (click)="recentOrders()"
                  >
                    Recent purchases
                  </button>
                }
                @if (!library()) {
                  <button
                    type="button"
                    class="btn btn-secondary"
                    [disabled]="busy()"
                    (click)="loadLibrary()"
                  >
                    All purchases and tips
                  </button>
                }
                @if (!memberships()) {
                  <button
                    type="button"
                    class="btn btn-secondary"
                    [disabled]="busy()"
                    (click)="loadMemberships()"
                  >
                    Manage memberships
                  </button>
                }
              </div>
            }
            @if (data.creatorProgram && tab() === 'purchases') {
              <p class="hint mb-3">
                For help with a purchase or tip, choose Get order help on the receipt. If you cannot
                find your order, contact
                @if (support) {
                  <a class="link" [href]="support" rel="noreferrer">Support</a>
                } @else {
                  the operator
                }
                with your order ID if available.
              </p>
            }
            <p role="status" [class]="arrival() ? 'notice notice-info mb-3' : ''">
              {{ arrival() }}
            </p>
            @for (order of listed(); track $index) {
              <article
                class="card mt-3 wrap-anywhere"
                [class.border-accent-fg]="receipt()?.id === order.id"
              >
                <h3 class="card-title">{{ order.label }}</h3>
                <p class="hint">
                  {{
                    order.kind === 'tip'
                      ? order.buyer
                        ? 'Tip sent'
                        : 'Tip received'
                      : order.buyer
                        ? 'Purchase'
                        : 'Sale'
                  }}
                  · {{ order.id }}
                </p>
                @if (order.gross === null) {
                  <p class="mt-2 text-sm">
                    {{ order.closed ? 'Closed' : 'Awaiting payment confirmation' }}
                  </p>
                } @else {
                  <p class="mt-2 text-sm">
                    {{ money(order.gross, order.currency) }}
                    @if (order.tax) {
                      including {{ money(order.tax, order.currency) }} tax
                    }
                    @if (order.paid_at) {
                      · {{ date(order.paid_at) }}
                    }
                    @if (order.remedy_total != null) {
                      · Total returned by refund and dispute
                      {{ money(order.remedy_total, order.currency) }}
                    } @else if (order.refunded) {
                      · Refunded {{ money(order.refunded, order.currency) }}
                    }
                    @if (order.review) {
                      · Under review
                    }
                  </p>
                  @if (order.license) {
                    <details class="mt-3 text-sm">
                      <summary class="cursor-pointer font-medium">
                        {{ order.kind === 'tip' ? 'Tip terms' : 'License and refund terms' }}
                      </summary>
                      <p class="mt-2">{{ order.license }}</p>
                      <p class="hint">
                        Terms {{ order.terms_version }} · Offer revision {{ order.revision }} ·
                        Release {{ order.version }}
                      </p>
                    </details>
                  }
                  @if (order.buyer) {
                    @if (order.kind !== 'tip') {
                      <p class="hint">{{ active(order) ? 'Access active' : 'Access inactive' }}</p>
                      @if (titleUrl(order); as url) {
                        <a class="btn btn-primary mt-3" [href]="url" rel="noreferrer"
                          >Open {{ order.label }}</a
                        >
                      }
                    }
                    @if (order.refund_requested_at) {
                      <p class="hint mt-2">
                        Refund requested {{ date(order.refund_requested_at) }}.
                      </p>
                    } @else if (order.license && refundDue(order); as day) {
                      <p class="hint mt-2">Full refund request deadline · {{ day }}</p>
                    }
                    @if (refundOutcome(order); as outcome) {
                      <p class="hint mt-2">{{ outcome }}</p>
                    }
                  } @else {
                    <p class="mt-2 text-sm">
                      Creator share {{ money(order.payable, order.currency) }} · Transferred
                      {{ money(order.transferred, order.currency) }}
                    </p>
                    @if (order.platform_fee != null) {
                      <p class="hint">
                        Platform fee {{ money(order.platform_fee, order.currency) }}
                      </p>
                    }
                    @if (order.processing_fee != null) {
                      <p class="hint">
                        Processing fee
                        {{ money(order.processing_fee, order.balance_currency || order.currency) }}
                      </p>
                    }
                    @if (order.payable > order.transferred) {
                      <p class="hint">
                        Eligible for release from {{ date(order.release_at) }}. Bank payout timing
                        is separate.
                      </p>
                    }
                  }
                }
                @let canCancel = canAct(order, 'cancel');
                @let canRefund = canAct(order, 'refund-request');
                @if (canCancel || canRefund) {
                  <div class="page-actions mt-3">
                    @if (canCancel) {
                      <button
                        class="btn btn-secondary"
                        type="button"
                        [disabled]="busy()"
                        (click)="confirming.set(order)"
                      >
                        Cancel at period end
                      </button>
                    }
                    @if (canRefund) {
                      <button
                        class="btn btn-secondary"
                        type="button"
                        [disabled]="busy()"
                        (click)="action(order, 'refund-request')"
                      >
                        Request a refund
                      </button>
                    }
                  </div>
                  @if (confirming() === order) {
                    <p class="mt-2 text-sm">
                      Stop renewing {{ order.label }} at the end of this period?
                    </p>
                    <div class="page-actions mt-2">
                      <button
                        type="button"
                        class="btn btn-secondary"
                        [disabled]="busy()"
                        (click)="confirming.set(null)"
                      >
                        Keep subscription
                      </button>
                      <button
                        type="button"
                        class="btn btn-primary"
                        [disabled]="busy()"
                        (click)="action(order, 'cancel')"
                      >
                        Confirm cancellation
                      </button>
                    </div>
                  }
                }
                @if (canViewSupport(order)) {
                  <app-order-support
                    [order]="order"
                    [busy]="busy()"
                    (send)="requestSupport(order, $event)"
                  />
                } @else if (order.creator && !order.buyer) {
                  @switch (order.support_notice) {
                    @case ('open') {
                      <p class="hint mt-2">A support case is open for this order.</p>
                    }
                    @case ('closed') {
                      <p class="hint mt-2">The support case for this order is closed.</p>
                    }
                  }
                }
              </article>
            } @empty {
              <p class="hint">
                {{
                  library()
                    ? 'No more purchases or tips.'
                    : memberships()
                      ? 'No more memberships.'
                      : tab() === 'sales'
                        ? 'No sales yet.'
                        : 'No purchases yet.'
                }}
              </p>
            }
            @if (library()?.length === 50) {
              <button
                type="button"
                class="btn btn-secondary mt-3"
                [disabled]="busy()"
                (click)="loadLibrary(library()?.at(-1)?.id)"
              >
                Older purchases and tips
              </button>
            }
            @if (memberships()?.length === 100) {
              <button
                type="button"
                class="btn btn-secondary mt-3"
                [disabled]="busy()"
                (click)="loadMemberships(memberships()?.at(-1)?.id)"
              >
                Next memberships
              </button>
            }
          </section>
        }
        @if (tab() === 'payouts') {
          <section aria-labelledby="payouts">
            <h2 id="payouts" class="section-title mb-2">Creator payouts</h2>
            @switch (data.payoutStatus) {
              @case ('not-started') {
                <p>
                  Set up payouts with Stripe. Nobody can buy your titles before that, even approved
                  ones.
                </p>
              }
              @case ('needs-attention') {
                <p role="status">
                  Your payout setup isn’t finished, so nobody can buy your titles or leave a tip.
                  Give Stripe the details it asks for below. Sales start by themselves about a
                  minute later.
                </p>
              }
              @case ('unavailable') {
                <p role="status">
                  We couldn’t confirm payout eligibility. Refresh to check again before selling.
                </p>
              }
              @case ('ready') {
                <p role="status">Your payout account is ready.</p>
              }
            }
            @if (data.payoutStatus === 'suspended') {
              <p>
                Your payouts are on hold.
                @if (support) {
                  <a class="link" [href]="support" rel="noreferrer">Support</a> can tell you more.
                } @else {
                  Ask the people who run this service about it.
                }
              </p>
            } @else if (data.creator) {
              @if (data.payoutStatus !== 'needs-attention') {
                <button
                  class="btn btn-secondary mt-4"
                  type="button"
                  [disabled]="busy()"
                  (click)="dashboard()"
                >
                  Open Stripe Express
                </button>
              }
            } @else if (!data.countries.length) {
              <p>
                {{
                  approved()
                    ? 'Payouts can’t be set up right now. Please try again later.'
                    : 'You can set up payouts once the people who run this service let you sell here.'
                }}
              </p>
            } @else {
              <label class="label mt-4" for="creator-country">Country of your payout account</label>
              <select
                #country
                id="creator-country"
                class="select"
                (change)="chosen.set(country.value)"
              >
                <option value="">Choose a country</option>
                @for (value of data.countries; track value) {
                  <option [value]="value" [selected]="value === chosen()">
                    {{ countries.of(value) }}
                  </option>
                }
              </select>
              <p class="hint">
                Confirm this country before continuing. It determines your verification
                requirements.
              </p>
              <button
                type="button"
                class="btn btn-primary mt-3"
                [disabled]="busy() || !chosen()"
                (click)="enroll(country.value)"
              >
                Set up payouts
              </button>
            }
          </section>
        }
        @if (tab() === 'account') {
          <h2 class="section-title mb-2">Account details</h2>
          <p>Your details at Stripe, and the bank account that your payouts go to.</p>
        }
        @if (tab() === 'tax') {
          <h2 class="section-title mb-2">Tax forms</h2>
          <p>If your earnings call for a 1099, it appears here in January.</p>
        }
        @if (tab() === 'review') {
          <app-marketplace-operator (reauthenticate)="signIn()" />
        }
      }
      @if (stripeKey(); as key) {
        <app-stripe-view
          [publishableKey]="key"
          [parts]="stripeParts()"
          (left)="refresh()"
          (failed)="message.set(failure($event))"
        />
      }
    </div>
  `,
})
export class MarketplacePage implements OnDestroy {
  private readonly api = inject(MarketplaceApi);
  private readonly requests = new OneAtATime((error) => this.failure(error));
  private readonly auth = inject(AuthService);
  private readonly me = inject(WorkspaceStore).me;
  private readonly redirect = inject(MARKETPLACE_REDIRECT);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly query = toSignal(this.route.queryParamMap, {
    initialValue: this.route.snapshot.queryParamMap,
  });
  private readonly status = viewChild.required<ElementRef<HTMLElement>>('status');
  private destroyed = false;
  private readonly config = inject(APP_CONFIG).settings;
  protected readonly terms = inject(APP_CONFIG).customization.links.find((l) => l.key === 'terms')
    ?.url;
  readonly operatorDelegated = !!this.config.marketplaceDelegated || !!this.config.supportOrigin;
  readonly enabled = this.config.marketplace;
  readonly support = this.config.supportOrigin;
  readonly reopen = signal<string | null>(null);
  readonly store = signal<MarketplaceStore | null>(null);
  readonly approved = computed(() => {
    const program = this.store()?.creatorProgram;
    return (
      program?.application?.status === 'approved' && program.application.terms === program.terms
    );
  });
  /** One thing at a time. They stay while the page reads everything again. */
  readonly tabs = linkedSignal<MarketplaceStore | null, readonly { key: Tab; label: string }[]>({
    source: this.store,
    computation: (data, previous) => (data ? this.tabsFor(data) : (previous?.value ?? [])),
  });
  readonly tab = computed<Tab>(() => {
    const view = this.query().get('view');
    const has = (key: string | null) => this.tabs().some((tab) => tab.key === key);
    if (has(view)) return view as Tab;
    // "sell" is where the apps and our emails send a seller: to the first thing that is still missing.
    if (view !== 'sell' || !has('application')) return 'purchases';
    if (!this.approved()) return 'application';
    return has('sales') && this.store()?.payoutStatus === 'ready' ? 'sales' : 'payouts';
  });
  /** The orders of this tab: what somebody bought and what they sold are apart. */
  readonly listed = computed(() => {
    const orders = this.store()?.orders ?? [];
    return this.tab() === 'sales'
      ? orders.filter((order) => !order.buyer)
      : (this.library() ?? this.memberships() ?? orders.filter((order) => order.buyer));
  });
  /** Set for a creator who has an account at Stripe. */
  readonly stripeKey = linkedSignal<MarketplaceStore | null, string | null>({
    source: this.store,
    computation: (data, previous) =>
      data ? (data.creator ? data.publishableKey : null) : (previous?.value ?? null),
  });
  /** Never the setup form together with the account: both ask for the same details. */
  readonly stripeParts = computed<readonly StripePartName[]>(() => {
    const data = this.store();
    if (!data?.creator) return [];
    switch (this.tab()) {
      case 'payouts':
        return data.payoutStatus === 'ready'
          ? ['notification-banner', 'payouts']
          : ['account-onboarding'];
      case 'account':
        return ['notification-banner', 'account-management'];
      case 'tax':
        return ['documents'];
      default:
        return [];
    }
  });
  readonly accepted = signal<MarketplaceOffer | null>(null);
  readonly licensed = signal<MarketplaceOffer | null>(null);
  readonly canViewSupport = canViewSupport;
  private libraryAfter?: string;
  readonly library = signal<MarketplaceOrder[] | null>(null);
  readonly memberships = signal<MarketplaceOrder[] | null>(null);
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly signInNeeded = signal(false);
  readonly chosen = signal('');
  readonly confirming = signal<MarketplaceOrder | null>(null);
  private readonly submitted = signal(new Set<string>());
  readonly returned = computed(() => orderId(this.query().get('order')));
  /** The order that Stripe's page came back with. */
  readonly receipt = computed(() =>
    this.store()?.orders.find((order) => order.buyer && order.id === this.returned())
  );
  readonly unconfirmed = computed(() => {
    const order = this.receipt();
    return !!order && order.gross === null && !order.closed;
  });
  /** What to say to somebody who comes from Stripe's page. An email links to an older order in the same way. */
  readonly arrival = computed(() => {
    const paid = this.receipt()?.paid_at;
    if (this.unconfirmed())
      return 'Stripe is confirming your payment. This page updates by itself, usually within seconds.';
    return paid && Date.now() - Date.parse(paid) < 600_000 && !this.receipt()?.refunded
      ? 'Payment received.'
      : '';
  });
  readonly filtered = computed(() =>
    ['product', 'resource', 'offer'].some((key) => this.query().has(key))
  );
  readonly offers = computed(() => {
    const query = this.query();
    const matches = (key: string, value: string) =>
      !query.has(key) || (query.getAll(key).length === 1 && query.get(key) === value);
    return (this.store()?.offers ?? []).filter(
      (o) =>
        matches('product', o.product) && matches('resource', o.resource) && matches('offer', o.id)
    );
  });

  constructor() {
    void this.refresh();
    if (this.returned()) this.awaitConfirmation();
    // A button further down can be the one that failed.
    effect(() => {
      if (this.message())
        this.status().nativeElement.scrollIntoView?.({
          behavior: scrollBehavior(),
          block: 'nearest',
        });
    });
  }

  private tabsFor(data: MarketplaceStore): { key: Tab; label: string }[] {
    const program = data.creatorProgram;
    const tabs: [Tab, string, unknown][] = [
      ['purchases', 'Purchases', true],
      ['sales', 'Sales', data.creator || data.orders.some((order) => !order.buyer)],
      [
        'payouts',
        'Payouts',
        !program || data.creator || data.countries.length || this.approved() || data.payoutStatus,
      ],
      ['account', 'Account details', data.creator && data.payoutStatus !== 'needs-attention'],
      ['tax', 'Tax forms', data.creator && program],
      ['application', program?.application ? 'Application' : 'Apply to sell', program],
      ['review', 'Operator review', data.admin && !this.operatorDelegated],
    ];
    return tabs.filter(([, , shown]) => shown).map(([key, label]) => ({ key, label }));
  }

  private awaitConfirmation(): void {
    const waits = signal(CONFIRMATION_WAITS_MS);
    const watch = effect((onCleanup) => {
      if (!this.store() || this.busy()) return;
      const [wait, ...later] = waits();
      if (!this.unconfirmed() || !wait) {
        watch.destroy();
        return;
      }
      const timer = setTimeout(() => void this.look().finally(() => waits.set(later)), wait);
      onCleanup(() => clearTimeout(timer));
    });
  }

  /** Reads the orders again while the page stays as it is. */
  private async look(): Promise<void> {
    const store = await firstValueFrom(this.api.store()).catch(() => null);
    if (store && !this.destroyed) this.store.set(store);
  }

  protected failure(error: unknown): string {
    switch (problemCode(error)) {
      case 'sign-in-needed':
        this.signInNeeded.set(true);
        return 'Sign in again before managing payments.';
      case 'verification-required':
        return 'Verify your email address before you set up payouts.';
      case 'seller-ineligible':
        return 'Verify your email and confirm eligibility for a US payout account.';
      case 'seller-application':
        return 'Review the agreement and complete all declarations before applying.';
      case 'seller-application-changed':
        return 'Your application changed. Refresh to check the latest decision and terms.';
      case 'creator-approval-required':
        return 'Your seller application has to be approved, with the latest terms, before you set up payouts.';
      case 'creator-unavailable':
        return 'The creator is unable to accept payments right now.';
      case 'offer-changed':
        this.store.set(null);
        return 'This offer changed. Refresh to review the new price.';
      case 'order-exists':
        return 'Check your purchases before trying again. If an earlier checkout expired or its terms changed, allow a moment for verification, then refresh your orders.';
      case 'support-changed':
        return 'Your support request changed. Refresh your orders to see the latest decision.';
      case 'order-not-found':
        return 'This order is unavailable. Refresh your purchases and check the receipt.';
      case 'billing-unavailable':
        return 'Stripe isn’t answering right now. Refresh your orders before trying again.';
      default:
        return 'The request could not be completed. Refresh your orders before retrying.';
    }
  }

  private async run(work: () => Promise<void>): Promise<void> {
    if (!this.enabled || this.destroyed || this.busy()) return;
    this.signInNeeded.set(false);
    this.reopen.set(null);
    await this.requests.run(work);
  }

  signIn(): void {
    // Back to the same address: a buyer may have come from an app with one offer in it.
    void this.auth.login(this.router.url, { reauthenticate: true });
  }

  private async load(): Promise<void> {
    this.recentOrders();
    this.chosen.set('');
    this.accepted.set(null);
    this.licensed.set(null);
    this.store.set(null);
    const store = await firstValueFrom(this.api.store());
    if (store.countries.length === 1) this.chosen.set(store.countries[0]);
    this.store.set(store);
  }

  refresh(): Promise<void> {
    return this.run(() => this.load());
  }

  recentOrders(): void {
    this.confirming.set(null);
    this.memberships.set(null);
    this.library.set(null);
  }

  loadLibrary(after?: string): Promise<void> {
    return this.run(() => this.showLibrary(after));
  }

  private async showLibrary(after?: string): Promise<void> {
    const account = this.me()?.id;
    const page = await firstValueFrom(this.api.library(after));
    if (!this.destroyed && account === this.me()?.id) {
      this.recentOrders();
      this.libraryAfter = after;
      this.library.set(page);
    }
  }

  requestSupport(order: MarketplaceOrder, request: OrderSupportRequest): Promise<void> {
    const account = this.me()?.id;
    const action = supportAction(order);
    if (
      !account ||
      !action ||
      !this.firstPayment(order) ||
      request.revision !== (order.support?.revision ?? 0) ||
      (action === 'new'
        ? request.reason !== 'purchase' && (request.reason !== 'delivery' || order.kind === 'tip')
        : request.reason !== action)
    )
      return Promise.resolve();
    return this.run(async () => {
      const inLibrary = !!this.library();
      const after = this.libraryAfter;
      try {
        await firstValueFrom(this.api.requestSupport(order.id, request));
      } catch (error) {
        if (problemCode(error) !== 'validation') throw error;
        this.message.set('Use 10–500 characters of plain text on one line and check your topic.');
        return;
      }
      if (this.destroyed || account !== this.me()?.id) return;
      const sent =
        action === 'appeal'
          ? 'Appeal submitted.'
          : action === 'details'
            ? 'Details submitted.'
            : 'Support request submitted.';
      try {
        // Refresh both views so switching back to recent orders cannot offer a duplicate appeal.
        await this.load();
        if (inLibrary && !this.destroyed && account === this.me()?.id)
          await this.showLibrary(after);
        this.message.set(sent);
      } catch (error) {
        const next =
          problemCode(error) === 'sign-in-needed'
            ? this.failure(error)
            : 'Refresh to see the latest status.';
        this.message.set(sent + ' We couldn’t reload your purchases. ' + next);
      }
    });
  }

  loadMemberships(after?: string): Promise<void> {
    return this.run(async () => {
      this.confirming.set(null);
      const account = this.me()?.id;
      const page = await firstValueFrom(this.api.memberships(after));
      if (!this.destroyed && account === this.me()?.id) {
        this.library.set(null);
        this.memberships.set(page);
      }
    });
  }

  active(order: MarketplaceOrder): boolean {
    return !!order.entitled && (!order.valid_until || Date.parse(order.valid_until) > Date.now());
  }

  productName(key: string): string {
    return this.config.products.find((p) => p.key === key)?.name ?? key;
  }

  /** Only a known product origin, route and immutable title key can become a library link. */
  titleUrl(order: MarketplaceOrder): string | null {
    if (!order.buyer || order.kind !== 'sale' || !order.artifact_type || !this.active(order))
      return null;
    return this.productTitle(order.product, order.resource, order.artifact_type);
  }

  readonly requestedTitle = computed(() => {
    const query = this.query();
    const value = (key: string) => (query.getAll(key).length === 1 ? query.get(key) : null);
    return this.productTitle(value('product'), value('resource'), value('artifact'));
  });

  private productTitle(
    productKey?: string | null,
    resource?: string | null,
    artifact?: string | null
  ): string | null {
    const product = this.config.products.find(
      (p) => p.key === productKey && p.productId === 'ayrport'
    );
    const id = orderId(/^title-([a-f0-9]{32})$/i.exec(resource ?? '')?.[1] ?? null);
    const types = {
      game: 'games',
      story: 'stories',
      track: 'music',
      image: 'graphics',
      poem: 'poetry',
    };
    if (!id || !product?.appUrl || !artifact || !Object.hasOwn(types, artifact)) return null;
    return new URL('/' + types[artifact as keyof typeof types] + '/' + id, product.appUrl).href;
  }

  refundDue(order: MarketplaceOrder): string | null {
    if (
      (order.refund_status != null && order.refund_status !== 'available') ||
      !order.paid_at ||
      !order.refund_days ||
      order.gross == null ||
      order.refunded >= order.gross
    )
      return null;
    const deadline = Date.parse(order.paid_at) + order.refund_days * 86400000;
    return Number.isFinite(deadline) ? formatDate(new Date(deadline), 'dateTime') : null;
  }

  refundOutcome(order: MarketplaceOrder): string | null {
    switch (order.refund_status) {
      case 'chargeback':
        return 'Your payment was returned in full through a dispute. No further refund is due.';
      case 'reconciled':
        return 'Your refund and dispute together covered the full payment.';
      case 'refunded':
        return 'Your payment was refunded in full.';
      case 'resolved':
        return 'Your request was closed. Contact support with your order ID if you need help.';
      case 'reopened':
        return order.refund_guaranteed
          ? 'Your refund is under review again. Your original full refund guarantee still applies.'
          : 'Your refund is under review again. You do not need to request it again.';
      case 'requested':
        return order.refund_guaranteed
          ? 'Your request qualifies for a full refund and is under review.'
          : 'Your refund request is under review.';
      default:
        return null;
    }
  }

  agreed(offer: MarketplaceOffer): boolean {
    return (
      !offer.termsVersion ||
      (!!offer.license &&
        this.accepted() === offer &&
        (offer.kind === 'tip' || this.licensed() === offer))
    );
  }

  readonly money = formatMoney;
  readonly countries = new Intl.DisplayNames(undefined, { type: 'region' });
  readonly date = formatDate;

  checkout(offer: MarketplaceOffer): Promise<void> {
    const account = this.me()?.id;
    if (
      !account ||
      !this.store()?.acceptOrders ||
      !this.agreed(offer) ||
      !this.offers().includes(offer)
    )
      return Promise.resolve();
    return this.run(async () => {
      // Keep retries idempotent within one version of the agreed terms. A fresh
      // quote after expiry must not reuse the old order ID under different terms.
      const key = [
        'market.attempt',
        account,
        offer.id,
        offer.revision,
        ...(offer.termsVersion ? [offer.termsVersion] : []),
      ].join('.');
      const previous = orderId(sessionStorage.getItem(key));
      const completed = this.store()?.orders.some(
        (order) => order.buyer && order.id === previous && (order.closed || order.gross != null)
      );
      const attempt = previous && !completed ? previous : crypto.randomUUID();
      sessionStorage.setItem(key, attempt);
      let result: { url: string };
      try {
        result = await firstValueFrom(this.api.checkout(attempt, offer));
      } catch (error) {
        const code = problemCode(error);
        const creator = !!offer.termsVersion;
        if (
          !(code === 'product-check-required' && (creator || offer.kind !== 'tip')) &&
          !(creator && code === 'offer-changed')
        )
          throw error;
        if (this.destroyed || account !== this.me()?.id || !this.offers().includes(offer)) return;
        const app = this.config.products.find((product) => product.key === offer.product);
        if (creator) {
          this.accepted.set(null);
          this.licensed.set(null);
          this.store.set(null);
        }
        this.message.set(
          'Reopen ' +
            (app?.name ?? offer.product) +
            ' to check availability and current terms. Start checkout within 15 minutes of checking access.'
        );
        this.reopen.set(
          this.productTitle(offer.product, offer.resource, offer.artifactType) ??
            app?.appUrl ??
            null
        );
        return;
      }
      if (this.destroyed || account !== this.me()?.id || !this.offers().includes(offer)) return;
      const url = stripeDestination(result.url, true);
      this.redirect(url);
      // A buyer who leaves Stripe can reopen the same unpaid order. A tip is a separate voluntary payment.
      if (offer.kind === 'tip') sessionStorage.removeItem(key);
    });
  }

  // A cancellation applies to the membership. A refund request belongs to one receipt.
  firstPayment(order: MarketplaceOrder): boolean {
    return (
      (this.library() ?? this.memberships() ?? this.store()?.orders)?.find(
        (row) => row.id === order.id
      ) === order
    );
  }

  private actionKey(order: MarketplaceOrder, name: OrderAction): string {
    return order.id + name + (name === 'refund-request' ? (order.receipt ?? '') : '');
  }

  canAct(order: MarketplaceOrder, name: OrderAction): boolean {
    return (
      ((name === 'refund-request' && !!order.receipt) || this.firstPayment(order)) &&
      order.buyer &&
      !this.submitted().has(this.actionKey(order, name)) &&
      (name === 'cancel'
        ? order.recurring && !order.closed
        : (order.refund_status == null || order.refund_status === 'available') &&
          !order.refund_requested_at &&
          order.gross != null &&
          order.refunded < order.gross)
    );
  }

  action(order: MarketplaceOrder, name: OrderAction): Promise<void> {
    if (!this.canAct(order, name) || (name === 'cancel' && this.confirming() !== order))
      return Promise.resolve();
    return this.run(async () => {
      await firstValueFrom(this.api.act(order.id, name, order.receipt));
      this.submitted.update((previous) => new Set(previous).add(this.actionKey(order, name)));
      this.confirming.set(null);
      this.message.set(
        name === 'cancel' ? 'Cancellation scheduled.' : 'Refund request submitted for review.'
      );
      void this.look();
    });
  }

  apply(input: SellerApplication): Promise<void> {
    const program = this.store()?.creatorProgram;
    if (
      !program ||
      !canApply(program) ||
      this.tab() !== 'application' ||
      input.terms !== program.terms ||
      input.termsUrl !== program.termsUrl ||
      input.policyRevision !== program.policy.revision ||
      input.revision !== (program.application?.revision ?? 0)
    )
      return Promise.resolve();
    return this.run(async () => {
      await firstValueFrom(this.api.apply(input));
      await this.load();
      this.message.set('Your application is sent. You get an email once it is decided.');
    });
  }

  enroll(country: string): Promise<void> {
    if (this.store()?.creator || !this.store()?.countries.includes(country))
      return Promise.resolve();
    return this.run(async () => {
      await firstValueFrom(this.api.enroll(country));
      await this.load();
      this.message.set('Now give Stripe the details it asks for.');
    });
  }

  dashboard(): Promise<void> {
    if (!this.store()?.creator) return Promise.resolve();
    return this.run(async () => {
      const { url } = await firstValueFrom(this.api.dashboard());
      if (!this.destroyed) this.redirect(stripeDestination(url, false));
    });
  }

  ngOnDestroy(): void {
    this.destroyed = true;
  }
}
