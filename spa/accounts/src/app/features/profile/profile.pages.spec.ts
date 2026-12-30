import { HttpTestingController } from '@angular/common/http/testing';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { UnsavedChanges, unsavedChangesGuard } from '@jagveerllc/platform/ui';
import { provideTestAppConfig, testProduct } from '@/core/config/app-config.testing';
import { WayBack } from '@/core/navigation/way-back';
import { testProfile } from '@/core/services/profiles.testing';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe, testPersonal, testWorkspace } from '@/core/services/workspace.testing';
import { workspaceAddress } from '@/features/workspace/workspace.guard';
import { WorkspaceLayout } from '@/features/workspace/workspace.layout';
import { handleGuard } from './handle.guard';
import { PictureEditor } from './picture-editor';
import { profileAddress, teamProfile } from './profile.guards';
import { ProfilePage } from './profile.page';
import { WelcomePage } from './welcome.page';

@Component({ template: 'elsewhere' })
class Elsewhere {}

const team = testWorkspace({ id: 'ws_team', slug: 'acme', name: 'Acme' });

/** Longer than the field waits before it checks a handle. */
const PAUSE = 320;

/** Opens a page of the account center as someone with this handle. */
async function open(address: string, handle: string | null = 'ada') {
  const square = vi.fn(() => Promise.resolve('AAAA'));
  TestBed.configureTestingModule({
    providers: [
      provideTestApi(),
      provideStubAuth(new StubAuthProvider().signIn()),
      // The app is at the test page's own address: going there only changes the fragment.
      provideTestAppConfig({
        products: [testProduct('chaox', 'Chaox', { appUrl: location.origin })],
        returnUrlOrigins: [location.origin],
      }),
      provideRouter(
        [
          {
            path: '',
            canActivateChild: [handleGuard],
            children: [
              { path: 'welcome', component: WelcomePage, data: { withoutHandle: true } },
              { path: 'account', component: Elsewhere, data: { withoutHandle: true } },
              { path: 'profile', component: ProfilePage },
              { path: 'profiles/:id', component: ProfilePage, canActivate: [profileAddress] },
              {
                path: 'w/:workspace',
                component: WorkspaceLayout,
                canActivate: [workspaceAddress],
                children: [
                  {
                    path: 'settings/profile',
                    component: ProfilePage,
                    canActivate: [teamProfile],
                    canDeactivate: [unsavedChangesGuard],
                  },
                ],
              },
              { path: '**', component: Elsewhere },
            ],
          },
        ],
        withComponentInputBinding()
      ),
      { provide: PictureEditor, useValue: { square } },
    ],
  });
  TestBed.inject(WayBack);
  const http = TestBed.inject(HttpTestingController);
  const harness = await RouterTestingHarness.create();
  // Not whenStable(): it waits for requests that the test answers later.
  const settle = async (ms = 0) => {
    harness.detectChanges();
    await new Promise((resolve) => setTimeout(resolve, ms));
    harness.detectChanges();
  };
  const me = (chosen: string | null) =>
    http
      .match('/api/me')
      .forEach((r) => r.flush({ ...testMe([testPersonal(), team]), handle: chosen }));
  // The shell loads the account before it shows a page.
  void TestBed.inject(WorkspaceStore).load();
  const opening = harness.navigateByUrl(address);
  await settle();
  me(handle);
  await opening;
  await settle();
  const el = harness.fixture.nativeElement as HTMLElement;
  const button = (text: string) =>
    [...el.querySelectorAll('button')].find((b) => b.textContent!.trim().startsWith(text))!;
  return {
    http,
    settle,
    square,
    me,
    el,
    button,
    url: () => TestBed.inject(Router).url,
    click: async (text: string) => {
      button(text).click();
      await settle();
    },
    type: async (selector: string, value: string, ms = 0) => {
      const field = el.querySelector<HTMLInputElement>(selector)!;
      field.value = value;
      field.dispatchEvent(new Event('input'));
      await settle(ms);
    },
  };
}

afterEach(() => {
  TestBed.inject(HttpTestingController).verify();
  sessionStorage.clear();
});

