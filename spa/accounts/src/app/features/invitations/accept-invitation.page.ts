import { Component, inject, input } from '@angular/core';
import { map } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { InvitationPreview, ROLE_LABELS } from '@/core/services/api.types';
import { JoinTeamComponent } from './join-team';

/** `/invitations/accept?token=…`, from the invitation email. Only the invited, verified address can use it. */
@Component({
  selector: 'app-accept-invitation-page',
  imports: [JoinTeamComponent],
  template: `<app-join-team [token]="token()" [read]="read" [join]="join" />`,
})
export class AcceptInvitationPage {
  private readonly api = inject(AccountsApi);

  readonly token = input<string | undefined>();
  readonly join = (token: string) => this.api.acceptInvitation(token);
  readonly read = (token: string) =>
    this.api.previewInvitation(token).pipe(
      map((invitation) => ({
        team: invitation.workspaceName,
        summary: `${invitation.invitedBy || 'Someone'} invited ${invitation.emailHint} to join this team as ${ROLE_LABELS[invitation.role]}.`,
        closed: closed(invitation),
        expiresAt: invitation.expiresAt,
        signIn: 'Sign in with the invited email address to join.',
      }))
    );
}

function closed({ status }: InvitationPreview): string | null {
  switch (status) {
    case 'pending':
      return null;
    case 'accepted':
      return 'This invitation has already been used.';
    case 'revoked':
      return 'This invitation was revoked.';
    default:
      return 'This invitation has expired. Ask for a new one.';
  }
}
