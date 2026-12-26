import type { Provider } from '@angular/core';
import { type TestSettings, provideTestConfig } from '@jagveerllc/platform/testing';
import type { ProductInfo, Settings } from './app-config';

/** A product of the catalog for tests, without links. */
export function testProduct(key: string, name: string, change: Partial<ProductInfo> = {}) {
  return { key, productId: key, name, appUrl: null, siteUrl: null, ...change };
}

/** The account center's configuration in tests, with what the test changes. */
export function provideTestAppConfig(
  settings: Partial<Settings> = {},
  config: Omit<TestSettings, 'settings'> = {}
): Provider {
  return provideTestConfig({
    app: { name: 'Jagveer account', version: '0.0.0-test' },
    ...config,
    settings: {
      products: [
        testProduct('arxtic', 'Arxtic'),
        testProduct('chaox', 'Chaox', { appUrl: 'https://app.chaox.io/' }),
      ],
      returnUrlOrigins: ['https://app.chaox.io'],
      billing: false,
      marketplace: false,
      connectors: false,
      linkedAccounts: false,
      devCredit: false,
      ...settings,
    } satisfies Settings,
  });
}
