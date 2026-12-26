import { Component, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { errorMessage } from '@jagveerllc/platform/http';
import { attachmentName, saveBlob } from '@jagveerllc/platform/ui';
import { AccountsApi } from '@/core/services/accounts-api';

/**
 * The Account page's "Download your data": a JSON file of everything the account center keeps about the person
 * (`GET /api/account/export`, saas-design.md 12.17).
 */
@Component({
  selector: 'app-data-export',
  template: `
    <section class="card mt-6" aria-labelledby="export-title" data-testid="data-export-section">
      <h2 id="export-title" class="section-title">Download your data</h2>
      <p class="mt-1 text-sm text-fg-2">
        A JSON file of what your account keeps about you: your profile, your workspaces and roles,
        the invitations you sent and received, the invite links, email domains and agents you added,
        your own usage records and your activity in Teams. It has no invoices, which are on each
        workspace's Billing page. What you made in the products stays in each product.
      </p>
      @if (error(); as message) {
        <p class="field-error mt-4" role="alert">{{ message }}</p>
      }
      <div class="mt-5 flex justify-end">
        <button
          type="button"
          class="btn btn-secondary"
          [disabled]="busy()"
          (click)="download()"
          data-testid="download-data"
        >
          @if (busy()) {
            <span class="spinner spinner-sm"></span>
          }
          Download your data
        </button>
      </div>
    </section>
  `,
})
export class DataExportSection {
  private readonly api = inject(AccountsApi);

  readonly busy = signal(false);
  readonly error = signal<string | null>(null);

  async download(): Promise<void> {
    if (this.busy()) {
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      const response = await firstValueFrom(this.api.exportAccountData());
      saveBlob(response.body!, attachmentName(response, 'account-data.json'));
    } catch (err) {
      this.error.set(
        errorMessage(err, {
          429: "You've downloaded your data several times in the last few minutes. Try again in 10 minutes.",
          other: "Your data couldn't be downloaded. Please try again.",
        })
      );
    } finally {
      this.busy.set(false);
    }
  }
}
