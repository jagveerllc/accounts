// docs/api.md lists every error code the API answers, and no others.
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import test from 'node:test';

const root = new URL('../', import.meta.url);

function answered() {
  const codes = new Set();
  for (const project of ['Api', 'Application', 'Domain', 'Infrastructure']) {
    const folder = new URL(`backend/Accounts.${project}/`, root);
    for (const file of readdirSync(folder, { recursive: true })) {
      if (!file.endsWith('.cs') || /(^|\/)(bin|obj)\//.test(file)) continue;
      const source = readFileSync(new URL(file, folder), 'utf8');
      // An exception's or a problem's arguments: the code is the only text in them without a space or a capital.
      for (const [, text] of source.matchAll(/\b(?:DomainException|WorkspaceLimitException|Problem)(?:\.\w+)?\(([^;]*)/g))
        for (const [, code] of text.matchAll(/"([a-z]+(?:-[a-z]+)*)"/g)) codes.add(code);
    }
  }
  return [...codes].sort();
}

function documented() {
  const page = readFileSync(new URL('docs/api.md', root), 'utf8');
  const codes = new Set();
  for (const table of page.split('\n\n').filter((part) => /^\| Code \| Status \|/m.test(part)))
    for (const [, cell] of table.matchAll(/^\| (`[^|]*) \|/gm))
      for (const [, code] of cell.matchAll(/`([a-z-]+)`/g)) codes.add(code);
  return [...codes].sort();
}

test('docs/api.md lists the error codes the API answers', () => {
  assert.deepEqual(documented(), answered());
});
