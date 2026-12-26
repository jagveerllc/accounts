import { Component, inject, input } from '@angular/core';
import { map } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { InviteLinkPreview, ROLE_LABELS } from '@/core/services/api.types';
import { JoinTeamComponent } from './join-team';

/**
 * `/join/:token`, an invite link that a Team's Owner or Admin shared. Anyone with the link and a verified email can
 * join while it works (docs/api.md, "Joining a Team").
 */
@Component({
  selector: 'app-join-link-page',
  imports: [JoinTeamComponent],
  template: `<app-join-team [token]="token()" [read]="read" [join]="join" />`,
})
export class JoinLinkPage {
  private readonly api = inject(AccountsApi);

  readonly token = input<string | undefined>();
  readonly join = (token: string) => this.api.joinByInviteLink(token);
  readonly read = (token: string) =>
    this.api.previewInviteLink(token).pipe(
      map((link) => ({
        team: link.workspaceName,
        summary: `${link.createdBy || 'Someone'} shared a link to join this team as ${ROLE_LABELS[link.role]}. It has ${link.memberCount} ${link.memberCount === 1 ? 'member' : 'members'}.`,
        closed: closed(link),
        expiresAt: link.expiresAt,
        signIn: 'Sign in or create an account to join. Your email address must be verified.',
      }))
    );
}

function closed({ status }: InviteLinkPreview): string | null {
  switch (status) {
    case 'active':
      return null;
    case 'usedUp':
      return 'This link has been used as many times as it allows. Ask for a new one.';
    case 'revoked':
      return 'This link was turned off. Ask for a new one.';
    default:
      return 'This link has expired. Ask for a new one.';
  }
}
