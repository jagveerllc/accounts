import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { AuthService } from '@/core/auth';
import { firstValueFrom } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { APP_CONFIG } from '@/core/config/app-config';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import {
  AdmissionChange,
  GrantChange,
  OperatorApi,
  OperatorDecision,
} from '@/core/services/operator-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { LoadingComponent } from '@/shared/loading';

type Change =
  | (AdmissionChange & Partial<Omit<GrantChange, keyof AdmissionChange>>)
  | (GrantChange & { subject?: never });

const workspaceId = /^ws_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

function valid(text: string, max: number): boolean {
  return (
    !!text.trim() &&
    text.trim().length <= max &&
    ![...text.trim()].some(
      (c) => c.charCodeAt(0) < 32 || (c.charCodeAt(0) >= 127 && c.charCodeAt(0) <= 159)
    )
  );
}

@Component({
  selector: 'app-operator-page',
  imports: [FormsModule, LoadErrorComponent, LoadMore, LoadingComponent],
  template: `
    <div class="page page-narrow">
      <header class="page-header">
        <div>
          <h1 class="page-title">Instance access</h1>
          <p class="page-subtitle">
            Review new accounts and manage workspace access across this installation.
          </p>
        </div>
      </header>
      <p role="status" class="mb-3 text-sm">{{ message() || (busy() ? 'Working…' : '') }}</p>
      @if (signInNeeded()) {
        <button type="button" class="btn-primary" (click)="signIn()">Sign in again</button>
      } @else if (allowed()) {
        @if (proposal(); as change) {
          <section class="card" aria-labelledby="decision-title">
            <h2 class="section-title" id="decision-title">Review access change</h2>
            <p class="mt-3 wrap-anywhere">
              <strong>{{ change.action }}</strong> ·
              @if (change.subject) {
                {{ change.subject }}
              } @else {
                {{ change.workspaceId }} · {{ change.product }}
                @if (change.profile) {
                  · {{ change.profile }}
                }
                @if (change.action === 'grant') {
                  · {{ change.expiresAt ? 'Expires ' + date(change.expiresAt) : 'No expiry' }}
                  @if (change.override) {
                    · Overrides paid access
                  }
                }
              }
            </p>
            <p class="hint wrap-anywhere">{{ change.reason }}</p>
            <div class="page-actions mt-4">
              <button type="button" class="btn btn-secondary" [disabled]="busy()" (click)="edit()">
                Back
              </button>
              <button type="button" class="btn btn-primary" [disabled]="busy()" (click)="confirm()">
                Confirm change
              </button>
            </div>
          </section>
        } @else {
          <section class="card" aria-labelledby="admission-title">
            <div class="section-header">
              <h2 class="section-title" id="admission-title">New accounts</h2>
              <button
                type="button"
                class="btn btn-secondary btn-sm"
                [disabled]="busy()"
                (click)="pending.load()"
              >
                Refresh requests
              </button>
            </div>
            <p class="hint">
              Choose a pending request or enter a subject from this installation’s identity
              provider. The decision applies at the next sign-in. Existing accounts are unaffected.
            </p>
            @if (pending.error(); as error) {
              <app-load-error
                [compact]="true"
                message="We couldn’t load the requests."
                [detail]="error"
                (retry)="pending.load()"
              />
            } @else if (pending.loading()) {
              <app-loading />
            } @else {
              <ul #requests class="my-4 divide-y divide-line">
                @for (row of pending.items(); track row.id) {
                  <li class="flex flex-wrap items-center justify-between gap-3 py-3">
                    <span class="wrap-anywhere text-sm"
                      >{{ row.target }} · {{ date(row.createdAt) }}</span
                    >
                    <button
                      type="button"
                      class="btn btn-secondary btn-sm"
                      [disabled]="busy()"
                      (click)="subject = row.target"
                    >
                      Select
                    </button>
                  </li>
                } @empty {
                  <li class="hint">Nobody is waiting.</li>
                }
              </ul>
              <app-load-more [list]="pending" [within]="requests" [quiet]="true" />
            }
            <fieldset class="mt-4 grid gap-3" [disabled]="busy()">
              <div class="field">
                <label class="label" for="subject">OIDC subject</label>
                <input
                  id="subject"
                  class="input"
                  autocomplete="off"
                  maxlength="255"
                  [(ngModel)]="subject"
                />
              </div>
              <div class="field">
                <label class="label" for="admission-reason">Reason for the audit log</label>
                <input
                  id="admission-reason"
                  class="input"
                  maxlength="512"
                  [(ngModel)]="admissionReason"
                />
              </div>
              <div class="page-actions">
                <button type="button" class="btn btn-secondary" (click)="admit('deny')">
                  Review denial
                </button>
                <button type="button" class="btn btn-primary" (click)="admit('allow')">
                  Review approval
                </button>
              </div>
            </fieldset>
          </section>

          <section class="card mt-6" aria-labelledby="grant-title">
            <h2 class="section-title" id="grant-title">Workspace access</h2>
            <p class="hint">
              Suspension blocks access until you resume it. During suspension you can still update
              the underlying manual grant. Access decisions do not change seats, invoices or
              credits.
            </p>
            <fieldset class="mt-4 grid gap-3" [disabled]="busy()">
              <div class="field">
                <label class="label" for="workspace-id">Workspace ID</label>
                <input
                  id="workspace-id"
                  class="input"
                  autocomplete="off"
                  maxlength="29"
                  [ngModel]="workspace"
                  (ngModelChange)="resetWorkspace($event)"
                />
              </div>
              <div>
                <button type="button" class="btn btn-secondary" (click)="loadHistory()">
                  Load access history
                </button>
              </div>
              @if (history(); as rows) {
                <ul class="divide-y divide-line">
                  @for (row of rows; track row.id) {
                    <li class="py-3 text-sm wrap-anywhere">
                      <strong>{{ row.scope }} · {{ row.action }}</strong>
                      @if (row.profile) {
                        · {{ row.profile }}
                      }
                      @if (row.override) {
                        · Paid override
                      }
                      · Revision {{ row.revision }}
                      @if (row.replacedAt) {
                        · Superseded
                      }
                      @if (row.expiresAt) {
                        · Expiry {{ date(row.expiresAt) }}
                      }
                      <p class="hint">
                        {{ date(row.createdAt) }} · {{ row.actor }} · {{ row.reason }}
                      </p>
                    </li>
                  } @empty {
                    <li class="hint">
                      No decisions recorded for this ID. Verify the workspace before continuing.
                    </li>
                  }
                </ul>
                <div class="field">
                  <label class="label" for="product">Product</label>
                  <select id="product" class="select" [(ngModel)]="product">
                    <option value="">Choose a product</option>
                    @for (app of products; track app.key) {
                      <option [value]="app.key">{{ app.name }}</option>
                    }
                  </select>
                </div>
                <div class="field">
                  <label class="label" for="decision">Access decision</label>
                  <select id="decision" class="select" [(ngModel)]="action">
                    <option value="grant">Grant a profile</option>
                    <option value="suspend">Suspend product access</option>
                    <option value="resume">Resume access under existing grants and plans</option>
                    <option value="revoke">Remove the manual grant</option>
                  </select>
                </div>
                @if (action === 'grant') {
                  <div class="field">
                    <label class="label" for="profile">Profile key from the product catalog</label>
                    <input
                      id="profile"
                      class="input"
                      maxlength="64"
                      autocomplete="off"
                      [(ngModel)]="profile"
                    />
                  </div>
                  <div class="field">
                    <label class="label" for="expiry">Expiry in local time (optional)</label>
                    <input id="expiry" type="datetime-local" class="input" [(ngModel)]="expiry" />
                  </div>
                  <label class="flex gap-2 text-sm">
                    <input type="checkbox" [(ngModel)]="override" />
                    Override paid access until this expiry
                  </label>
                  <p class="hint">
                    Otherwise a paid plan takes priority. A grant without an expiry stays in place
                    until replaced.
                  </p>
                }
                <div class="field">
                  <label class="label" for="grant-reason">Reason for the audit log</label>
                  <input
                    id="grant-reason"
                    class="input"
                    maxlength="512"
                    [(ngModel)]="grantReason"
                  />
                </div>
                <div>
                  <button type="button" class="btn btn-primary" (click)="grant()">
                    Review access change
                  </button>
                </div>
              }
            </fieldset>
          </section>
        }
      } @else {
        <p class="notice notice-warning">An instance operator account is required.</p>
      }
    </div>
  `,
})
export class OperatorPage {
  private readonly api = inject(OperatorApi);
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  readonly signInNeeded = signal(false);

