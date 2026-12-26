import { DOCUMENT } from '@angular/common';
import { DestroyRef, computed, inject, signal } from '@angular/core';
import { errorMessage } from '@jagveerllc/platform/http';
import { Observable, firstValueFrom } from 'rxjs';
import { OneAtATime } from '@/core/one-at-a-time';

/**
 * Leaves for a page of Stripe's (checkout, credit, the customer portal). Its buttons stay busy until the browser has
 * left, and work again when the person comes back through the back/forward cache. Create it in an injection context.
 */
export class StripeRedirect {
  private readonly window = inject(DOCUMENT).defaultView!;
  private readonly destroyRef = inject(DestroyRef);
  private readonly requests: OneAtATime;
  private readonly leaving = signal(false);
  readonly busy = computed(() => this.requests.busy() || this.leaving());
  readonly message;

  /** @param failure Says what went wrong, and may react to it. The server's own words by default. */
  constructor(failure: (error: unknown) => string = errorMessage) {
    this.requests = new OneAtATime(failure);
    this.message = this.requests.message;
    const shown = (event: PageTransitionEvent) => {
      if (event.persisted) this.leaving.set(false);
    };
    this.window.addEventListener('pageshow', shown);
    this.destroyRef.onDestroy(() => this.window.removeEventListener('pageshow', shown));
  }

  /** @param wanted Whether the person still wants that page once Stripe has answered. */
  async open(session: Observable<{ url: string }>, wanted = () => true): Promise<void> {
    if (this.leaving()) return;
    await this.requests.run(async () => {
      const { url } = await firstValueFrom(session);
      if (this.destroyRef.destroyed || !wanted()) return;
      this.leaving.set(true);
      this.window.location.assign(url);
    });
  }
}
