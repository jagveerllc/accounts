import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { EmailDomain, Workspace, WorkspaceRole } from '@/core/services/api.types';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { domainOf, EmailDomainsSection } from './email-domains.section';

const team = (role: WorkspaceRole): Workspace => ({
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role,
  memberCount: 2,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: true,
    canManageMembers: true,
    canDelete: role === 'owner',
    canTransferOwnership: role === 'owner',
    canLeave: true,
    canManageEmailDomains: role === 'owner',
  },
});

const acme: EmailDomain = { domain: 'acme.com', addedBy: 'Ada', createdAt: '2026-12-01T10:00:00Z' };

async function render(role: WorkspaceRole, api: Record<string, unknown>) {
  const toast = { success: vi.fn(), info: vi.fn(), error: vi.fn() };
  TestBed.configureTestingModule({
    imports: [EmailDomainsSection],
    providers: [
      { provide: AccountsApi, useValue: api },
      { provide: ToastService, useValue: toast },
      {
        provide: WorkspaceStore,
        useValue: { me: () => ({ email: 'Ada@Acme.com', emailVerified: true }) },
      },
    ],
  });
  const fixture = TestBed.createComponent(EmailDomainsSection);
  fixture.componentRef.setInput('workspace', team(role));
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  return { fixture, el: fixture.nativeElement as HTMLElement, settle, toast };
}

describe('EmailDomainsSection', () => {
  it('lets Owners add their own domain and remove one', async () => {
    const api = {
      emailDomains: vi
        .fn()
        .mockReturnValueOnce(of([]))
        .mockReturnValueOnce(of([acme]))
        .mockReturnValue(of([])),
      addEmailDomain: vi.fn(() => of(acme)),
      removeEmailDomain: vi.fn(() => of(undefined)),
    };
    const { fixture, el, settle, toast } = await render('owner', api);
    expect(el.textContent).toContain('No email domains.');
    expect(el.querySelector('[data-testid=domain-hint]')?.textContent).toContain(
      'You can add acme.com'
    );

    fixture.componentInstance.domain = ' acme.com ';
    await fixture.componentInstance.add();
    await settle();
    expect(api.addEmailDomain).toHaveBeenCalledWith('ws_1', 'acme.com');
    expect(toast.success).toHaveBeenCalledWith('People on acme.com can now join.');
    expect(el.querySelector('[data-testid=email-domains]')?.textContent).toContain('acme.com');

    fixture.componentInstance.removal.ask(acme);
    await fixture.componentInstance.remove();
    await settle();
    expect(api.removeEmailDomain).toHaveBeenCalledWith('ws_1', 'acme.com');
  });

  it('shows why a domain was refused', async () => {
    const api = {
      emailDomains: vi.fn(() => of([])),
      addEmailDomain: vi.fn(() =>
        throwError(
          () =>
            new HttpErrorResponse({
              status: 400,
              error: {
                code: 'public-email-domain',
                detail: "gmail.com is a public email provider's domain.",
              },
            })
        )
      ),
    };
    const { fixture, el, settle } = await render('owner', api);
    fixture.componentInstance.domain = 'gmail.com';
    await fixture.componentInstance.add();
    await settle();
    expect(el.querySelector('[role=alert]')?.textContent).toContain('public email provider');
    const input = el.querySelector('#email-domain')!;
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(input.getAttribute('aria-describedby')).toContain('domain-error');
    expect(el.querySelector('#domain-error')?.textContent).toContain('public email provider');
  });

  it('says so when the list can’t be loaded, and tries again', async () => {
    const api = {
      emailDomains: vi
        .fn()
        .mockReturnValueOnce(throwError(() => new Error('offline')))
        .mockReturnValue(of([acme])),
    };
    const { el, settle } = await render('owner', api);
    expect(el.textContent).not.toContain('No email domains.');
    el.querySelector<HTMLButtonElement>('app-load-error button')!.click();
    await settle();
    expect(el.querySelector('[data-testid=email-domains]')?.textContent).toContain('acme.com');
  });

  it('shows Admins the list without the form', async () => {
    const api = { emailDomains: vi.fn(() => of([acme])) };
    const { el } = await render('admin', api);
    expect(el.textContent).toContain('acme.com');
    expect(el.querySelector('#email-domain')).toBeNull();
    expect(el.querySelector('[aria-label="Remove acme.com"]')).toBeNull();
    expect(el.textContent).toContain('Only Owners can change the email domains.');
  });
});

describe('domainOf', () => {
  it('takes the lower-cased part after the last @', () => {
    expect(domainOf('Ada@Acme.COM')).toBe('acme.com');
    expect(domainOf('"a@b"@example.org')).toBe('example.org');
    expect(domainOf('nobody')).toBe('');
    expect(domainOf(null)).toBe('');
  });
});
