import { type PlatformConfig, platformConfigToken } from '@jagveerllc/platform/config';

/** What `GET /api/config` says about the account center alone. The rest is the same in every app. */
export interface Settings {
  /** Products in the catalog, for "Back to <Product>" and product names. */
  products: ProductInfo[];
  /** Origins that `?return=` may send the user back to. Anything else is ignored. */
  returnUrlOrigins: string[];
  /** Plans and payments. */
  billing: boolean;
  marketplace: boolean;
  /** Personal connections to external assistants. */
  connectors: boolean;
  /** The identity provider offers account linking. */
  linkedAccounts: boolean;
  /** The development-only credit grant endpoint exists. */
  devCredit: boolean;
  /** The public Support portal replaces local reports and appeals after cutover. */
  supportOrigin?: string;
  accessDelegated?: boolean;
  marketplaceDelegated?: boolean;
}

export interface ProductInfo {
  key: string;
  productId: string;
  name: string;
  /** The product's app in this environment (App:ProductLinks), or null. */
  appUrl: string | null;
  /** The product's website in this environment (App:ProductLinks), or null. */
  siteUrl: string | null;
  /** What people sell in the product, if they can. */
  marketplace?: {
    /** The app's page to sell something, or null where creators can't. */
    sellAt: string | null;
    /** `page` is the app's page of one, with `{id}` for its ID. */
    items: { type: string; name: string; page: string | null }[];
  };
}

export type AppConfig = PlatformConfig<Settings>;

export const APP_CONFIG = platformConfigToken<Settings>();
