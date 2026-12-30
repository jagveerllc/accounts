import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { formatMoney } from '@jagveerllc/platform/i18n';
import { APP_CONFIG } from '@/core/config/app-config';
import type { MarketplaceOffer } from '@/core/services/marketplace-api';
import { describeTitle } from './titles';

/** One thing to buy, or a tip to leave: its price, what the buyer agrees to and the button that leads to Stripe. */
@Component({
  selector: 'app-buy-offer',
  host: { class: 'block' },
  template: `
    @let item = offer();
    <article class="card min-w-0 wrap-anywhere">
      <h3 class="card-title">{{ item.label }}</h3>
      <p class="hint">{{ about() }}</p>
      <p class="mt-3 text-lg font-semibold">
        {{ money(item.amount, item.currency) }}
        @if (item.kind === 'monthly') {
          per month
        } @else if (item.kind === 'yearly') {
          per year
        }
        @if (item.kind !== 'tip') {
          plus tax
        }
      </p>
      @if (item.kind === 'monthly' || item.kind === 'yearly') {
        <p class="mt-2 text-sm">This renews by itself until you cancel it.</p>
      }
      @if (item.kind === 'tip') {
        <p class="mt-2 text-sm">
          @if (!item.license) {
            A tip gives you no additional access.
          }
          We keep {{ money(item.fee, item.currency) }} of it, and the card fee comes out of the
          rest. Everything else goes to the creator.
        </p>
      }
      @if (item.termsVersion) {
        <p class="mt-3 text-sm">{{ item.license }}</p>
        @if (item.kind !== 'tip') {
          <!-- Some states want this apart from every other term. -->
          <div class="mt-4 text-sm">
            <label class="flex items-start gap-2">
              <input
                type="checkbox"
                class="mt-1"
                #license
                [disabled]="busy() || !item.license"
                [checked]="licensed()"
                (change)="licensed.set(license.checked)"
              />
              I am buying a license to use this work here, not the work itself. It ends with a
              refund, and can end if I break the terms or the title has to be taken down.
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
            [disabled]="busy() || !item.license"
            [checked]="accepted()"
            (change)="accepted.set(consent.checked)"
          />
          I live in the United States, am legally an adult and am authorized to pay. I agree to
          these terms ({{ item.termsVersion }}).
        </label>
      }
      <button
        type="button"
        class="btn btn-primary mt-4"
        [disabled]="busy() || !agreed()"
        [attr.data-offer]="item.id"
        (click)="buy.emit(item)"
      >
        Continue to checkout
      </button>
      @if (item.kind !== 'tip') {
        <p class="hint mt-2">Stripe adds the tax and shows the total before you pay.</p>
      }
    </article>
  `,
})
export class BuyOffer {
  readonly offer = input.required<MarketplaceOffer>();
  readonly busy = input.required<boolean>();
  readonly buy = output<MarketplaceOffer>();
  private readonly config = inject(APP_CONFIG);
  protected readonly terms = this.config.customization.links.find((l) => l.key === 'terms')?.url;
  protected readonly money = formatMoney;
  protected readonly about = computed(() => {
    const { product, artifactType } = this.offer();
    return describeTitle(this.config.settings.products, product, artifactType);
  });
  // A yes counts for exactly the price and terms on the screen.
  protected readonly licensed = linkedSignal({ source: this.offer, computation: () => false });
  protected readonly accepted = linkedSignal({ source: this.offer, computation: () => false });
  protected readonly agreed = computed(() => {
    const { termsVersion, license, kind } = this.offer();
    return !termsVersion || (!!license && this.accepted() && (kind === 'tip' || this.licensed()));
  });
}
