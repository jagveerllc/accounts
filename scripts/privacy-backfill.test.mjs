import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { backfill } from './privacy-backfill.mjs';

test('wraps legacy digests once, separated by purpose, without passing a secret to psql', () => {
  const secret = 'b'.repeat(32);
  const legacy = createHash('sha256').update('handle:ada').digest('hex');
  const seen = new Set();
  const updated = [];
  function run(sql) {
    assert.equal(sql.includes(secret), false);
    if (sql.startsWith('WITH')) {
      updated.push(sql.match(/v1-[A-Za-z0-9_-]{43}/)[0]);
      return ['1'];
    }
    if (seen.has(sql)) return [];
    seen.add(sql);
    return [legacy];
  }
  assert.equal(backfill(secret, run), 3);
  assert.equal(new Set(updated).size, 3);
  assert.equal(updated[2], 'v1-VL8jGpNS5-8RRXPI0Hst1a2K1Q54Nod4BKQn4w5PU8o');
  assert.equal(backfill(secret, run), 0);
  assert.throws(() => backfill('short', run), /HashSecret/);
  assert.throws(() => backfill(secret, () => ['malformed']), /Unexpected result/);
});
