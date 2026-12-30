import { testProduct } from '@/core/config/app-config.testing';
import { describeTitle, titleLink } from './titles';

const products = [testProduct('ayrport', 'Ayrport', { appUrl: 'https://read.example.org/' })];
const title = 'title-18a8805a1d924a7ca05f84e234bc36cc';

it('links only to a title of a known app', () => {
  expect(titleLink(products, 'ayrport', title, 'poem')).toBe(
    'https://read.example.org/poetry/18a8805a-1d92-4a7c-a05f-84e234bc36cc'
  );
  expect(titleLink(products, 'ayrport', 'title-../../admin', 'poem')).toBeNull();
  expect(titleLink(products, 'other', title, 'poem')).toBeNull();
  expect(titleLink(products, 'ayrport', title, 'constructor')).toBeNull();
  expect(titleLink(products, 'ayrport', title, null)).toBeNull();
});

it('says what a title is and where', () => {
  expect(describeTitle(products, 'ayrport', 'track')).toBe('Music on Ayrport');
  expect(describeTitle(products, 'ayrport')).toBe('Ayrport');
  expect(describeTitle(products, null, 'poem')).toBe('Poem');
  expect(describeTitle(products)).toBe('');
});
