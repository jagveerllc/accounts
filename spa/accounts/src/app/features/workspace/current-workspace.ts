import { Injectable, computed, signal } from '@angular/core';
import { workspaceLabel } from '@/core/format';
import { Workspace } from '@/core/services/api.types';

/** The workspace the pages under `/w/:workspace` show. Provided by {@link WorkspaceLayout}. */
@Injectable()
export class CurrentWorkspace {
  private readonly _workspace = signal<Workspace | null>(null);

  readonly workspace = this._workspace.asReadonly();
  /** Stable ID for API calls (the slug can change). */
  readonly id = computed(() => this._workspace()?.id ?? null);
  readonly isTeam = computed(() => this._workspace()?.kind === 'team');
  readonly label = computed(() => {
    const workspace = this.workspace();
    return workspace ? workspaceLabel(workspace) : '';
  });

  set(workspace: Workspace | null): void {
    this._workspace.set(workspace);
  }
}