describe('choosing a handle', () => {
  it('comes before every page of the account center, which opens afterwards', async () => {
    const { http, settle, me, el, type, click, url } = await open(
      '/w/acme/billing?add=chaox',
      null
    );
    expect(url()).toBe('/welcome?next=%2Fw%2Facme%2Fbilling%3Fadd%3Dchaox');

    await type('#handle', '@Ada', PAUSE);
    http
      .expectOne('/api/handles/ada?profileId=ws_personal')
      .flush({ available: true, reason: null });
    await settle();
    expect(el.querySelector('#handle-verdict')!.textContent).toContain('@ada is free.');

    await click('Continue');
    const save = http.expectOne('/api/profiles/ws_personal/handle');
    expect([save.request.method, save.request.body]).toEqual(['PUT', { handle: 'ada' }]);
    save.flush(testProfile());
    await settle();
    me('ada');
    await settle();
    expect(url()).toBe('/w/acme/billing?add=chaox');
  });

  it('checks once the typing pauses, and says why a handle can’t be had', async () => {
    const { http, settle, el, type, click } = await open('/welcome', null);
    await type('#handle', 'a');
    await type('#handle', 'admin', PAUSE);
    http
      .expectOne('/api/handles/admin?profileId=ws_personal')
      .flush({ available: false, reason: '"admin" is reserved.' });
    await settle();
    expect(el.querySelector('#handle-verdict')!.textContent).toContain('"admin" is reserved.');
    expect(el.querySelector('#handle')!.getAttribute('aria-invalid')).toBe('true');

    // The check doesn't answer, and someone else was faster.
    await type('#handle', 'grace', PAUSE);
    http
      .expectOne('/api/handles/grace?profileId=ws_personal')
      .flush(null, { status: 429, statusText: 'Too Many Requests' });
    await click('Continue');
    http
      .expectOne('/api/profiles/ws_personal/handle')
      .flush({ detail: '"grace" is taken.' }, { status: 409, statusText: 'Conflict' });
    await settle();
    expect(el.querySelector('#handle-verdict')!.textContent).toContain('"grace" is taken.');
    await type('#handle', '');
    expect(el.querySelector('#handle-verdict')!.textContent).not.toContain('taken');
  });

  it('goes back to the app that asked, but nowhere else', async () => {
    const back = `${location.origin}${location.pathname}#back`;
    const { http, settle, type, click } = await open(
      `/welcome?product=chaox&return=${encodeURIComponent(back)}`,
      null
    );
    await type('#handle', 'ada');
    await click('Continue');
    http.expectOne('/api/profiles/ws_personal/handle').flush(testProfile());
    await settle();
    expect(location.hash).toBe('#back');
    history.replaceState(null, '', location.pathname);

    TestBed.resetTestingModule();
    const other = await open('/welcome?product=chaox&return=https%3A%2F%2Fevil.example%2F', null);
    await other.type('#handle', 'ada');
    await other.click('Continue');
    other.http.expectOne('/api/profiles/ws_personal/handle').flush(testProfile());
    await other.settle();
    other.me('ada');
    await other.settle();
    expect(other.url()).toBe('/');
  });

  it('isn’t asked of who has one, or to delete the account', async () => {
    const first = await open(
      '/welcome?product=chaox&return=' + encodeURIComponent(location.origin)
    );
    expect(first.el.querySelector('h1')!.textContent).toBe("You're @ada");
    expect(first.el.querySelector('[data-testid=return-to-product]')).not.toBeNull();
    TestBed.resetTestingModule();
    expect((await open('/account?delete=1', null)).url()).toBe('/account?delete=1');
  });
});

