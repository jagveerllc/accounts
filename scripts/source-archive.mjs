// Create a private release candidate for review. No upload or history export.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, realpathSync, writeFileSync } from 'node:fs';
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';

const mandatory = ['LICENSE', 'NOTICE', 'identity/LICENSE', 'identity/NOTICE',
  'identity/password-blacklists/LICENSE.SecLists', 'scripts/installation.mjs',
  'docker/backend.Dockerfile', 'docker/frontend.Dockerfile', 'identity/Dockerfile',
  'charts/identity/Chart.yaml', 'charts/accounts/Chart.yaml'];

export function verifyFiles(entries) {
  const paths = [];
  for (const entry of entries) {
    const match = /^100(?:644|755) blob [a-f0-9]{40}\t([^\r\n\t]+)$/.exec(entry);
    if (!match) throw new Error('Unexpected Git object, submodule, link or file name');
    const name = match[1];
    if (/(^|\/)(\.env|appsettings\.Local\.json|appsettings\.extra\.json|id_rsa|id_ed25519|credentials\.json|service-account\.json)$|\.(pfx|p12|key|pem)$/i.test(name))
      throw new Error('Potentially private file in source commit. Review the tracked files before archiving.');
    paths.push(name);
  }
  if (!mandatory.every(name => paths.includes(name))) throw new Error('Missing release source, license or notice');
  return paths.sort();
}

export function pack(root, revision, destination) {
  const inside = (base, path) => {
    const rel = relative(base, path);
    return !isAbsolute(rel) && rel !== '..' && !rel.startsWith('..' + sep);
  };
  const target = resolve(destination);
  if (inside(resolve(root), target)) throw new Error('Store release files outside the repository');
  destination = join(realpathSync(dirname(target)), basename(target));
  if (inside(realpathSync(root), destination)) throw new Error('Store release files outside the repository');
  const run = (cmd, args, input) => execFileSync(cmd, args, {
    cwd: root, input, maxBuffer: 128 * 1024 * 1024, stdio: ['pipe', 'pipe', 'pipe'],
  });
  const git = (...args) => run('git', ['--no-replace-objects', ...args]);
  if (!/^[0-9a-f]{40}$/.test(revision) || git('rev-parse', '--verify', 'HEAD').toString().trim() !== revision)
    throw new Error('Expected the reviewed, full commit ID at HEAD');
  if (git('status', '--porcelain=v1', '--untracked-files=all').length)
    throw new Error('Use a clean checkout and store release files outside the repository');
  const source = verifyFiles(git('ls-tree', '-r', '-z', revision).toString().split('\0').filter(Boolean));
  for (const name of ['LICENSE', 'NOTICE']) {
    if (!git('show', revision + ':' + name).equals(git('show', revision + ':identity/' + name)))
      throw new Error('Identity distribution files differ from Accounts');
  }
  const prefix = 'accounts-' + revision;
  const tar = git('archive', '--format=tar', '--prefix=' + prefix + '/', revision);
  const names = run('tar', ['-tf', '-'], tar).toString().split('\n').filter(p => p && !p.endsWith('/')).sort();
  if (names.length !== source.length || source.some((path, index) => names[index] !== prefix + '/' + path))
    throw new Error('Archive omitted tracked content or contains unexpected entries');
  const compressed = gzipSync(tar);
  const file = prefix + '.tar.gz';
  const hash = createHash('sha256').update(compressed).digest('hex');
  mkdirSync(destination, { mode: 0o700 });
  const write = (name, data) => writeFileSync(join(destination, name), data, { flag: 'wx', mode: 0o600 });
  write(file, compressed);
  write('SHA256SUMS', hash + '  ' + file + '\n');
  return { revision, file, files: names.length, sha256: hash };
}

const script = fileURLToPath(import.meta.url);
if (process.argv[1] && resolve(process.argv[1]) === script) {
  try {
    if (process.argv.length !== 4) throw new Error('Use source-archive.mjs COMMIT NEW_DIRECTORY');
    console.log(JSON.stringify(pack(dirname(dirname(script)), process.argv[2], resolve(process.argv[3]))));
  } catch (error) {
    console.error(error.status === undefined ? error.message : 'Inspect Git, tar and the clean source checkout');
    process.exitCode = 1;
  }
}
