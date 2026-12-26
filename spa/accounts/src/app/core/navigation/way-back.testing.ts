import { type Provider, signal } from '@angular/core';
import { Origin, WayBack } from './way-back';

/** The app that sent the person here, for a page's test. Default: none. */
export function provideTestWayBack(
  product: string | null = null,
  url: string | null = null
): Provider {
  return { provide: WayBack, useValue: { origin: signal<Origin>({ product, url }) } };
}
