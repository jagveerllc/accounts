import { Component, DestroyRef, computed, inject, signal, viewChild } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { Confirmation } from '@/core/confirmation';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import { Member, ROLE_LABELS } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { SignInAgain } from '@/shared/sign-in-again';
import { errorMessage } from '@jagveerllc/platform/http';
import {
  ConfirmDialogComponent,
  Dialog,
  LoadErrorComponent,
  ToastService,
  trackUnsavedChanges,
} from '@jagveerllc/platform/ui';
import { formatUsd } from '@/core/format';
import { CurrentWorkspace } from './current-workspace';
import { EmailDomainsSection } from './email-domains.section';

/** Rename, transfer ownership, leave, delete. The handle is on the profile (`/profiles/:id`). */
@Component({
  selector: 'app-settings-page',
  imports: [
    FormsModule,
    RouterLink,
    ConfirmDialogComponent,
    Dialog,
    EmailDomainsSection,
    LoadErrorComponent,
    SignInAgain,
  ],
  template: `
    @if (current.workspace(); as w) {
      <section class="card" aria-labelledby="general-title">
        <h2 id="general-title" class="section-title">General</h2>
        @if (w.permissions.canRename) {
          <form class="mt-5" (ngSubmit)="save()">
            <div class="field">
              <label class="label" for="ws-name">Workspace name</label>
              <input
                id="ws-name"
                [attr.aria-invalid]="saveError() ? 'true' : null"
                [attr.aria-describedby]="saveError() ? 'ws-name-error' : null"
                name="name"
                class="input"
                [(ngModel)]="name"
                [disabled]="busy()"
                maxlength="80"
                required
              />
            </div>
            @if (saveError(); as message) {
              <p id="ws-name-error" class="field-error" role="alert">{{ message }}</p>
            }
            <div class="mt-5 flex justify-end">
              <button type="submit" class="btn btn-primary" [disabled]="busy() || !dirty(w)">
                @if (busy()) {
                  <span class="spinner spinner-sm"></span>
                  Saving…
                } @else {
                  Save
                }
              </button>
            </div>
          </form>
        } @else {
          <dl class="mt-4 grid grid-cols-[8rem_1fr] gap-y-2 text-sm">
            <dt class="text-fg-3">Name</dt>
            <dd class="text-fg">{{ w.name }}</dd>
            <dt class="text-fg-3">Handle</dt>
            <dd class="mono text-fg">&#64;{{ w.slug }}</dd>
          </dl>
          <p class="hint mt-4">Only Owners and Admins can change them.</p>
        }
      </section>

      @if (w.permissions.canRename) {
        <section class="card mt-6" aria-labelledby="public-title">
          <h2 id="public-title" class="section-title">Public profile</h2>
          <p class="mt-1 text-sm wrap-anywhere text-fg-2">
            People see &#64;{{ w.slug }} in every app, with a picture, a bio and links. The handle
            is also the address of this workspace.
          </p>
          <a
            [routerLink]="['/profiles', w.id]"
            class="btn btn-secondary btn-sm mt-4"
            data-testid="profile-link"
            >Edit profile</a
          >
        </section>
      }

      @if (w.kind === 'team' && w.permissions.canManageMembers) {
        <app-email-domains [workspace]="w" />
      }

      @if (w.kind === 'team' && w.permissions.canManageMembers) {
        <section class="card mt-6" aria-labelledby="activity-title">
          <h2 id="activity-title" class="section-title">Activity</h2>
          <p class="mt-1 text-sm text-fg-2">
            Who changed members, invitations, agents, the plan and these settings, for the last
            year.
          </p>
          <a routerLink="activity" class="btn btn-secondary btn-sm mt-4" data-testid="activity-link"
            >View activity</a
          >
        </section>
      }

      @if (w.permissions.canTransferOwnership) {
        <section class="card mt-6" aria-labelledby="transfer-title">
          <h2 id="transfer-title" class="section-title">Transfer ownership</h2>
          <p class="mt-1 text-sm text-fg-2">
            The member you choose becomes an Owner and you become an Admin.
          </p>
          @if (members.error()) {
            <app-load-error
              compact
              class="mt-4 block"
              message="We couldn’t load the members."
              [busy]="members.isLoading()"
              (retry)="members.reload()"
            />
          } @else if (members.hasValue() && others().length === 0) {
            <p class="mt-4 text-sm text-fg-3">Invite someone first.</p>
          } @else {
            <div class="mt-5 flex flex-col gap-3 sm:flex-row sm:items-end">
              <div class="min-w-0 max-w-xl flex-1">
                <label class="label" for="transfer-to">New Owner</label>
                <select
                  id="transfer-to"
                  class="select truncate"
                  [(ngModel)]="transferTo"
                  [attr.aria-describedby]="transferTarget() ? 'transfer-email' : null"
                >
                  <option value="">Choose a member</option>
                  @for (m of others(); track m.accountId) {
                    <option [value]="m.accountId">
                      {{ m.name }} · {{ m.email }} ({{ roleLabels[m.role] }})
                    </option>
                  }
                </select>
                @if (transferTarget(); as target) {
                  <p id="transfer-email" class="mt-2 text-sm wrap-anywhere text-fg-2">
                    {{ target.email }}
                  </p>
                }
              </div>
              <button
                type="button"
                class="btn btn-secondary"
                [disabled]="!transferTarget()"
                (click)="transfer.ask(transferTarget()!)"
              >
                Transfer ownership
              </button>
            </div>
          }
        </section>
      }

      @if (w.kind === 'team') {
        <section class="card mt-6 border-danger-fg/25 p-0" aria-labelledby="danger-title">
          <h2 id="danger-title" class="section-title px-5 pt-5">Leave or delete</h2>
          <div class="flex flex-wrap items-center justify-between gap-x-6 gap-y-3 px-5 py-4">
            <div class="min-w-0 flex-1 basis-64">
              <p class="text-sm font-medium wrap-anywhere text-fg">Leave {{ current.label() }}</p>
              <p class="text-sm text-fg-2">
                @if (w.permissions.canLeave) {
                  You'll need a new invitation to come back.
                } @else {
                  You're the only Owner. Make someone else an Owner before you leave.
                }
              </p>
            </div>
            <button
              type="button"
              class="btn btn-danger-subtle"
              [disabled]="!w.permissions.canLeave"
              (click)="leaving.ask(true)"
            >
              Leave team
            </button>
          </div>
          @if (w.permissions.canDelete) {
            <div
              class="flex flex-wrap items-center justify-between gap-x-6 gap-y-3 border-t border-line px-5 py-4"
            >
              <div class="min-w-0 flex-1 basis-64">
                <p class="text-sm font-medium wrap-anywhere text-fg">
                  Delete {{ current.label() }}
                </p>
                <p class="text-sm text-fg-2">
                  The team disappears for every member, in every product.
                </p>
              </div>
              <button
                type="button"
                class="btn btn-danger-subtle"
                (click)="openDelete()"
                data-testid="delete-workspace"
              >
                Delete team
              </button>
            </div>
          }
        </section>
      } @else {
        <p class="notice mt-6">Your Personal workspace can't be deleted or left.</p>
      }

      @if (transfer.target(); as target) {
        <app-confirm-dialog
          class="wrap-anywhere"
          [title]="'Make ' + target.name + ' an Owner?'"
          [message]="
            target.email +
            ' will own ' +
            current.label() +
            '. You’ll become an Admin. Only an Owner can restore your ownership.'
          "
          confirmLabel="Transfer ownership"
          [destructive]="false"
          [busy]="transfer.busy()"
          [error]="transfer.error()"
          (confirmed)="transferOwnership()"
          (cancelled)="transfer.cancel()"
        />
      }
      @if (leaving.target()) {
        <app-confirm-dialog
          class="wrap-anywhere"
          [title]="'Leave ' + current.label() + '?'"
          message="You lose access to the team in every product. You'll need a new invitation to come back."
          confirmLabel="Leave team"
          [busy]="leaving.busy()"
          [error]="leaving.error()"
          (confirmed)="leave()"
          (cancelled)="leaving.cancel()"
        />
      }
      @if (deletion.target()) {
        <app-dialog
          [heading]="'Delete ' + current.label() + '?'"
          detail="The team, its members and its plan disappear for everyone, in every product."
          panelClass="max-w-md"
          [busy]="deletion.busy()"
          (closed)="deletion.cancel()"
        >
          <form class="contents" (ngSubmit)="delete()">
            <div class="dialog-body">
              @if (lostCredit(); as credit) {
                <p class="mb-5 text-sm text-warning-fg" data-testid="lost-credit">
                  Its {{ credit }} of prepaid credit is lost.
                </p>
              }
              <div>
                <label class="label wrap-anywhere" for="delete-confirm"
                  >Type <span class="font-semibold text-fg">{{ w.name }}</span> to confirm</label
                >
                @let mismatch = confirmName !== '' && confirmName !== w.name;
                <input
                  id="delete-confirm"
                  name="confirmName"
                  class="input"
                  [(ngModel)]="confirmName"
                  autocomplete="off"
                  [attr.aria-invalid]="mismatch ? 'true' : null"
                  [attr.aria-describedby]="mismatch ? 'delete-mismatch' : null"
                />
                @if (mismatch) {
                  <p class="field-error" id="delete-mismatch">
                    The team name must match exactly, including capital letters.
                  </p>
                }
              </div>
              @if (deletion.error(); as why) {
                <p class="field-error" role="alert">{{ why }}</p>
              }
            </div>
            <div class="dialog-footer">
              <button
                type="button"
                class="btn btn-ghost"
                [disabled]="deletion.busy()"
                (click)="deletion.cancel()"
              >
                Cancel
              </button>
              <button
                type="submit"
                class="btn btn-danger"
                [disabled]="confirmName !== w.name || deletion.busy()"
                data-testid="confirm-delete"
              >
                @if (deletion.busy()) {
                  <span class="spinner spinner-sm"></span>
                }
                Delete team
              </button>
            </div>
          </form>
        </app-dialog>
      }
      <app-sign-in-again />
    }
  `,
})
export class SettingsPage {
  private readonly api = inject(AccountsApi);
  private readonly destroyRef = inject(DestroyRef);
  private readonly store = inject(WorkspaceStore);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  readonly current = inject(CurrentWorkspace);

