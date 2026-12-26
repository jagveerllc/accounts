import { HttpTestingController } from '@angular/common/http/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTestApi, provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testMe } from '@/core/services/workspace.testing';
import { OperatorPage } from './operator.page';

const admissions = '/api/operator/admissions';
const grants = '/api/operator/grants';
const workspace = 'ws_01hxv7a6gqg66cvge3w2n3y48b';

async function setup(operator = true, query: Record<string, string> = {}) {
  TestBed.configureTestingModule({
    imports: [OperatorPage],
    providers: [
      provideTestApi(),
      provideRouter([]),
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: convertToParamMap(query) } },
      },
      provideStubAuth(new StubAuthProvider().signIn()),
      provideTestAppConfig(),
      { provide: WorkspaceStore, useValue: { me: signal({ ...testMe(), operator }) } },
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(OperatorPage);
  fixture.detectChanges();
  if (operator) {
    http.expectOne(admissions).flush({ items: [] });
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  }
  const page = fixture.componentInstance;
  const history = async () => {
    page.resetWorkspace(workspace);
    const reading = page.loadHistory();
    http.expectOne(grants + '/' + workspace).flush([]);
    await reading;
  };
  return { page, http, history, fixture };
}

afterEach(() => TestBed.inject(HttpTestingController).verify());

it('does not request private lists without the instance operator flag', async () => {
  const { page, http } = await setup(false);
  page.admit('allow');
  expect(page.proposal()).toBeNull();
  http.expectNone((r) => r.url.startsWith('/api/operator'));
});

it('starts with the workspace that a report links to', async () => {
  const { fixture } = await setup(true, { workspace });
  const field = fixture.nativeElement.querySelector('#workspace-id') as HTMLInputElement;
  expect(field.value).toBe(workspace);
});

it('requires a reason and explicit confirmation and preserves the command on uncertain writes', async () => {
  const { page, http, fixture } = await setup();
  page.subject = 'sub-2';
  page.admit('allow');
  expect(page.proposal()).toBeNull();
  page.admissionReason = '  Approved by administrator  ';
  page.admit('allow');
  fixture.detectChanges();
  expect(fixture.nativeElement.textContent).toContain('sub-2');
  http.expectNone(admissions);
  const first = page.confirm();
  const sent = http.expectOne(admissions);
  expect(sent.request.body).toEqual({
    requestId: expect.any(String),
    subject: 'sub-2',
    action: 'allow',
    reason: 'Approved by administrator',
  });
  sent.flush({}, { status: 503, statusText: 'Unavailable' });
  await first;
  const retry = page.confirm();
  const resent = http.expectOne(admissions);
  expect(resent.request.body).toEqual(sent.request.body);
  resent.flush({ revision: 1 });
  await Promise.resolve();
  http.expectOne(admissions).flush({ items: [] });
  await retry;
  expect(page.proposal()).toBeNull();
  expect(page.message()).toContain('Revision 1');
});

it('checks the workspace, requires a deadline for overrides and translates local time to UTC', async () => {
  const { page, http, history } = await setup();
  page.resetWorkspace('not-an-id');
  await page.loadHistory();
  http.expectNone((r) => r.url.startsWith(grants));
  await history();
  page.product = 'chaox';
  page.profile = 'studio';
  page.grantReason = 'Temporary exception';
  page.override = true;
  page.grant();
  expect(page.proposal()).toBeNull();
  page.expiry = '2099-12-31T19:30';
  page.grant();
  const saving = page.confirm();
  const posted = http.expectOne(grants);
  expect(posted.request.body).toEqual({
    requestId: expect.any(String),
    workspaceId: workspace,
    action: 'grant',
    product: 'chaox',
    reason: 'Temporary exception',
    profile: 'studio',
    override: true,
    expiresAt: new Date(page.expiry).toISOString(),
  });
  posted.flush({ revision: 8 });
  await Promise.resolve();
  // A 5xx would be read again first.
  http
    .expectOne(grants + '/' + workspace)
    .flush([], { status: 429, statusText: 'Too Many Requests' });
  await saving;
  expect(page.message()).toContain('Revision 8');
  expect(page.proposal()).toBeNull();
  expect(page.history()).toBeNull();
});

it.each(['suspend', 'resume', 'revoke'] as const)(
  'omits previous grant fields on %s and clears operator data on refusal',
  async (action) => {
    const { page, http, history } = await setup();
    await history();
    page.product = 'chaox';
    page.profile = 'studio';
    page.override = true;
    page.grantReason = 'Case 42';
    page.action = action;
    page.grant();
    const saving = page.confirm();
    const posted = http.expectOne(grants);
    expect(posted.request.body).toEqual({
      requestId: expect.any(String),
      workspaceId: workspace,
      action,
      product: 'chaox',
      reason: 'Case 42',
    });
    posted.flush({ code: 'operator-required' }, { status: 403, statusText: 'Forbidden' });
    await saving;
    expect(page.history()).toBeNull();
    expect(page.pending.items()).toEqual([]);
    expect(page.allowed()).toBe(false);
  }
);
