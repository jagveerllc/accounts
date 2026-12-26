import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test from 'node:test';
import { pack, verifyFiles } from './source-archive.mjs';

test('archive excludes history, rejects local state and keeps all tracked license and build inputs', t => {
  const tmp = mkdtempSync(join(tmpdir(), 'accounts-source-'));
  t.after(() => rmSync(tmp, { recursive: true, force: true }));
  const root = join(tmp, 'source');
  mkdirSync(root);
  const git = (...args) => execFileSync('git', args, { cwd: root }).toString().trim();
  git('init', '-q');
  const files = ['LICENSE', 'NOTICE', 'identity/LICENSE', 'identity/NOTICE',
    'identity/password-blacklists/LICENSE.SecLists', 'scripts/installation.mjs',
    'docker/backend.Dockerfile', 'docker/frontend.Dockerfile', 'identity/Dockerfile',
    'charts/identity/Chart.yaml', 'charts/accounts/Chart.yaml', 'backend/Example.cs'];
  for (const file of files) {
    mkdirSync(dirname(join(root, file)), { recursive: true });
    writeFileSync(join(root, file), 'sample');
  }
  git('add', '.');
  git('-c', 'user.email=release@example.invalid', '-c', 'user.name=Test', '-c', 'commit.gpgsign=false',
    'commit', '-qm', 'Synthetic release');
  const revision = git('rev-parse', 'HEAD');
  const out = join(tmp, 'release');
  assert.throws(() => pack(root, 'HEAD', out), /full commit/);
  assert.throws(() => pack(root, revision, join(root, 'release')), /outside the repository/);
  symlinkSync(root, join(tmp, 'alias'), 'dir');
  assert.throws(() => pack(root, revision, join(tmp, 'alias', 'release')), /outside the repository/);
  const candidate = pack(root, revision, out);
  assert.equal(candidate.files, files.length);
  assert.match(candidate.sha256, /^[a-f0-9]{64}$/);
  assert.equal(readFileSync(join(out, 'SHA256SUMS'), 'utf8'), candidate.sha256 + '  ' + candidate.file + '\n');
  assert.deepEqual(pack(root, revision, join(tmp, 'again')), candidate);
  assert.throws(() => pack(root, revision, out), /EEXIST/);
  writeFileSync(join(root, 'private.env'), 'local');
  assert.throws(() => pack(root, revision, out), /clean checkout/);
  assert.throws(() => verifyFiles(['100644 blob ' + revision + '\tsecrets/runtime.pfx']), /private/);
  assert.throws(() => verifyFiles(['120000 blob ' + revision + '\tlink']), /Git object/);
  assert.throws(() => verifyFiles([]), /Missing/);
});
