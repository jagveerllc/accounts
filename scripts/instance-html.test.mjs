// Run with node --test scripts/instance-html.test.mjs in an Accounts checkout.
// Sibling checkouts exercise the same startup script against each product's own HTML.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const accounts = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
for (const app of ['accounts', 'arxtic', 'biostox', 'chaox', 'caxadia', 'ayrport', 'xygnal']) {
  const checkout = app === 'accounts'
    ? accounts
    : process.env[app.toUpperCase() + '_DIR'] || path.join(accounts, '..', app);
  const shell = path.join(checkout, 'spa', app, 'src', 'index.html');
  const startup = path.join(checkout, 'docker/nginx/entrypoint/40-instance.sh');
  test(app + ' provides safe instance metadata before Angular boots', {
    skip: app !== 'accounts' && !existsSync(shell),
  }, (t) => {
    const dir = mkdtempSync(path.join(tmpdir(), 'instance-html-'));
    t.after(() => rmSync(dir, { recursive: true }));
    const render = (settings) => {
      execFileSync('sh', [startup, shell, dir], { env: { PATH: process.env.PATH, ...settings } });
      return readFileSync(path.join(dir, 'index.html'), 'utf8');
    };
    const original = readFileSync(shell, 'utf8');
    assert.equal(render({}), original);
    const branded = render({
      INSTANCE_NAME: 'Poetry & Arts <title>',
      INSTANCE_DESCRIPTION: '"News" & words',
      INSTANCE_FAVICON: '/assets/leaf.svg',
      INSTANCE_SOCIAL_IMAGE: '/leaf.png',
      INSTANCE_ORIGIN: 'https://poetry.example/',
    });
    assert.equal(branded.match(/<title>/g)?.length, 1);
    assert.equal(branded.match(/name="description"/g)?.length, 1);
    assert.equal(branded.match(/rel="icon"/g)?.length, 1);
    assert.ok(branded.includes('<title>Poetry &amp; Arts &lt;title&gt;</title>'));
    assert.ok(branded.includes('property="og:description" content="&quot;News&quot; &amp; words"'));
    assert.ok(branded.includes('property="og:image" content="https://poetry.example/leaf.png"'));
    assert.ok(branded.includes('rel="icon" href="/assets/leaf.svg"'));
    const placeholder = '<p role="status" class="instance-loading">Loading Poetry &amp; Arts &lt;title&gt;…</p>';
    assert.ok(branded.includes(placeholder));
    assert.equal(branded.replace(placeholder, '').split('</head>')[1], original.split('</head>')[1]);
    const unsafe = render({
      INSTANCE_NAME: 'Example',
      INSTANCE_FAVICON: '//untrusted.example/icon.svg',
      INSTANCE_SOCIAL_IMAGE: '/../private.png',
      INSTANCE_ORIGIN: 'https://poetry.example',
    });
    assert.doesNotMatch(unsafe, /untrusted\.example|private\.png/);
    assert.equal(render({}), original);
  });
}
