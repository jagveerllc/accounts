import { HttpTestingController } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { StubAuthProvider, provideStubAuth, provideTestApi } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { guides } from './permissions.testing';
import { ConnectionRequest } from '@/core/services/api.types';
import { ConsentPage, isCallback } from './consent.page';

function request(product: keyof typeof guides = 'chaox'): ConnectionRequest {
  const scopes = {
    chaox: ['chaox.read', 'chaox.source', 'chaox.write', 'chaox.run', 'offline_access'],
    caxadia: ['caxadia.read', 'caxadia.post', 'caxadia.drafts', 'offline_access'],
    arxtic: [
      'arxtic.read',
      'arxtic.comment',
      'arxtic.suggest',
      'arxtic.apply',
      'arxtic.manage',
      'offline_access',
    ],
    biostox: ['biostox.read', 'biostox.follow', 'biostox.views', 'offline_access'],
    xygnal: ['xygnal.read', 'xygnal.triage', 'xygnal.drafts', 'xygnal.outcomes', 'offline_access'],
    ayrport: ['ayrport.read', 'ayrport.write', 'ayrport.project', 'ayrport.publish'],
  }[product];
  return {
    clientName: 'Claude',
    redirectHost: 'claude.ai',
    redirectUri: 'https://claude.ai/api/mcp/auth_callback',
    product,
    scopeGuide: guides[product],
    resource: 'https://app.example.com/mcp',
    scopes,
    workspaces: [
      {
        id: 'a',
        name: 'Research',
        slug: 'research',
        kind: 'team',
        role: 'admin',
        allowedScopes: scopes,
      },
      {
        id: 'b',
        name: 'Shared',
        slug: 'shared',
        kind: 'team',
        role: 'viewer',
        allowedScopes: [scopes[0]],
      },
    ],
  };
}

const open = '/api/oauth/requests/open';
const decide = '/api/oauth/requests/decide';

function setup(
  hash: string | null = 'request=Ticket_1&redirect_uri=https://wrong.example',
  enabled = true
) {
  const fragment = new BehaviorSubject(hash);
  const auth = new StubAuthProvider().signIn({ sub: 'one' });
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideTestApi(),
      provideTestAppConfig({ connectors: enabled, products: [] }),
      provideStubAuth(auth),
      { provide: ActivatedRoute, useValue: { fragment } },
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(ConsentPage);
  const el: HTMLElement = fixture.nativeElement;
  fixture.detectChanges();
  const load = (preview: ConnectionRequest) => {
    const sent = http.expectOne({ method: 'POST', url: open });
    expect(sent.request.body).toEqual({ request: 'Ticket_1' });
    sent.flush(preview);
    fixture.detectChanges();
  };
  const select = (id: string) => {
    const picker = el.querySelector('select')!;
    picker.value = id;
    picker.dispatchEvent(new Event('change'));
    fixture.detectChanges();
  };
  const check = (scope: string) => {
    el.querySelector<HTMLInputElement>('input[value="' + scope + '"]')!.click();
    fixture.detectChanges();
  };
  const checked = () =>
    [...el.querySelectorAll<HTMLInputElement>('input:checked')].map((box) => box.value);
  return { http, fixture, el, fragment, auth, load, select, check, checked };
}

