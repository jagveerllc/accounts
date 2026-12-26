import type { Settings } from '@/core/config/app-config';

/** Where "Back to <Product>" leads. */
export interface ProductReturn {
  productKey: string;
  productName: string;
  url: string;
}

/**
 * Resolves `?product=&return=` into a "Back to <Product>" link, or null.
 *
 * `return` is untrusted input from the query string, so it is only used when
 * it is an absolute http(s) URL whose origin is in `returnUrlOrigins`
 * (App:ReturnUrlOrigins). Everything else is ignored: no open redirects.
 * Instance-aware directories additionally bind the return to that instance's origin.
 */
export function resolveProductReturn(
  config: Pick<Settings, 'products' | 'returnUrlOrigins'>,
  product: string | null | undefined,
  returnUrl: string | null | undefined
): ProductReturn | null {
  const match = config.products.find((p) => p.key === product?.trim().toLowerCase());
  if (!match || !returnUrl) {
    return null;
  }
  let url: URL;
  try {
    url = new URL(returnUrl);
  } catch {
    return null;
  }
  if (url.protocol !== 'https:' && url.protocol !== 'http:') {
    return null;
  }
  if (url.username || url.password) {
    return null;
  }
  try {
    if (!match.appUrl || new URL(match.appUrl).origin !== url.origin) return null;
  } catch {
    return null;
  }
  const allowed = config.returnUrlOrigins.some((origin) => {
    try {
      return new URL(origin).origin === url.origin;
    } catch {
      return false;
    }
  });
  return allowed ? { productKey: match.key, productName: match.name, url: url.href } : null;
}
