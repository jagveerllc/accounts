import { Component, computed, inject } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { ActivatedRoute } from '@angular/router';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { checkoutWorkspace } from '@/core/billing/plans';
import { AccountsApi } from '@/core/services/accounts-api';
import { PricingTableComponent } from './pricing-table';
import { LoadingComponent } from '@/shared/loading';

/** `/pricing`: the plans with Stripe's prices. */
@Component({
  selector: 'app-pricing-page',
  imports: [PricingTableComponent, LoadErrorComponent, LoadingComponent],
  template: `
    <div class="page">
      <div class="page-narrow">
        <div class="page-header">
          <div>
            <h1 class="page-title">Plans</h1>
            <p class="page-subtitle">
              Compare plans for your Personal workspace or a team you own.
            </p>
          </div>
        </div>
        @if (prices(); as p) {
          @if (p.enabled) {
            <app-pricing-table [pricing]="p" [workspace]="workspace" />
          } @else {
            <div class="panel empty-state" data-testid="billing-off">
              <p class="empty-title">There are no plans here</p>
              <p class="empty-text">Billing isn't set up on this server.</p>
            </div>
          }
        } @else if (pricing.error()) {
          <app-load-error message="We couldn’t load the plans." (retry)="pricing.reload()" />
        } @else {
          <app-loading />
        }
      </div>
    </div>
  `,
})
export class PricingPage {
  private readonly api = inject(AccountsApi);
  private readonly query = inject(ActivatedRoute).snapshot.queryParamMap;
  readonly pricing = rxResource({ stream: () => this.api.pricing() });
  readonly prices = computed(() => (this.pricing.hasValue() ? this.pricing.value() : null));
  readonly workspace = checkoutWorkspace(this.query.getAll('workspace'));
}
