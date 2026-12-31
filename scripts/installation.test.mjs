import assert from 'node:assert/strict';
import test from 'node:test';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { build, validate, parseDocument, collectDeployments, collectDescriptors } from './installation.mjs';
import { idsOf, products } from './instances.mjs';

const read = name => JSON.parse(readFileSync(new URL('../deploy/' + name, import.meta.url)));
const example = () => read('installation.example.json');
const digest = letter => 'sha256:' + letter.repeat(64);
const lock = digest('a');
const other = { productId: 'ayrport', origin: 'https://new.example.org', port: 19000 };
function pair(productId) {
  const profile = example();
  delete profile.bundles;
  if (!products.includes(productId)) profile.billing = 'none';
  profile.releases = { [productId]: { backend: lock, frontend: lock, collab: lock, objstore: lock } };
  profile.instances = Object.fromEntries([productId, 'second'].map((id, n) => [
    id, { productId, origin: 'https://' + id + '.example.org', port: 19000 + n },
  ]));
  return profile;
}

test('an offline collection accepts a custom app alone and rejects conflicting release files', () => {
  const app = { id: 'atelier', features: ['exhibit'], limits: ['members'], meters: [], servingFeature: 'exhibit' };
  assert.deepEqual(collectDescriptors([app]), { atelier: app });
  assert.throws(() => collectDescriptors([app, { ...app }]), /Duplicate/);
  assert.throws(() => collectDescriptors([{ ...app, schemaVersion: 2 }]), /Invalid/);
  assert.throws(() => collectDescriptors([{ ...app, id: '../atelier' }]), /Invalid/);
  assert.throws(() => collectDescriptors([]), /at least one/);
});

test('every product subset runs with billing off and with Stripe', () => {
  assert.equal(products.length, 6);
  const lock = { backend: digest('a'), frontend: digest('b'), collab: digest('c'), objstore: digest('d') };
  for (let mask = 1; mask < 64; mask++) {
    const ids = products.filter((_, i) => mask & (1 << i));
    const input = example();
    delete input.bundles;
    input.instances = Object.fromEntries(ids.map((id, i) =>
      [id, { productId: id, origin: 'https://' + id + '.example.org', port: 19000 + i }]));
    input.releases = Object.fromEntries(ids.map(id => [id, lock]));
    for (const billing of ['none', 'stripe']) {
      const files = build({ ...input, billing });
      const catalog = files['catalog.json'];
      const { config } = files['accounts.values.json'];
      const { services } = files['compose.json'];
      assert.deepEqual(Object.keys(catalog.Products), ids);
      assert.deepEqual(Object.keys(catalog.ProductDescriptors), ids);
      assert.deepEqual(Object.keys(files['identity.values.json'].realm.instances), ids);
      assert.deepEqual(Object.keys(config.productLinks), ids);
      assert.deepEqual(Object.keys(files['services.json']), ids);
      assert.equal(services['check-clients'].environment.REALM_INSTANCES, ids.map(id => id + ':' + id).join(','));
      assert.equal(services.api.environment.Billing__Provider, billing);
      assert.equal(services.api.ports, undefined);
      assert.equal(catalog.InstallationId, input.installationId);
      for (const [id, product] of Object.entries(catalog.Products)) {
        const descriptor = catalog.ProductDescriptors[id];
        assert.equal(descriptor.id, id);
        assert.deepEqual([...descriptor.limits].sort(), product.RequiredLimits);
        assert.deepEqual([...descriptor.meters].sort(), Object.keys(product.Meters).sort());
        assert.deepEqual(descriptor.meterUnits ?? {},
          Object.fromEntries(Object.entries(product.Meters).map(([key, rate]) => [key, rate.Unit])));
        assert.ok(product.RequiredLimits.includes('members'));
        for (const [profile, tier] of Object.entries(product.Tiers)) {
          assert.deepEqual(Object.keys(tier.Limits).sort(), product.RequiredLimits);
          if (id === 'xygnal')
            assert.equal(tier.Limits.source_interval_hours, { free: 12, pro: 3, team: 1, enterprise: 1 }[profile]);
        }
        assert.equal(product.Tiers.team.Limits.members, null);
      }
      if (billing === 'none') assert.equal(catalog.Billing, undefined);
      else {
        const offers = Object.entries(catalog.Billing.Items);
        assert.equal(offers.length, ids.length * 4);
        for (const [key, item] of offers) {
          assert.ok(ids.includes(item.Product));
          assert.ok(key.startsWith(input.installationId + '_'));
        }
      }
      for (const id of products)
        assert.equal(services['configure-identity'].environment[id.toUpperCase() + '_REDIRECT_URIS'],
          ids.includes(id) ? JSON.stringify([input.instances[id].origin + '/auth/callback']) : undefined);
      assert.doesNotMatch(JSON.stringify(files), /jagveer\.com|pkg\.dev|stripe-mock|start-dev|dev-password/);
    }
  }
});

