import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { AuthService } from '@jagveerllc/platform/auth';
import { UnsavedChanges } from '@jagveerllc/platform/ui';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { Member, Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { CurrentWorkspace } from './current-workspace';
import { SettingsPage } from './settings.page';

const team: Workspace = {
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role: 'owner',
  memberCount: 1,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: true,
    canManageMembers: true,
    canDelete: true,
    canTransferOwnership: true,
    canLeave: true,
  },
};

async function render(billing: ReturnType<typeof vi.fn>, members: Member[] = []) {
  const api = {
    renameWorkspace: vi.fn(),
    deleteWorkspace: vi.fn(),
    members: vi.fn(() => of(members)),
    transferOwnership: vi.fn(() => of(team)),
    billing,
  };
  TestBed.configureTestingModule({
    imports: [SettingsPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
      { provide: WorkspaceStore, useValue: { refresh: vi.fn() } },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(team);
  const fixture = TestBed.createComponent(SettingsPage);
  fixture.detectChanges();
  await fixture.whenStable();
  const open = async () => {
    fixture.componentInstance.openDelete();
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  return { fixture, el: fixture.nativeElement as HTMLElement, api, open };
}

it('identifies a same-name transfer by email through confirmation, then sends only the selected account ID', async () => {
  const members: Member[] = ['east', 'west'].map((side) => ({
    name: 'Sam Patel',
    email: `sam@${side}.example.org`,
    role: 'admin',
    accountId: side,
    joinedAt: '2026-11-01T00:00:00Z',
    isYou: false,
    billable: true,
  }));
  const { fixture, api, el } = await render(vi.fn(), members);
  vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const select = el.querySelector<HTMLSelectElement>('#transfer-to')!;
  expect(select.options[1].textContent).toContain(members[0].email);
  expect(select.options[2].textContent).toContain(members[1].email);
  select.value = 'west';
  select.dispatchEvent(new Event('change'));
  fixture.detectChanges();
  expect(select.getAttribute('aria-describedby')).toBe('transfer-email');
  expect(el.querySelector('#transfer-email')?.textContent?.trim()).toBe(members[1].email);
  el.querySelector<HTMLButtonElement>('[aria-labelledby=transfer-title] button')!.click();
  fixture.detectChanges();
  const dialog = el.querySelector<HTMLElement>('[role=alertdialog]')!;
  expect(dialog.textContent).toContain(members[1].email);
  expect(dialog.textContent).not.toContain(members[0].email);
  expect(api.transferOwnership).not.toHaveBeenCalled();
  dialog.querySelector<HTMLButtonElement>('[data-testid=confirm]')!.click();
  await fixture.whenStable();
  expect(api.transferOwnership).toHaveBeenCalledWith('ws_1', 'west');
});

describe('SettingsPage team deletion', () => {
  it('links the team name confirmation to the mismatch explanation only while needed', async () => {
    const { el, fixture, open } = await render(vi.fn(() => of({ creditUsd: '0.00' })));
    await open();
    expect(el.querySelector('[role=dialog] h2')?.textContent).toBe('Delete Acme (acme)?');
    const input = el.querySelector<HTMLInputElement>('#delete-confirm')!;
    const type = (name: string) => {
      input.value = name;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      fixture.detectChanges();
    };
    expect(input.hasAttribute('aria-invalid')).toBe(false);
    type('wrong');
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(input.getAttribute('aria-describedby')).toContain('delete-mismatch');
    expect(el.querySelector('#delete-mismatch')).not.toBeNull();
    type(team.name);
    expect(input.hasAttribute('aria-invalid')).toBe(false);
    expect(input.hasAttribute('aria-describedby')).toBe(false);
  });

  it('says how much prepaid credit deleting the team loses', async () => {
    const { el, api, open } = await render(vi.fn(() => of({ creditUsd: '12.500000' })));
    await open();

    expect(api.billing).toHaveBeenCalledWith('ws_1');
    expect(el.querySelector('[data-testid=lost-credit]')?.textContent).toContain(
      '$12.50 of prepaid credit is lost'
    );
  });

  it('says nothing about credit when there is none, or when billing can not be read', async () => {
    const none = await render(vi.fn(() => of({ creditUsd: '0.000000' })));
    await none.open();
    expect(none.el.querySelector('[role=dialog]')).not.toBeNull();
    expect(none.el.querySelector('[data-testid=lost-credit]')).toBeNull();

    TestBed.resetTestingModule();
    const failing = await render(vi.fn(() => throwError(() => new Error('down'))));
    await failing.open();
    expect(failing.el.querySelector('[data-testid=lost-credit]')).toBeNull();
  });
});

it('keeps the dialog open with the reason when the team can’t be deleted', async () => {
  const { fixture, el, open, api } = await render(vi.fn(() => of({ creditUsd: '0.00' })));
  api.deleteWorkspace.mockReturnValue(throwError(() => new Error('offline')));
  await open();
  fixture.componentInstance.confirmName = team.name;
  await fixture.componentInstance.delete();
  fixture.detectChanges();
  expect(el.querySelector('[role=dialog] [role=alert]')).not.toBeNull();
});

it('asks for a new sign-in in place of the question when the last one is too long ago', async () => {
  const { fixture, el, open, api } = await render(vi.fn(() => of({ creditUsd: '0.00' })));
  const login = vi.spyOn(TestBed.inject(AuthService), 'login').mockResolvedValue();
  api.deleteWorkspace.mockReturnValue(
    throwError(
      () => new HttpErrorResponse({ status: 403, error: { code: 'sign-in-needed', detail: 'No.' } })
    )
  );
  await open();
  fixture.componentInstance.confirmName = team.name;
  await fixture.componentInstance.delete();
  fixture.detectChanges();
  expect(el.querySelectorAll('[role=dialog], [role=alertdialog]')).toHaveLength(1);
  const question = el.querySelector<HTMLElement>('[role=alertdialog]')!;
  expect(question.textContent).toContain('Sign in again first');
  question.querySelector<HTMLButtonElement>('[data-testid=confirm]')!.click();
  expect(login).toHaveBeenCalledWith('/', { reauthenticate: true });
});

it('renames the workspace, and leaves its handle to the profile', async () => {
  const { fixture, el, api } = await render(vi.fn());
  expect(el.querySelector('[data-testid=profile-link]')!.getAttribute('href')).toBe(
    '/profiles/ws_1'
  );
  const updated = { ...team, name: 'New name' };
  api.renameWorkspace.mockReturnValue(of(updated));
  const page = fixture.componentInstance;
  const unsaved = TestBed.inject(UnsavedChanges);
  page.name = ` ${updated.name} `;
  expect(unsaved.any()).toBe(true);
  await page.save();
  expect(unsaved.any()).toBe(false);
  expect(api.renameWorkspace).toHaveBeenCalledWith('ws_1', 'New name');
  expect(page.current.workspace()).toEqual(updated);
  expect(page.dirty(page.current.workspace()!)).toBe(false);
});

it('doesn’t ask about a name typed before the team was left', async () => {
  const { fixture, api } = await render(vi.fn());
  const leave = vi.fn(() => of(undefined));
  Object.assign(api, { leave });
  const asked = vi.fn();
  vi.spyOn(TestBed.inject(Router), 'navigate').mockImplementation(() => {
    asked(TestBed.inject(UnsavedChanges).any());
    return Promise.resolve(true);
  });
  const page = fixture.componentInstance;
  page.name = 'Half a name';
  page.leaving.ask(true);
  await page.leave();
  expect(leave).toHaveBeenCalledWith('ws_1');
  expect(asked).toHaveBeenCalledWith(false);
});
