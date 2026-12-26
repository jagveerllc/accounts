// Offline, bounded backfill for pre-HMAC installations. psql receives digests only.
import { spawnSync } from 'node:child_process';
import { createHmac } from 'node:crypto';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const tables = [
  ['InvitedAddresses', 'AddressHash', 'invitation'],
  ['DeletedAccountUsages', 'AddressHash', 'usage'],
  ['Handles', 'Name', 'handle'],
];

function query(input) {
  const { Privacy__HashSecret: _, ...env } = process.env;
  const result = spawnSync('psql', ['-X', '-qAt', '-v', 'ON_ERROR_STOP=1'], { env, input, encoding: 'utf8' });
  if (result.status !== 0) throw new Error('psql failed. Check connectivity, database permissions and key conflicts.');
  return result.stdout.trim().split('\n').filter(Boolean);
}

export function backfill(secret, run = query) {
  if (!secret || secret.trim().length < 32) throw new Error('Set Privacy__HashSecret to the active key.');
  const key = createHmac('sha256', secret).update('accounts/privacy/v1').digest();
  let changed = 0;
  for (const [table, column, purpose] of tables) {
    for (;;) {
      const page = run(`SELECT "${column}" FROM "${table}" WHERE "${column}" ~ '^[0-9a-f]{64}$' ORDER BY "${column}" LIMIT 500;`);
      if (!page.length) break;
      const pairs = page.map(digest => {
        if (!/^[0-9a-f]{64}$/.test(digest)) throw new Error('Unexpected result from psql.');
        const hashed = createHmac('sha256', key).update(purpose + ':' + digest).digest('base64url');
        return `('${digest}', 'v1-${hashed}')`;
      });
      const [count] = run(`WITH updated AS (
        UPDATE "${table}" SET "${column}" = v.replacement FROM (VALUES ${pairs.join(',')}) AS v(original, replacement)
        WHERE "${column}" = v.original RETURNING 1
      ) SELECT count(*) FROM updated;`);
      if (Number(count) !== page.length) throw new Error('Unexpected update count. Pause writes before continuing.');
      changed += page.length;
    }
  }
  return changed;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  if (process.argv[2] !== '--apply' || !process.env.PGDATABASE) {
    throw new Error('Set PGDATABASE and run node scripts/privacy-backfill.mjs --apply during a maintenance window.');
  }
  console.log(`Protected ${backfill(process.env.Privacy__HashSecret)} legacy records.`);
}
