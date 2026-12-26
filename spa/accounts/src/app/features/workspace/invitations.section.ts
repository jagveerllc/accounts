import {
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  input,
  output,
  viewChild,
} from '@angular/core';
import { ConfirmDialogComponent, ToastService } from '@jagveerllc/platform/ui';
import { firstValueFrom } from 'rxjs';
import { Confirmation } from '@/core/confirmation';
import { formatDate } from '@jagveerllc/platform/i18n';
import { workspaceLabel } from '@/core/format';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  CreatedInvitation,
  Invitation,
  Member,
  ROLE_LABELS,
  Workspace,
} from '@/core/services/api.types';

/** The invitations nobody has accepted yet, and the expired ones that can be sent again. */
@Component({
  selector: 'app-invitations-section',
  imports: [ConfirmDialogComponent],
  template: `
    <section class="mt-10" aria-labelledby="invitations-title">
      <div class="section-header">
        <h2 #heading id="invitations-title" class="section-title outline-none" tabindex="-1">
          Pending invitations
          <span class="ml-1 font-sans text-sm font-normal text-fg-3">{{ pending().length }}</span>
        </h2>
      </div>
      @if (pending().length === 0 && expired().length === 0) {
        <p class="panel px-5 py-4 text-sm text-fg-3">No pending invitations.</p>
      } @else {
        <ul class="card-flush" data-testid="invitations">
          @for (i of pending(); track i.id) {
            <li
              class="list-row justify-between max-sm:flex-col max-sm:items-stretch max-sm:gap-2 max-sm:px-3"
            >
              <div class="min-w-0">
                <p class="text-sm wrap-anywhere text-fg">{{ i.email }}</p>
                <p class="text-xs text-fg-3">
                  {{ roleLabels[i.role] }} ·
                  {{ i.lastSentAt ? 'sent again ' + date(i.lastSentAt) + ' · ' : '' }}expires
                  {{ date(i.expiresAt) }}
                </p>
              </div>
              @if (i.role !== 'owner' || workspace().role === 'owner') {
                <div class="flex shrink-0 gap-1 max-sm:justify-end">
                  <button
                    type="button"
                    class="btn btn-sm btn-ghost max-sm:min-h-11"
                    [disabled]="sending.busy()"
                    (click)="resend(i)"
                    [attr.aria-label]="'Resend the invitation for ' + i.email"
                  >
                    Resend
                  </button>
                  <button
                    type="button"
                    class="btn btn-sm btn-ghost max-sm:min-h-11"
                    (click)="revoking.ask(i)"
                    [attr.aria-label]="'Revoke the invitation for ' + i.email"
                  >
                    Revoke
                  </button>
                </div>
              }
            </li>
          }
          @for (i of expired(); track i.id) {
            <li
              class="list-row justify-between max-sm:flex-col max-sm:items-stretch max-sm:gap-2 max-sm:px-3"
              data-status="expired"
            >
              <div class="min-w-0">
                <p class="text-sm wrap-anywhere text-fg-2">{{ i.email }}</p>
                <p class="text-xs text-fg-3">
                  {{ roleLabels[i.role] }} ·
                  <span class="text-warning-fg">expired {{ date(i.expiresAt) }}</span>
                </p>
              </div>
              @if (i.role !== 'owner' || workspace().role === 'owner') {
                <button
                  type="button"
                  class="btn btn-sm btn-ghost max-sm:min-h-11 max-sm:self-end"
                  [disabled]="sending.busy()"
                  (click)="resend(i)"
                  [attr.aria-label]="'Send the invitation for ' + i.email + ' again'"
                >
                  Send again
                </button>
              }
            </li>
          }
        </ul>
      }
    </section>

    @if (revoking.target(); as invitation) {
      <app-confirm-dialog
        class="wrap-anywhere"
        title="Revoke invitation?"
        [message]="
          invitation.email +
          ' will no longer be able to join ' +
          label(workspace()) +
          ' using this invitation.'
        "
        confirmLabel="Revoke invitation"
        [busy]="revoking.busy()"
        [error]="revoking.error()"
        (confirmed)="revoke()"
        (cancelled)="revoking.cancel()"
      />
    }
  `,
})
export class InvitationsSection {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);
  private readonly injector = inject(Injector);
  private readonly heading = viewChild.required<ElementRef<HTMLElement>>('heading');

  readonly workspace = input.required<Workspace>();
  /** Every recent invitation, newest first, as the API lists them. */
  readonly invitations = input.required<Invitation[]>();
  readonly members = input.required<Member[]>();
  /** An invitation was sent again, with a new link. */
  readonly resent = output<CreatedInvitation>();
  readonly revoked = output<Invitation>();

  readonly pending = computed(() => this.invitations().filter((i) => i.status === 'pending'));
  readonly expired = computed(() => renewable(this.invitations(), this.members()));
  readonly sending = new OneAtATime();
  readonly revoking = new Confirmation<Invitation>();
  readonly roleLabels = ROLE_LABELS;
  readonly label = workspaceLabel;
  readonly date = formatDate;

  /** Sends the invitation again. The error interceptor says so when it can't be. */
  async resend(invitation: Invitation): Promise<void> {
    await this.sending.run(async () => {
      const created = await firstValueFrom(
        this.api.resendInvitation(this.workspace().id, invitation.id)
      );
      if (created.emailSent) {
        this.toast.success(`The invitation was sent to ${invitation.email} again.`);
      }
      this.resent.emit(created);
    });
  }

  async revoke(): Promise<void> {
    const done = await this.revoking.confirm(async (invitation) => {
      await firstValueFrom(this.api.revokeInvitation(this.workspace().id, invitation.id));
      this.toast.success(`The invitation for ${invitation.email} was revoked.`);
      this.revoked.emit(invitation);
    });
    // The row with the button that opened the dialog is gone.
    if (done) {
      afterNextRender(() => this.heading().nativeElement.focus(), { injector: this.injector });
    }
  }
}

/**
 * Expired invitations worth sending again: the newest for each address that has no pending invitation and isn't a
 * member yet. `invitations` is newest first, as the API lists them.
 */
export function renewable(invitations: Invitation[], members: Member[]): Invitation[] {
  const taken = new Set(members.map((m) => m.email.toLowerCase()));
  for (const i of invitations) {
    if (i.status === 'pending' || i.status === 'accepted') {
      taken.add(i.email.toLowerCase());
    }
  }
  const result: Invitation[] = [];
  for (const i of invitations) {
    const email = i.email.toLowerCase();
    if (i.status === 'expired' && !taken.has(email)) {
      taken.add(email);
      result.push(i);
    }
  }
  return result;
}