test('three Ayrports and Arxtic have one issuer, digest locks and a bundle of named members', () => {
  const input = example();
  const files = build(input);
  assert.deepEqual(build(structuredClone(input)), files);
  const catalog = files['catalog.json'];
  assert.deepEqual(Object.keys(catalog.Products), idsOf(input));
  assert.equal(Object.keys(catalog.Billing.Items).length, 17);
  assert.equal(catalog.Billing.Items['studio_poetry-garden_pro_monthly'].Product, 'poetry-garden');
  const bundle = catalog.Billing.Items['studio_bundle_creative-v1'];
  assert.deepEqual(bundle.Profiles, { 'poetry-garden': 'pro', 'visual-arts': 'pro' });
  assert.equal(bundle.UnitAmountUsd, 35);
  assert.equal(files['identity.values.json'].realm.instances['poetry-garden'].productId, 'ayrport');
  assert.equal(new Set(Object.values(files['services.json']).map(s => s.issuer)).size, 1);
  assert.deepEqual(files['compose.json'].services['check-clients'].environment, {
    REALM_INSTANCES: 'independent-arcade:ayrport,poetry-garden:ayrport,research:arxtic,visual-arts:ayrport',
  });
  const { api, web, identity } = files['compose.json'].services;
  const { digests } = input.images;
  assert.deepEqual([api, web, identity].map(service => service.image.split('@')[1]), [digests.backend, digests.frontend, digests.keycloak]);
  assert.equal(files['accounts.values.json'].backend.image.digest, digests.backend);
  assert.equal(files['identity.values.json'].image.digest, digests.keycloak);
  assert.equal(files['accounts.values.json'].config.links.source, input.links.source);
  assert.equal(api.environment.Links__Source, input.links.source);
  assert.equal(files['research.values.json'].config.links.source, undefined);
});

for (const product of products) test(product + ' paired deployments have disjoint credentials and data bindings', () => {
  const input = pair(product);
  input.connectors = true;
  input.instances.second.config = { instance: { name: 'Second', admission: 'approval', approvedSubjects: ['approved'] },
    operator: { subjects: ['owner'] }, features: { connectors: false } };
  const files = build(input);
  const inventory = files['deployment.json'].instances;
  const stack = files['compose.json'];
  const catalog = files['catalog.json'].Products;
  for (const field of ['release','namespace','secret','database','username','values'])
    assert.notEqual(inventory[product][field], inventory.second[field]);
  assert.equal(catalog.second.ProductId,product);
  assert.equal(catalog.second.Listed,false);
  assert.deepEqual(catalog.second.ApprovedSubjects,['approved']);
  assert.equal(files['second.values.json'].config.features.connectors,false);
  assert.equal(files[product + '.values.json'].config.features.connectors,true);
  for (const [id, deploy] of Object.entries(inventory)) {
    assert.equal(files['services.json'][id].workspaceAttribute,'workspaces_' + id);
    for (const meter of Object.keys(catalog[id].Meters)) assert.ok(meter.startsWith(id + '.'));
    const values = files[deploy.values];
    const { environment: env, networks, env_file: secrets } = stack.services[deploy.release + '-api'];
    assert.equal(values.config.instance.id,id);
    assert.equal(env.Instance__Id,id);
    assert.deepEqual([env.Accounts__Url,env.Accounts__ApiUrl,env.Accounts__Issuer],
      [input.accountOrigin,'http://accounts-api.accounts.svc.cluster.local:8080',input.identityOrigin + '/realms/jagveer']);
    assert.equal(env.Links__Support,input.links.support);
    assert.equal(env.ForwardedHeaders__ForwardLimit,'2');
    assert.equal(env.Database__Name,deploy.database);
    if (product === 'ayrport') assert.equal(env.Database__MaxPoolSize,'4');
    assert.equal(values.config.operator?.subjects.join(),
      product !== 'ayrport' ? undefined : id === 'second' ? 'owner' : '');
    assert.deepEqual(networks,[deploy.release,deploy.release + '-control']);
    assert.equal(stack.networks[networks[1]].internal,true);
    assert.deepEqual(secrets,[{ path: './secrets/' + deploy.secret + '.env', format: 'raw' }]);
    assert.ok(Object.values(deploy.images).every(image => image.endsWith('@' + lock)));
    assert.equal(JSON.stringify(values).includes('approved"'),false);
  }
});

test('ordinary sale closure preserves protected access and suspension stops it', () => {
  const input = pair('biostox');
  const config = input.instances.second.config = { commerce: { resources: { assistant: 'buy' } },
    features: { assistant: false } };
  const files = build(input);
  assert.equal(files['catalog.json'].Products.second.CommerceState,'closed');
  assert.equal(files['second.values.json'].config.features.assistant,true);
  assert.equal(files['catalog.json'].Products.biostox.CommerceState,'active');
  config.commerce.state = 'suspended';
  const emergency = build(input);
  assert.equal(emergency['second.values.json'].config.features.assistant,false);
  assert.deepEqual(emergency['second.values.json'].config.commerce.resources,{assistant:'buy'});
});

test('restricted admission unlists an instance, closes anonymous reading and needs an operator', () => {
  for (const [product, key] of [['ayrport','publicAccess'],['arxtic','publicPages']]) {
    const input = pair(product);
    input.instances.second.config = { instance: { admission: 'invite' } };
    assert.throws(() => build(input), /requires an operator/);
    input.operators = ['owner'];
    const files = build(input);
    const { [product]: open, second } = files['catalog.json'].Products;
    assert.deepEqual([open.Listed, second.Listed, second.Admission], [true, false, 'invite']);
    assert.equal(files['second.values.json'].config.features[key], false);
    assert.notEqual(files[product + '.values.json'].config.features[key], false);
    input.instances.second.config.features = { [key]: true };
    assert.equal(build(input)['second.values.json'].config.features[key], true);
  }
});

