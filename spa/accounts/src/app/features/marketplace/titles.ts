import type { ProductInfo } from '@/core/config/app-config';
import type { MarketplaceOrder } from '@/core/services/marketplace-api';

/** The kinds of titles that creators sell: what a person calls one, and where Ayrport shows it. */
const KINDS: Record<string, { name: string; route: string }> = {
  game: { name: 'Game', route: 'games' },
  story: { name: 'Story', route: 'stories' },
  track: { name: 'Music', route: 'music' },
  image: { name: 'Graphic', route: 'graphics' },
  poem: { name: 'Poem', route: 'poetry' },
};

/** An ID in the form that the server uses, or null for anything else. */
export function orderId(input: string | null | undefined): string | null {
  if (!input || !/^(?:[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})$/i.test(input))
    return null;
  return input
    .toLowerCase()
    .replaceAll('-', '')
    .replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5');
}

/** "Poem on Ayrport" */
export function describeTitle(
  products: readonly ProductInfo[],
  product?: string | null,
  artifact?: string | null
): string {
  const app = products.find((p) => p.key === product)?.name ?? product ?? '';
  const kind = artifact && Object.hasOwn(KINDS, artifact) ? KINDS[artifact].name : null;
  return kind && app ? `${kind} on ${app}` : (kind ?? app);
}

/** The page of a title. Only a known app, route and title ID become a link. */
export function titleLink(
  products: readonly ProductInfo[],
  product?: string | null,
  resource?: string | null,
  artifact?: string | null
): string | null {
  const app = products.find((p) => p.key === product && p.productId === 'ayrport');
  const id = orderId(/^title-([a-f0-9]{32})$/i.exec(resource ?? '')?.[1]);
  if (!id || !app?.appUrl || !artifact || !Object.hasOwn(KINDS, artifact)) return null;
  return new URL('/' + KINDS[artifact].route + '/' + id, app.appUrl).href;
}

/** Whether what was bought can be opened now. */
export function isActive(order: MarketplaceOrder): boolean {
  return !!order.entitled && (!order.valid_until || Date.parse(order.valid_until) > Date.now());
}