describe('ConsentPage', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('explains a registered product from its reviewed server profile', () => {
    const { load, el, select } = setup();
    const base = request();
    const scopes = ['atelier.read', 'atelier.hang'];
    load({
      ...base,
      product: 'hall',
      productId: 'atelier',
      scopes,
      scopeGuide: [
        { scope: 'atelier.read', label: 'Read frames' },
        { scope: 'atelier.hang', label: 'Hang artwork' },
      ],
      workspaces: [{ ...base.workspaces[0], allowedScopes: scopes }],
    });
    select('a');
    expect(el.textContent).toContain('Atelier (hall)');
    expect(el.textContent).toContain('Read frames');
    expect(el.textContent).toContain('Hang artwork');
  });

  it('refuses a permission the provider cannot explain', () => {
    const { load, el } = setup();
    load({ ...request(), scopeGuide: [] });
    expect(el.textContent).toContain('invalid or expired');
  });

  it('displays the instance while explaining only the canonical product scopes', () => {
    const { load, el, select } = setup();
    load({ ...request('ayrport'), product: 'poetry', productId: 'ayrport' });
    select('a');
    expect(el.querySelector('h1')?.textContent).toContain('Ayrport (poetry)');
    expect(el.textContent).toContain('Read the catalog and workspace details');
  });

  it('rejects scopes for a different product in an instance grant', () => {
    const { load, el } = setup();
    load({ ...request('chaox'), product: 'poetry', productId: 'ayrport' });
    expect(el.textContent).toContain('invalid or expired');
  });

  it('does not load requests from ambiguous or invalid tickets', () => {
    const { el, http, fragment, fixture } = setup('request=one&request=two');
    expect(el.textContent).toContain('invalid or expired');
    for (const hash of ['request=..', 'request=', 'one', '', null]) {
      fragment.next(hash);
      fixture.detectChanges();
      expect(el.textContent).toContain('invalid or expired');
    }
    expect(el.querySelector('select')).toBeNull();
    http.expectNone(() => true);
  });

  it('keeps Xygnal drafts separate from approval and hides writes from viewers', () => {
    const { el, load, select } = setup();
    load(request('xygnal'));
    select('a');
    expect(el.textContent).toContain('Contact details stay private');
    expect(el.textContent).toContain('approve each send');
    expect(el.querySelector<HTMLInputElement>('input[value="xygnal.drafts"]')!.checked).toBe(false);
    select('b');
    expect(el.querySelector('input[value="xygnal.drafts"]')).toBeNull();
  });

  it('hides consent on unconfigured servers', () => {
    const { el } = setup(undefined, false);
    expect(el.textContent).toContain('unavailable on this server');
  });

  it('warns about unverified desktop clients, preselects nothing and keeps publishing separate from uploads', async () => {
    const { fixture, load, select, check, checked, el, http } = setup();
    const redirectUri = 'http://127.0.0.1:51789/callback';
    const app = request('ayrport');
    const scopes = [...app.scopes, 'offline_access'];
    app.workspaces[0].allowedScopes = scopes;
    load({
      ...app,
      scopes,
      clientName: 'Desktop client',
      redirectHost: '127.0.0.1',
      redirectUri,
    });
    select('a');
    expect(el.querySelector('[role="alert"]')?.textContent).toContain(redirectUri);
    expect(el.textContent).toContain('Publish and unpublish titles');
    expect(checked()).toEqual([]);
    expect(el.textContent).toContain('Access lasts 10 minutes.');
    check('ayrport.write');
    const decision = fixture.componentInstance.decide(true);
    const post = http.expectOne(decide);
    expect(post.request.body.scopes).toEqual(['ayrport.read', 'ayrport.write']);
    post.flush({ redirectUrl: 'http://127.0.0.1:51790/callback?code=wrongport' });
    await decision;
    expect(fixture.componentInstance.error()).toContain('Couldn’t verify');
  });

  it('separates suggestions from direct edits and live sections', async () => {
    const { fixture, load, select, check, checked, el, http } = setup();
    load(request('arxtic'));
    select('a');
    expect(el.textContent).toContain("workspace's included AI usage");
    expect(checked()).toEqual(['offline_access']);
    check('arxtic.suggest');
    const decision = fixture.componentInstance.decide(true);
    const post = http.expectOne(decide);
    expect(post.request.body.scopes).toEqual(['arxtic.read', 'arxtic.suggest', 'offline_access']);
    post.flush({}, { status: 400, statusText: 'Bad request' });
    await decision;
  });

  it('explains sharing in Team workspaces and filters out workspaces without agents', () => {
    const { load, select, el } = setup();
    const data = request('biostox');
    data.workspaces.push({ ...data.workspaces[0], id: 'c', kind: 'personal' });
    data.workspaces[1].allowedScopes = [];
    load(data);
    expect(el.querySelector('option[value="b"]')).toBeNull();
    select('a');
    expect(el.textContent).toContain('share saved views with Research');
    select('c');
    expect(el.textContent).toContain('Saved views stay private');
    expect(el.textContent).not.toContain('share saved views');
  });

  it('requires a workspace, resets choices on switch and grants only lasting read by default', async () => {
    const { fixture, http, load, select, check, checked, el } = setup();
    load(request());
    const submit = el.querySelector<HTMLButtonElement>('button.btn-primary')!;
    expect(submit.disabled).toBe(true);
    select('a');
    expect(checked()).toEqual(['offline_access']);
    expect(el.textContent).toContain('approve each proposal in Chaox');
    expect(el.textContent).toContain('Access lasts up to 30 days.');
    check('chaox.run');
    check('offline_access');
    expect(el.textContent).toContain('Access lasts 10 minutes.');
    select('b');
    expect(el.querySelectorAll('input')).toHaveLength(0);
    expect(el.textContent).toContain('Access lasts 10 minutes.');
    expect(el.textContent).toContain('Viewer');
    select('a');
    expect(checked()).toEqual(['offline_access']);
    submit.click();
    submit.click();
    const post = http.expectOne({ url: decide, method: 'POST' });
    expect(post.request.body).toEqual({
      request: 'Ticket_1',
      approve: true,
      workspaceId: 'a',
      scopes: ['chaox.read', 'offline_access'],
    });
    post.flush({ redirectUrl: 'https://wrong.example/api/mcp/auth_callback?code=sensitive' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(el.textContent).toContain('Couldn’t verify');
    expect(el.textContent).not.toContain('sensitive');
  });

  it('keeps private authoring separate from reading code and only shows requested permissions', async () => {
    const { fixture, load, check, select, http, el } = setup();
    load({
      ...request(),
      scopes: ['chaox.read', 'chaox.write', 'chaox.source', 'unexpected.scope'],
    });
    select('a');
    expect(el.querySelectorAll('input')).toHaveLength(2);
    check('chaox.write');
    const submit = fixture.componentInstance.decide(true);
    const post = http.expectOne(decide);
    expect(post.request.body.scopes).toEqual(['chaox.read', 'chaox.write']);
    post.flush({}, { status: 400, statusText: 'Bad request' });
    await submit;
  });

  it('requires explicit consent to post as a Team and clears it on identity or ticket change', async () => {
    const { fixture, fragment, auth, load, check, checked, select, http, el } = setup();
    const data = request('caxadia');
    data.scopeGuide = data.scopeGuide!.map((rule) =>
      rule.scope === 'caxadia.post'
        ? { ...rule, detail: 'External publication is permanent.' }
        : rule
    );
    load(data);
    select('a');
    expect(el.textContent).toContain('External publication is permanent.');
    expect(checked()).toEqual(['offline_access']);
    expect(el.textContent).toContain('Claude can publish as Research without asking again.');
    expect(el.textContent).toContain('Posts can reach this Team or the whole network.');
    check('caxadia.post');
    auth.signIn({ sub: 'two' });
    fixture.detectChanges();
    load(request('caxadia'));
    select('a');
    expect(checked()).toEqual(['offline_access']);
    check('caxadia.post');
    const submit = fixture.componentInstance.decide(true);
    const post = http.expectOne(decide);
    expect(post.request.body.scopes).toEqual(['caxadia.read', 'caxadia.post', 'offline_access']);
    fragment.next('request=next');
    fixture.detectChanges();
    post.flush({ redirectUrl: 'https://wrong.example' });
    await submit;
    expect(fixture.componentInstance.error()).toBe('');
    http.expectOne(open).flush({}, { status: 404, statusText: 'Expired' });
    fixture.detectChanges();
    expect(el.textContent).toContain('invalid or expired');
    expect(el.querySelector('button')).toBeNull();
  });

  it('explains network-wide posting as the signed-in person for a Personal workspace', () => {
    const { load, checked, el } = setup();
    const personal = request('caxadia');
    personal.workspaces = [
      { ...personal.workspaces[0], kind: 'personal', role: 'owner', name: 'Personal' },
    ];
    load(personal);
    expect(el.textContent).toContain('Claude can publish as you without asking again.');
    expect(el.textContent).toContain('Posts can reach the whole network.');
    expect(checked()).toEqual(['offline_access']);
  });

  it('can decline without a workspace and sends no permissions', async () => {
    const { fixture, http, load } = setup();
    load({ ...request(), workspaces: [] });
    const decision = fixture.componentInstance.decide(false);
    const post = http.expectOne(decide);
    expect(post.request.body).toEqual({ request: 'Ticket_1', approve: false });
    post.flush({}, { status: 404, statusText: 'Gone' });
    await decision;
  });
});

describe('isCallback', () => {
  it('allows local callbacks only for the approved desktop host, port and path', () => {
    const app = {
      ...request(),
      clientName: 'Desktop client',
      redirectHost: 'localhost',
      redirectUri: 'http://localhost:45678/callback',
    };
    expect(isCallback(app, app.redirectUri + '?code=demo')).toBe(true);
    expect(isCallback({ ...app, clientName: 'ChatGPT' }, app.redirectUri)).toBe(false);
    for (const url of [
      'http://localhost/callback',
      'http://localhost:0/callback',
      'http://localhost:70000/callback',
      'http://localhost:45678/a/../callback',
      'http://localhost:45678/callback#',
      'http://127.1:45678/callback',
      'http://example.org:45678/callback',
      'http://localhost:45678/other',
    ]) {
      expect(
        isCallback(
          {
            ...app,
            redirectHost: url.includes('example') ? 'example.org' : 'localhost',
            redirectUri: url,
          },
          url
        )
      ).toBe(false);
    }
  });

  it('accepts only the exact registered HTTPS callback with a variable query string', () => {
    const data = request();
    expect(isCallback(data, data.redirectUri + '?code=demo&state=opaque')).toBe(true);
    for (const url of [
      'http://claude.ai/api/mcp/auth_callback',
      'https://claude.ai:444/api/mcp/auth_callback',
      'https://claude.ai/other',
      'https://user@claude.ai/api/mcp/auth_callback',
      data.redirectUri + '#code',
      'https://claude.ai.example/api/mcp/auth_callback',
      '//claude.ai/api/mcp/auth_callback',
      'javascript:void(0)',
    ]) {
      expect(isCallback(data, url)).toBe(false);
    }
  });
});