test('bad inputs fail before render, including hidden landing routes and normalized resource IDs', () => {
  for (const mutate of [
    p => { p.instances.accounts = other; }, p => { p.instances['foo-service'] = other; },
    p => { p.instances['arxtic'] = other; }, p => { p.instances.second.origin = p.instances.ayrport.origin; },
    p => { p.instances.second.port = p.instances.ayrport.port; }, p => { p.instances.second.port = 8300; },
    p => { p.releases.ayrport.backend = 'tag'; }, p => { delete p.images.digests; }, p => { p.images.version = 'latest'; },
    p => { p.instances.second.origin = 'https://name:secret@example.net'; },
    p => { p.instances.second.origin = 'https://other.example.org/path'; },
    p => { p.instances.second.gameDomain = 'example.org'; p.instances.second.storage =
      {provider:'gcs',bucket:'upload',releaseBucket:'published'}; },
    p => { p.config.branding.logo = '//example.org/logo'; }, p => { p.config.branding.theme = 'x'; },
    p => { p.config.instance.timeZone = 'not-a-zone'; }, p => { p.config.analytics = {}; },
    p => { p.config.features = { execution: false }; }, p => { p.config.navigation = { landingPage:'/games' }; },
    p => { p.config.navigation = { landingPage:'studio',hidden:['studio'] }; },
    p => { p.config.navigation = { customLinks:[{label:'L',url:'javascript:alert(1)'}] }; },
    p => { const id = 'a0000000-1111-2222-3333-000000000000';
      p.instances.second.config = {commerce:{resources:{[id]:'one',[id.toUpperCase()]:'two'}}}; },
    p => { p.instances.second.config = {commerce:{resources:{'00000000-0000-0000-0000-000000000000':'two'}}}; },
    p => { p.instances.second.config = {features:{processing:true}}; },
    p => { p.version = 1; }, p => { p.topology = 'standalone'; }, p => { p.instances = {}; },
    p => { p.instances.second.productId = 'fake'; }, p => { p.instances.second.origin = p.accountOrigin; },
    p => { p.accountOrigin = 'http://unsafe.example.org'; }, p => { p.accountOrigin = 'https://name:password@host'; },
    p => { p.identityOrigin = 'https://a.example.org:88000'; }, p => { p.billing = 'test'; },
    p => { p.stripeSecret = 'fixture'; }, p => { p.smtp.password = 'fixture'; }, p => { p.admission = 'invite'; },
    p => { p.name = 'Bad\nvalue'; }, p => { p.installationId = 'INVALID'; }, p => { delete p.accountOrigin; },
  ]) {
    const profile = pair('ayrport');
    mutate(profile);
    assert.throws(() => validate(profile), String(mutate));
  }
});

test('bug reports of every app go to one address, which only Accounts has', () => {
  const input = pair('biostox');
  assert.equal(build(input)['accounts.values.json'].config.bugReports, undefined);
  input.bugReports = 'bugs@studio.example';
  const files = build(input);
  assert.deepEqual(files['accounts.values.json'].config.bugReports, { email: input.bugReports });
  assert.equal(files['compose.json'].services.api.environment.BugReports__Email, input.bugReports);
  assert.doesNotMatch(JSON.stringify(files['biostox.values.json']), /bugs@/);
  input.bugReports = 'bugs';
  assert.throws(() => build(input), /bugReports/);
});

test('Accounts sends every email with the installation\'s prefix and footer', () => {
  const input = pair('biostox');
  input.mail = { subjectPrefix: '[Studio]', footer: 'Studio help' };
  const files = build(input);
  assert.equal(files['accounts.values.json'].config.email.subjectPrefix, '[Studio]');
  assert.equal(files['compose.json'].services.api.environment.Email__Footer, 'Studio help');
  assert.equal(files['accounts.values.json'].config.email.from, input.smtp.from);
  assert.equal(files['biostox.values.json'].config.email, undefined);
  input.mail.footer = 'one\naddress';
  assert.throws(() => build(input));
  delete input.mail;
  input.instances.second.smtp = input.smtp;
  assert.throws(() => build(input), /Unknown field/);
});

test('duplicate JSON members cannot replace settings before validation', () => {
  assert.throws(() => parseDocument('{"instances":{"a":1,"\\u0061":2}}'), /Duplicate/);
  assert.throws(() => parseDocument('{"key":[{"a":{},"a":2}]}'), /Duplicate/);
  assert.deepEqual(parseDocument('{"first":[{"id":1},{"id":2}],"second":"}"}'),{first:[{id:1},{id:2}],second:'}'});
});

test('a plain Ayrport omits catalog, game domain and worker by default', () => {
  const files = build(pair('ayrport'));
  const values = files['second.values.json'];
  assert.equal(values.config.features.delivery, true);
  assert.equal(values.config.features.publishing, true);
  assert.equal(values.config.features.processing, false);
  assert.equal(values.gameContent, undefined);
  assert.equal(values.processor, undefined);
});

test('suspending paid Ayrport delivery retains the protected mapping and reserves its inactive game domain', () => {
  const input = pair('ayrport');
  const app = input.instances.second;
  app.gameDomain = 'untrusted.example.net';
  app.storage = { provider: 'gcs', bucket: 'uploads', releaseBucket: 'published' };
  const resources = { 'a0000000-1111-2222-3333-000000000000': 'buy-game' };
  app.config = { commerce: { resources } };
  assert.equal(build(input)['second.values.json'].gameContent.rootDomain, app.gameDomain);
  app.config.commerce.state = 'suspended';
  const files = build(input);
  const values = files['second.values.json'];
  assert.equal(values.gameContent, undefined);
  assert.equal(values.config.features.delivery, false);
  assert.deepEqual(values.config.commerce.resources, resources);
  const target = files['deployment.json'].instances.second;
  assert.equal(target.gameDomain, app.gameDomain);
  for (const component of ['web','api']) {
    const env = files['compose.json'].services[target.release + '-' + component].environment;
    assert.ok(!JSON.stringify(env).includes(app.gameDomain));
  }
  input.instances.ayrport.origin = 'https://other.untrusted.example.net';
  assert.throws(() => build(input), /domain overlap/);
});

