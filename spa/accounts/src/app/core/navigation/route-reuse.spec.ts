import { Component, inject } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, RouteReuseStrategy, RouterOutlet, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { FreshPageForEachPath } from './route-reuse';

let opened: string[] = [];

@Component({ template: '' })
class Page {
  constructor() {
    opened.push('page');
  }
}

@Component({ imports: [RouterOutlet], template: '<router-outlet />' })
class Layout {
  constructor() {
    opened.push('layout ' + inject(ActivatedRoute).snapshot.params['workspace']);
  }
}

it('starts a workspace’s pages afresh for another workspace, and keeps them for the same one', async () => {
  opened = [];
  TestBed.configureTestingModule({
    providers: [
      { provide: RouteReuseStrategy, useExisting: FreshPageForEachPath },
      provideRouter([
        {
          path: 'w/:workspace',
          component: Layout,
          children: [
            { path: 'members', component: Page },
            { path: 'usage', component: Page },
          ],
        },
      ]),
    ],
  });
  const page = await RouterTestingHarness.create('/w/acme/members');
  expect(opened).toEqual(['layout acme', 'page']);

  await page.navigateByUrl('/w/globex/members');
  expect(opened).toEqual(['layout acme', 'page', 'layout globex', 'page']);

  // Another page or other query parameters keep the layout.
  await page.navigateByUrl('/w/globex/usage');
  await page.navigateByUrl('/w/globex/usage?product=arxtic');
  expect(opened).toEqual(['layout acme', 'page', 'layout globex', 'page', 'page']);
});

it('starts an invitation’s page afresh for another invitation', async () => {
  opened = [];
  TestBed.configureTestingModule({
    providers: [
      { provide: RouteReuseStrategy, useExisting: FreshPageForEachPath },
      provideRouter([{ path: 'invitations/accept', component: Page }]),
    ],
  });
  const page = await RouterTestingHarness.create('/invitations/accept?token=first');
  await page.navigateByUrl('/invitations/accept?token=first&product=arxtic');
  expect(opened).toHaveLength(1);
  await page.navigateByUrl('/invitations/accept?token=second');
  expect(opened).toHaveLength(2);
});
