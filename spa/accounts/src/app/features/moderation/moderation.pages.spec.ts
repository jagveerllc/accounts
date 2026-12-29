import { HttpTestingController } from '@angular/common/http/testing';
import { Type } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTestApi, provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { CaseSummary, ContentDecision, ModerationCase } from '@/core/services/moderation-api';
import { testProfile } from '@/core/services/profiles.testing';
import { CasePage } from './case.page';
import { CasesPage } from './cases.page';
import { DecisionsPage } from './decisions.page';

const summary = (id: string, over: Partial<CaseSummary> = {}): CaseSummary => ({
  id,
  product: 'chaox',
  kind: 'simulation',
  summary: 'Falling sand',
  state: 'open',
  hidden: true,
  urgent: false,
  reports: 3,
  openedAt: '2026-10-15T12:00:00Z',
  closedAt: null,
  author: { workspaceId: 'ws_1', name: 'Ada', kind: 'personal', slug: 'ada' },
  ...over,
});

const detail = (over: Partial<ModerationCase> = {}): ModerationCase => ({
  id: 'cas_1',
  product: 'chaox',
  kind: 'simulation',
  itemId: 's1',
  version: 'v1',
  state: 'open',
  hidden: true,
  urgent: true,
  openedAt: '2026-10-15T12:00:00Z',
  closedAt: null,
  author: { workspaceId: 'ws_1', name: 'Ada', kind: 'personal', slug: 'ada' },
  url: 'https://app.chaox.io/s/1',
  title: 'Falling sand',
  text: '<img src=x> **bold**',
  context: null,
  images: [{ type: 'image/png', data: 'AAAA' }],
  own: false,
  canDecide: true,
  authorHidden: false,
  reports: [
    {
      id: 'rep_1',
      reporterName: 'Bob',
      product: 'chaox',
      category: 'spam',
      reason: 'Look',
      createdAt: '2026-10-15T12:00:00Z',
      waiting: true,
    },
  ],
  decisions: [],
  otherCases: [],
  ...over,
});

const decision = (over: Partial<ContentDecision> = {}): ContentDecision => ({
  id: 7,
  product: 'chaox',
  kind: 'simulation',
  url: 'https://app.chaox.io/s/1',
  summary: 'Falling sand',
  team: null,
  hidden: true,
  reason: 'This is spam',
  automatic: false,
  decidedAt: '2026-10-15T12:00:00Z',
  appealUntil: '2026-11-14T12:00:00Z',
  appealText: null,
  appealedAt: null,
  ...over,
});

