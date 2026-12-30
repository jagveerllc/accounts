import { readLastWorkspace, rememberLastWorkspace, resolveEntry } from './entry';

const personal = { id: 'ws_01aaa', slug: 'ada', kind: 'personal' } as const;
const acme = { id: 'ws_01bbb', slug: 'acme', kind: 'team' } as const;

describe('resolveEntry', () => {
  it('opens the requested workspace by ID or slug', () => {
    expect(resolveEntry([personal, acme], 'WS_01BBB', null)).toBe(acme);
    expect(resolveEntry([personal, acme], 'acme', personal.id)).toBe(acme);
  });

  it('opens none for a workspace the account is not in', () => {
    expect(resolveEntry([personal, acme], 'other', personal.id)).toBeNull();
  });

  it('opens the last-used workspace, else the Personal one', () => {
    expect(resolveEntry([personal, acme], null, acme.id)).toBe(acme);
    expect(resolveEntry([acme, personal], null, 'ws_gone')).toBe(personal);
    expect(resolveEntry([acme, personal], null, null)).toBe(personal);
    expect(resolveEntry([], null, null)).toBeNull();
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
