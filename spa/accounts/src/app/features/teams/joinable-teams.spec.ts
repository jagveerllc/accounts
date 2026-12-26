import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { of, throwError } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { JoinableTeam, Workspace } from '@/core/services/api.types';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { JoinableTeamsComponent } from './joinable-teams';

const acme: JoinableTeam = {
  id: 'ws_acme',
  slug: 'acme',
  name: 'Acme',
  memberCount: 4,
  domain: 'acme.com',
};

const joined: Workspace = {
  id: 'ws_acme',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role: 'member',
  memberCount: 5,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: false,
    canManageMembers: false,
    canDelete: false,
    canTransferOwnership: false,
    canLeave: true,
  },
};

async function render(api: Record<string, unknown>) {
  const toast = { success: vi.fn(), info: vi.fn(), error: vi.fn() };
  const store = { refresh: vi.fn().mockResolvedValue({}) };
  TestBed.configureTestingModule({
    imports: [JoinableTeamsComponent],
    providers: [
      provideRouter([]),
      { provide: AccountsApi, useValue: api },
      { provide: ToastService, useValue: toast },
      { provide: WorkspaceStore, useValue: store },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(JoinableTeamsComponent);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  return { fixture, el: fixture.nativeElement as HTMLElement, settle, toast, store, navigate };
}

describe('JoinableTeamsComponent', () => {
  it('shows nothing without Teams to join, or when they cannot be read', async () => {
    const none = await render({ joinableTeams: vi.fn(() => of([])) });
    expect(none.el.querySelector('[data-testid=joinable-teams]')).toBeNull();

    TestBed.resetTestingModule();
    const failing = await render({
      joinableTeams: vi.fn(() => throwError(() => new Error('down'))),
    });
    expect(failing.el.querySelector('[data-testid=joinable-teams]')).toBeNull();
  });

  it('joins a Team and opens it', async () => {
    const api = {
      joinableTeams: vi.fn(() => of([acme])),
      joinTeamByDomain: vi.fn(() => of(joined)),
    };
    const { fixture, el, settle, toast, store, navigate } = await render(api);
    expect(el.querySelector('[data-team=acme]')?.textContent).toContain('4 members');
    expect(el.textContent).toContain('acme.com');

    await fixture.componentInstance.join(acme);
    await settle();
    expect(api.joinTeamByDomain).toHaveBeenCalledWith('ws_acme');
    expect(store.refresh).toHaveBeenCalled();
    expect(toast.success).toHaveBeenCalledWith('You joined Acme.');
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'overview']);
    expect(el.querySelector('[data-testid=joinable-teams]')).toBeNull();
  });

  it('keeps the Team listed when joining is refused', async () => {
    const api = {
      joinableTeams: vi.fn(() => of([acme])),
      joinTeamByDomain: vi.fn(() =>
        throwError(
          () => new HttpErrorResponse({ status: 409, error: { code: 'member-limit-reached' } })
        )
      ),
    };
    const { fixture, el, settle, navigate } = await render(api);
    await fixture.componentInstance.join(acme);
    await settle();
    expect(navigate).not.toHaveBeenCalled();
    expect(el.querySelector('[data-team=acme]')).not.toBeNull();
    expect(fixture.componentInstance.busy()).toBeNull();
  });
});
