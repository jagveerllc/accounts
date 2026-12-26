import { DOCUMENT, Injectable, Signal, computed, effect, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationStart, Router } from '@angular/router';
import { AuthService } from '@jagveerllc/platform/auth';
import { APP_CONFIG } from '@/core/config/app-config';
import { InstanceDirectory } from './instance-directory';
import { ProductReturn, resolveProductReturn } from './product-return';

const KEY = 'accounts.wayBack';

/** What an app's link said, as it came: `?product=&return=`. {@link injectWayBack} decides whether it leads anywhere. */
export interface Origin {
  product: string | null;
  url: string | null;
}

const NOWHERE: Origin = { product: null, url: null };

/**
 * The app that sent the person here and the page it wants them back on. The browser's tab remembers it, also on Stripe's
 * pages, so no link in the account center has to carry it. The next app's link replaces it.
 */
@Injectable({ providedIn: 'root' })
export class WayBack {
  private readonly router = inject(Router);
  private readonly storage = inject(DOCUMENT).defaultView?.sessionStorage;
  private readonly remembered = signal(this.read());
  readonly origin = this.remembered.asReadonly();

  constructor() {
    this.router.events.pipe(takeUntilDestroyed()).subscribe((event) => {
      if (!(event instanceof NavigationStart)) return;
      const query = this.router.parseUrl(event.url).queryParamMap;
      // At checkout `product` is what the person buys, and `app` where they come from.
      if (query.has('return'))
        this.remember({
          product: query.get('app') ?? query.get('product'),
          url: query.get('return'),
        });
    });
    // The next person in this tab doesn't see where this one came from.
    const auth = inject(AuthService);
    effect(() => {
      if (!auth.loading() && !auth.isAuthenticated()) this.remember(NOWHERE);
    });
  }

  private remember(origin: Origin): void {
    this.remembered.set(origin);
    try {
      this.storage?.setItem(KEY, JSON.stringify(origin));
    } catch {
      // Blocked storage: the way back lasts until the page is loaded again.
    }
  }

  private read(): Origin {
    try {
      return { ...NOWHERE, ...JSON.parse(this.storage?.getItem(KEY) ?? '{}') };
    } catch {
      return NOWHERE;
    }
  }
}

/** Where "Back to <Product>" leads, also for an app that only the signed-in person sees. Null when it leads nowhere. */
export function injectWayBack(): Signal<ProductReturn | null> {
  const config = inject(APP_CONFIG).settings;
  const directory = inject(InstanceDirectory, { optional: true });
  const { origin } = inject(WayBack);
  return computed(() => {
    const { product, url } = origin();
    return (
      resolveProductReturn(config, product, url) ?? directory?.privateReturn(product, url) ?? null
    );
  });
}