test('Caxadia anonymous social reads require explicit opt-in', () => {
  const input = pair('caxadia');
  input.instances.second.config = {instance:{visibility:'public'}};
  const files = build(input);
  assert.equal(files['caxadia.values.json'].config.instance.visibility,'private');
  assert.equal(files['second.values.json'].config.instance.visibility,'public');
  const unsupported = pair('ayrport');
  unsupported.instances.second.config = {instance:{visibility:'public'}};
  assert.throws(() => build(unsupported), /visibility-enabled/);
});

test('the generated inventory includes only the required storage and model dependencies', () => {
  for (const [product,key] of [['xygnal','research'],['biostox','assistant'],['caxadia','chat']]) {
    const input = pair(product);
    input.instances.second.config = {features:{[key]:false}};
    const inventory = build(input)['deployment.json'].instances;
    assert.ok(inventory[product].services.includes('model'));
    assert.ok(!inventory.second.services.includes('model'));
  }
  const input = pair('ayrport');
  input.instances.second.storage = {provider:'gcs',bucket:'uploads',releaseBucket:'published'};
  const inventory = build(input)['deployment.json'].instances;
  assert.ok(!inventory.ayrport.services.includes('storage'));
  assert.ok(inventory.second.services.includes('storage'));
});

test('only the trusted GCS and control-plane paths are added to generated network policies', () => {
  const input = pair('ayrport');
  input.instances.second.storage = {provider:'gcs',bucket:'uploads',releaseBucket:'published'};
  const files = build(input);
  const {extraEgress} = files['ayrport.values.json'].networkPolicy;
  assert.equal(extraEgress.length,1);
  assert.deepEqual(extraEgress[0].ports,[{protocol:'TCP',port:8080}]);
  const peer = extraEgress[0].to[0];
  assert.equal(peer.namespaceSelector.matchLabels['kubernetes.io/metadata.name'],'accounts');
  assert.equal(peer.podSelector.matchLabels['app.kubernetes.io/component'],'backend');
  const gcs = files['second.values.json'].networkPolicy.extraEgress;
  assert.equal(gcs[1].to[0].ipBlock.cidr,'169.254.169.254/32');
  const peers = files['accounts.values.json'].networkPolicy.apiIngressFrom;
  assert.deepEqual(peers.map(p => p.namespaceSelector.matchLabels['kubernetes.io/metadata.name']),
    Object.values(files['deployment.json'].instances).map(p => p.namespace));
  const jobs = pair('chaox');
  jobs.instances.second.storage = {provider:'gcs',bucket:'uploads'};
  jobs.instances.second.config = {features:{execution:true}};
  Object.assign(jobs.releases.chaox,{runtime:lock,cloudrunner:lock});
  assert.equal(build(jobs)['second.values.json'].networkPolicy.allowMetadataServer,true);
});

test('switches of an app are taken with their value', () => {
  for (const [product, name] of [['caxadia','linkPreviews'],['caxadia','push'],['arxtic','push']]) for (const on of [true,false]) {
    const input = pair(product);
    input.instances.second.config = {features:{[name]:on}};
    assert.equal(build(input)['second.values.json'].config.features[name], on);
  }
  const input = pair('biostox');
  input.instances.second.config = {features:{push:true}};
  assert.throws(() => validate(input), /Unsupported capability/);
});

test('operations inventory separates backup prefixes, scoped files and asset origins', () => {
  const profile = pair('xygnal');
  profile.config.branding.logo = '/branding/logo.svg';
  const files = build(profile);
  const {branding, backups, composeSecretFiles} = files['operations.json'];
  assert.equal(branding.second.logo,'https://second.example.org/branding/logo.svg');
  assert.equal(branding.accounts.logo,profile.accountOrigin + '/branding/logo.svg');
  assert.equal(new Set(Object.values(backups).map(b => b.prefix)).size,4);
  const second = files['deployment.json'].instances.second;
  assert.deepEqual(composeSecretFiles[second.release + '-api'], ['./secrets/' + second.secret + '.env']);
  assert.ok(!JSON.stringify(composeSecretFiles[second.release + '-api']).includes(files['deployment.json'].instances.xygnal.secret));
  assert.ok(composeSecretFiles.identity.includes('./secrets/jagveer_smtp-password'));
  profile.instances.keycloak = other;
  assert.throws(() => build(profile),/Reserved instance/);
});

test('shared settings must be safe for Accounts even if every product overrides the same key', () => {
  const input = pair('ayrport');
  input.config.branding.logo = '//outside.example/foreign.svg';
  for (const app of Object.values(input.instances)) app.config = {branding:{logo:'/local.svg'}};
  assert.throws(() => validate(input), /canonical/);
  input.config.branding.logo = '/shared.svg';
  input.releases.unknown = input.releases.ayrport;
  assert.throws(() => validate(input), /Unknown release/);
  const oversized = pair('arxtic');
  for (let n = 0; n < 255; n++) oversized.instances['instance-' + n] = other;
  assert.throws(() => validate(oversized), /field installation.instances/);
});

const presets = () => read('installation.ayrport.example.json');

