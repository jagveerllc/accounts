import type { ProductInfo } from '@/core/config/app-config';
import type { MarketplaceOrder } from '@/core/services/marketplace-api';

/** An ID in the form that the server uses, or null for anything else. */
export function orderId(input: string | null | undefined): string | null {
  if (!input || !/^(?:[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})$/i.test(input))
    return null;
  return input
    .toLowerCase()
    .replaceAll('-', '')
    .replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5');
}

/** What people sell in the products, as each product describes it. */
function itemType(product?: ProductInfo, type?: string | null) {
  return product?.marketplace?.items.find((item) => item.type === type);
}

/** Such as "Poem on Ayrport". */
export function describeItem(
  products: readonly ProductInfo[],
  product?: string | null,
  type?: string | null
): string {
  const app = products.find((p) => p.key === product);
  const name = app?.name ?? product ?? '';
  const kind = itemType(app, type)?.name;
  return kind ? `${kind} on ${name}` : name;
}

/** The product's page of something sold, whose ID ends its resource. Null for a type without a page, or anything unknown. */
export function itemLink(
  products: readonly ProductInfo[],
  product?: string | null,
  resource?: string | null,
  type?: string | null
): string | null {
  const app = products.find((p) => p.key === product);
  const page = itemType(app, type)?.page;
  const id = orderId(/^[\w.:-]+-([a-f0-9]{32})$/i.exec(resource ?? '')?.[1]);
  return id && page && app?.appUrl ? new URL(page.replace('{id}', id), app.appUrl).href : null;
}

/** Whether what was bought can be opened now. */
export function isActive(order: MarketplaceOrder): boolean {
  return !!order.entitled && (!order.valid_until || Date.parse(order.valid_until) > Date.now());
}
