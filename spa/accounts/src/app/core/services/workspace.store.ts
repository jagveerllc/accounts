import { Injectable, computed, inject, signal } from '@angular/core';
import { errorMessage } from '@jagveerllc/platform/http';
import { firstValueFrom } from 'rxjs';
import { AccountsApi } from './accounts-api';
import { Me, Workspace } from './api.types';

/** The signed-in account and its workspaces, shared by the shell and the pages. */
@Injectable({ providedIn: 'root' })
export class WorkspaceStore {
  private readonly api = inject(AccountsApi);
  private readonly _me = signal<Me | null>(null);
  private request: Promise<Me> | null = null;
  private revision = 0;

  readonly me = this._me.asReadonly();
  readonly loading = signal(false);
  /** Why the account couldn't be loaded, while there is none. */
  readonly failure = signal<string | null>(null);
  readonly workspaces = computed(() => this._me()?.workspaces ?? []);
  readonly personal = computed(() => this.workspaces().find((w) => w.kind === 'personal') ?? null);

  /** The URL slug distinguishes teams whose display names match. */
  private readonly repeatedNames = computed(() => {
    const seen = new Set<string>();
    const repeated = new Set<string>();
    for (const team of this.workspaces()) {
      if (team.kind !== 'team') continue;
      const name = team.name.trim().toLowerCase();
      if (seen.has(name)) repeated.add(name);
      seen.add(name);
    }
    return repeated;
  });

  needsSlug(workspace: Workspace): boolean {
    return (
      workspace.kind === 'team' && this.repeatedNames().has(workspace.name.trim().toLowerCase())
    );
  }

  /** Loads the account once; later calls reuse it until {@link refresh}. */
  load(): Promise<Me> {
    return (this.request ??= this.fetch());
  }

  /**
   * Reloads after a change (new team, accepted invitation, rename, leave). The change itself is done, so a reload that
   * fails is only shown by the error interceptor.
   */
  async refresh(): Promise<void> {
    this.request = this.fetch();
    await this.request.catch(() => undefined);
  }

  find(ref: string): Workspace | undefined {
    return this.workspaces().find((w) => w.id === ref || w.slug === ref);
  }

  private async fetch(): Promise<Me> {
    // A membership change can trigger a refresh while the shell is still opening.
    // The initial callers should also get the latest account, even if their request failed.
    const revision = ++this.revision;
    this.loading.set(true);
    try {
      const me = await firstValueFrom(this.api.me());
      if (revision !== this.revision) return this.load();
      this._me.set(me);
      this.failure.set(null);
      return me;
    } catch (err) {
      if (revision !== this.revision) return this.load();
      this.request = null;
      this.failure.set(errorMessage(err));
      throw err;
    } finally {
      if (revision === this.revision) this.loading.set(false);
    }
  }
}
