import { Component, computed, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import { Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { injectWayBack } from '@/core/navigation/way-back';
import { HandleFieldComponent } from '@/features/profile/handle-field';
import { BackToProductComponent } from '@/shared/back-to-product';
import { JoinableTeamsComponent } from './joinable-teams';
import { IconComponent } from '@/shared/icon';

const HANDLE_REFUSALS = new Set(['invalid-handle', 'handle-reserved', 'handle-taken']);

/**
 * `/teams/new?product=&return=`: creates a Team. Products link here to let
 * people create a team; afterwards the page offers "Back to <Product>".
 * Checkout links here with `?next=/checkout?...` and gets the new team back.
 */
@Component({
  selector: 'app-new-team-page',
  imports: [
    FormsModule,
    RouterLink,
    BackToProductComponent,
    HandleFieldComponent,
    JoinableTeamsComponent,
    IconComponent,
  ],
  template: `
    <div class="page">
      <div class="page-narrow">
        @if (created(); as team) {
          <div class="panel empty-state" data-testid="team-created">
            <div class="empty-icon">
              <svg appIcon="check" class="text-success-fg" />
            </div>
            <h1 class="empty-title">{{ team.name }} is ready</h1>
            <p class="empty-text">You're its Owner. Invite members from the Members page.</p>
            <div class="mt-6 flex flex-wrap justify-center gap-2">
              <app-back-to-product [primary]="true" />
              <a [routerLink]="['/w', team.slug, 'members']" class="btn btn-secondary"
                >Invite members</a
              >
              <a [routerLink]="['/w', team.slug, 'overview']" class="btn btn-ghost">Open team</a>
            </div>
          </div>
        } @else {
          <div class="page-header">
            <div>
              <h1 class="page-title">Create a team</h1>
              <p class="page-subtitle">
                Your team shares a workspace, a plan and a usage balance.
                @if (wayBack(); as app) {
                  You'll go back to {{ app.productName }} when you're done.
                }
              </p>
            </div>
          </div>
          <app-joinable-teams />
          <form class="card" (ngSubmit)="create()">
            <div class="field">
              <label class="label" for="team-name">Team name</label>
              <input
                id="team-name"
                [attr.aria-invalid]="errorIn() === 'name' ? 'true' : null"
                [attr.aria-describedby]="errorIn() === 'name' ? 'team-error' : null"
                name="name"
                class="input"
                [(ngModel)]="name"
                required
                maxlength="80"
                autocomplete="off"
                placeholder="Acme"
              />
            </div>
            <app-handle-field
              [(handle)]="handle"
              [optional]="true"
              [error]="errorIn() === 'handle' ? error() : ''"
            >
              The team's name in every app and in links. Leave it empty to make one of the team
              name, or enter 3 to 40 lowercase letters, digits or hyphens.
            </app-handle-field>
            @if (error() && errorIn() !== 'handle') {
              <p id="team-error" class="field-error" role="alert">{{ error() }}</p>
            }
            <div class="mt-6 flex justify-end gap-2">
              <a routerLink="/" class="btn btn-ghost">Cancel</a>
              <button type="submit" class="btn btn-primary" [disabled]="busy() || !name.trim()">
                @if (busy()) {
                  <span class="spinner spinner-sm"></span>
                  Creating…
                } @else {
                  Create team
                }
              </button>
            </div>
          </form>
        }
      </div>
    </div>
  `,
})
export class NewTeamPage {
  private readonly api = inject(AccountsApi);
  private readonly store = inject(WorkspaceStore);
  private readonly router = inject(Router);
  readonly wayBack = injectWayBack();

  /** `?next=/checkout?...`: back to checkout with the new team (only account-center checkout paths). */
  readonly next = input<string | undefined>();

  name = '';
  readonly handle = signal('');
  private readonly refusal = signal<string | null>(null);
  private readonly creation = new OneAtATime((error) => {
    this.refusal.set(problemCode(error));
    return errorMessage(error);
  });
  readonly busy = this.creation.busy;
  readonly error = this.creation.message;
  /** The field that the server refused. Null for what no field can put right, such as too many Teams. */
  readonly errorIn = computed(() => {
    const code = this.error() && this.refusal();
    if (!code) return null;
    return code === 'invalid-name' ? 'name' : HANDLE_REFUSALS.has(code) ? 'handle' : null;
  });
  readonly created = signal<Workspace | null>(null);

  async create(): Promise<void> {
    const name = this.name.trim();
    if (!name) return;
    await this.creation.run(async () => {
      const team = await firstValueFrom(this.api.createTeam(name, this.handle()));
      await this.store.refresh();
      const next = this.next();
      if (next?.startsWith('/checkout?')) {
        await this.router.navigateByUrl(`${next}&workspace=${encodeURIComponent(team.id)}`);
      } else if (this.wayBack()) {
        this.created.set(team);
      } else {
        await this.router.navigate(['/w', team.slug, 'overview']);
      }
    });
  }
}
