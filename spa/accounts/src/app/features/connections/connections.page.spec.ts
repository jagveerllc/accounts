import { guides } from './permissions.testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AppConnection } from '@/core/services/api.types';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe, testWorkspace } from '@/core/services/workspace.testing';
import { ConnectionsPage } from './connections.page';

const connection: AppConnection = {
  id: 'con_first',
  clientName: 'ChatGPT',
  product: 'caxadia',
  workspaceId: 'a',
  workspaceName: 'Research',
  scopes: ['caxadia.read', 'caxadia.post', 'offline_access'],
  createdAt: '2026-11-04T03:00:00Z',
  expiresAt: '2026-12-04T03:00:00Z',
};
const endpoint = '/api/oauth/connections';

function setup(enabled = true) {
  const auth = new StubAuthProvider().signIn({ sub: 'first' });
  const toast = { success: vi.fn(), error: vi.fn() };
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideTestApi(),
      provideTestAppConfig({ connectors: enabled }),
      provideStubAuth(auth),
      { provide: ToastService, useValue: toast },
      {
        provide: WorkspaceStore,
        useValue: {
          me: () => ({
            ...testMe(
              ['east', 'west'].map((slug) =>
                testWorkspace({ id: 'ws_' + slug, name: 'Research', slug })
              )
            ),
            sub: 'first',
          }),
        },
      },
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(ConnectionsPage);
  const el: HTMLElement = fixture.nativeElement;
  fixture.detectChanges();
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  const load = async (connections: AppConnection[]) => {
    http
      .expectOne({ method: 'GET', url: endpoint })
      .flush({
        enabled,
        connections: connections.map((c) => ({
          ...c,
          scopeGuide: guides[(c.productId ?? c.product) as keyof typeof guides],
        })),
      });
    await settle();
  };
  const click = (selector: string) => {
    el.querySelector<HTMLButtonElement>(selector)!.click();
    fixture.detectChanges();
  };
  return { http, settle, el, load, click, auth, toast };
}

describe('ConnectionsPage', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('allows direct revocation even if new connections are disabled', async () => {
    const { load, el } = setup(false);
    await load([connection]);
    expect(el.textContent).toContain('unavailable');
    expect(el.querySelector('li button')?.textContent).toContain('Disconnect');
  });

  it('names all product permissions on desktop grants', async () => {
    const { load, el } = setup();
    const grant = { ...connection, clientName: 'Desktop client' };
    await load([
      { ...grant, id: 'con_a', product: 'arxtic', scopes: ['arxtic.read', 'arxtic.apply'] },
      { ...grant, id: 'con_b', product: 'biostox', scopes: ['biostox.read', 'biostox.follow'] },
      { ...grant, id: 'con_s', product: 'ayrport', scopes: ['ayrport.read', 'ayrport.publish'] },
    ]);
    expect(el.textContent).toContain('Desktop client · Arxtic');
    expect(el.textContent).toContain('edit directly');
    expect(el.textContent).toContain('Manage your follows');
    expect(el.textContent).toContain('Publish and unpublish titles');
    expect(el.querySelectorAll('li button')).toHaveLength(3);
  });

  it('marks permissions the current role or plan no longer allows as paused', async () => {
    const { load, el } = setup();
    await load([{ ...connection, pausedScopes: ['caxadia.post'] }]);
    const items = [...el.querySelectorAll('li li')];
    expect(items.find((li) => li.textContent!.includes('Publish posts'))?.textContent).toContain(
      'Paused'
    );
    expect(items.filter((li) => li.textContent!.includes('Paused'))).toHaveLength(1);
    expect(el.querySelector('[data-testid=paused-note]')).not.toBeNull();
  });

  it('requires confirmation and disconnects only the selected grant', async () => {
    const { http, settle, el, load, click, toast } = setup();
    await load([connection, { ...connection, id: 'con_second', workspaceName: 'Personal' }]);
    expect(el.textContent).toContain('Publish posts and replies directly');
    expect(el.textContent).toContain('Access while you’re away');
    click('li button');
    expect(el.querySelector('[role="alertdialog"]')?.textContent).toContain('Research');
    click('[role="alertdialog"] button');
    http.expectNone((req) => req.method === 'DELETE');
    click('li button');
    click('[data-testid=confirm]');
    expect(el.querySelector<HTMLButtonElement>('[data-testid=confirm]')!.disabled).toBe(true);
    http.expectOne({ method: 'DELETE', url: endpoint + '/con_first' }).flush(null);
    await settle();
    expect(el.textContent).not.toContain('Research');
    expect(el.textContent).toContain('Personal');
    expect(toast.success).toHaveBeenCalledOnce();
  });

  it('identifies same-name teams through revocation and keeps a grant identifiable after leaving', async () => {
    const { load, el, click, http } = setup();
    await load(
      ['east', 'west', 'former'].map((key) => ({
        ...connection,
        id: 'con_' + key,
        workspaceId: 'ws_' + key,
      }))
    );
    expect(el.textContent).toContain('Research (east)');
    expect(el.textContent).toContain('Research (ws_former)');
    click('button[aria-label$="Research (west)"]');
    const message = el.querySelector('[role=alertdialog]')!.textContent;
    expect(message).toContain('Research (west)');
    expect(message).not.toContain('Research (east)');
    click('[data-testid=confirm]');
    http.expectOne({ method: 'DELETE', url: endpoint + '/con_west' }).flush(null);
  });

  it('retains grants on failure and clears the list when signed in as someone else', async () => {
    const { http, settle, el, load, click, auth } = setup();
    // A 5xx would be read again first.
    http.expectOne(endpoint).flush({}, { status: 429, statusText: 'Too Many Requests' });
    await settle();
    click('[role=alert] button');
    await load([connection]);
    click('li button');
    click('[data-testid=confirm]');
    http.expectOne(endpoint + '/con_first').flush({}, { status: 500, statusText: 'Unavailable' });
    await settle();
    expect(el.querySelector('[role=alertdialog] [role=alert]')).not.toBeNull();
    click('[role=alertdialog] button');
    expect(el.textContent).toContain('Research');
    auth.signIn({ sub: 'second' });
    await settle();
    expect(el.textContent).not.toContain('Research');
    await load([]);
    expect(el.textContent).toContain('No connected apps');
  });
});
