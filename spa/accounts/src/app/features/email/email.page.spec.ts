import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { AuthService } from '@/core/auth';
import { AccountsApi } from '@/core/services/accounts-api';
import { NotificationPreferences } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { ToastService, UnsavedChanges } from '@jagveerllc/platform/ui';
import { EmailPage } from './email.page';

const saved: NotificationPreferences = {
  activity: true,
  digest: 'off',
  usageAlerts: { includedUsage: [80, 100], spendLimit: [80, 100], thresholds: [50, 80, 100] },
};
const failure = (status: number, detail: string) =>
  throwError(() => new HttpErrorResponse({ status, error: { detail } }));

async function render(
  options: {
    update?: ReturnType<typeof vi.fn>;
    load?: ReturnType<typeof vi.fn>;
    consent?: 'blocked' | 'requested';
    ask?: ReturnType<typeof vi.fn>;
  } = {}
) {
  const api = {
    notificationPreferences: options.load ?? vi.fn(() => of(saved)),
    updateNotificationPreferences: options.update ?? vi.fn((p: NotificationPreferences) => of(p)),
    invitationConsent: options.ask ?? vi.fn(() => of({})),
  };
  const auth = { login: vi.fn().mockResolvedValue(undefined) };
  const store = {
    me: () => ({ email: 'ada@example.com', invitationConsent: options.consent }),
    refresh: vi.fn(),
  };
  const toast = { success: vi.fn(), error: vi.fn() };
  TestBed.configureTestingModule({
    imports: [EmailPage],
    providers: [
      { provide: AccountsApi, useValue: api },
      { provide: ToastService, useValue: toast },
      { provide: AuthService, useValue: auth },
      { provide: WorkspaceStore, useValue: store },
    ],
  });
  const fixture = TestBed.createComponent(EmailPage);
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  const box = (id: string) => el.querySelector<HTMLInputElement>(`#${id}, [data-testid=${id}]`)!;
  const click = async (id: string) => {
    box(id).click();
    await settle();
  };
  const choose = async (digest: string) => {
    const select = el.querySelector<HTMLSelectElement>('#digest')!;
    select.value = digest;
    select.dispatchEvent(new Event('change'));
    await settle();
  };
  const save = () => el.querySelector<HTMLButtonElement>('[data-testid=save-email]')!;
  return { el, api, auth, store, toast, box, click, choose, save, settle };
}

describe('EmailPage', () => {
  it('shows what is saved, and saves the whole choice after a change', async () => {
    const { el, box, click, choose, save, api, toast, settle } = await render();

    expect(box('activity').checked).toBe(true);
    expect(el.querySelector<HTMLSelectElement>('#digest')!.value).toBe('off');
    expect(box('includedUsage-50').checked).toBe(false);
    expect(box('includedUsage-80').checked).toBe(true);
    expect(save().disabled).toBe(true);

    await click('activity');
    await choose('weekly');
    await click('includedUsage-50');
    await click('includedUsage-100');
    await click('spendLimit-80');
    await click('spendLimit-100');
    save().click();
    await settle();

    expect(api.updateNotificationPreferences).toHaveBeenCalledWith({
      activity: false,
      digest: 'weekly',
      usageAlerts: { includedUsage: [50, 80], spendLimit: [], thresholds: [50, 80, 100] },
    });
    expect(toast.success).toHaveBeenCalledWith('Saved.');
    expect(save().disabled).toBe(true);
  });

  it('counts a change undone as no change', async () => {
    const { click, save } = await render();

    const unsaved = TestBed.inject(UnsavedChanges);
    await click('spendLimit-80');
    expect(save().disabled).toBe(false);
    expect(unsaved.any()).toBe(true);
    await click('spendLimit-80');
    expect(save().disabled).toBe(true);
    expect(unsaved.any()).toBe(false);
  });

  it('shows a refused save next to the form and keeps the choice', async () => {
    const { el, box, click, save, settle } = await render({
      update: vi.fn(() => failure(400, 'Pick 50, 80 or 100.')),
    });

    await click('includedUsage-50');
    save().click();
    await settle();
    expect(el.querySelector('[role=alert]')!.textContent).toContain('Pick 50, 80 or 100.');
    expect(box('includedUsage-50').checked).toBe(true);
    expect(save().disabled).toBe(false);
  });

  it('offers to try again when the choices cannot be loaded', async () => {
    const load = vi.fn(() => failure(500, 'Something broke.'));
    const { el, settle } = await render({ load });
    expect(el.querySelector('[role=alert]')!.textContent).toContain('Something broke.');
    expect(el.querySelector('form')).toBeNull();

    load.mockImplementation(() => of(saved) as never);
    el.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
    await settle();
    expect(el.querySelector('form')).not.toBeNull();
  });

  it.each(['blocked', 'requested'] as const)(
    'changes only when asked whether invitations come again (%s)',
    async (consent) => {
      const { api, store, click } = await render({ consent });
      expect(api.invitationConsent).not.toHaveBeenCalled();
      await click('invite-consent');
      expect(api.invitationConsent).toHaveBeenCalledExactlyOnceWith(consent === 'blocked');
      expect(store.refresh).toHaveBeenCalledOnce();
    }
  );

  it('says nothing of invitations to somebody who gets them, and comes back here after a fresh sign-in', async () => {
    expect((await render()).el.textContent).not.toContain('Invitation');
    TestBed.resetTestingModule();
    const stale = new HttpErrorResponse({ status: 403, error: { code: 'sign-in-needed' } });
    const { auth, click } = await render({
      consent: 'blocked',
      ask: vi.fn(() => throwError(() => stale)),
    });
    await click('invite-consent');
    expect(auth.login).toHaveBeenCalledWith('/email', { reauthenticate: true });
  });
});
