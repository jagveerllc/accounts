/** A workspace as the entry points need it. */
export interface EntryWorkspace {
  id: string;
  slug: string;
  kind: 'personal' | 'team';
}

const lastWorkspaceKey = (sub: string) => `accounts.lastWorkspace:${sub}`;

/**
 * The workspace that an account center entry point (`/`, `/plans`, `/billing`, `/usage`, `/members`) opens (saas-design.md
 * 12.6): the one the `workspace` parameter names (`ws_…` ID or slug), or null when the account isn't in it. Without the
 * parameter the last-used one, else the Personal one.
 */
export function resolveEntry<T extends EntryWorkspace>(
  workspaces: readonly T[],
  requested: string | null | undefined,
  lastUsedId: string | null | undefined
): T | null {
  const ref = requested?.trim().toLowerCase();
  const found = ref
    ? workspaces.find((w) => w.id.toLowerCase() === ref || w.slug === ref)
    : (workspaces.find((w) => w.id === lastUsedId) ??
      workspaces.find((w) => w.kind === 'personal') ??
      workspaces[0]);
  return found ?? null;
}

/** A browser can be shared by several people, even on the same teams. Ignore the old, unscoped key. */
export function readLastWorkspace(sub: string | undefined): string | null {
  try {
    return sub ? (globalThis.localStorage?.getItem(lastWorkspaceKey(sub)) ?? null) : null;
  } catch {
    return null;
  }
}

export function rememberLastWorkspace(sub: string | undefined, id: string): void {
  try {
    if (sub) globalThis.localStorage?.setItem(lastWorkspaceKey(sub), id);
  } catch {
    // Private mode or blocked storage: nothing to remember.
  }
}