  signIn(): void {
    void this.auth.login(this.router.url, { reauthenticate: true });
  }

  private readonly requests = new OneAtATime((error) => this.failure(error));
  private readonly store = inject(WorkspaceStore);
  readonly products = inject(APP_CONFIG).settings.products;
  readonly busy = this.requests.busy;
  readonly denied = signal(false);
  readonly proposal = signal<Change | null>(null);
  readonly pending = pagedList<OperatorDecision>({
    fetch: (cursor) =>
      firstValueFrom(this.api.admissions(cursor)).catch((error) => {
        this.failure(error);
        throw error;
      }),
    noun: ['request', 'requests'],
  });
  readonly history = signal<OperatorDecision[] | null>(null);
  readonly message = this.requests.message;
  subject = '';
  admissionReason = '';
  /** A report's page links here with the workspace of who published the item. */
  workspace = inject(ActivatedRoute).snapshot.queryParamMap.get('workspace') ?? '';
  product = '';
  action: GrantChange['action'] = 'grant';
  profile = '';
  expiry = '';
  override = false;
  grantReason = '';

  constructor() {
    if (this.allowed()) void this.pending.load();
  }

  allowed(): boolean {
    return this.store.me()?.operator === true && !this.denied();
  }

  readonly date = (value: DateValue) => formatDate(value, 'dateTime');

