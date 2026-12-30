import { Component, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { AuthService } from '@/core/auth';
import { AccountsApi } from '@/core/services/accounts-api';
import { WorkspaceStore } from '@/core/services/workspace.store';

/** For somebody whose address gets no invitations any more: asks for them again. Others see nothing. */
@Component({
  selector: 'app-invitation-emails',
  template: `
    @if (store.me(); as me) {
      @if (me.invitationConsent; as state) {
        <section class="card mt-6" aria-labelledby="invite-title">
          <h2 class="section-title" id="invite-title">Invitation emails</h2>
          <p class="mt-1 text-sm wrap-anywhere text-fg-2" role="status">
            @if (state === 'requested') {
              Your request is under review for up to 24 hours. Invitation emails stay blocked until
              approval.
            } @else {
              Invitation emails to {{ me.email }} are blocked. You can ask to receive future team
              and app invitations again. Reviewers have 24 hours to approve your request.
            }
          </p>
          <button
            type="button"
            class="btn btn-secondary btn-sm mt-4"
            [disabled]="saving()"
            (click)="request(state === 'blocked')"
            data-testid="invite-consent"
          >
            {{ state === 'requested' ? 'Withdraw request' : 'Request invitation emails' }}
          </button>
          @if (error(); as message) {
            <p class="mt-3 text-sm text-danger-fg" role="alert">{{ message }}</p>
          }
        </section>
      }
    }
  `,
})
export class InvitationEmailsSection {
  private readonly api = inject(AccountsApi);
  private readonly auth = inject(AuthService);
  readonly store = inject(WorkspaceStore);
  readonly saving = signal(false);
  readonly error = signal('');

  async request(request: boolean): Promise<void> {
    if (this.saving()) return;
    this.saving.set(true);
    this.error.set('');
    try {
      await firstValueFrom(this.api.invitationConsent(request));
      await this.store.refresh();
    } catch (error) {
      if (problemCode(error) === 'sign-in-needed') {
        await this.auth.login('/email', { reauthenticate: true });
      } else {
        this.error.set(errorMessage(error));
      }
    } finally {
      this.saving.set(false);
    }
  }
}
