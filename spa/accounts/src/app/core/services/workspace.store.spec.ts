import { TestBed } from '@angular/core/testing';
import { of, Subject, throwError } from 'rxjs';
import { AccountsApi } from './accounts-api';
import { Me } from './api.types';
import { WorkspaceStore } from './workspace.store';
import { testMe, testWorkspace } from './workspace.testing';

describe('WorkspaceStore', () => {
  for (const result of ['late success', 'late failure']) {
    it('keeps the refreshed membership list after a ' + result, async () => {
      const old = new Subject<Me>();
      const fresh = new Subject<Me>();
      const me = vi.fn().mockReturnValueOnce(old).mockReturnValueOnce(fresh);
      TestBed.configureTestingModule({ providers: [{ provide: AccountsApi, useValue: { me } }] });
      const store = TestBed.inject(WorkspaceStore);
      const initial = store.load();
      const refreshed = store.refresh();
      const latest = testMe([testWorkspace({ role: 'viewer' })]);
      fresh.next(latest);
      await refreshed;
      if (result === 'late success') {
        old.next(testMe([testWorkspace()]));
      } else {
        old.error(new Error('offline'));
      }
      expect(await initial).toBe(latest);
      expect(store.me()).toBe(latest);
      expect(await store.load()).toBe(latest);
      expect(me).toHaveBeenCalledTimes(2);
    });
  }

  it('keeps what it has when reloading after a change fails', async () => {
    const mine = testMe([testWorkspace()]);
    const me = vi
      .fn()
      .mockReturnValueOnce(of(mine))
      .mockReturnValueOnce(throwError(() => new Error('offline')))
      .mockReturnValueOnce(of(mine));
    TestBed.configureTestingModule({ providers: [{ provide: AccountsApi, useValue: { me } }] });
    const store = TestBed.inject(WorkspaceStore);
    await store.load();
    await store.refresh();
    expect(store.me()).toBe(mine);
    await store.load();
    expect(me).toHaveBeenCalledTimes(3);
  });
});
