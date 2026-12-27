import { Component, computed, inject, input, output, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { problemCode } from '@jagveerllc/platform/http';
import { firstValueFrom } from 'rxjs';
import { requestOf } from '@/core/billing/plans';
import { APP_CONFIG } from '@/core/config/app-config';
import { formatDate } from '@jagveerllc/platform/i18n';
import { workspaceLabel } from '@/core/format';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  Agent,
  CreatedInvitation,
  PlanRequest,
  ROLE_DESCRIPTIONS,
  ROLE_LABELS,
  ROLES,
  Workspace,
  WorkspaceRole,
} from '@/core/services/api.types';
import { SignInAgain } from '@/shared/sign-in-again';
import { PlanChangeDialog } from './plan-change.dialog';

/**
 * Invites a person by email. When the Team's seats are taken, an Owner or Admin can add one here (saas-design.md 12.5)
 * and the invitation is sent once the seat is there.
 */
@Component({
  selector: 'app-invite-section',
  imports: [FormsModule, PlanChangeDialog, RouterLink, SignInAgain],
  template: `
    <section class="card mb-8" aria-labelledby="invite-title">
      <h2 id="invite-title" class="section-title">Invite a member</h2>
      <p class="mt-1 mb-4 text-sm text-fg-2">
        The recipient must accept with this verified email address before the invitation expires.
        Pending invitations don’t use seats.
      </p>
      <form class="flex flex-col gap-3 sm:flex-row sm:items-end" (ngSubmit)="invite()">
        <div class="min-w-0 max-w-xl flex-1">
          <label class="label" for="invite-email">Email</label>
          <input
            id="invite-email"
            [attr.aria-invalid]="requests.message() ? 'true' : null"
            [attr.aria-describedby]="requests.message() ? 'invite-error' : null"
            name="email"
            type="email"
            class="input"
            [ngModel]="email()"
            (ngModelChange)="email.set($event); forgetRefusal()"
            [disabled]="requests.busy()"
            required
            autocomplete="off"
            placeholder="name@example.com"
          />
        </div>
        <div class="sm:w-36">
          <label class="label" for="invite-role">Role</label>
          <select
            id="invite-role"
            name="role"
            class="select"
            aria-describedby="invite-role-hint"
            [ngModel]="role()"
            (ngModelChange)="role.set($event); forgetRefusal()"
            [disabled]="requests.busy()"
          >
            @for (role of roles(); track role) {
              <option [value]="role">{{ roleLabels[role] }}</option>
            }
          </select>
        </div>
        <button
          type="submit"
          class="btn btn-primary"
          [disabled]="requests.busy() || !email().trim()"
        >
          @if (requests.busy()) {
            <span class="spinner spinner-sm"></span>
          }
          Send invitation
        </button>
      </form>
      <p id="invite-role-hint" class="hint">
        {{ roleLabels[role()] }}: {{ roleDescriptions[role()] }}
      </p>
      @if (requests.message(); as message) {
        <p id="invite-error" class="field-error" role="alert">{{ message }}</p>
        @if (limitNote(); as note) {
          <p class="hint" data-testid="limit-note">{{ note }}</p>
        }
        @if (seats() === 'no-plan') {
          <p class="hint">
            This team is on Free.
            @if (workspace().role === 'owner') {
              <a [routerLink]="['../billing']" class="link">Choose a plan</a>
              to add seats.
            } @else {
              Ask an Owner to choose a plan.
            }
          </p>
        } @else if (seats()) {
          <div class="notice mt-4 flex-wrap items-center justify-between" data-testid="add-seat">
            <p class="wrap-anywhere">
              Every seat in {{ label(workspace()) }} is taken. Add one to invite {{ email() }}.
            </p>
            <button type="button" class="btn btn-secondary" (click)="addingSeat.set(true)">
              Add a seat
            </button>
          </div>
        }
      }
      @if (created(); as c) {
        <div
          class="notice mt-4 flex-col items-start"
          [class]="c.emailSent ? 'notice-success' : 'notice-warning'"
          data-testid="invitation-link"
        >
          <p class="text-fg">
            {{
              c.emailSent
                ? 'Invitation sent to ' + c.invitation.email + '.'
                : 'The email could not be sent. Share this link with ' + c.invitation.email + ':'
            }}
          </p>
          <p>Expires {{ date(c.invitation.expiresAt) }}.</p>
          <code class="code block w-full text-xs break-all text-fg-2">{{ c.acceptUrl }}</code>
        </div>
      }
    </section>

    @if (seatChange(); as change) {
      <app-plan-change-dialog
        [change]="change"
        (changed)="seatAdded()"
        (closed)="addingSeat.set(false)"
      />
    }
    <app-sign-in-again />
  `,
})
export class InviteSection {
  private readonly api = inject(AccountsApi);
  private readonly billed = inject(APP_CONFIG).settings.billing;

