import type { ProductInfo } from '@/core/config/app-config';
import type { ScopeDescription } from '@/core/services/api.types';

export const STAY_CONNECTED: ScopeDescription = {
  scope: 'offline_access',
  label: 'Stay connected for up to 30 days',
  detail: 'Allows access even when you’re away.',
};

/** A registered instance can only request scopes belonging to its canonical product. */
export function connectionDetails(
  app: { product: string; productId?: string; resource?: string; scopeGuide?: ScopeDescription[] },
  products: ProductInfo[]
) {
  const entry = products.find((p) => p.key === app.product);
  const canonical = entry?.productId ?? app.productId ?? app.product;
  const guide = app.scopeGuide;
  if (
    (app.productId && app.productId !== canonical) ||
    !Array.isArray(guide) ||
    guide.length > 24 ||
    guide.some(
      (rule) =>
        !rule ||
        typeof rule.scope !== 'string' ||
        !rule.scope.startsWith(canonical + '.') ||
        !/^[a-z][a-z0-9_-]{0,39}$/.test(rule.scope.slice(canonical.length + 1)) ||
        typeof rule.label !== 'string' ||
        !rule.label.trim() ||
        (rule.detail != null && typeof rule.detail !== 'string')
    ) ||
    new Set(guide.map((rule) => rule.scope)).size !== guide.length
  )
    return null;
  const read = guide.find((rule) => rule.scope === canonical + '.read');
  if (!read) return null;
  if (entry?.productId && entry.appUrl && app.resource) {
    try {
      const resource = new URL(app.resource);
      if (
        resource.username ||
        resource.password ||
        resource.origin !== new URL(entry.appUrl).origin
      )
        return null;
    } catch {
      return null;
    }
  }
  const name = entry?.name ?? canonical.charAt(0).toUpperCase() + canonical.slice(1);
  return {
    name: app.product === canonical ? name : name + ' (' + app.product + ')',
    permissions: { read, optional: guide.filter((rule) => rule !== read) },
  };
}
