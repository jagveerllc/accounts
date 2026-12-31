import {
  Component,
  computed,
  effect,
  ElementRef,
  inject,
  InjectionToken,
  input,
  linkedSignal,
  OnDestroy,
  signal,
  viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { isNotFound, problemCode } from '@jagveerllc/platform/http';
import { AuthService } from '@/core/auth';
import { CONFIRMATION_WAITS_MS } from '@/core/billing/confirmation-waits';
import { APP_CONFIG } from '@/core/config/app-config';
import { formatMoney } from '@jagveerllc/platform/i18n';
import { LoadErrorComponent, scrollBehavior } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import {
  MarketplaceApi,
  MarketplaceOffer,
  MarketplaceOrder,
  MarketplaceStore,
  OrderAction,
  OrderSupportRequest,
  PURCHASES_PAGE,
  SellerApplication,
} from '@/core/services/marketplace-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { LoadingComponent } from '@/shared/loading';
import { BuyOffer } from './buy-offer';
import { CreatorApplication, canApply } from './creator-application';
import { namesItem } from './marketplace.guards';
import { MembershipCard } from './membership-card';
import { PurchaseCard } from './purchase-card';
import { SaleCard } from './sale-card';
import { SellerStatement } from './seller-statement';
import { SellerSteps } from './seller-steps';
import { StripePartName, StripeView } from './stripe-view';
import { isActive, itemLink, orderId } from './items';

/** The parts of selling, one at a time. */
type Tab = 'sales' | 'payouts' | 'account' | 'tax' | 'application';

export const MARKETPLACE_REDIRECT = new InjectionToken<(url: string) => void>(
  'Marketplace redirect',
  {
    providedIn: 'root',
    factory: () => (url) => window.location.assign(url),
  }
);

/**
 * Opens an empty tab at once, while the click still allows it, and answers what fills it. Without an address it closes. Where
 * the browser opens none, the page itself goes there.
 */
export const RECEIPT_TAB = new InjectionToken<() => (url: string | null) => void>('Receipt tab', {
  providedIn: 'root',
  factory: () => () => {
    const tab = window.open('', '_blank');
    if (tab) tab.opener = null;
    return (url) => {
      if (!url) tab?.close();
      else if (tab) tab.location.replace(url);
      else window.location.assign(url);
    };
  },
});

/** Stripe's pages that this one leads to, by their hosts. */
const STRIPE = {
  checkout: ['checkout.stripe.com'],
  account: ['connect.stripe.com', 'dashboard.stripe.com'],
  receipt: ['pay.stripe.com'],
};

/** Never hand an arbitrary return link, userinfo, port or lookalike domain to the browser. */
export function stripeDestination(link: string, page: keyof typeof STRIPE): string {
  const url = new URL(link);
  if (
    url.protocol !== 'https:' ||
    url.port ||
    url.username ||
    url.password ||
    !STRIPE[page].includes(url.hostname)
  ) {
    throw new Error('Invalid payment destination.');
  }
  return url.href;
}

/**
 * `/marketplace`: what the person bought from creators, one order of it (`?order=`), or one thing to buy (`?product=&resource=`).
 * `/marketplace/selling`: what they earn from their own work, with a tab for each part (`?view=`).
 */
@Component({
  selector: 'app-marketplace-page',
  imports: [
    RouterLink,
    LoadErrorComponent,
    LoadingComponent,
    BuyOffer,
    CreatorApplication,
    MembershipCard,
    PurchaseCard,
    SaleCard,
    SellerStatement,
    SellerSteps,
    StripeView,
  ],
  template: `
    <div class="page page-narrow">
      <header class="page-header">
        <div>
          @if (selling()) {
            <h1 class="page-title">Selling</h1>
            <p class="page-subtitle">What you earn from your own work in the Marketplace.</p>
          } @else if (buying()) {
            <h1 class="page-title">Marketplace</h1>
          } @else {
            <h1 class="page-title">Purchases</h1>
            <p class="page-subtitle">What you bought from creators in the Marketplace.</p>
          }
        </div>
      </header>
      @if (!enabled) {
        <p class="notice notice-info">The marketplace is unavailable.</p>
      }
      <p
        #status
        role="status"
        class="scroll-mt-20"
        [class]="notice() ? 'notice notice-info mb-4' : ''"
      >
        {{ notice() }}
      </p>
      @if (reopen(); as url) {
        <a class="btn btn-secondary mb-4" [href]="url">Back to the app</a>
      }
      @if (signInNeeded()) {
        <button class="btn btn-secondary mb-4" type="button" (click)="signIn()">
          Sign in again
        </button>
      }
      @if (store(); as data) {
        @if (data.creatorProgram && data.test) {
          <p class="notice notice-info mb-4">
            Test mode: no real payments or payouts. Use test cards and test details only.
          </p>
        }
        @if (tabs().length > 1) {
          <nav class="tabs mt-4 mb-6" aria-label="Selling">
            @for (item of tabs(); track item.key) {
              <a
                class="tab"
                [class.tab-active]="tab() === item.key"
                [attr.aria-current]="tab() === item.key ? 'page' : null"
                routerLink="/marketplace/selling"
                [queryParams]="{ view: item.key }"
                >{{ item.label }}</a
              >
            }
          </nav>
        }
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
        @if (!selling()) {
          @if (buying()) {
            <section class="section" aria-labelledby="offers">
              <h2 id="offers" class="section-title mb-4">
                @if (owned(); as order) {
                  You already have {{ order.label }}
                } @else {
                  {{ tipping() ? 'Leave a tip' : 'Complete your purchase' }}
                }
              </h2>
              @if (offers().length) {
                <div class="grid gap-4">
                  @for (offer of offers(); track offer.id) {
                    <app-buy-offer [offer]="offer" [busy]="busy()" (buy)="checkout($event)" />
                  }
                </div>
              } @else if (owned()) {
                <p>You don’t need to buy it again.</p>
              } @else if (!data.acceptOrders) {
                <p>Buying is paused right now. Please try again later.</p>
              } @else {
                <p>
                  This price is no longer current. A price is good for 15 minutes. Go back and
                  choose <strong>Buy</strong> again.
                </p>
              }
              <div class="page-actions mt-6">
                @if (page(); as page) {
                  <a
                    class="btn"
                    [class]="offers().length ? 'btn-secondary' : 'btn-primary'"
                    [href]="page.url"
                    >{{ owned() ? 'Open it' : 'Back to ' + page.app }}</a
                  >
                }
                <a class="btn btn-secondary" routerLink="/marketplace">Your purchases</a>
              </div>
            </section>
          } @else if (receipt(); as payments) {
            <section class="section" aria-labelledby="order">
              <div class="section-header">
                <h2 id="order" class="section-title">Your purchase</h2>
                <a routerLink="/marketplace" class="link text-sm">All purchases</a>
              </div>
              <p role="status" [class]="arrival() ? 'notice notice-info mb-3' : ''">
                {{ arrival() }}
              </p>
              @for (order of payments; track $index) {
                <app-purchase-card
                  class="mt-3"
                  [order]="order"
                  [busy]="busy()"
                  (receipt)="openReceipt(order)"
                  (refund)="act(order, 'refund-request')"
                  (help)="requestSupport(order, $event)"
                />
              } @empty {
                <p>
                  This account has no such order. If you bought it with another account, sign in
                  with that one.
                </p>
              }
            </section>
          } @else {
            @if (offers().length) {
              <section class="section" aria-labelledby="offers">
                <h2 id="offers" class="section-title mb-4">Offers</h2>
                @if (!data.acceptOrders) {
                  <p class="notice notice-info mb-3">Buying is paused right now.</p>
                }
                <div class="grid gap-4 md:grid-cols-2">
                  @for (offer of offers(); track offer.id) {
                    <app-buy-offer
                      [offer]="offer"
                      [busy]="busy() || !data.acceptOrders"
                      (buy)="checkout($event)"
                    />
                  }
                </div>
              </section>
            }
            @if (memberships().length) {
              <section class="section" aria-labelledby="memberships">
                <h2 id="memberships" class="section-title mb-4">Memberships</h2>
                @for (order of memberships(); track order.id) {
                  <app-membership-card
                    class="mt-3"
                    [order]="order"
                    [busy]="busy()"
                    (cancelled)="act(order, 'cancel')"
                  />
                }
              </section>
            }
            <section class="section" aria-labelledby="one-time">
              <h2 id="one-time" class="section-title mb-4" [class.sr-only]="!memberships().length">
                One-time purchases and tips
              </h2>
              @for (order of purchases(); track order.receipt) {
                <app-purchase-card
                  class="mt-3"
                  [order]="order"
                  [busy]="busy()"
                  (receipt)="openReceipt(order)"
                  (refund)="act(order, 'refund-request')"
                  (help)="requestSupport(order, $event)"
                />
              } @empty {
                <p class="hint">
                  You haven’t bought anything yet. What you buy from creators appears here.
                </p>
              }
              @if (more()) {
                <button
                  type="button"
                  class="btn btn-secondary mt-4"
                  [disabled]="busy()"
                  (click)="older()"
                >
                  Show older purchases
                </button>
              }
              @if (support && purchases().length) {
                <p class="hint mt-4">
                  Is something missing?
                  <a class="link" [href]="support" rel="noreferrer">Contact Support</a>
                </p>
              }
              @if (billing(); as address) {
                <p class="hint mt-4">
                  The invoices of your plan are under
                  <a class="link" [routerLink]="address">Billing</a>.
                </p>
              }
            </section>
          }
        }
        @if (tab() === 'sales') {
          <section class="section" aria-labelledby="sales">
            <h2 id="sales" class="section-title mb-2">Sales and tips</h2>
            @if (data.creatorProgram?.policy; as policy) {
              <p class="hint mb-4">
                We hold each payment for {{ policy.holdDays }} days, in case the buyer wants a
                refund. After that your part goes to your payout account, as soon as
                {{ money(policy.payoutCents, 'usd') }} or more is ready.
              </p>
            }
            @for (order of data.sales; track $index) {
              <app-sale-card class="mt-3" [order]="order" />
            } @empty {
              <p>No sales yet. Each sale and tip appears here as soon as it is paid.</p>
            }
          </section>
          @if (data.sales.length) {
            <app-seller-statement class="mt-10 block" />
          }
        }
        @if (tab() === 'payouts') {
          <section aria-labelledby="payouts">
            <h2 id="payouts" class="section-title mb-2">Payouts</h2>
            @switch (data.payoutStatus) {
              @case ('not-started') {
                <p>
                  Set up payouts with Stripe. Nobody can buy your work before that, even once it is
                  approved.
                </p>
              }
              @case ('needs-attention') {
                <p role="status">
                  Your payout setup isn’t finished, so nobody can buy your work or leave a tip. Give
                  Stripe the details it asks for below. Sales start by themselves about a minute
                  later.
                </p>
              }
              @case ('unavailable') {
                <p role="status">
                  Stripe isn’t answering, so we can’t tell whether your payouts are set up. Until it
                  does, nobody can buy your work.
                </p>
                <button
                  class="btn btn-secondary mt-4"
                  type="button"
                  [disabled]="busy()"
                  (click)="refresh()"
                >
                  Check again
                </button>
              }
              @case ('ready') {
                <p role="status">
                  Your payouts are set up. Money from your sales appears here once its waiting time
                  is over, and Stripe sends it to your bank.
                </p>
              }
              @case ('suspended') {
                <p>
                  Your payouts are on hold.
                  @if (support) {
                    <a class="link" [href]="support" rel="noreferrer">Support</a> can tell you more.
                  } @else {
                    Ask the people who run this service about it.
                  }
                </p>
              }
            }
            @if (!data.creator && data.payoutStatus !== 'suspended') {
              @if (!data.countries.length) {
                <p>
                  {{
                    approved()
                      ? 'Payouts can’t be set up right now. Please try again later.'
                      : 'You can set up payouts once the people who run this service let you sell here.'
                  }}
                </p>
              } @else {
                @if (data.countries.length > 1) {
                  <label class="label mt-4" for="creator-country"
                    >Country of your bank account</label
                  >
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
                    This can’t be changed later. Stripe asks for different details in each.
                  </p>
                } @else {
                  <p class="hint mt-2">
                    You need a bank account in this country: {{ countries.of(data.countries[0]) }}.
                  </p>
                }
                <button
                  type="button"
                  class="btn btn-primary mt-3"
                  [disabled]="busy() || !chosen()"
                  (click)="enroll(chosen())"
                >
                  Set up payouts
                </button>
              }
            }
          </section>
        }
        @if (tab() === 'account') {
          <h2 class="section-title mb-2">Account details</h2>
          <p>
            Your details at Stripe, and the bank account that your payouts go to. You can also
            <button type="button" class="link" [disabled]="busy()" (click)="dashboard()">
              open this account on Stripe’s own site</button
            >.
          </p>
        }
        @if (tab() === 'tax') {
          <h2 class="section-title mb-2">Tax forms</h2>
          <p>If your earnings call for a 1099, it appears here in January.</p>
        }
      } @else if (busy()) {
        <app-loading />
      } @else if (enabled) {
        <app-load-error [message]="message() || 'We couldn’t load this.'" (retry)="refresh()" />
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
  private readonly workspaces = inject(WorkspaceStore);
  private readonly me = this.workspaces.me;
  private readonly redirect = inject(MARKETPLACE_REDIRECT);
  private readonly openTab = inject(RECEIPT_TAB);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly query = toSignal(this.route.queryParamMap, {
    initialValue: this.route.snapshot.queryParamMap,
  });
  private readonly status = viewChild.required<ElementRef<HTMLElement>>('status');
  private destroyed = false;
  /** From the route. */
  readonly selling = input(false);
  private readonly config = inject(APP_CONFIG).settings;
  readonly enabled = this.config.marketplace;
  readonly support = this.config.supportOrigin;
  /** Where the invoices of the person's own plan are. */
  readonly billing = computed(() => {
    const personal = this.workspaces.personal();
    return this.config.billing && personal ? `/w/${personal.slug}/billing` : null;
  });
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly signInNeeded = signal(false);
  /** Where to go when the app has to check something before a checkout. */
  readonly reopen = signal<string | null>(null);
  readonly store = signal<MarketplaceStore | null>(null);
  /** What happened, for the top of the page. When nothing could be loaded, that is said in the page's place. */
  readonly notice = computed(() => (this.store() ? this.message() : ''));
  readonly approved = computed(() => {
    const program = this.store()?.creatorProgram;
    return (
      program?.application?.status === 'approved' && program.application.terms === program.terms
    );
  });
  /** Of selling. They stay while the page reads everything again. */
  readonly tabs = linkedSignal<MarketplaceStore | null, readonly { key: Tab; label: string }[]>({
    source: this.store,
    computation: (data, previous) => (data ? this.tabsFor(data) : (previous?.value ?? [])),
  });
  readonly tab = computed<Tab | null>(() => {
    const view = this.query().get('view');
    const has = (key: string | null) => this.tabs().some((tab) => tab.key === key);
    if (!this.selling()) return null;
    if (has(view)) return view as Tab;
    // The first thing that is still missing, else what was sold.
    if (has('application') && !this.approved()) return 'application';
    return has('sales') && this.store()?.payoutStatus === 'ready' ? 'sales' : 'payouts';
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
        if (data.payoutStatus === 'unavailable') return [];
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
  readonly chosen = linkedSignal(() => {
    const countries = this.store()?.countries ?? [];
    return countries.length === 1 ? countries[0] : '';
  });
  readonly countries = new Intl.DisplayNames(undefined, { type: 'region' });
  readonly money = formatMoney;

  readonly memberships = linkedSignal(() => this.store()?.memberships ?? []);
  readonly purchases = linkedSignal(() => this.store()?.purchases ?? []);
  readonly more = linkedSignal(() => this.store()?.purchases.length === PURCHASES_PAGE);

  /** Somebody comes from an app to buy one thing. Nothing else is on the page then. */
  readonly buying = computed(() => !this.selling() && namesItem(this.query()));
  readonly offers = computed(() => {
    const query = this.query();
    const matches = (key: string, value: string) =>
      !query.has(key) || (query.getAll(key).length === 1 && query.get(key) === value);
    return (this.store()?.offers ?? []).filter(
      (o) =>
        matches('product', o.product) &&
        matches('resource', o.resource) &&
        matches('offer', o.id) &&
        // The prices of what somebody has just looked at in an app. Only the app's own link leads to one.
        (this.buying() || !o.termsVersion)
    );
  });
  readonly tipping = computed(
    () => this.offers().length > 0 && this.offers().every((offer) => offer.kind === 'tip')
  );
  /** It is theirs already, for example after going back in the browser. */
  readonly owned = computed(() => {
    const query = this.query();
    return this.offers().length
      ? undefined
      : this.purchases().find(
          (order) =>
            order.kind !== 'tip' &&
            !!order.resource &&
            order.product === query.get('product') &&
            order.resource === query.get('resource') &&
            isActive(order)
        );
  });
  /** The app's page of what the address names. */
  readonly page = computed(() => {
    const query = this.query();
    const value = (key: string) => (query.getAll(key).length === 1 ? query.get(key) : null);
    const url = itemLink(
      this.config.products,
      value('product'),
      value('resource'),
      value('artifact') ?? this.owned()?.artifact_type
    );
    const app = this.config.products.find((product) => product.key === value('product'));
    return url && app ? { url, app: app.name } : null;
  });

  /** The order in the address: Stripe's page came back with it, or an email links to it. */
  readonly returned = computed(() => orderId(this.query().get('order')));
  private readonly viewed = signal<MarketplaceOrder[]>([]);
  readonly receipt = computed(() => (this.returned() ? this.viewed() : null));
  readonly unconfirmed = computed(() => {
    const [payment] = this.receipt() ?? [];
    return !!payment && payment.gross === null && !payment.closed;
  });
  private readonly waited = signal(false);
  readonly arrival = computed(() => {
    if (this.unconfirmed())
      return this.waited()
        ? 'Stripe takes longer than usual to confirm your payment. You don’t need to pay again. Come back to this page later.'
        : 'Stripe is confirming your payment. This page updates by itself, usually within seconds.';
    const [payment] = this.receipt() ?? [];
    const paid = payment?.paid_at;
    return paid && Date.now() - Date.parse(paid) < 600_000 && !payment.refunded
      ? payment.kind === 'tip'
        ? 'Payment received. Thank you!'
        : 'Payment received. You can open it now.'
      : '';
  });

  constructor() {
    void this.refresh();
    if (this.returned()) this.awaitConfirmation();
    // A button further down can be the one that failed.
    effect(() => {
      if (this.notice())
        this.status().nativeElement.scrollIntoView?.({
          behavior: scrollBehavior(),
          block: 'nearest',
        });
    });
  }

  private tabsFor(data: MarketplaceStore): { key: Tab; label: string }[] {
    if (!this.selling()) return [];
    const program = data.creatorProgram;
    const tabs: [Tab, string, unknown][] = [
      ['sales', 'Sales', data.creator || data.sales.length],
      ['payouts', 'Payouts', !program || data.creator || program.application],
      ['account', 'Account details', data.creator && data.payoutStatus !== 'needs-attention'],
      ['tax', 'Tax forms', data.creator && program],
      ['application', program?.application ? 'Application' : 'Apply to sell', program],
    ];
    return tabs.filter(([, , shown]) => shown).map(([key, label]) => ({ key, label }));
  }

  private awaitConfirmation(): void {
    const waits = signal(CONFIRMATION_WAITS_MS);
    const watch = effect((onCleanup) => {
      if (!this.store() || this.busy()) return;
      const [wait, ...later] = waits();
      if (!this.unconfirmed() || !wait) {
        this.waited.set(true);
        watch.destroy();
        return;
      }
      const timer = setTimeout(() => void this.look().finally(() => waits.set(later)), wait);
      onCleanup(() => clearTimeout(timer));
    });
  }

  /** Reads everything again while the page stays as it is. */
  private async look(): Promise<void> {
    await this.load().catch(() => null);
  }

  protected failure(error: unknown): string {
    switch (problemCode(error)) {
      case 'sign-in-needed':
        this.signInNeeded.set(true);
        return 'Please sign in again before you continue.';
      case 'verification-required':
        return 'Verify your email address before you set up payouts.';
      case 'seller-ineligible':
        return 'Verify your email address first. Your payout account has to be in the US.';
      case 'seller-application':
        return 'Fill in everything and agree to the seller agreement first.';
      case 'seller-application-changed':
        void this.look();
        return 'Your application has changed in the meantime. This is how it stands now.';
      case 'creator-approval-required':
        return 'Your seller application has to be approved, with the latest terms, before you set up payouts.';
      case 'creator-unavailable':
        return 'This creator can’t take payments right now. You haven’t paid anything.';
      case 'product-check-failed':
        return 'The app can’t deliver this right now, so you can’t buy it. You haven’t paid anything.';
      case 'order-exists':
        return 'You have already started to buy this. Look under your purchases first, and try again in a few minutes if it isn’t there.';
      case 'support-changed':
        void this.look();
        return 'There was news about your request in the meantime. This is how it stands now.';
      case 'refund-decided':
        void this.look();
        return 'We have already answered your refund request. If something is new, choose Get help.';
      case 'billing-unavailable':
        return 'Stripe isn’t answering right now. Please try again in a few minutes.';
      default:
        return this.store()
          ? 'That didn’t work. Reload the page before you try again.'
          : 'We couldn’t load this. Please try again.';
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
    const id = this.returned();
    const [store, viewed] = await Promise.all([
      firstValueFrom(this.api.store()),
      id ? this.order(id) : [],
    ]);
    if (this.destroyed) return;
    this.viewed.set(viewed);
    this.store.set(store);
  }

  /** The payments of one order, or none when this account has no such order. */
  private async order(id: string): Promise<MarketplaceOrder[]> {
    try {
      return await firstValueFrom(this.api.order(id));
    } catch (error) {
      if (isNotFound(error)) return [];
      throw error;
    }
  }

  refresh(): Promise<void> {
    return this.run(() => this.load());
  }

  older(): Promise<void> {
    return this.run(async () => {
      const last = this.purchases().at(-1)?.receipt;
      if (!last) return;
      const page = await firstValueFrom(this.api.purchases(last));
      this.purchases.update((shown) => [...shown, ...page]);
      this.more.set(page.length === PURCHASES_PAGE);
    });
  }

  /** Shows one order as it is now, wherever it is on the page. */
  private async update(id: string): Promise<void> {
    const payments = await this.order(id);
    const now = (shown: MarketplaceOrder[]) =>
      shown.map((old) =>
        old.id === id ? (payments.find((next) => next.receipt === old.receipt) ?? old) : old
      );
    this.purchases.update(now);
    this.memberships.update((shown) => shown.map((old) => (old.id === id && payments[0]) || old));
    this.viewed.update(now);
  }

  /** What was asked for is done. If its new state can't be read, say so instead of asking for it again. */
  private async done(order: MarketplaceOrder, message: string): Promise<void> {
    const shown = await this.update(order.id).then(
      () => true,
      () => false
    );
    this.message.set(shown ? message : message + ' Reload the page to see how it stands.');
  }

  requestSupport(order: MarketplaceOrder, request: OrderSupportRequest): Promise<void> {
    return this.run(async () => {
      await firstValueFrom(this.api.requestSupport(order.id, request));
      await this.done(order, 'We got your message.');
    });
  }

  openReceipt({ receipt }: MarketplaceOrder): Promise<void> {
    return this.run(async () => {
      if (!receipt) return;
      const show = this.openTab();
      try {
        const { url } = await firstValueFrom(this.api.receipt(receipt));
        show(stripeDestination(url, 'receipt'));
      } catch (error) {
        show(null);
        throw error;
      }
    });
  }

  act(order: MarketplaceOrder, action: OrderAction): Promise<void> {
    return this.run(async () => {
      await firstValueFrom(this.api.act(order.id, action, order.receipt));
      await this.done(
        order,
        action === 'cancel' ? 'Your membership is cancelled.' : 'We got your refund request.'
      );
    });
  }

  checkout(offer: MarketplaceOffer): Promise<void> {
    const account = this.me()?.id;
    if (!account || !this.store()?.acceptOrders || !this.offers().includes(offer))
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
      const ended =
        previous && (await this.order(previous)).some((o) => o.closed || o.gross !== null);
      const attempt = previous && !ended ? previous : crypto.randomUUID();
      sessionStorage.setItem(key, attempt);
      let result: { url: string };
      try {
        result = await firstValueFrom(this.api.checkout(attempt, offer));
      } catch (error) {
        const code = problemCode(error);
        if (code !== 'offer-changed' && code !== 'product-check-required') throw error;
        await this.changed(offer, code);
        return;
      }
      if (this.destroyed || account !== this.me()?.id || !this.offers().includes(offer)) return;
      const url = stripeDestination(result.url, 'checkout');
      this.redirect(url);
      // A buyer who leaves Stripe can reopen the same unpaid order. A tip is a separate voluntary payment.
      if (offer.kind === 'tip') sessionStorage.removeItem(key);
    });
  }

  /** The price on the screen doesn't count any more: show today's, or say that the app has to be asked again. */
  private async changed(offer: MarketplaceOffer, code: string): Promise<void> {
    this.store.set(null);
    await this.load();
    if (code === 'product-check-required') {
      const app = this.config.products.find((product) => product.key === offer.product);
      this.message.set(
        `${app?.name ?? 'The app'} has to check this first. Open it there again, and buy it within 15 minutes.`
      );
      this.reopen.set(app?.appUrl ?? null);
    } else if (this.offers().length)
      this.message.set('The price or the terms have changed. Please look at them again.');
  }

  apply(input: SellerApplication): Promise<void> {
    const program = this.store()?.creatorProgram;
    if (!program || !canApply(program)) return Promise.resolve();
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
      if (!this.destroyed) this.redirect(stripeDestination(url, 'account'));
    });
  }

  ngOnDestroy(): void {
    this.destroyed = true;
  }
}