function open<T>(page: Type<T>, inputs: Record<string, unknown> = {}) {
  TestBed.configureTestingModule({
    imports: [page],
    providers: [
      provideTestApi(),
      provideRouter([]),
      provideStubAuth(new StubAuthProvider().signIn()),
      provideTestAppConfig(),
    ],
  });
  const fixture = TestBed.createComponent(page);
  Object.entries(inputs).forEach(([key, value]) => fixture.componentRef.setInput(key, value));
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  // Not whenStable(): it waits for the profile, which the test answers later.
  const settle = async () => {
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  const click = async (text: string) => {
    [...el.querySelectorAll('button')].find((b) => b.textContent!.trim().startsWith(text))!.click();
    await settle();
  };
  const type = async (selector: string, value: string) => {
    const field = el.querySelector<HTMLTextAreaElement>(selector)!;
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await settle();
  };
  return { fixture, el, settle, click, type, http: TestBed.inject(HttpTestingController) };
}

const buttons = (el: HTMLElement) =>
  [...el.querySelectorAll('button')].map((b) => b.textContent!.replace(/\s+/g, ' ').trim());

afterEach(() => TestBed.inject(HttpTestingController).verify());

describe('CasesPage', () => {
  it('lists what waits a page at a time, and what was decided', async () => {
    const { el, http, settle, click } = open(CasesPage);
    http.expectOne('/api/moderation/cases?closed=false').flush({
      items: [summary('cas_1', { state: 'appealed', urgent: true })],
      nextCursor: '1.cas_1',
    });
    await settle();
    expect(el.textContent).toContain('Falling sand');
    expect(el.textContent).toContain('Chaox simulation by Ada · 3 reports');
    expect(el.querySelector('.badge-warning')!.textContent).toBe('Appealed');
    expect(el.querySelector('.badge-danger')!.textContent).toBe('Urgent');

    await click('Load more');
    http.expectOne('/api/moderation/cases?closed=false&cursor=1.cas_1').flush({
      items: [
        summary('cas_2', { summary: null, kind: 'profile', product: 'accounts', reports: 1 }),
      ],
      nextCursor: null,
    });
    await settle();
    expect(el.querySelectorAll('.badge-danger').length).toBe(1);
    expect([...el.querySelectorAll('li a')].map((a) => a.textContent)).toEqual([
      'Falling sand',
      'Profile',
    ]);

    await click('Decided');
    http
      .expectOne('/api/moderation/cases?closed=true')
      .flush({ detail: 'Too many requests.' }, { status: 429, statusText: 'Too many' });
    await settle();
    expect(el.querySelector('[role=alert]')!.textContent).toContain('Too many requests.');
    await click('Try again');
    http.expectOne('/api/moderation/cases?closed=true').flush({ items: [], nextCursor: null });
    await settle();
    expect(el.textContent).toContain('No reports have been decided yet.');
  });
});

describe('CasePage', () => {
  it('sends delegated profile decisions to Administration without loading private profile controls', async () => {
    const { el, http, settle } = open(CasePage, { id: 'cas_1' });
    http
      .expectOne('/api/moderation/cases/cas_1')
      .flush(detail({ kind: 'profile', identityDelegated: true }));
    await settle();
    expect(el.textContent).toContain('reviewed in Administration');
    expect(el.querySelector('#reason')).toBeNull();
    expect(el.querySelector('app-clear-profile')).toBeNull();
  });

  /** Whoever published it has nothing on their profile. */
  const noProfile = (http: HttpTestingController) =>
    http
      .expectOne({ method: 'GET', url: '/api/moderation/profiles/ws_1' })
      .flush(null, { status: 404, statusText: 'Not Found' });

  it('shows what was reported as text only, and decides with a reason', async () => {
    const { el, http, settle, click, type } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(detail());
    await settle();
    noProfile(http);
    await settle();
    expect(el.textContent).toContain('<img src=x> **bold**');
    expect([...el.querySelectorAll('img')].map((i) => i.getAttribute('src'))).toEqual([
      'data:image/png;base64,AAAA',
    ]);
    expect(el.textContent).toContain('Bob');

    await click('Keep it hidden');
    expect(el.querySelector('[role=status]')!.textContent).toBe('Write a reason first.');
    await type('#reason', '  Spam ');
    await click('Keep it hidden');
    const request = http.expectOne('/api/moderation/cases/cas_1');
    expect([request.request.method, request.request.body]).toEqual([
      'PUT',
      { version: 'v1', hidden: true, reason: 'Spam' },
    ]);
    request.flush(detail({ state: 'closed', closedAt: '2026-10-16T12:00:00Z' }));
    await settle();
    expect(el.querySelector('[role=status]')!.textContent).toContain('Saved.');
    expect(buttons(el)).toEqual(['Show it again', 'Suspend Ada']);
  });

  it('shows the newer copy that was reported meanwhile, before anything is decided', async () => {
    const { el, http, settle, click, type } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(detail());
    await settle();
    noProfile(http);
    await settle();
    await type('#reason', 'Harmless');
    await click('Show it again');
    http
      .expectOne({ method: 'PUT', url: '/api/moderation/cases/cas_1' })
      .flush(
        { detail: 'Someone reported a newer version of this.', code: 'case-changed' },
        { status: 409, statusText: 'Conflict' }
      );
    await settle();
    http
      .expectOne({ method: 'GET', url: '/api/moderation/cases/cas_1' })
      .flush(detail({ version: 'v2', text: 'Buy pills' }));
    await settle();
    expect(el.textContent).toContain('Buy pills');
    expect(el.querySelector('[role=status]')!.textContent).toContain('a newer version');
    expect(el.querySelector<HTMLTextAreaElement>('#reason')!.value).toBe('Harmless');

    await click('Keep it hidden');
    const again = http.expectOne({ method: 'PUT', url: '/api/moderation/cases/cas_1' });
    expect(again.request.body).toMatchObject({ version: 'v2', hidden: true });
    again.flush(detail({ version: 'v2', state: 'closed' }));
    await settle();
  });

  it('suspends the author in every app, and reads the case again', async () => {
    const { el, http, settle, click, type } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(detail());
    await settle();
    noProfile(http);
    await settle();
    expect(el.querySelector('a[href^="/operator"]')!.getAttribute('href')).toBe(
      '/operator?workspace=ws_1'
    );
    await type('#reason', 'Spam everywhere');
    await click('Suspend Ada');
    const request = http.expectOne('/api/moderation/profiles/ws_1');
    expect(request.request.body).toEqual({ hidden: true, reason: 'Spam everywhere' });
    request.flush(detail({ id: 'cas_9', kind: 'profile' }));
    await settle();
    http.expectOne('/api/moderation/cases/cas_1').flush(detail({ authorHidden: true }));
    await settle();
    expect(buttons(el)).toContain('End the suspension of Ada');
  });

  it('takes away parts of the profile with a reason of its own, shown as text and images only', async () => {
    const { el, http, settle, click, type } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(detail({ kind: 'agent', itemId: 'agt_1' }));
    await settle();
    http.expectOne('/api/moderation/profiles/agt_1').flush(
      testProfile({
        id: 'agt_1',
        kind: 'agent',
        name: 'Scout',
        handle: 'scout',
        oldHandles: ['rude-word'],
        bio: '<b>Rude</b>',
        links: ['https://bad.example'],
        picture: 'BBBB',
      })
    );
    await settle();
    const section = el.querySelector('app-clear-profile')!;
    // The name is the agent's own everywhere: not a part that goes.
    const labels = [...section.querySelectorAll('label span.block.text-fg-3')];
    expect(labels.map((l) => l.textContent)).toEqual([
      'Handle',
      'Earlier handle',
      'Picture',
      'Bio',
      'Links',
    ]);
    expect(section.textContent).toContain('<b>Rude</b>');
    expect(section.querySelector('a')).toBeNull();

    const [, earlier, picture, bio] =
      section.querySelectorAll<HTMLInputElement>('input[type=checkbox]');
    earlier.click();
    picture.click();
    bio.click();
    await type('#clear-reason', ' Rude ');
    await click('Take away');
    const request = http.expectOne('/api/moderation/profiles/agt_1/clear');
    expect(request.request.body).toEqual({
      parts: ['picture', 'bio'],
      handles: ['rude-word'],
      reason: 'Rude',
    });
    request.flush(testProfile({ id: 'agt_1', kind: 'agent', bio: null, picture: null }));
    await settle();
    expect(section.textContent).not.toContain('Rude');
    expect(section.querySelectorAll('input:checked')).toHaveLength(0);
    expect(section.textContent).toContain('Taken away.');
  });

  it('offers no decision about your own content, and says when the copy is gone', async () => {
    const { el, http, settle } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(
      detail({
        own: true,
        canDecide: false,
        url: null,
        title: null,
        text: null,
        images: [],
        reports: [],
        state: 'closed',
      })
    );
    await settle();
    expect(buttons(el)).toEqual([]);
    expect(el.textContent).toContain('The copy was deleted.');
    expect(el.textContent).toContain('Another moderator decides.');
  });

  it('leaves their own content to another moderator, and to them when there is none', async () => {
    const { fixture, el, http, settle } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(detail({ own: true, canDecide: false }));
    await settle();
    expect(el.textContent).toContain('Another moderator decides.');
    expect(buttons(el)).toEqual([]);

    fixture.componentRef.setInput('id', 'cas_2');
    fixture.detectChanges();
    http.expectOne('/api/moderation/cases/cas_2').flush(detail({ id: 'cas_2', own: true }));
    await settle();
    expect(el.textContent).toContain('there is no other moderator');
    expect(buttons(el)).toEqual(['Show it again', 'Keep it hidden']);
  });

  it('shows only the case in the address', async () => {
    const { fixture, el, http, settle } = open(CasePage, { id: 'cas_1' });
    http.expectOne('/api/moderation/cases/cas_1').flush(detail());
    await settle();
    noProfile(http);
    await settle();
    fixture.componentRef.setInput('id', 'cas_2');
    fixture.detectChanges();
    expect(el.textContent).not.toContain('Falling sand');
    http
      .expectOne('/api/moderation/cases/cas_2')
      .flush({}, { status: 429, statusText: 'Too many' });
    await settle();
    expect(el.textContent).not.toContain('Falling sand');
    [...el.querySelectorAll('button')].find((b) => b.textContent!.includes('Try again'))!.click();
    await settle();
    http
      .expectOne('/api/moderation/cases/cas_2')
      .flush(detail({ id: 'cas_2', own: true, canDecide: false }));
    await settle();
    expect(el.textContent).toContain('Falling sand');
  });
});

describe('DecisionsPage', () => {
  it('says why something is hidden and sends one appeal', async () => {
    const { el, http, settle, click, type } = open(DecisionsPage);
    http.expectOne('/api/decisions').flush({
      items: [
        decision(),
        decision({ id: 6, reason: null, automatic: true, appealUntil: null, team: 'Acme' }),
      ],
      nextCursor: 'next',
    });
    await settle();
    expect(el.textContent).toContain('This is spam');
    expect(el.textContent).toContain('Several people reported it');
    expect(el.textContent).toContain('Acme');

    await click('Appeal');
    await click('Send appeal');
    http.expectNone('/api/decisions/7/appeal');
    await type('#appeal', 'It is art');
    await click('Send appeal');
    const request = http.expectOne('/api/decisions/7/appeal');
    expect(request.request.body).toEqual({ text: 'It is art' });
    request.flush(null, { status: 204, statusText: 'No content' });
    await settle();
    expect(el.textContent).toContain('It is art');
    expect(buttons(el)).toEqual(['Load older']);

    await click('Load older');
    http
      .expectOne('/api/decisions?cursor=next')
      .flush({ items: [decision({ id: 5, hidden: false })], nextCursor: null });
    await settle();
    expect([...el.querySelectorAll('.badge')].map((b) => b.textContent)).toEqual([
      'Hidden',
      'Hidden',
      'Visible again',
    ]);
  });

  it('keeps the text when the appeal fails', async () => {
    const { el, http, settle, click, type } = open(DecisionsPage);
    http.expectOne('/api/decisions').flush({ items: [decision()], nextCursor: null });
    await settle();
    await click('Appeal');
    await type('#appeal', 'It is art');
    await click('Send appeal');
    http
      .expectOne('/api/decisions/7/appeal')
      .flush(
        { detail: 'Too late.', code: 'appeal-closed' },
        { status: 409, statusText: 'Conflict' }
      );
    await settle();
    expect(el.querySelector('[role=status]')!.textContent).toBe('Too late.');
    expect(el.querySelector<HTMLTextAreaElement>('#appeal')!.value).toBe('It is art');
  });
});
