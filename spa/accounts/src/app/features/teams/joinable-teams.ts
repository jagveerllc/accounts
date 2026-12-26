import { Component, OnInit, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { JoinableTeam } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { ToastService } from '@jagveerllc/platform/ui';

/**
 * "Teams you can join": Teams that allow the domain of the signed-in person's verified email (docs/api.md, "Joining
 * a Team"). Shows nothing when there are none. Joining makes the person a Member and opens the Team.
 */
@Component({
  selector: 'app-joinable-teams',
  template: `
    @if (teams().length > 0) {
      <section class="mb-8" aria-labelledby="joinable-title" data-testid="joinable-teams">
        <div class="section-header">
          <h2 id="joinable-title" class="section-title">Teams you can join</h2>
        </div>
        <ul class="card-flush">
          @for (t of teams(); track t.id) {
            <li class="list-row flex-wrap justify-between gap-y-2" [attr.data-team]="t.slug">
              <div class="min-w-0">
                <p class="truncate text-sm font-medium text-fg">{{ t.name }}</p>
                <p class="text-xs text-fg-3">
                  {{ t.memberCount }} {{ t.memberCount === 1 ? 'member' : 'members' }} · open to
                  <span class="mono">{{ t.domain }}</span> email addresses
                </p>
              </div>
              <button
                type="button"
                class="btn btn-sm btn-secondary"
                [disabled]="busy() !== null"
                (click)="join(t)"
                [attr.aria-label]="'Join ' + t.name"
              >
                @if (busy() === t.id) {
                  <span class="spinner spinner-sm"></span>
                }
                Join
              </button>
            </li>
          }
        </ul>
        <p class="hint">
          You join as a Member. Your email address's domain lets you in without an invitation.
        </p>
      </section>
    }
  `,
})
export class JoinableTeamsComponent implements OnInit {
  private readonly api = inject(AccountsApi);
  private readonly store = inject(WorkspaceStore);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);

  readonly teams = signal<JoinableTeam[]>([]);
  /** The Team being joined. */
  readonly busy = signal<string | null>(null);

  async ngOnInit(): Promise<void> {
    try {
      this.teams.set(await firstValueFrom(this.api.joinableTeams()));
    } catch {
      // Optional: the page works without it.
    }
  }

  async join(team: JoinableTeam): Promise<void> {
    if (this.busy()) {
      return;
    }
    this.busy.set(team.id);
    try {
      const workspace = await firstValueFrom(this.api.joinTeamByDomain(team.id));
      this.teams.update((teams) => teams.filter((t) => t.id !== team.id));
      await this.store.refresh();
      this.toast.success(`You joined ${workspace.name}.`);
      await this.router.navigate(['/w', workspace.slug, 'overview']);
    } catch {
      // The error interceptor shows the problem (a full Team, a removed domain).
    } finally {
      this.busy.set(null);
    }
  }
}
