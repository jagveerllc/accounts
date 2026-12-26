import { Component, computed, inject, input, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { AccountsApi } from '@/core/services/accounts-api';
import { EmailDomain, Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { ConfirmDialogComponent, LoadErrorComponent, ToastService } from '@jagveerllc/platform/ui';
import { Confirmation } from '@/core/confirmation';
import { OneAtATime } from '@/core/one-at-a-time';
import { formatDate } from '@jagveerllc/platform/i18n';
import { workspaceLabel } from '@/core/format';

/** Refusals that are about the domain typed. */
const REFUSED_DOMAIN = [
  'invalid-domain',
  'public-email-domain',
  'domain-not-verified',
  'email-domain-exists',
  'validation',
];

/** The domain of an email address, lower-cased ('' without one). */
export function domainOf(email: string | null | undefined): string {
  const at = (email ?? '').lastIndexOf('@');
  return at < 0
    ? ''
    : (email ?? '')
        .slice(at + 1)
        .trim()
        .toLowerCase();
}

/**
 * A Team's allowed email domains, in Settings (docs/api.md, "Joining a Team"). People with a verified email on one
 * see the Team under "Teams you can join" and join as Members. Owners add domains their own verified email is on and
 * remove them; Admins see the list.
 */
@Component({
  selector: 'app-email-domains',
  imports: [FormsModule, ConfirmDialogComponent, LoadErrorComponent],
  template: `
    <section class="card mt-6" aria-labelledby="domains-title">
      <h2 id="domains-title" class="section-title">Email domains</h2>
      <p class="mt-1 text-sm text-fg-2">
        People with a verified email address on one of these domains can join
        {{ workspace().name }} as Members without an invitation, while it has room for them.
      </p>

      @if (domains.error()) {
        <app-load-error
          compact
          class="mt-4 block"
          message="We couldn’t load the email domains."
          [busy]="domains.isLoading()"
          (retry)="domains.reload()"
        />
      } @else if (domains.value()?.length) {
        <ul class="card-flush mt-4" data-testid="email-domains">
          @for (d of domains.value(); track d.domain) {
            <li class="list-row justify-between">
              <div class="min-w-0">
                <p class="mono truncate text-sm text-fg">{{ d.domain }}</p>
                <p class="text-xs text-fg-3">
                  Added {{ date(d.createdAt) }}{{ d.addedBy ? ' by ' + d.addedBy : '' }}
                </p>
              </div>
              @if (canManage()) {
                <button
                  type="button"
                  class="btn btn-sm btn-ghost"
                  (click)="removal.ask(d)"
                  [attr.aria-label]="'Remove ' + d.domain"
                >
                  Remove
                </button>
              }
            </li>
          }
        </ul>
      } @else if (domains.hasValue()) {
        <p class="mt-4 text-sm text-fg-3">No email domains. Only invited people can join.</p>
      }

      @if (canManage()) {
        <form class="mt-5 flex flex-col gap-3 sm:flex-row sm:items-end" (ngSubmit)="add()">
          <div class="min-w-0 max-w-xl flex-1">
            <label class="label" for="email-domain">Domain</label>
            <input
              id="email-domain"
              name="domain"
              class="input font-mono"
              [(ngModel)]="domain"
              (ngModelChange)="clearError()"
              [attr.aria-invalid]="domainInvalid() ? 'true' : null"
              [attr.aria-describedby]="domainInvalid() ? 'domain-hint domain-error' : 'domain-hint'"
              maxlength="253"
              autocomplete="off"
              [placeholder]="ownDomain() || 'example.com'"
              required
            />
          </div>
          <button
            type="submit"
            class="btn btn-secondary"
            [disabled]="busy() || domains.isLoading() || !domain.trim()"
          >
            @if (busy()) {
              <span class="spinner spinner-sm"></span>
            }
            Add domain
          </button>
        </form>
        <p id="domain-hint" class="hint" data-testid="domain-hint">{{ hint() }}</p>
        @if (error(); as message) {
          <p id="domain-error" class="field-error" role="alert">{{ message }}</p>
        }
      } @else {
        <p class="hint mt-4">Only Owners can change the email domains.</p>
      }
    </section>

    @if (removal.target(); as d) {
      <app-confirm-dialog
        class="wrap-anywhere"
        [title]="'Remove ' + d.domain + ' from ' + label(workspace()) + '?'"
        [message]="
          'People on ' +
          d.domain +
          ' can no longer join without an invitation. Members who joined stay.'
        "
        confirmLabel="Remove domain"
        [busy]="removal.busy()"
        [error]="removal.error()"
        (confirmed)="remove()"
        (cancelled)="removal.cancel()"
      />
    }
  `,
})
export class EmailDomainsSection {
  private readonly api = inject(AccountsApi);
  private readonly store = inject(WorkspaceStore);
  private readonly toast = inject(ToastService);

  readonly workspace = input.required<Workspace>();
  readonly label = workspaceLabel;

  readonly domains = rxResource({
    params: () => this.workspace().id,
    stream: ({ params: id }) => this.api.emailDomains(id),
  });
  readonly removal = new Confirmation<EmailDomain>();
  private readonly adding = new OneAtATime((err) => {
    this.domainInvalid.set(REFUSED_DOMAIN.includes(problemCode(err) ?? ''));
    return errorMessage(err);
  });
  readonly busy = this.adding.busy;
  readonly error = this.adding.message;
  readonly canManage = computed(() => this.workspace().permissions.canManageEmailDomains === true);
  /** The domain of the signed-in person's verified email, the one they can add. */
  readonly ownDomain = computed(() => {
    const me = this.store.me();
    return me?.emailVerified ? domainOf(me.email) : '';
  });

  readonly hint = computed(() => {
    const own = this.ownDomain();
    return own
      ? `You can add ${own}, the domain of your verified email address. Public email providers can't be added.`
      : "You can add the domain of your own verified email address. Public email providers can't be added.";
  });

  domain = '';
  readonly domainInvalid = signal(false);

  clearError(): void {
    this.error.set('');
    this.domainInvalid.set(false);
  }

  async add(): Promise<void> {
    const domain = this.domain.trim();
    if (!domain) return;
    this.domainInvalid.set(false);
    await this.adding.run(async () => {
      const added = await firstValueFrom(this.api.addEmailDomain(this.workspace().id, domain));
      this.domain = '';
      this.toast.success(`People on ${added.domain} can now join.`);
      this.domains.reload();
    });
  }

  async remove(): Promise<void> {
    await this.removal.confirm(async ({ domain }) => {
      await firstValueFrom(this.api.removeEmailDomain(this.workspace().id, domain));
      this.toast.success(`${domain} removed.`);
      this.domains.reload();
    });
  }

  date(value: string): string {
    return formatDate(value);
  }
}
