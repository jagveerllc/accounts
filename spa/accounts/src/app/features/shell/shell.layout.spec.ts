import { HttpErrorResponse } from '@angular/common/http';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, RouterOutlet, type Routes, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { parseCustomization } from '@jagveerllc/platform/config';
import { Workspaces } from '@jagveerllc/platform/shell';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { Observable, of, throwError } from 'rxjs';
import { routes } from '../../app.routes';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { rememberLastWorkspace } from '@/core/navigation/entry';
import { WayBack } from '@/core/navigation/way-back';
import { AccountsApi } from '@/core/services/accounts-api';
import { Me } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe, testPersonal, testWorkspace } from '@/core/services/workspace.testing';
import { FrameWorkspaces } from './frame-workspaces';
import { ShellLayout } from './shell.layout';

@Component({ template: '<p data-testid="page">page</p>' })
class Page {}
@Component({ imports: [RouterOutlet], template: '<router-outlet />' })
class Nested {}

const personal = testPersonal();
const acme = testWorkspace({ id: 'ws_acme', slug: 'acme', name: 'Acme' });
const globex = testWorkspace({ id: 'ws_globex', slug: 'globex', name: 'Globex' });
const POETRY = 'https://poetry.example/library';

async function setUp(
  me: () => Observable<Me> = () => of(testMe([personal, acme, globex])),
  ...config: Parameters<typeof provideTestAppConfig>
) {
  const api = {
    me: vi.fn(me),
    memberApps: vi.fn(() =>
      of({
        instances: [
          {
            id: 'poetry',
            productId: 'ayrport',
            name: 'Poetry',
            appUrl: 'https://poetry.example',
            allowedReturnOrigin: 'https://poetry.example',
          },
          {
            id: 'gallery',
            productId: 'ayrport',
            name: 'Gallery',
            appUrl: 'https://gallery.example',
          },
        ],
      })
    ),
  };
  const auth = new StubAuthProvider().signIn({ sub: testMe().sub });
  // The shell's own routes, with an empty page in place of each of theirs.
  const empty = (list: Routes): Routes =>
    list.map((route) => ({
      ...route,
      ...(route.children
        ? { children: empty(route.children) }
        : route.redirectTo === undefined && { loadComponent: undefined, component: Page }),
      ...(route.path === 'w/:workspace' && { loadComponent: undefined, component: Nested }),
      canDeactivate: [],
    }));
  TestBed.configureTestingModule({
    providers: [
      provideRouter([
        {
          path: '',
          component: ShellLayout,
          children: empty(routes.find((route) => route.path === '')!.children!),
        },
      ]),
      provideTestAppConfig(...config),
      provideTestApi(),
      provideStubAuth(auth),
      { provide: AccountsApi, useValue: api },
      { provide: Workspaces, useExisting: FrameWorkspaces },
    ],
  });
  TestBed.inject(WayBack);
  await TestBed.inject(WorkspaceStore)
    .load()
    .catch(() => undefined);
  const harness = await RouterTestingHarness.create();
  const el = () => harness.routeNativeElement as HTMLElement;
  const settle = async () => {
    harness.detectChanges();
    await harness.fixture.whenStable();
    harness.detectChanges();
  };
  const open = async (url: string) => {
    await harness.navigateByUrl(url);
    await settle();
  };
  const testId = (id: string) => el().querySelector<HTMLElement>(`[data-testid=${id}]`);
  const press = async (id: string) => {
    testId(id)!.click();
    await settle();
  };
  /** The pages of the settings' frame, by group: the labels, and which one is open. */
  const pages = () =>
    [...el().querySelectorAll('[data-testid=settings-nav] > div')].map((group) =>
      [...group.querySelectorAll('a')].map(
        (a) => a.textContent!.trim() + (a.hasAttribute('aria-current') ? ' *' : '')
      )
    );
  return { api, auth, el, open, pages, press, settle, testId };
}

