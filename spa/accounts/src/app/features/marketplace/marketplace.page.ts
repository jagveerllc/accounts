import {
  Component,
  computed,
  ElementRef,
  inject,
  InjectionToken,
  OnDestroy,
  signal,
  viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { problemCode } from '@jagveerllc/platform/http';
import { AuthService } from '@/core/auth';
import { APP_CONFIG } from '@/core/config/app-config';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import { OneAtATime } from '@/core/one-at-a-time';
import {
  MarketplaceApi,
  MarketplaceOffer,
  MarketplaceOrder,
  MarketplaceStore,
  OrderAction,
} from '@/core/services/marketplace-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { MarketplaceOperator } from './marketplace-operator';

interface StripeSession {
  create(name: string): HTMLElement;
  logout(): Promise<void>;
}
interface StripeConnect {
  init(options: { publishableKey: string; fetchClientSecret(): Promise<string> }): StripeSession;
}

function orderId(input: string | null): string | null {
  if (!input || !/^(?:[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})$/i.test(input))
    return null;
  return input
    .toLowerCase()
    .replaceAll('-', '')
    .replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5');
}

async function loadConnect(): Promise<StripeConnect> {
  const win = window as Window & { StripeConnect?: StripeConnect };
  if (!win.StripeConnect) {
    await new Promise<void>((resolve, reject) => {
      const script = document.createElement('script');
      script.src = 'https://connect-js.stripe.com/v1.0/connect.js';
      script.onload = () => resolve();
      script.onerror = () => reject(new Error('Unable to load Stripe Connect.'));
      document.head.append(script);
    });
  }
  if (!win.StripeConnect) throw new Error('Stripe Connect unavailable.');
  return win.StripeConnect;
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
  imports: [RouterLink, MarketplaceOperator],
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
      <p role="status" [class.hint]="!message()">{{ message() || (busy() ? 'Working…' : '') }}</p>
      @if (reopen(); as url) {
        <a class="btn btn-secondary mt-3" [href]="url">Reopen product</a>
      }
      @if (signInNeeded()) {
        <button class="btn btn-secondary mt-3" type="button" (click)="signIn()">
          Sign in again
        </button>
      }
      @if (store(); as data) {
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
                <p class="hint">{{ offer.product }} · {{ offer.resource }}</p>
                <p class="mt-3 font-medium">
                  {{ money(offer.amount, offer.currency) }}
                  {{
                    offer.kind === 'monthly'
                      ? 'per month'
                      : offer.kind === 'yearly'
                        ? 'per year'
                        : 'once'
                  }}
                  before tax
                </p>
                <p class="hint">
                  The operator retains {{ money(offer.fee, offer.currency) }}. Creator funds are
                  held for {{ data.refundDays }} days before transfer.
                </p>
                @if (offer.kind === 'tip') {
                  <p class="mt-2 text-sm">A tip gives you no additional access.</p>
                }
                @if (offer.kind === 'monthly' || offer.kind === 'yearly') {
                  <p class="mt-2 text-sm">
                    This subscription renews automatically until cancelled.
                  </p>
                }
                <button
                  type="button"
                  class="btn btn-primary mt-4"
                  [disabled]="busy() || !data.acceptOrders"
                  [attr.data-offer]="offer.id"
                  (click)="checkout(offer)"
                >
                  Continue to checkout
                </button>
              </article>
            } @empty {
              <p class="hint">No matching offers are available.</p>
            }
          </div>
        </section>

        <section class="section" aria-labelledby="orders">
          <h2 id="orders" class="section-title mb-4">
            {{ memberships() ? 'Your open memberships' : 'Purchases and earnings' }}
          </h2>
          <div class="page-actions mb-3">
            @if (memberships()) {
              <button
                type="button"
                class="btn btn-secondary"
                [disabled]="busy()"
                (click)="recentOrders()"
              >
                Recent orders
              </button>
            } @else {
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
          @if (returned()) {
            <p class="notice notice-info mb-3">
              Access updates after payment confirmation. Refresh to check your order.
            </p>
          }
          @for (order of memberships() ?? data.orders; track $index) {
            <article
              class="card mt-3 wrap-anywhere"
              [class.border-accent-fg]="returned() === order.id"
            >
              <h3 class="card-title">{{ order.label }}</h3>
              <p class="hint">{{ order.buyer ? 'Purchase' : 'Sale' }} · {{ order.id }}</p>
              @if (order.gross === null) {
                <p class="mt-2 text-sm">
                  {{ order.closed ? 'Closed' : 'Awaiting payment confirmation' }}
                </p>
              } @else {
                <p class="mt-2 text-sm">
                  {{ money(order.gross, order.currency) }}
                  @if (order.paid_at) {
                    · {{ date(order.paid_at) }}
                  }
                  @if (order.refunded) {
                    · Refunded {{ money(order.refunded, order.currency) }}
                  }
                  @if (order.review) {
                    · Under review
                  }
                </p>
                @if (order.buyer) {
                  @if (order.kind !== 'tip') {
                    <p class="hint">{{ active(order) ? 'Access active' : 'Access inactive' }}</p>
                  }
                } @else {
                  <p class="mt-2 text-sm">
                    Creator share {{ money(order.payable, order.currency) }} · Transferred
                    {{ money(order.transferred, order.currency) }}
                  </p>
                  @if (order.payable > order.transferred) {
                    <p class="hint">
                      Eligible for release from {{ date(order.release_at) }}. Bank payout timing is
                      separate.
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
            </article>
          } @empty {
            <p class="hint">{{ memberships() ? 'No more memberships.' : 'No orders yet.' }}</p>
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

        <section class="card section" aria-labelledby="creator">
          <h2 id="creator" class="section-title">Creator payouts</h2>
          @if (!data.creator && !data.countries.length) {
            <p class="hint">
              Contact the operator to request creator access and confirm payout availability.
            </p>
          } @else if (!data.creator) {
            <label class="label mt-4" for="creator-country">Country of your payout account</label>
            <select
              #country
              id="creator-country"
              class="select"
              (change)="chosen.set(country.value)"
            >
              <option value="">Choose a country</option>
              @for (value of data.countries; track value) {
                <option [value]="value">{{ value }}</option>
              }
            </select>
            <p class="hint">
              Confirm this country before continuing. It determines your verification requirements.
            </p>
            <button
              type="button"
              class="btn btn-primary mt-3"
              [disabled]="busy() || !chosen()"
              (click)="enroll(country.value)"
            >
              Start enrollment
            </button>
          } @else {
            <div class="page-actions mt-4">
              <button class="btn btn-primary" type="button" [disabled]="busy()" (click)="connect()">
                Verification and account details
              </button>
              <button
                class="btn btn-secondary"
                type="button"
                [disabled]="busy()"
                (click)="dashboard()"
              >
                Open Stripe Express
              </button>
            </div>
          }
        </section>
        @if (data.admin && !operatorDelegated) {
          <app-marketplace-operator (reauthenticate)="signIn()" />
        }
      }
      <div #embedded class="mt-4"></div>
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
  private readonly embedded = viewChild.required<ElementRef<HTMLElement>>('embedded');
  private session?: StripeSession;
  private destroyed = false;
  private readonly config = inject(APP_CONFIG).settings;
  readonly operatorDelegated = !!this.config.marketplaceDelegated || !!this.config.supportOrigin;
  readonly enabled = this.config.marketplace;
  readonly reopen = signal<string | null>(null);
  readonly store = signal<MarketplaceStore | null>(null);
  readonly memberships = signal<MarketplaceOrder[] | null>(null);
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly signInNeeded = signal(false);
  readonly chosen = signal('');
  readonly confirming = signal<MarketplaceOrder | null>(null);
  private readonly submitted = signal(new Set<string>());
  readonly returned = computed(() => orderId(this.query().get('order')));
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
  }

  private failure(error: unknown): string {
    switch (problemCode(error)) {
      case 'sign-in-needed':
        this.signInNeeded.set(true);
        return 'Sign in again before managing payments.';
      case 'verification-required':
        return 'Verify your account email address before enrolling as a creator.';
      case 'creator-unavailable':
        return 'The creator is unable to accept payments right now.';
      case 'offer-changed':
        this.store.set(null);
        return 'This offer changed. Refresh to review the new price.';
      case 'order-exists':
        return 'An order already exists. Check your purchases before trying again.';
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
    this.store.set(null);
    this.store.set(await firstValueFrom(this.api.store()));
    if (!this.store()?.creator) this.closeSession();
  }

  refresh(): Promise<void> {
    return this.run(() => this.load());
  }

  recentOrders(): void {
    this.confirming.set(null);
    this.memberships.set(null);
  }

  loadMemberships(after?: string): Promise<void> {
    return this.run(async () => {
      this.confirming.set(null);
      const account = this.me()?.id;
      const page = await firstValueFrom(this.api.memberships(after));
      if (!this.destroyed && account === this.me()?.id) this.memberships.set(page);
    });
  }

  active(order: MarketplaceOrder): boolean {
    return !!order.entitled && (!order.valid_until || Date.parse(order.valid_until) > Date.now());
  }

  readonly money = formatMoney;
  readonly date = formatDate;

  checkout(offer: MarketplaceOffer): Promise<void> {
    const account = this.me()?.id;
    if (!account || !this.store()?.acceptOrders || !this.offers().includes(offer))
      return Promise.resolve();
    return this.run(async () => {
      const key = ['market.attempt', account, offer.id, offer.revision].join('.');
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
        if (offer.kind === 'tip' || problemCode(error) !== 'product-check-required') throw error;
        const app = this.config.products.find((product) => product.key === offer.product);
        this.message.set(
          'Reopen ' +
            (app?.name ?? offer.product) +
            ' and start checkout from its purchase prompt within 15 minutes of checking access.'
        );
        this.reopen.set(app?.appUrl ?? null);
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
      (this.memberships() ?? this.store()?.orders)?.find((row) => row.id === order.id) === order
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
        : order.gross != null && order.refunded < order.gross)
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
    });
  }

  enroll(country: string): Promise<void> {
    if (this.store()?.creator || !this.store()?.countries.includes(country))
      return Promise.resolve();
    return this.run(async () => {
      await firstValueFrom(this.api.enroll(country));
      await this.load();
      this.message.set('Continue with verification and account details.');
    });
  }

  connect(): Promise<void> {
    const data = this.store();
    if (!data?.creator) return Promise.resolve();
    return this.run(async () => {
      const stripe = await loadConnect();
      if (this.destroyed) return;
      this.session ??= stripe.init({
        publishableKey: data.publishableKey,
        fetchClientSecret: async () => {
          try {
            return (await firstValueFrom(this.api.accountSession())).clientSecret;
          } catch (error) {
            if (!this.destroyed) this.message.set(this.failure(error));
            throw error;
          }
        },
      });
      this.embedded().nativeElement.replaceChildren(
        this.session.create('notification-banner'),
        this.session.create('account-onboarding'),
        this.session.create('account-management'),
        this.session.create('payouts')
      );
    });
  }

  dashboard(): Promise<void> {
    if (!this.store()?.creator) return Promise.resolve();
    return this.run(async () => {
      const { url } = await firstValueFrom(this.api.dashboard());
      if (!this.destroyed) this.redirect(stripeDestination(url, false));
    });
  }

  private closeSession(): void {
    if (!this.session) return;
    if (!this.destroyed) this.embedded().nativeElement.replaceChildren();
    void this.session.logout().catch(() => {});
    this.session = undefined;
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.closeSession();
  }
}