describe('ProfilePage', () => {
  /** With the first list, which loads beside the profile. */
  async function openProfile(profile = testProfile()) {
    const page = await open(`/profiles/${profile.id}`);
    page.http.match('/api/workspaces/acme').forEach((r) => r.flush(team));
    await page.settle();
    page.http.expectOne(`/api/profiles/${profile.id}`).flush(profile);
    await page.settle();
    page.http.expectOne(`/api/profiles/${profile.id}/followers`).flush({
      items: [
        {
          id: 'ws_g',
          kind: 'person',
          handle: 'grace',
          name: 'Grace',
          since: '2026-12-01T12:00:00Z',
        },
      ],
      nextCursor: 'c1',
    });
    await page.settle();
    return page;
  }

  it('saves the words and links, and keeps what is typed when the picture is saved', async () => {
    const { http, settle, square, el, type, click, button } = await openProfile();
    expect(el.querySelector('h1')!.textContent).toBe('Your profile');
    expect(button('Save').disabled).toBe(true);
    await type('#profile-name', ' Ada Lovelace ');
    await type('#profile-links', 'https://one.example\n\n  https://two.example ');

    const file = el.querySelector<HTMLInputElement>('input[type=file]')!;
    const picture = new File(['x'], 'me.png', { type: 'image/png' });
    Object.defineProperty(file, 'files', { value: [picture] });
    file.dispatchEvent(new Event('change'));
    await settle();
    expect(square).toHaveBeenCalledWith(picture);
    const put = http.expectOne('/api/profiles/ws_personal/picture');
    expect([put.request.method, put.request.body]).toEqual(['PUT', { data: 'AAAA' }]);
    put.flush(testProfile({ picture: 'AAAA' }));
    await settle();
    expect(el.querySelector('img')!.getAttribute('src')).toBe('data:image/jpeg;base64,AAAA');

    await click('Save');
    const save = http.expectOne('/api/profiles/ws_personal');
    expect(save.request.body).toEqual({
      name: 'Ada Lovelace',
      bio: 'Numbers',
      links: ['https://one.example', 'https://two.example'],
    });
    save.flush(
      testProfile({
        name: 'Ada Lovelace',
        links: ['https://one.example', 'https://two.example'],
        picture: 'AAAA',
      })
    );
    await settle();
    expect(button('Save').disabled).toBe(true);
    expect(el.querySelector<HTMLInputElement>('#profile-name')!.value).toBe('Ada Lovelace');

    await click('Remove picture');
    const remove = http.expectOne('/api/profiles/ws_personal/picture');
    expect(remove.request.method).toBe('DELETE');
    remove.flush(testProfile());
    await settle();
    expect(el.querySelector('img')).toBeNull();
  });

  it('has something unsaved while a word or the handle differs from what is stored', async () => {
    const { type } = await openProfile();
    const unsaved = TestBed.inject(UnsavedChanges);
    expect(unsaved.any()).toBe(false);
    await type('#profile-bio', 'Half a sentence');
    expect(unsaved.any()).toBe(true);
    await type('#profile-bio', 'Numbers');
    expect(unsaved.any()).toBe(false);
    await type('#handle', 'countess');
    expect(unsaved.any()).toBe(true);
  });

  it('says when a file isn’t a picture', async () => {
    const { settle, square, el } = await openProfile();
    square.mockRejectedValueOnce(new Error('InvalidStateError'));
    const file = el.querySelector<HTMLInputElement>('input[type=file]')!;
    Object.defineProperty(file, 'files', { value: [new File(['x'], 'notes.txt')] });
    file.dispatchEvent(new Event('change'));
    await settle();
    expect(el.querySelector('[role=alert]')!.textContent).toContain('can’t read this picture');
  });

  it('changes the handle, the workspace’s address with it, and then says until when it stays', async () => {
    const { http, settle, me, el, type, click, button } = await openProfile();
    expect(button('Change handle').disabled).toBe(true);
    await type('#handle', 'ada-l');
    await click('Change handle');
    http
      .expectOne('/api/profiles/ws_personal/handle')
      .flush(testProfile({ handle: 'ada-l', handleFixedUntil: '2027-01-21T12:00:00Z' }));
    await settle();
    me('ada-l');
    await settle(PAUSE);
    http.expectNone((r) => r.url.startsWith('/api/handles/'));
    expect(el.querySelector('#handle-hint')!.textContent).toContain('again on Jan 21, 2027');
    expect(el.querySelector<HTMLInputElement>('#handle')!.disabled).toBe(true);
    expect(button('Change handle')).toBeUndefined();
  });

  it('has a Team’s profile in its settings, without a field for the name, and says when a moderator hid it', async () => {
    const { http, el, settle, click, type, url } = await openProfile(
      testProfile({ id: team.id, kind: 'team', name: 'Acme', handle: 'acme', hidden: true })
    );
    expect(url()).toBe('/w/acme/settings/profile');
    expect(el.querySelectorAll('h1')).toHaveLength(1);
    expect(el.querySelector('#profile-name')).toBeNull();
    expect(el.querySelector('a[href="/w/acme/settings"]')).not.toBeNull();
    expect(el.querySelector('.notice-warning')!.textContent).toContain('A moderator hid');
    await type('#profile-bio', 'We build');
    await click('Save');
    const save = http.expectOne('/api/profiles/ws_team');
    expect(save.request.body.name).toBeNull();
    save.flush({ detail: 'No.' }, { status: 400, statusText: 'Bad Request' });
    await settle();
    expect(el.querySelector('[role=alert]')!.textContent).toBe('No.');
  });

  it('goes to a Team’s new address once nothing typed would be lost', async () => {
    const acme = { id: team.id, kind: 'team' as const, name: 'Acme', handle: 'acme' };
    const { http, el, settle, click, type, url } = await openProfile(testProfile(acme));
    await type('#profile-bio', 'We build');
    await type('#handle', 'acme-labs');
    await click('Change handle');
    http
      .expectOne('/api/profiles/ws_team/handle')
      .flush(testProfile({ ...acme, handle: 'acme-labs' }));
    await settle();
    const moved = { ...team, slug: 'acme-labs' };
    http.expectOne('/api/me').flush({ ...testMe([testPersonal(), moved]) });
    await settle();
    expect(url()).toBe('/w/acme/settings/profile');
    expect(el.querySelector<HTMLTextAreaElement>('#profile-bio')!.value).toBe('We build');

    await click('Save');
    http
      .expectOne('/api/profiles/ws_team')
      .flush(testProfile({ ...acme, handle: 'acme-labs', bio: 'We build' }));
    await settle();
    expect(url()).toBe('/w/acme-labs/settings/profile');
    expect(TestBed.inject(UnsavedChanges).any()).toBe(false);
    http.match(() => true);
  });

  it('names the agent whose profile it is', async () => {
    const { el, url } = await openProfile(
      testProfile({ id: 'ws_agent', kind: 'agent', name: 'Scout', handle: 'scout' })
    );
    expect(url()).toBe('/profiles/ws_agent');
    expect(el.querySelector('h1')!.textContent).toBe('Profile of Scout');
  });

  it('is one page for a person, whichever address leads there', async () => {
    const { http, url } = await open('/w/ada/settings/profile');
    expect(url()).toBe('/profile');
    http.expectOne(`/api/profiles/${testPersonal().id}`);
  });

  it('lists followers a page at a time, and ends a follow in every app', async () => {
    const { http, settle, el, click } = await openProfile();
    const names = () =>
      [...el.querySelectorAll('[data-testid=linked-profiles] p.font-medium')].map((p) =>
        p.textContent!.replace(/\s+/g, ' ').trim()
      );
    expect(names()).toEqual(['Grace']);
    await click('Load more');
    http.expectOne('/api/profiles/ws_personal/followers?cursor=c1').flush({
      items: [
        { id: 'ws_t', kind: 'team', handle: 'acme', name: null, since: '2026-11-01T12:00:00Z' },
      ],
      nextCursor: null,
    });
    await settle();
    expect(names()).toEqual(['Grace', '@acme Team']);

    await click('Following (1)');
    http.expectOne('/api/profiles/ws_personal/following').flush({
      items: [
        {
          id: 'ws_g',
          kind: 'person',
          handle: 'grace',
          name: 'Grace',
          since: '2026-12-01T12:00:00Z',
        },
      ],
      nextCursor: null,
    });
    await settle();
    await click('Unfollow');
    const end = http.expectOne('/api/profiles/ws_personal/following/ws_g');
    expect(end.request.method).toBe('DELETE');
    end.flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    expect(el.textContent).toContain('Follows nobody yet.');
    expect(el.textContent).toContain('Following (0)');
  });

  it('offers to try again when the profile can’t be loaded', async () => {
    const { http, settle, el } = await open('/profiles/ws_other');
    http
      .expectOne('/api/profiles/ws_other')
      .flush({ detail: 'No such profile.' }, { status: 404, statusText: 'Not Found' });
    await settle();
    expect(el.textContent).toContain('No such profile.');
    expect(el.querySelector('form')).toBeNull();
  });
});
