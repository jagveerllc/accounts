import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { StubAuthProvider, provideStubAuth } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { WayBack, injectWayBack } from './way-back';

@Component({ template: '' })
class Page {}

const RETURN = 'https://app.chaox.io/w/acme?x=1';
const LINK = `/account?product=chaox&return=${encodeURIComponent(RETURN)}`;

/** The account center as a browser's tab opens it. Another call is the same tab after a page of another site. */
async function openTab(url: string, auth = new StubAuthProvider().signIn()) {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [
      provideRouter([{ path: '**', component: Page }]),
      provideTestAppConfig(),
      provideStubAuth(auth),
    ],
  });
  TestBed.inject(WayBack);
  const router = TestBed.inject(Router);
  const target = TestBed.runInInjectionContext(injectWayBack);
  await router.navigateByUrl(url);
  TestBed.tick();
  return { auth, router, target };
}

describe('WayBack', () => {
  beforeEach(() => sessionStorage.clear());
  afterEach(() => sessionStorage.clear());

  it('remembers the app on every page and after a visit to another site', async () => {
    const { router, target } = await openTab(LINK);
    expect(target()).toEqual({ productKey: 'chaox', productName: 'Chaox', url: RETURN });

    await router.navigateByUrl('/pricing');
    expect(target()?.url).toBe(RETURN);

    expect((await openTab('/w/ws_1/billing?checkout=success')).target()?.url).toBe(RETURN);
  });

  it('takes the app at checkout from `app`, because `product` is what the person buys', async () => {
    const { target } = await openTab(
      `/checkout?product=arxtic&app=chaox&return=${encodeURIComponent(RETURN)}`
    );
    expect(target()?.productName).toBe('Chaox');
  });

  it('forgets the last app when another link leads nowhere', async () => {
    const { router, target } = await openTab(LINK);
    await router.navigateByUrl('/account?product=chaox&return=https://evil.example.com/');
    expect(target()).toBeNull();
  });

  it('forgets it when the person signs out', async () => {
    const { auth, target } = await openTab(LINK);
    await auth.logout();
    TestBed.tick();
    expect(target()).toBeNull();
    expect((await openTab('/account')).target()).toBeNull();
  });

  it('ignores what else is in the storage', async () => {
    sessionStorage.setItem('accounts.wayBack', '{broken');
    expect((await openTab('/account')).target()).toBeNull();
  });
});
