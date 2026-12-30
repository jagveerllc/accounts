import { testProduct } from '@/core/config/app-config.testing';
import { describeItem, itemLink } from './items';

const products = [
  testProduct('press', 'Press', {
    appUrl: 'https://read.example.org/',
    marketplace: {
      sellAt: null,
      items: [
        { type: 'poem', name: 'Poem', page: '/poetry/{id}/read' },
        { type: 'pass', name: 'Pass', page: null },
      ],
    },
  }),
  testProduct('hall', 'Hall', { appUrl: 'https://hall.example.org/' }),
];
const poem = 'title-18a8805a1d924a7ca05f84e234bc36cc';

it('links only to what a product says that people sell in it', () => {
  expect(itemLink(products, 'press', poem, 'poem')).toBe(
    'https://read.example.org/poetry/18a8805a-1d92-4a7c-a05f-84e234bc36cc/read'
  );
  expect(itemLink(products, 'press', 'title-../../admin', 'poem')).toBeNull();
  expect(itemLink(products, 'press', poem, 'pass')).toBeNull();
  expect(itemLink(products, 'press', poem, 'constructor')).toBeNull();
  expect(itemLink(products, 'press', poem, null)).toBeNull();
  expect(itemLink(products, 'hall', poem, 'poem')).toBeNull();
  expect(itemLink(products, 'other', poem, 'poem')).toBeNull();
});

it('says what something is and where', () => {
  expect(describeItem(products, 'press', 'poem')).toBe('Poem on Press');
  expect(describeItem(products, 'press', 'track')).toBe('Press');
  expect(describeItem(products, 'press')).toBe('Press');
  expect(describeItem(products, 'other', 'poem')).toBe('other');
  expect(describeItem(products)).toBe('');
});