  readonly roleLabels = ROLE_LABELS;
  name = this.current.workspace()?.name ?? '';
  private readonly saving = new OneAtATime();
  readonly busy = this.saving.busy;
  readonly saveError = this.saving.message;

  readonly members = rxResource({
    params: () =>
      this.current.workspace()?.permissions.canTransferOwnership ? this.current.id()! : undefined,
    stream: ({ params: id }) => this.api.members(id),
  });
  readonly others = computed(() =>
    this.members.hasValue() ? this.members.value().filter((m) => !m.isYou) : []
  );
  readonly transferTo = signal('');
  readonly transferTarget = computed(
    () => this.others().find((m) => m.accountId === this.transferTo()) ?? null
  );
  private readonly signInAgain = viewChild(SignInAgain);
  private readonly refused = (error: unknown): string => {
    // The new sign-in is asked for in place of the open question, not on top of it.
    if (this.signInAgain()?.after(error)) {
      this.transfer.target.set(null);
      this.deletion.target.set(null);
    }
    return errorMessage(error);
  };
  readonly transfer = new Confirmation<Member>(this.refused);
  readonly leaving = new Confirmation();
  readonly deletion = new Confirmation(this.refused);
  confirmName = '';
  /** The team's prepaid credit, formatted, when it has some: deleting the team forfeits it. */
  readonly lostCredit = signal<string | null>(null);

