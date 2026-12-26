import { Injectable, computed, inject } from '@angular/core';
import { Router } from '@angular/router';
import { Workspace, WorkspaceRole, Workspaces, WorkspacesStatus } from '@jagveerllc/platform/shell';
import { AuthService } from '@/core/auth';
import { readLastWorkspace } from '@/core/navigation/entry';
import type { Workspace as AccountWorkspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';

const ROLES: Record<AccountWorkspace['role'], WorkspaceRole> = {
  owner: 'Owner',
  admin: 'Admin',
  member: 'Member',
  viewer: 'Viewer',
};

/**
 * The workspaces as the frame of every app reads them. Here they come with the account ({@link WorkspaceStore}, which the
 * pages read), and the current one is the one in the address.
 */
@Injectable({ providedIn: 'root' })
export class FrameWorkspaces extends Workspaces {
  private readonly store = inject(WorkspaceStore);
  private readonly shown = inject(Router).lastSuccessfulNavigation;
  private readonly person = inject(AuthService).user;

  override readonly status = computed<WorkspacesStatus>(() =>
    this.store.me() ? 'ready' : 'loading'
  );
  override readonly workspaces = computed(() => this.store.workspaces().map(framed));

  /** The ID or handle in the address of a workspace's page. */
  private readonly address = computed(() => {
    const [first, ref] = this.shown()?.finalUrl?.root.children['primary']?.segments ?? [];
    return first?.path === 'w' ? (ref?.path ?? '') : null;
  });

  /** Elsewhere the last one used or the Personal one, so that its pages stay in the navigation. */
  override readonly current = computed(() => {
    const ref = this.address() ?? readLastWorkspace(this.person()?.sub);
    const workspace =
      (ref ? this.store.find(ref) : undefined) ??
      (this.address() === null ? this.store.personal() : null);
    return workspace ? framed(workspace) : null;
  });

  override ensureLoaded(): Promise<void> {
    return this.store.load().then(
      () => undefined,
      () => undefined
    );
  }

  override reload(): Promise<void> {
    return this.store.refresh();
  }

  override selectHome(): void {
    // The address says which one is current.
  }

  /** The account center's own pages are in its settings. Only "Create team" is a link of the frame. */
  override accountUrl(page: Parameters<Workspaces['accountUrl']>[0]): string | null {
    return page === 'createTeam' ? '/teams/new' : null;
  }
}

function framed({ id, slug, name, kind, role }: AccountWorkspace): Workspace {
  return {
    id,
    externalId: id,
    slug,
    name,
    kind: kind === 'personal' ? 'Personal' : 'Team',
    role: ROLES[role],
    entitlements: { tier: '', features: [], limits: {}, included: true },
  };
}
