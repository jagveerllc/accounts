import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { AuthService } from '@/core/auth';
import { AccountsApi, MemberApp } from '@/core/services/accounts-api';
import { resolveProductReturn } from './product-return';

interface Destination {
  key: string;
  productId: string;
  name: string;
  url: string;
  host: string;
  returnOrigin?: string;
}

function admittedApps(instances: MemberApp[]): Destination[] {
  const apps = new Map<string, Destination>();
  for (const item of instances) {
    if (!item?.id || !item.productId || typeof item.name !== 'string' || apps.has(item.id))
      continue;
    try {
      const url = new URL(item.appUrl);
      const local = /^(?:localhost|.+\.localhost|127\.0\.0\.1|\[::1\])$/.test(url.hostname);
      if (
        url.username ||
        url.password ||
        !(url.protocol === 'https:' || (url.protocol === 'http:' && local))
      )
        continue;
      apps.set(item.id, {
        key: item.id,
        productId: item.productId,
        name: item.name,
        url: url.href,
        host: url.host,
        returnOrigin: item.allowedReturnOrigin === url.origin ? url.origin : undefined,
      });
    } catch {
      // An invalid link never becomes a destination.
    }
  }
  return [...apps.values()];
}

/**
 * The apps that this person can use, with those that only they see. One per signed-in shell. Never cache private
 * destinations in storage or the public config.
 */
@Injectable()
export class InstanceDirectory {
  private readonly auth = inject(AuthService);
  private readonly api = inject(AccountsApi);
  private readonly session = signal<{ subject: string; items: Destination[] } | null>(null);
  readonly current = computed(() => {
    const directory = this.session();
    return directory && this.auth.user()?.sub === directory.subject ? directory.items : null;
  });

  constructor() {
    // The session token only goes to the same-origin Accounts API.
    effect((onCleanup) => {
      const subject = this.auth.user()?.sub;
      this.session.set(null);
      if (!subject) return;
      const request = this.api.memberApps().subscribe({
        next: ({ instances }) => {
          if (!Array.isArray(instances) || this.auth.user()?.sub !== subject) return;
          this.session.set({ subject, items: admittedApps(instances) });
        },
        error: () => this.session.set(null),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  /** The app's address, for someone who can use it. */
  urlOf(id: string): string | undefined {
    return this.current()?.find((item) => item.key === id)?.url;
  }

  privateReturn(product: string | null | undefined, returnUrl: string | null | undefined) {
    const app = this.current()?.find((item) => item.key === product?.trim().toLowerCase());
    if (!app?.returnOrigin) return null;
    return resolveProductReturn(
      {
        products: [
          {
            key: app.key,
            productId: app.productId,
            name: app.name,
            appUrl: app.url,
            siteUrl: null,
          },
        ],
        returnUrlOrigins: [app.returnOrigin],
      },
      product,
      returnUrl
    );
  }
}