  private failure(error: unknown): string {
    if (problemCode(error) === 'sign-in-needed') this.signInNeeded.set(true);
    if (problemCode(error) === 'operator-required') {
      this.denied.set(true);
      this.pending.clear();
      this.history.set(null);
      this.proposal.set(null);
    }
    return errorMessage(error);
  }

  private async run(work: () => Promise<void>): Promise<void> {
    if (this.allowed()) await this.requests.run(work);
  }

  admit(action: AdmissionChange['action']): void {
    if (this.busy() || !this.allowed()) return;
    if (!valid(this.subject, 255) || !valid(this.admissionReason, 512)) {
      this.message.set('Enter the subject and a reason.');
      return;
    }
    this.message.set('');
    this.proposal.set({
      requestId: crypto.randomUUID(),
      action,
      subject: this.subject.trim(),
      reason: this.admissionReason.trim(),
    });
  }

  private clearGrant(): void {
    this.product = this.profile = this.expiry = this.grantReason = '';
    this.action = 'grant';
    this.override = false;
  }

  resetWorkspace(id: string): void {
    this.history.set(null);
    this.workspace = id;
    this.clearGrant();
  }

  private async readHistory(id: string): Promise<void> {
    this.history.set(null);
    const rows = await firstValueFrom(this.api.grants(id));
    if (id === this.workspace) this.history.set(rows);
  }

  loadHistory(): Promise<void> {
    return this.run(async () => {
      if (!workspaceId.test(this.workspace)) {
        this.message.set('Enter the exact workspace ID starting with ws_.');
        return;
      }
      await this.readHistory(this.workspace);
    });
  }

  grant(): void {
    if (!this.allowed() || this.busy() || !this.history() || !workspaceId.test(this.workspace))
      return;
    if (!this.products.some((p) => p.key === this.product) || !valid(this.grantReason, 512)) {
      this.message.set('Choose the product and enter a reason.');
      return;
    }
    const change: GrantChange = {
      requestId: crypto.randomUUID(),
      workspaceId: this.workspace,
      product: this.product,
      action: this.action,
      reason: this.grantReason.trim(),
    };
    if (this.action === 'grant') {
      const expiry = this.expiry ? Date.parse(this.expiry) : null;
      if (
        !valid(this.profile, 64) ||
        (this.override && !expiry) ||
        (expiry != null && !(expiry > Date.now()))
      ) {
        this.message.set(
          'Enter a profile key. Use a future expiry for temporary grants and overrides.'
        );
        return;
      }
      change.profile = this.profile.trim();
      if (expiry) change.expiresAt = new Date(expiry).toISOString();
      if (this.override) change.override = true;
    }
    this.message.set('');
    this.proposal.set(change);
  }

  edit(): void {
    if (!this.busy()) {
      this.proposal.set(null);
      this.message.set('');
    }
  }

  confirm(): Promise<void> {
    const change = this.proposal();
    if (!change) return Promise.resolve();
    return this.run(async () => {
      // Keep the original UUID and payload on a failed or uncertain write.
      const saved = await firstValueFrom(
        change.subject != null ? this.api.admit(change) : this.api.grant(change)
      );
      this.proposal.set(null);
      const receipt = 'Decision recorded. Revision ' + saved.revision + '.';
      if (change.subject != null) {
        this.subject = this.admissionReason = '';
        void this.pending.load();
        this.message.set(receipt);
        return;
      }
      this.clearGrant();
      try {
        await this.readHistory(change.workspaceId!);
      } catch (error) {
        if (problemCode(error) === 'operator-required') throw error;
        this.message.set(receipt + ' Refresh to see the updated list.');
        return;
      }
      this.message.set(receipt);
    });
  }
}