  readonly workspace = input.required<Workspace>();
  /** The Team's agents: they count toward the limits that can refuse an invitation. */
  readonly agents = input.required<Agent[]>();
  /** The invitation sent last, with its link. */
  readonly created = input<CreatedInvitation | null>(null);
  readonly invited = output<CreatedInvitation>();

  readonly email = signal('');
  readonly role = signal<WorkspaceRole>('member');
  /** Owners assign any role; Admins assign roles below Owner. */
  readonly roles = computed(() =>
    this.workspace().role === 'owner' ? ROLES : ROLES.filter((role) => role !== 'owner')
  );
  readonly requests = new OneAtATime();
  private readonly signInAgain = viewChild.required(SignInAgain);
  /** After a refusal: how agents take part in the limit. */
  readonly limitNote = signal<string | null>(null);
  /** After a refusal for want of a seat: the plan with one more, or that there is no plan to add it to. */
  readonly seats = signal<PlanRequest | 'no-plan' | null>(null);
  readonly addingSeat = signal(false);
  readonly seatChange = computed(() => {
    const request = this.seats();
    return this.addingSeat() && request && request !== 'no-plan'
      ? { title: 'Add a seat', request }
      : null;
  });
  readonly roleLabels = ROLE_LABELS;
  readonly roleDescriptions = ROLE_DESCRIPTIONS;
  readonly label = workspaceLabel;
  readonly date = formatDate;

  async invite(): Promise<void> {
    const email = this.email().trim();
    if (!email) return;
    await this.requests.run(async () => {
      this.seats.set(null);
      try {
        const invitation = await firstValueFrom(
          this.api.invite(this.workspace().id, email, this.role())
        );
        this.email.set('');
        this.invited.emit(invitation);
      } catch (error) {
        const code = problemCode(error);
        this.signInAgain().after(error);
        this.limitNote.set(limitNote(code, this.agents()));
        if (code === 'seat-limit' && this.role() !== 'viewer' && this.billed)
          await this.priceSeat();
        throw error;
      }
    });
  }

  /** What was refused was another invitation. */
  forgetRefusal(): void {
    this.requests.message.set('');
  }

  async seatAdded(): Promise<void> {
    this.addingSeat.set(false);
    await this.invite();
  }

  private async priceSeat(): Promise<void> {
    try {
      const billing = await firstValueFrom(this.api.billing(this.workspace().id));
      const plan = billing.subscription?.entitled ? billing.subscription.plan : null;
      if (!plan) {
        this.seats.set('no-plan');
      } else if (plan.tier === 'team' && billing.permissions.canAddSeats) {
        this.seats.set({ ...requestOf(plan), seats: plan.seats + 1 });
      }
    } catch {
      // The refusal says enough without the offer.
    }
  }
}

/** The invitation was refused at a limit: how much of it agents take, when they take any. */
function limitNote(code: string | null, agents: Agent[]): string | null {
  if (code === 'seat-limit') {
    const seated = agents.filter((agent) => agent.billable).length;
    if (seated === 0) return null;
    return seated === 1
      ? 'Agents count too: a Member agent holds one of these seats. Making it a Viewer frees the seat.'
      : `Agents count too: Member agents hold ${seated} of these seats. Making one a Viewer frees its seat.`;
  }
  if (code === 'member-limit' && agents.length > 0) {
    return agents.length === 1
      ? 'Agents count toward the members limit too, and this team has one. Removing it makes room.'
      : `Agents count toward the members limit too, and this team has ${agents.length}. Removing one makes room.`;
  }
  return null;
}
