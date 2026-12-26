/**
 * Test data for workspaces and the signed-in account. Not imported by application code.
 */
import { Me, Workspace } from './api.types';

/** A workspace; a Team owned by the account unless `overrides` say otherwise. */
export function testWorkspace(overrides: Partial<Workspace> = {}): Workspace {
  const role = overrides.role ?? 'owner';
  const owner = role === 'owner';
  return {
    id: 'ws_team',
    slug: 'acme',
    name: 'Acme',
    kind: 'team',
    role,
    memberCount: 1,
    agentCount: 0,
    createdAt: '2026-11-01T00:00:00Z',
    permissions: {
      canRename: owner || role === 'admin',
      canManageMembers: owner || role === 'admin',
      canDelete: owner,
      canTransferOwnership: owner,
      canLeave: !owner,
    },
    ...overrides,
  };
}

/** The Personal workspace of {@link testMe}'s account. */
export const testPersonal = (overrides: Partial<Workspace> = {}): Workspace =>
  testWorkspace({
    id: 'ws_personal',
    slug: 'ada',
    name: 'Ada Lovelace',
    kind: 'personal',
    ...overrides,
  });

/** The signed-in account with these workspaces (its Personal workspace alone by default). */
export function testMe(workspaces: Workspace[] = [testPersonal()]): Me {
  return {
    id: 'acc_ada',
    sub: 'sub-ada',
    email: 'ada@example.com',
    emailVerified: true,
    name: 'Ada Lovelace',
    username: null,
    handle: 'ada',
    workspaces,
  };
}