test('seven Ayrports from one release keep isolated services and ordered catalogs', () => {
  const input = presets();
  const files = build(input);
  const rows = Object.values(files['deployment.json'].instances);
  assert.equal(rows.length, 7);
  for (const field of ['database','namespace','workerNamespace','secret','gameDomain']) {
    const names = rows.map(row => row[field]).filter(Boolean);
    assert.equal(new Set(names).size, names.length);
  }
  const compose = files['compose.json'].services;
  for (const row of rows) {
    const values = files[row.values];
    const config = values.config;
    const env = compose[row.release + '-api'].environment;
    const kinds = config.catalog.enabledKinds;
    assert.deepEqual(kinds, row.enabledKinds);
    assert.deepEqual(kinds.map((_, n) => env['Catalog__EnabledKinds__' + n]), kinds);
    assert.equal(env.Navigation__LandingPage, config.navigation.landingPage);
    assert.equal(Boolean(values.gameContent), kinds.some(kind => ['game','story'].includes(kind)));
    const filesRequired = kinds.some(kind => kind !== 'poem');
    assert.equal(row.services.includes('processor'), filesRequired);
    assert.equal(row.services.includes('storage'), filesRequired);
    assert.equal(row.buckets.length, filesRequired ? 2 : 0);
    assert.equal(env.Features__Processing, 'false');
    if (filesRequired) {
      assert.equal(values.processor.serviceAccount.namespace, row.workerNamespace);
      assert.equal(values.processor.image, row.images.processor);
      assert.equal(files['operations.json'].helmOnly[config.instance.id].capability, 'processing');
    }
    if (kinds.includes('story')) {
      assert.equal(config.stories.uploads, true);
      assert.equal(env.Stories__Uploads, 'false');
      assert.equal(env.Stories__Reading, 'true');
      assert.equal(env.GameDelivery__RootDomain, row.gameDomain);
    }
  }
  assert.equal(files['private-community.values.json'].config.features.publicAccess, false);
  assert.equal(files['catalog.json'].Products['private-community'].Listed, false);
});

test('reject broken story delivery, a hidden landing page, unsupported kinds and incomplete service locks', () => {
  for (const edit of [
    (a, p) => delete p.releases.ayrport.processor,
    a => delete a.gameDomain,
    a => a.gameDomain = 'example.org',
    a => delete a.storage,
    a => a.storage.releaseBucket = a.storage.bucket,
    a => a.config.features.processing = false,
    a => a.config.stories.reading = false,
    a => a.config.stories.uploads = 'false',
    a => a.config.navigation.hidden = ['stories'],
    a => a.config.catalog.enabledKinds = [],
    a => a.config.catalog.enabledKinds = ['story','story'],
    a => a.config.catalog.enabledKinds = ['unknown'],
    a => a.config.catalog.enabledKinds = ['poem'],
    (a, p) => p.config.catalog = {enabledKinds:['poem']},
  ]) {
    const input = presets();
    edit(input.instances['story-library'], input);
    assert.throws(() => build(input), String(edit));
  }
  const input = pair('arxtic');
  input.instances.second.config = {catalog:{enabledKinds:['game']}};
  assert.throws(() => validate(input), /catalog deployment/);
});

test('read-only stories keep a launch host and storage without a processing worker', () => {
  const input = presets();
  const library = input.instances['story-library'];
  library.config.stories.uploads = false;
  library.config.features = {publishing:false,processing:false};
  const files = build(input);
  assert.equal(files['story-library.values.json'].gameContent.rootDomain, library.gameDomain);
  assert.equal(files['story-library.values.json'].processor, undefined);
  delete library.gameDomain;
  assert.throws(() => build(input), /gameDomain/);
});

test('the installer, the realm scripts and the identity chart refuse the same instance names', () => {
  const file = path => readFileSync(new URL('../' + path, import.meta.url), 'utf8');
  const names = text => text.match(/[a-z][a-z-]+/g).sort();
  const installer = names(file('scripts/instances.mjs').match(/reserved = new Set\(\(([^)]+)\)/)[1]);
  assert.ok(installer.includes('keycloak'));
  for (const id of ['administrator', 'administration', 'administration-api', 'support', 'support-api']) {
    assert.ok(installer.includes(id));
    const input = pair('arxtic');
    input.instances[id] = input.instances.second;
    delete input.instances.second;
    assert.throws(() => validate(input), /Reserved/);
  }
  assert.deepEqual(names(file('identity/realm/scripts/instances.sh').match(/^ +(account\|.+)\|\*-service/m)[1]), installer);
  assert.deepEqual(names(file('charts/identity/templates/_helpers.tpl').match(/\$reserved := list (.+) }}/)[1]), installer);
});

test('a minimum age asks new accounts to agree to the terms, however it is installed', () => {
  const input = example();
  const asked = value => {
    const files = build(value);
    const { environment } = Object.values(files['compose.json'].services).find(s => s.environment?.REALM_DISPLAY_NAME);
    return { values: files['identity.values.json'].realm.terms, compose: environment.TERMS_ENABLED && environment };
  };
  assert.deepEqual(asked(input), { values: undefined, compose: undefined });
  const { values, compose } = asked({ ...input, minimumAge: 16 });
  assert.deepEqual(values, { termsUrl: input.links.terms, privacyUrl: input.links.privacy, minimumAge: 16 });
  assert.equal(compose.TERMS_URL, input.links.terms);
  assert.equal(compose.PRIVACY_URL, input.links.privacy);
  assert.equal(compose.MINIMUM_AGE, '16');
  assert.throws(() => validate({ ...input, minimumAge: '18' }), /minimumAge/);
});