  constructor() {
    trackUnsavedChanges(() => {
      const w = this.current.workspace();
      return !!w?.permissions.canRename && this.dirty(w);
    });
  }

  async save(): Promise<void> {
    const w = this.current.workspace();
    if (!w?.permissions.canRename || !this.dirty(w)) return;
    await this.saving.run(async () => {
      const updated = await firstValueFrom(this.api.renameWorkspace(w.id, this.name.trim()));
      // The route stays the same, so the layout won't refetch it.
      this.current.set(updated);
      this.name = updated.name;
      this.toast.success('Saved.');
      await this.store.refresh();
    });
  }

  dirty(w: { name: string }): boolean {
    return this.name.trim() !== w.name && !!this.name.trim();
  }

  async transferOwnership(): Promise<void> {
    await this.transfer.confirm(async (member) => {
      const updated = await firstValueFrom(
        this.api.transferOwnership(this.current.id()!, member.accountId)
      );
      this.current.set(updated);
      this.toast.success(`${member.name} (${member.email}) is now an Owner.`);
      await this.store.refresh();
      await this.goTo(['/w', updated.slug, 'overview']);
    });
  }

  async leave(): Promise<void> {
    await this.leaving.confirm(async () => {
      const w = this.current.workspace()!;
      await firstValueFrom(this.api.leave(w.id));
      this.toast.success(`You left ${w.name}.`);
      await this.store.refresh();
      await this.goTo(['/']);
    });
  }

  openDelete(): void {
    this.confirmName = '';
    this.deletion.ask(true);
    this.api.billing(this.current.id()!).subscribe({
      next: ({ creditUsd }) =>
        this.lostCredit.set(Number(creditUsd) > 0 ? formatUsd(creditUsd) : null),
      error: () => {}, // Without it the dialog just doesn't mention credit.
    });
  }

  async delete(): Promise<void> {
    const w = this.current.workspace()!;
    if (this.confirmName !== w.name) return;
    await this.deletion.confirm(async () => {
      await firstValueFrom(this.api.deleteWorkspace(w.id));
      this.toast.success(`${w.name} was deleted.`);
      await this.store.refresh();
      await this.goTo(['/']);
    });
  }

  /** The page that follows a change, unless the person has already gone elsewhere. */
  private async goTo(page: string[]): Promise<void> {
    if (this.destroyRef.destroyed) return;
    // A name typed before that isn't worth a question any more.
    this.name = this.current.workspace()?.name ?? '';
    await this.router.navigate(page);
  }
}
