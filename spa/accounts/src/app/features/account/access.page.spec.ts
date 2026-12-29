import { HttpTestingController } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { APP_CONFIG } from '@/core/config/app-config';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { InstanceDirectory } from '@/core/navigation/instance-directory';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testPersonal, testWorkspace } from '@/core/services/workspace.testing';
import { AccessPage } from './access.page';
import { AdmissionPanel } from './admission-panel';

const access = '/api/me/instance-access?workspaceId=';
const queue = '/api/operator/instance-requests/gallery';
const gallery = { id: 'gallery', name: 'Art gallery', state: 'available', operator: false };
const row = {
  subject: 'sub-artist',
  requestId: 'pending-id',
  workspaceId: 'ws_01hxv7a6gqg66cvge3w2n3y48b',
  workspaceKind: 'team' as const,
  requestedAt: '2026-11-01T00:00:00Z',
};

beforeEach(() => {
  TestBed.configureTestingModule({
    imports: [AccessPage, AdmissionPanel],
    providers: [
      provideTestApi(),
      provideTestAppConfig(),
      {
        provide: InstanceDirectory,
        useValue: {
          urlOf: (id: string) => (id === 'gallery' ? 'https://gallery.example/' : undefined),
        },
      },
      {
        provide: WorkspaceStore,
        useValue: {
          personal: signal(testPersonal()),
          workspaces: signal([testPersonal(), testWorkspace()]),
          needsSlug: () => false,
        },
      },
    ],
  });
});
afterEach(() => TestBed.inject(HttpTestingController).verify());

it('does not restore delegated instance review from a stale access response', async () => {
  TestBed.inject(APP_CONFIG).settings.accessDelegated = true;
  const fixture = TestBed.createComponent(AccessPage);
  TestBed.inject(HttpTestingController)
    .expectOne(access + 'ws_personal')
    .flush([{ ...gallery, operator: true }]);
  await fixture.whenStable();
  fixture.detectChanges();
  expect(fixture.componentInstance.managed()).toEqual([]);
  expect(fixture.nativeElement.textContent).not.toContain('Review app access');
});

it('sends a request for the selected team only and hides the queue from ordinary members', async () => {
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(AccessPage);
  const page = fixture.componentInstance;
  http.expectOne(access + 'ws_personal').flush([]);
  await new Promise((resolve) => setTimeout(resolve));
  const loading = page.load('ws_team');
  http.expectOne(access + 'ws_team').flush([gallery]);
  await loading;
  fixture.detectChanges();
  expect(fixture.nativeElement.textContent).toContain('Art gallery');
  expect(fixture.nativeElement.textContent).not.toContain('Review app access');
  const requesting = page.request(gallery.id);
  const sent = http.expectOne('/api/me/instance-requests');
  expect(sent.request.body).toEqual({
    workspaceId: 'ws_team',
    instanceId: gallery.id,
    requestId: expect.any(String),
  });
  sent.flush(null, { status: 202, statusText: 'Accepted' });
  await new Promise((resolve) => setTimeout(resolve));
  http.expectOne(access + 'ws_team').flush([{ ...gallery, state: 'pending' }]);
  await requesting;
  fixture.detectChanges();
  expect(fixture.nativeElement.textContent).toContain('Waiting for approval');
});

it('opens an app that the person may use, which the Apps menu shows only when it is public', async () => {
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(AccessPage);
  const member = { ...gallery, state: 'admitted', role: 'member' };
  http.expectOne(access + 'ws_personal').flush([member, { ...member, id: 'poetry' }]);
  await new Promise((resolve) => setTimeout(resolve));
  fixture.detectChanges();
  const links = [...(fixture.nativeElement as HTMLElement).querySelectorAll('li a')];
  expect(links.map((a) => [a.getAttribute('href'), a.textContent!.trim()])).toEqual([
    ['https://gallery.example/', 'Open Art gallery'],
  ]);
});

it('binds a decision to the selected pending request and preserves the decision ID on retry', async () => {
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(AdmissionPanel);
  fixture.componentRef.setInput('instances', [gallery]);
  const panel = fixture.componentInstance;
  const loading = panel.load(gallery.id);
  http.expectOne(queue).flush({ items: [row] });
  await loading;
  panel.select(row);
  panel.review();
  expect(panel.proposal()).toBeNull();
  panel.reason = 'Approved for reading';
  panel.review();
  fixture.detectChanges();
  expect(fixture.nativeElement.textContent).toContain(row.subject);
  const post = '/api/operator/instance-members';
  http.expectNone(post);
  const saving = panel.confirm();
  const sent = http.expectOne(post);
  expect(sent.request.body).toEqual({
    instanceId: 'gallery',
    workspaceId: row.workspaceId,
    subject: row.subject,
    action: 'allow',
    role: 'viewer',
    reason: panel.reason,
    pendingRequestId: row.requestId,
    requestId: expect.any(String),
  });
  sent.flush({}, { status: 503, statusText: 'Unavailable' });
  await saving;
  const retry = panel.confirm();
  const second = http.expectOne(post);
  expect(second.request.body).toEqual(sent.request.body);
  second.flush({});
  await new Promise((resolve) => setTimeout(resolve));
  http.expectOne(queue).flush({ items: [] });
  await retry;
  expect(panel.proposal()).toBeNull();
  expect(panel.selected).toBeUndefined();
});

it('keeps personal access as owner and never submits a role override', async () => {
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(AdmissionPanel);
  fixture.componentRef.setInput('instances', [gallery]);
  const panel = fixture.componentInstance;
  const personal = { ...row, workspaceKind: 'personal' as const };
  const loading = panel.load(gallery.id);
  http.expectOne(queue).flush({ items: [personal] });
  await loading;
  panel.select(personal);
  fixture.detectChanges();
  expect(fixture.nativeElement.querySelector('#maximum-role')).toBeNull();
  panel.reason = 'Approved';
  panel.review();
  expect(panel.proposal()?.role).toBeUndefined();
});
