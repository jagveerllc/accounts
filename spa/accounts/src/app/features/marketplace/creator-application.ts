import { Component, computed, inject, input, output, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import { APP_CONFIG } from '@/core/config/app-config';
import type { CreatorProgram, SellerApplication } from '@/core/services/marketplace-api';

export function canApply(program: CreatorProgram): boolean {
  const { application, terms } = program;
  return (
    !application ||
    application.status === 'declined' ||
    (application.status !== 'suspended' && application.terms !== terms)
  );
}

@Component({
  selector: 'app-creator-application',
  imports: [RouterLink],
  template: `
    @let seller = program();
    @let policy = seller.policy;
    @let application = seller.application;
    <section class="card section space-y-4 wrap-anywhere" aria-labelledby="seller-title">
      <div>
        <h2 class="section-title" id="seller-title">
          {{ application ? 'Seller application' : 'Apply to sell your work' }}
        </h2>
        <p class="hint mt-2">
          US adults can sell what they publish and take tips. Each application is reviewed, and so
          is everything they sell, before its sale starts.
        </p>
      </div>
      <dl class="grid gap-4 text-sm sm:grid-cols-2">
        <div>
          <dt class="hint">Price or tip</dt>
          <dd class="font-medium">
            {{ usd(policy.minimumCents) }} to {{ usd(policy.maximumCents) }} USD
          </dd>
        </div>
        <div>
          <dt class="hint">Deducted from your earnings</dt>
          <dd class="font-medium">
            {{ policy.basisPoints / 100 }}% platform fee + payment processing
          </dd>
        </div>
        <div>
          <dt class="hint">Earliest transfer</dt>
          <dd class="font-medium">
            After {{ policy.holdDays }} days, from {{ usd(policy.payoutCents) }}
          </dd>
        </div>
        <div>
          <dt class="hint">Full refund requests</dt>
          <dd class="font-medium">Within {{ policy.refundDays }} days of payment</dd>
        </div>
      </dl>
      @if (application) {
        <div role="status" class="space-y-2 border-t border-line pt-4">
          <p class="hint">Sent {{ date(application.submittedAt) }}</p>
          @if (application.status === 'suspended') {
            <p class="font-semibold">Selling suspended</p>
          } @else if (application.terms !== seller.terms) {
            <p class="font-semibold">
              Terms have changed. Review the fees and agreement, then apply again. New sales are
              paused until approval.
            </p>
          } @else if (application.status === 'approved') {
            <p class="font-semibold">Approved</p>
            <p class="text-sm">
              You set the price of your work where you publish it. Free work can ask for a tip.
            </p>
            @for (app of apps; track app.name) {
              <a class="btn btn-secondary mr-3" [href]="app.url">Open {{ app.name }}</a>
            }
            @if (setUp()) {
              <a
                class="btn btn-primary"
                routerLink="/marketplace/selling"
                [queryParams]="{ view: 'payouts' }"
                >Set up your payouts</a
              >
            }
          } @else if (application.status === 'pending') {
            <p class="font-semibold">In review</p>
            <p class="text-sm">
              You get an email once it is decided. After that you set up your payouts.
            </p>
          } @else {
            <p class="font-semibold">Application declined</p>
          }
          @if (application.reason) {
            <p class="text-sm">{{ application.reason }}</p>
          }
          @if (application.status === 'declined' || application.status === 'suspended') {
            @if (support) {
              <a class="link text-sm" rel="noreferrer" [href]="support"
                >Contact Support for a review</a
              >
            } @else {
              <p class="hint">Ask the people who run this service to look at it again.</p>
            }
          }
        </div>
      }
      @if (available()) {
        <fieldset class="grid min-w-0 gap-4 text-sm" [disabled]="busy()">
          <legend class="mb-3 font-semibold">About your work</legend>
          <label>
            What do you plan to sell?
            <textarea
              #about
              class="textarea mt-2 w-full"
              rows="3"
              maxlength="1000"
              minlength="10"
              aria-describedby="seller-hint"
              required
              (input)="description.set(about.value.trim())"
            ></textarea>
          </label>
          <p id="seller-hint" class="hint">
            Use 10 to 1,000 characters. Leave out bank details, identity documents and tax
            information.
          </p>
          <label class="flex items-start gap-2">
            <input type="checkbox" #age class="mt-1" (change)="adult.set(age.checked)" />
            I live in the United States and am legally an adult where I live.
          </label>
          <label class="flex items-start gap-2">
            <input
              type="checkbox"
              #ownership
              class="mt-1"
              (change)="rights.set(ownership.checked)"
            />
            I have the rights to distribute and license all content in my work.
          </label>
          <div>
            <a class="link" [href]="seller.termsUrl" target="_blank" rel="noopener noreferrer"
              >Read the seller agreement (opens in a new tab)</a
            >
            <label class="mt-3 flex items-start gap-2">
              <input type="checkbox" #terms class="mt-1" (change)="accepted.set(terms.checked)" />
              I agree to the seller agreement ({{ seller.terms }}), fees, holds and refund policy.
            </label>
          </div>
          <button
            type="button"
            class="btn btn-primary justify-self-start"
            data-testid="apply"
            [disabled]="!ready()"
            (click)="submit()"
          >
            {{ application ? 'Resubmit application' : 'Submit application' }}
          </button>
        </fieldset>
      } @else {
        <a class="link text-sm" [href]="seller.termsUrl" target="_blank" rel="noopener noreferrer"
          >Read the seller agreement (opens in a new tab)</a
        >
      }
    </section>
  `,
})
export class CreatorApplication {
  readonly program = input.required<CreatorProgram>();
  readonly payouts = input<string | null>();
  readonly busy = input.required<boolean>();
  protected readonly setUp = computed(() =>
    ['not-started', 'needs-attention'].includes(this.payouts() ?? 'not-started')
  );
  readonly apply = output<SellerApplication>();
  private readonly settings = inject(APP_CONFIG).settings;
  protected readonly support = this.settings.supportOrigin;
  /** Where people publish and sell. */
  protected readonly apps = this.settings.products.flatMap(({ name, appUrl, marketplace }) =>
    appUrl && marketplace?.sellAt ? { name, url: new URL(marketplace.sellAt, appUrl).href } : []
  );
  protected readonly date = formatDate;
  protected readonly usd = (amount: number) => formatMoney(amount, 'usd');
  protected readonly available = computed(() => canApply(this.program()));
  protected readonly description = signal('');
  protected readonly adult = signal(false);
  protected readonly rights = signal(false);
  protected readonly accepted = signal(false);
  protected readonly ready = computed(
    () =>
      this.available() &&
      !this.busy() &&
      this.description().length >= 10 &&
      this.description().length <= 1000 &&
      this.adult() &&
      this.rights() &&
      this.accepted()
  );

  protected submit(): void {
    if (!this.ready()) return;
    const { application, terms, termsUrl, policy } = this.program();
    this.apply.emit({
      terms,
      termsUrl,
      policyRevision: policy.revision,
      revision: application?.revision ?? 0,
      country: 'US',
      description: this.description(),
      adult: this.adult(),
      ownsRights: this.rights(),
      acceptsTerms: this.accepted(),
    });
  }
}
