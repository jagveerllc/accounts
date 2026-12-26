/** A workspace as the entry points need it. */
export interface EntryWorkspace {
  id: string;
  slug: string;
}

export type EntryResult<T extends EntryWorkspace> =
  { kind: 'open'; workspace: T } | { kind: 'pick'; reason: 'several' | 'not-found' };

const lastWorkspaceKey = (sub: string) => `accounts.lastWorkspace:${sub}`;

/**
 * Where an account center entry point (`/`, `/billing`, `/usage`, `/members`) goes (saas-design.md 12.6):
 * the `workspace` parameter (`ws_…` ID or slug) when the account is a member of it; otherwise the last-used
 * workspace; otherwise the only one; otherwise a picker.
 */
export function resolveEntry<T extends EntryWorkspace>(
  workspaces: readonly T[],
  requested: string | null | undefined,
  lastUsedId: string | null | undefined
): EntryResult<T> {
  const ref = requested?.trim().toLowerCase();
  if (ref) {
    const match = workspaces.find((w) => w.id.toLowerCase() === ref || w.slug === ref);
    return match ? { kind: 'open', workspace: match } : { kind: 'pick', reason: 'not-found' };
  }
  const lastUsed = lastUsedId ? workspaces.find((w) => w.id === lastUsedId) : undefined;
  if (lastUsed) {
    return { kind: 'open', workspace: lastUsed };
  }
  if (workspaces.length === 1) {
    return { kind: 'open', workspace: workspaces[0] };
  }
  return { kind: 'pick', reason: 'several' };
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