test('optional independent Administration and Support deployment carries no app or provider secrets', () => {
  const input = example();
  assert.equal(build(input)['administration.values.json'], undefined);
  assert.equal(build(input)['identity.values.json'].realm.administration, undefined);
  const admin = input.administration = {
    operatorOrigin: 'https://operators.example.org', supportOrigin: 'https://help.example.org',
    internalOrigin: 'https://operations.internal.example.org', fallbackEmail: 'help@example.org',
    source: 'https://source.example.org/cooperative/administration/v1', digest: digest('d'),
    reviewers: ['first-reviewer', 'second-reviewer', 'reader'], specialists: ['first-reviewer', 'second-reviewer'],
    custodians: ['second-reviewer'], memberSignIn: true,
  };
  const files = build(input);
  const { services } = files['compose.json'];
  const support = files['administration-support.template.json'];
  assert.equal(support.Support.Public, true);
  assert.equal(support.Support.MemberClientId, 'support');
  assert.equal(support.Support.FallbackEmail, admin.fallbackEmail);
  assert.deepEqual(support.Support.Queues.map(q => q.Id), ['general', ...idsOf(input)]);
  // Both ways to install turn on the realm's clients at the same origins.
  const realm = value => ({ values: build(value)['identity.values.json'].realm.administration,
    variables: build(value)['compose.json'].services['configure-identity'].environment });
  assert.deepEqual(realm(input).values, { consoleUrl: admin.operatorOrigin, supportUrl: admin.supportOrigin });
  assert.equal(realm(input).variables.ADMINISTRATOR_ENABLED, 'true');
  assert.equal(realm(input).variables.ADMINISTRATOR_REDIRECT_URIS, JSON.stringify([admin.operatorOrigin + '/']));
  assert.equal(realm(input).variables.SUPPORT_ROOT_URL, admin.supportOrigin);
  const values = files['administration.values.json'];
  assert.deepEqual(values.support, { enabled: true, hostnames: ['help.example.org'] });
  assert.deepEqual(values.httpRoute.hostnames, ['operators.example.org']);
  assert.equal(values.backend.image.digest, admin.digest);
  assert.equal(values.config.administration.authority, input.identityOrigin + '/realms/jagveer');
  assert.deepEqual(values.config.support.queues[0], { id: 'general', name: 'General support', reviewers: admin.reviewers,
    specialists: admin.specialists, custodians: admin.custodians });
  assert.equal(values.config.support.public, undefined);
  const hidden = structuredClone(input);
  for (const instance of Object.values(hidden.instances)) instance.listed = false;
  const publicQueues = build(hidden)['administration-support.template.json'].Support.Queues;
  assert.deepEqual(publicQueues, [{ Id: 'general', Name: 'General support' }]);
  assert.deepEqual(build(hidden)['administration-support.template.json'].Support.HistoryOnly, idsOf(input));
  assert.deepEqual(build(hidden)['administration.values.json'].config.support.historyOnly, idsOf(input));
  hidden.administration.memberSignIn = false;
  assert.deepEqual(realm(hidden).values, { consoleUrl: admin.operatorOrigin, supportUrl: '' });
  assert.equal(realm(hidden).variables.SUPPORT_ENABLED, undefined);
  assert.equal(build(hidden)['administration-support.template.json'].Support.HistoryOnly, undefined);
  for (const config of [
    { links: { support: admin.internalOrigin + '/secret' } },
    { navigation: { customLinks: [{ label: 'Staff', url: admin.operatorOrigin + '/desk' }] } },
  ]) {
    const forbidden = structuredClone(input);
    forbidden.instances[idsOf(input)[0]].config = config;
    assert.throws(() => build(forbidden), /Private Administration link/);
  }
  assert.doesNotMatch(JSON.stringify(support), /first-reviewer|operators.example|internal.example|assword|erviceKey/);
  assert.equal(files['administration-operator.template.json'].Support.Queues[0].Specialists.length, 2);
  assert.equal(files['operations.json'].administration.clients.length, 2);
  assert.deepEqual(services['administration-operator'].ports, ['127.0.0.1:5290:8080', '127.0.0.1:5292:8081']);
  assert.equal(files['operations.json'].backups.administration.database, 'administration');
  for (const name of ['migrate', 'operator', 'support']) {
    const job = services['administration-' + name];
    assert.equal(job.volumes[0].source, './secrets/administration-' + name + '.json');
    assert.equal(job.image, input.images.registry + '/images/administration-backend@' + admin.digest);
    assert.equal(job.environment.ADMINISTRATION_SURFACE, name === 'support' ? 'support' : 'operator');
    assert.deepEqual(job.networks, ['administration-' + name]);
  }
  for (const change of [
    { specialists: ['first-reviewer', 'visitor'] }, { custodians: [] },
    { supportOrigin: input.accountOrigin }, { internalOrigin: admin.operatorOrigin },
    { operatorOrigin: admin.supportOrigin + ':8443' }, { reviewers: ['same', 'same'] },
    { supportOrigin: 'http://example.org' }, { digest: 'latest' }, { serviceKey: 'secret' },
    { supportOrigin: input.instances[idsOf(input)[0]].origin },
  ]) assert.throws(() => build({ ...input, administration: { ...admin, ...change } }));
});

test('deployment profiles are data, cannot override bundled IDs or inject settings', () => {
  const profiles = read('profiles.example.json');
  const app = profiles.atelier;
  const input = pair('atelier');
  assert.deepEqual(collectDeployments([app.deployment]), { atelier: app.deployment });
  assert.throws(() => collectDeployments([app.deployment, app.deployment]), /duplicate/);
  assert.throws(() => build(input), /Unknown release/);
  assert.throws(() => build(input, { ...profiles, arxtic: app }), /Invalid deployment/);
  for (const edit of [
    a => a.deployment.id = 'another',
    a => a.descriptor.id = 'another',
    a => a.deployment.schemaVersion = 2,
    a => a.deployment.topology = 'image://unsafe',
    a => a.deployment.environment = { Administration__Enabled: true },
    a => a.deployment.command = ['/bin/bash'],
    a => a.deployment.legacyOperatorSubjects = true,
    a => a.deployment.requiredServices.push('shell'),
    a => a.deployment.worker = 'true',
    a => a.deployment.capabilities['__bad'] = { requires: [], services: [] },
    a => a.deployment.capabilities.publicExhibits.requires = ['undeclared'],
    a => a.deployment.capabilities.publicExhibits.requires = ['publicExhibits'],
    a => a.deployment.capabilities.execution = { requires: [], services: ['cloudrunner'] },
    a => a.deployment.capabilities.eXecution = { requires: [], services: [] },
    a => a.deployment.defaults = { processing: true },
    a => a.descriptor.connectorScopes[0].scope = 'another.read',
    a => a.descriptor.connectorScopes[0].label = '${TOKEN}',
    a => a.tiers.team.Features.push('undeclared'),
    a => delete a.tiers.free.Limits.members,
    a => a.descriptor.limits.push('usage'),
    a => a.tiers.pro.Limits.members = 'unlimited',
    a => delete a.freeEnabled,
  ]) {
    const invalid = structuredClone(profiles);
    edit(invalid.atelier);
    assert.throws(() => build(input, invalid), /Invalid deployment/, String(edit));
  }
});

