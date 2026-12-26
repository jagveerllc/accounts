import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { readLastWorkspace } from '@/core/navigation/entry';
import { AccountsApi } from '@/core/services/accounts-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe, testWorkspace } from '@/core/services/workspace.testing';
import { WorkspaceLayout } from './workspace.layout';

const team = testWorkspace();

async function open(api: Record<string, unknown>) {
  TestBed.configureTestingModule({
    imports: [WorkspaceLayout],
    providers: [
      provideRouter([]),
      provideTestAppConfig({ billing: true }),
      { provide: AccountsApi, useValue: api },
      { provide: WorkspaceStore, useValue: { me: testMe } },
    ],
  });
  const fixture = TestBed.createComponent(WorkspaceLayout);
  fixture.componentRef.setInput('workspace', team.slug);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  return { el: fixture.nativeElement as HTMLElement, settle };
}

describe('WorkspaceLayout', () => {
  afterEach(() => localStorage.removeItem(`accounts.lastWorkspace:${testMe().sub}`));

  it('opens the workspace, remembers it and warns about a failed payment', async () => {
    const { el } = await open({
      workspace: () => of(team),
      billing: () => of({ subscription: { status: 'past_due', pastDue: true, graceEndsAt: null } }),
    });
    expect(el.querySelector('[data-testid=workspace-name]')?.textContent).toBe(team.name);
    expect(readLastWorkspace(testMe().sub)).toBe(team.id);
    expect(el.querySelector('[data-testid=past-due-banner]')).not.toBeNull();
  });

  it('says when the person isn’t a member, without offering another try', async () => {
    const { el } = await open({
      workspace: () =>
        throwError(
          () => new HttpErrorResponse({ status: 404, error: { code: 'workspace-not-found' } })
        ),
    });
    expect(el.querySelector('h1')?.textContent).toBe('Workspace not found');
    expect(el.querySelector('app-load-error')).toBeNull();
  });

  it('tries again after a failed load', async () => {
    const { el, settle } = await open({
      workspace: vi
        .fn()
        .mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 429 })))
        .mockReturnValue(of(team)),
      billing: () => of({ subscription: null }),
    });
    el.querySelector<HTMLButtonElement>('app-load-error button')!.click();
    await settle();
    expect(el.querySelector('[data-testid=workspace-name]')?.textContent).toBe(team.name);
    expect(el.querySelector('[data-testid=past-due-banner]')).toBeNull();
  });
});