describe('ShellLayout', () => {
  afterEach(() => {
    localStorage.clear();
    sessionStorage.clear();
  });

  it('has the pages of the person and of the workspace beside each of them', async () => {
    const { open, pages, testId } = await setUp();
    const workspace = ['General', 'Overview', 'Members', 'Billing', 'Usage'];
    await open('/account/connections');
    expect(pages()).toEqual([['General', 'Account', 'Email', 'Connected apps *'], workspace]);

    await open('/w/acme/members');
    expect(testId('page')).not.toBeNull();
    expect(testId('current-workspace')?.textContent).toContain('Acme');
    expect(pages()[1]).toEqual(['General', 'Overview', 'Members *', 'Billing', 'Usage']);

    await open('/w/acme/settings/activity');
    expect(pages()[1][0]).toBe('General *');
    await open('/decisions');
    expect(pages().flat().join()).not.toContain('*');
  });

  it('shows the handle in the address when a link has the ID', async () => {
    const { open } = await setUp();
    await open('/w/ws_acme/billing?checkout=success');
    expect(TestBed.inject(Router).url).toBe('/w/acme/billing?checkout=success');
  });

  it('opens another workspace on the page that is open', async () => {
    const { open, press } = await setUp();
    const url = () => TestBed.inject(Router).url;
    for (const page of ['billing', 'settings', 'settings/activity']) {
      await open(`/w/acme/${page}`);
      await press('workspace-switcher');
      await press('switch-globex');
      expect(url()).toBe(`/w/globex/${page}`);
    }
    await open('/account');
    await press('workspace-switcher');
    await press('switch-acme');
    expect(url()).toBe('/w/acme/overview');
  });

  it("shows no workspace for one that isn't the person's", async () => {
    const { open, pages, testId } = await setUp();
    await open('/w/elsewhere/overview');
    expect(pages()).toHaveLength(1);
    expect(testId('current-workspace')).toBeNull();
  });

  it('elsewhere keeps the last-used workspace, else the Personal one, in the bar', async () => {
    const { open, testId } = await setUp();
    await open('/pricing');
    expect(testId('current-workspace')?.textContent).toContain('Ada Lovelace');

    rememberLastWorkspace(testMe().sub, acme.id);
    await open('/w/globex/overview');
    await open('/checkout?product=chaox&tier=team&interval=monthly');
    expect(testId('current-workspace')?.textContent).toContain('Acme');
  });

  it('leads back to the app that sent the person here, on every page', async () => {
    const { open, testId } = await setUp();
    await open('/account');
    expect(testId('back-to-product')).toBeNull();

    await open('/account?product=chaox&return=https://app.chaox.io/w/acme');
    expect(testId('back-to-product')?.textContent?.trim()).toBe('Back to Chaox');
    await open('/w/acme/billing');
    expect(testId('back-to-product')?.getAttribute('href')).toBe('https://app.chaox.io/w/acme');
  });

  it('leads back to an app that only this person sees, until they sign out', async () => {
    const { auth, open, settle, testId } = await setUp();
    await open(`/account?product=poetry&return=${POETRY}`);
    expect(testId('back-to-product')?.getAttribute('href')).toBe(POETRY);

    await open('/account?product=gallery&return=https://gallery.example/private');
    expect(testId('back-to-product')).toBeNull();

    await open(`/account?product=poetry&return=${POETRY}`);
    await auth.logout();
    await settle();
    expect(testId('back-to-product')).toBeNull();
  });

  it('lists the apps that this person can use, until they sign out', async () => {
    const { auth, el, open, press, settle, testId } = await setUp();
    await open('/account');
    await press('apps-menu');
    const items = [...el().querySelectorAll<HTMLAnchorElement>('[role=menu] a')];
    expect(items.map((a) => a.href)).toEqual([
      'https://poetry.example/',
      'https://gallery.example/',
    ]);
    expect(items[0].textContent).toContain('Poetry');
    expect(document.activeElement).toBe(items[0]);
    items[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(el().querySelector('[role=menu]')).toBeNull();
    expect(document.activeElement).toBe(testId('apps-menu'));

    await auth.logout();
    await settle();
    expect(testId('apps-menu')).toBeNull();
  });

  it('closes retired pages and menu items even with a cached operator flag', async () => {
    const { el, open, press } = await setUp(() => of({ ...testMe([personal]), operator: true }), {
      supportOrigin: 'https://support.example',
    });
    await open('/moderation');
    expect(TestBed.inject(Router).url).not.toBe('/moderation');
    await open('/operator');
    expect(TestBed.inject(Router).url).not.toBe('/operator');
    await open('/decisions');
    expect(TestBed.inject(Router).url).toBe('/account');
    await press('user-menu');
    expect(
      el().querySelector('[role=menu] a[href="/operator"], [role=menu] a[href="/moderation"]')
    ).toBeNull();
  });

  it('hides delegated access and keeps the independent moderation link', async () => {
    const { el, open, press } = await setUp(() =>
      of({ ...testMe([personal]), operator: true, accessDelegated: true })
    );
    await open('/account');
    await press('user-menu');
    const paths = [...el().querySelectorAll<HTMLAnchorElement>('[role=menu] a')].map((a) =>
      a.getAttribute('href')
    );
    expect(paths).not.toContain('/operator');
    expect(paths).toContain('/moderation');
  });

  it.each([true, false])(
    'links the operator and marketplace pages only for whom they are (%s)',
    async (shown) => {
      const { el, open, press } = await setUp(
        () => of({ ...testMe([personal]), operator: shown }),
        { marketplace: shown }
      );
      await open('/account');
      await press('user-menu');
      const menu = [...el().querySelectorAll<HTMLAnchorElement>('[role=menu] a')];
      const paths = menu.map((a) => a.getAttribute('href'));
      expect(paths).toContain(`/profiles/${personal.id}`);
      expect(paths).toContain('/teams/new');
      expect(paths).toContain('/settings');
      for (const path of ['/operator', '/moderation', '/marketplace'])
        expect(paths.includes(path)).toBe(shown);
      expect(menu.every((a) => a.querySelector('path')?.getAttribute('d'))).toBe(true);
    }
  );

  it("says when the account can't be loaded, and loads it again on Try again", async () => {
    const failure = new HttpErrorResponse({
      status: 503,
      error: { code: 'account-not-ready', detail: 'Your account is being set up.' },
    });
    const { el, api, open, settle, testId } = await setUp(() => throwError(() => failure));
    await open('/w/acme/overview');

    const alert = el().querySelector<HTMLElement>('app-load-error')!;
    expect(alert.textContent).toContain('We couldn’t load your account');
    expect(alert.textContent).toContain('Your account is being set up.');
    expect(testId('page')).toBeNull();

    api.me.mockReturnValue(of(testMe([personal, acme])));
    alert.querySelector('button')!.click();
    await settle();
    expect(el().querySelector('app-load-error')).toBeNull();
    expect(testId('page')).not.toBeNull();
  });
});