test('a new product can say what people sell in it', () => {
  const profiles = read('profiles.example.json');
  const print = { type: 'print', name: 'Print', page: '/prints/{id}/view', taxCode: 'txcd_10501000' };
  const render = marketplace => {
    profiles.atelier.descriptor.marketplace = marketplace;
    return build(pair('atelier'), profiles)['catalog.json'].ProductDescriptors.atelier.marketplace;
  };
  const sold = { sellAt: '/studio/new', items: [print, { type: 'etching', name: 'Etching' }] };
  assert.deepEqual(render(sold), sold);
  for (const wrong of [
    null, {}, { items: [] }, { ...sold, fee: 1 }, { ...sold, sellAt: 'https://elsewhere.example' }, { ...sold, sellAt: '//elsewhere.example' },
    { items: [print, print] }, { items: [{ type: 'print' }] }, { items: [{ ...print, type: 'A print' }] }, { items: [{ ...print, name: ' ' }] },
    { items: [{ ...print, page: '/prints' }] }, { items: [{ ...print, page: '/prints/{id}/{id}' }] }, { items: [{ ...print, page: '//x/{id}' }] },
    { items: [{ ...print, taxCode: '10501000' }] }, { items: [{ ...print, price: 1 }] },
  ]) assert.throws(() => render(wrong), /Invalid deployment/, JSON.stringify(wrong));
});

test('a seventh product renders two isolated bindings alongside the originals', t => {
  const input = pair('atelier');
  input.instances['gallery-two'] = input.instances.second;
  delete input.instances.second;
  input.instances['gallery-two'].config = {
    instance: { admission: 'invite' }, operator: { subjects: ['gallery-owner'] },
  };
  for (const [i, id] of products.entries()) {
    input.instances[id] = { productId: id, origin: 'https://' + id + '.example.org', port: 19400 + i };
    input.releases[id] = { ...input.releases.atelier };
  }
  const cwd = fileURLToPath(new URL('../', import.meta.url));
  const temp = mkdtempSync(join(tmpdir(), 'installer-'));
  t.after(() => rmSync(temp, { recursive: true, force: true }));
  const file = join(temp, 'input.json'), dest = join(temp, 'out');
  writeFileSync(file, JSON.stringify(input));
  execFileSync(process.execPath, ['scripts/installation.mjs','--profiles','deploy/profiles.example.json',
    'render',file,dest], { cwd });
  const rendered = file => readFileSync(join(dest, file), 'utf8');
  const data = file => JSON.parse(rendered(file));
  const realm = rendered('jagveer.yaml');
  const inventory = data('deployment.json').instances;
  const catalog = data('catalog.json');
  const { services } = data('compose.json');
  assert.equal(Object.keys(catalog.ProductDescriptors).length, 7);
  assert.equal(Object.keys(catalog.Products).length, 8);
  assert.deepEqual(data('identity.values.json').realm.additionalProducts, ['atelier']);
  assert.equal(services['check-clients'].environment.REALM_ADDITIONAL_PRODUCTS, 'atelier');
  assert.equal(catalog.Products['gallery-two'].Listed, false);
  assert.equal(data('gallery-two.values.json').config.features.publicExhibits, false);
  assert.equal(data('atelier.values.json').config.features.publicExhibits, undefined);
  assert.deepEqual(data('appsettings.extra.json'), {});
  assert.equal(catalog.Billing, undefined);
  assert.equal((realm.match(/claim.name: caxadia_actor/g) ?? []).length, 1);
  const first = inventory.atelier, second = inventory['gallery-two'];
  for (const field of ['release','namespace','database','username','secret'])
    assert.notEqual(first[field], second[field]);
  for (const id of ['atelier', 'gallery-two']) {
    const { release } = inventory[id];
    assert.equal(services[release + '-worker'].environment.App__Role, 'worker');
    assert.equal(services[release + '-api'].environment.Instance__Id, id);
    assert.equal(data(id + '.values.json').config.operator, undefined);
    assert.equal(catalog.Products[id].ProductId, 'atelier');
    assert.deepEqual(catalog.Products[id].Tiers.free, { Features: ['exhibit'], Limits: { members: 3 } });
    for (const line of ['clientId: "' + id + '"', 'clientId: ' + id + '-service',
      'included.client.audience: "' + id + '"', 'user.attribute: workspaces_' + id])
      assert.equal(realm.split('\n').filter(l => l.trim().endsWith(line)).length, 1, line);
  }
  // Optional pinned binary for the two control-plane charts.
  if (process.env.HELM) for (const chart of ['accounts', 'identity']) {
    const output = execFileSync(process.env.HELM, ['template', chart, 'charts/' + chart, '-f',
      join(dest, chart + '.values.json')], { cwd, encoding: 'utf8' });
    assert.match(output, /gallery-two/);
  }
});

