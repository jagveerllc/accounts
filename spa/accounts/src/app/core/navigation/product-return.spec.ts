import { testProduct } from '@/core/config/app-config.testing';
import { resolveProductReturn } from './product-return';

const config = {
  products: [
    testProduct('chaox', 'Chaox', { appUrl: 'https://app.chaox.io/' }),
    testProduct('arxtic', 'Arxtic'),
  ],
  returnUrlOrigins: ['https://app.chaox.io'],
};

describe('resolveProductReturn', () => {
  it('returns the link for an allow-listed origin and a known product', () => {
    expect(
      resolveProductReturn(config, 'chaox', 'https://app.chaox.io/w/acme/simulations?x=1')
    ).toEqual({
      productKey: 'chaox',
      productName: 'Chaox',
      url: 'https://app.chaox.io/w/acme/simulations?x=1',
    });
    expect(resolveProductReturn(config, 'CHAOX', 'https://app.chaox.io/')?.productName).toBe(
      'Chaox'
    );
  });

  it('binds a v2 return to the selected instance even if both origins are allowed', () => {
    const config = {
      products: [
        testProduct('poetry', 'Poetry', { appUrl: 'https://poetry.example' }),
        testProduct('gallery', 'Gallery', { appUrl: 'https://gallery.example' }),
      ],
      returnUrlOrigins: ['https://poetry.example', 'https://gallery.example'],
    };
    expect(resolveProductReturn(config, 'poetry', 'https://gallery.example/page')).toBeNull();
    expect(
      resolveProductReturn(config, 'gallery', 'https://gallery.example/page')?.productName
    ).toBe('Gallery');
  });

  it.each([
    ['another origin', 'chaox', 'https://evil.example.com/'],
    ['a look-alike host', 'chaox', 'https://app.chaox.io.evil.example.com/'],
    ['another port', 'chaox', 'https://app.chaox.io:8443/'],
    ['a different scheme', 'chaox', 'http://app.chaox.io/'],
    ['credentials in the URL', 'chaox', 'https://user:pass@app.chaox.io/'],
    ['javascript:', 'chaox', 'javascript:alert(1)'],
    ['a relative URL', 'chaox', '/w/acme'],
    ['a protocol-relative URL', 'chaox', '//app.chaox.io/'],
    ['an unknown product', 'other', 'https://app.chaox.io/'],
    ['no product', null, 'https://app.chaox.io/'],
    ['no return URL', 'chaox', null],
  ])('ignores %s', (_case, product, returnUrl) => {
    expect(resolveProductReturn(config, product, returnUrl)).toBeNull();
  });
});
