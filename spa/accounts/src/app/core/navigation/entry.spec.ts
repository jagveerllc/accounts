import { readLastWorkspace, rememberLastWorkspace, resolveEntry } from './entry';

const personal = { id: 'ws_01aaa', slug: 'ada' };
const acme = { id: 'ws_01bbb', slug: 'acme' };

describe('resolveEntry', () => {
  it('opens the requested workspace by ID or slug', () => {
    expect(resolveEntry([personal, acme], 'WS_01BBB', null)).toEqual({
      kind: 'open',
      workspace: acme,
    });
    expect(resolveEntry([personal, acme], 'acme', personal.id)).toEqual({
      kind: 'open',
      workspace: acme,
    });
  });

  it('shows the picker for a workspace the account is not in', () => {
    expect(resolveEntry([personal, acme], 'other', personal.id)).toEqual({
      kind: 'pick',
      reason: 'not-found',
    });
  });

  it('opens the last-used workspace, then the only one, else picks', () => {
    expect(resolveEntry([personal, acme], null, acme.id)).toEqual({
      kind: 'open',
      workspace: acme,
    });
    expect(resolveEntry([personal, acme], null, 'ws_gone')).toEqual({
      kind: 'pick',
      reason: 'several',
    });
    expect(resolveEntry([personal], null, null)).toEqual({ kind: 'open', workspace: personal });
  });

  it('ignores the legacy key and remembers each signed-in account separately', () => {
    localStorage.setItem('accounts.lastWorkspace', 'ws_shared');
    try {
      expect(readLastWorkspace('ada')).toBeNull();
      rememberLastWorkspace('ada', acme.id);
      expect(readLastWorkspace('bob')).toBeNull();
      rememberLastWorkspace('bob', personal.id);
      rememberLastWorkspace(undefined, acme.id);
      expect(readLastWorkspace('ada')).toBe(acme.id);
      expect(readLastWorkspace('bob')).toBe(personal.id);
      expect(readLastWorkspace(undefined)).toBeNull();
    } finally {
      localStorage.clear();
    }
  });
});