test('new products advertise only registered operations with approved consent warnings', () => {
  const input = pair('atelier');
  input.connectors = true;
  const profiles = read('profiles.example.json');
  const descriptor = profiles.atelier.descriptor;
  const readScope = descriptor.connectorScopes[0];
  for (const warning of ['publish','share-views']) {
    descriptor.connectorScopes = [readScope, { scope: 'atelier.issue', label: 'Issue exhibits', warning }];
    const files = build(input, profiles);
    assert.equal(files['catalog.json'].ProductDescriptors.atelier.connectorScopes[1].warning, warning);
    assert.equal(files['atelier.values.json'].config.features.connectors, true);
  }
  for (const warning of [false, null, 'share', 'PUBLISH', '']) {
    descriptor.connectorScopes[1].warning = warning;
    assert.throws(() => build(input, profiles), /Invalid deployment/);
  }
  for (const empty of [[], undefined]) {
    if (empty) descriptor.connectorScopes = empty;
    else delete descriptor.connectorScopes;
    const files = build(input, profiles);
    assert.equal(files['accounts.values.json'].config.connectors.enabled, false);
    assert.equal(files['catalog.json'].Products.atelier.ConnectorsEnabled, false);
    assert.equal(files['second.values.json'].config.features.connectors, false);
    input.instances.second.config = { features: { connectors: true } };
    assert.throws(() => build(input, profiles), /declared product scopes/);
    delete input.instances.second.config;
  }
  const mixed = example();
  Object.assign(mixed.instances, input.instances);
  Object.assign(mixed.releases, input.releases);
  mixed.connectors = true;
  const files = build(mixed, profiles);
  assert.equal(files['accounts.values.json'].config.connectors.enabled, true);
  assert.equal(files['catalog.json'].Products.atelier.ConnectorsEnabled, false);
  assert.equal(files['catalog.json'].Products.research.ConnectorsEnabled, true);
});

function pricedAtelier() {
  const input = pair('atelier');
  input.billing = 'stripe';
  input.bundles = {
    gallery: { name: 'Both galleries', instanceIds: ['atelier','second'], tier: 'pro', interval: 'monthly',
      amountCents: 1250, includedCents: 100 },
  };
  return input;
}

test('an invite-only mapped instance never opens anonymous reading to preserve purchases', () => {
  const input = pricedAtelier();
  const profiles = read('profiles.example.json');
  const profile = profiles.atelier.deployment;
  const config = input.instances.second.config = {
    instance: { admission: 'invite' }, operator: { subjects: ['owner'] },
    features: { publicExhibits: false }, commerce: { resources: { publicExhibits: 'pass' } },
  };
  for (const key of ['publicExhibits', 'publicexhibits']) {
    profile.resource = key;
    assert.throws(() => build(input, profiles), /Invalid deployment/);
  }
  profile.resource = 'viewExhibits';
  profile.capabilities.viewExhibits = { requires: [], services: [] };
  config.commerce.resources = { viewExhibits: 'pass' };
  config.features.viewExhibits = true;
  const files = build(input, profiles);
  assert.equal(files['second.values.json'].config.features.publicExhibits, false);
  const { release } = files['deployment.json'].instances.second;
  for (const role of ['api','worker'])
    assert.equal(files['compose.json'].services[release + '-' + role].environment.Features__PublicExhibits, 'false');
  profile.capabilities.viewExhibits.requires = ['publicExhibits'];
  assert.throws(() => build(input, profiles), /Disabled dependency/);
});

test('a resource mapping cannot opt in to execution, processing or arbitrary disabled operations', () => {
  const input = pricedAtelier();
  const profiles = read('profiles.example.json');
  const profile = profiles.atelier.deployment;
  const config = input.instances.second.config = {};
  for (const key of ['execution','processing','publishing','apiKeys','connectors','manageSecrets']) {
    const deployment = structuredClone(profile);
    deployment.resource = key;
    deployment.capabilities[key] = { requires: [], services: [] };
    if (key === 'execution') {
      delete deployment.worker;
      deployment.topology = 'execution';
      deployment.defaults = { execution: false };
      deployment.capabilities.execution.services = ['cloudrunner','storage'];
      Object.assign(input.releases.atelier, { cloudrunner: lock, runtime: lock });
    }
    profiles.atelier.deployment = deployment;
    config.commerce = { resources: { [key]: 'pass' } };
    config.features = { [key]: false };
    assert.throws(() => build(input, profiles), /Invalid deployment|Mapped resource is disabled/);
  }
  config.commerce.state = 'suspended';
  assert.equal(build(input, profiles)['second.values.json'].config.features.manageSecrets, false);
});

test('Stripe requires offers and accepts a priced custom-only bundle or a mixed catalog', () => {
  const input = pair('atelier');
  input.billing = 'stripe';
  const profiles = read('profiles.example.json');
  assert.throws(() => validate(input, profiles), /Stripe requires at least one billing item/);
  assert.throws(() => build(input, profiles), /Stripe requires at least one billing item/);
  const priced = build(pricedAtelier(), profiles);
  const { Items } = priced['catalog.json'].Billing;
  assert.deepEqual(Object.keys(Items), ['studio_bundle_gallery']);
  assert.equal(Items.studio_bundle_gallery.UnitAmountUsd, 12.5);
  assert.deepEqual(Items.studio_bundle_gallery.Profiles, { atelier: 'pro', second: 'pro' });
  const mixed = example();
  Object.assign(mixed.instances, input.instances);
  Object.assign(mixed.releases, input.releases);
  const files = build(mixed, profiles);
  assert.deepEqual(files['catalog.json'].Billing, build(example())['catalog.json'].Billing);
  assert.equal(files['catalog.json'].Products.second.ProductId, 'atelier');
});
