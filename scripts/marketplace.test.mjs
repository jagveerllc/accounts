import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { configureMarketplace } from './marketplace.mjs';
import { build } from './installation.mjs';
import { products } from './instances.mjs';

const json = name => JSON.parse(readFileSync(new URL('../deploy/' + name + '.example.json', import.meta.url), 'utf8'));
function candidate(id = 'ayrport') {
  const policy = json('marketplace');
  const { bundles, ...settings } = json('installation');
  const lock = settings.releases.arxtic;
  Object.assign(settings, { installationId: policy.InstallationId,
    releases: { [id]: { ...lock, objstore: lock.collab } },
    instances: { [id]: { productId: id, origin: 'https://app.example.org', port: 18400 } } });
  for (const offer of Object.values(policy.Offers)) offer.Product = id;
  return { files: build(settings), policy };
}

test('independent marketplace defaults off and configures exactly the selected app', () => {
  for (const product of products) {
    const { files, policy } = candidate(product);
    configureMarketplace(files,policy);
    const web = files['compose.json'].services.web.environment;
    assert.equal(web.CSP_MARKETPLACE, undefined);
    assert.equal(files['appsettings.extra.json'].Marketplace.Enabled, false);
    Object.assign(policy, { Enabled: true, AcceptOrders: true, PlatformAccount: 'acct_demo', PublishableKey: 'pk_test_demo' });
    policy.Offers.support.Enabled = true;
    policy.Routes[1].Approved = true;
    policy.Routes[1].Evidence = 'sandbox approval';
    configureMarketplace(files,policy);
    assert.equal(web.CSP_MARKETPLACE, 'on');
    assert.deepEqual(files['accounts.values.json'].config.extraAppSettings, files['appsettings.extra.json']);
  }
});

test('rejects invalid bindings, skews, route assumptions and amounts', () => {
  for (const change of [
    p => p.Offers.story.Product = 'chaox',
    p => p.Live = true,
    p => p.AcceptOrders = true,
    p => p.Enabled = true,
    p => p.Unrecognized = true,
    p => p.Offers.story.Revision = 0,
    p => p.Offers.support.Amount = 0.1,
    p => p.Offers.support.Amount = 99,
    p => p.TipFees.usd.BasisPoints = 10000,
    p => p.SaleFees.usd.Minimum = 2000,
    p => p.InstallationId = 'other',
    p => p.Routes[0].Approved = true,
    p => p.Routes.push(p.Routes[0]),
    p => p.Routes[1].BankCountry = 'US',
    p => Object.assign(p.Routes[1], { Approved: true, Evidence: 'test', FullAgreement: false }),
    p => Object.assign(p.Routes[1], { Approved: true, Evidence: 'test', MaxDelayDays: 1 }),
    p => Object.assign(p.Routes[1], { Approved: true, Evidence: 'test', BankCountry: 'ZZ', CreatorCountry: 'ZZ' }),
  ]) {
    const { files, policy } = candidate();
    change(policy);
    assert.throws(() => configureMarketplace(files,policy), /Invalid marketplace/);
  }
});

test('a sale requires a matching resource on the exact instance, tips confer no rights', () => {
  const settings = json('installation');
  const policy = json('marketplace');
  policy.InstallationId = settings.installationId;
  for (const offer of Object.values(policy.Offers)) offer.Product = 'poetry-garden';
  policy.Offers.support.Enabled = true;
  configureMarketplace(build(settings),policy);
  const commerce = {resources:{'a0000000-1111-2222-3333-000000000000':'story_one'}};
  settings.instances['visual-arts'].config.commerce = commerce;
  policy.Offers.story.Enabled = true;
  assert.throws(() => configureMarketplace(build(settings),policy), /instance resource mapping/);
  settings.instances['poetry-garden'].config.commerce = commerce;
  const files = build(settings);
  configureMarketplace(files,policy);
  assert.equal(files['appsettings.extra.json'].Marketplace.Offers.story.Product,'poetry-garden');
});

test('creator applications require a selected installation, an approved route and versioned HTTPS terms', () => {
  const {files, policy} = candidate();
  const legacy = { ...policy };
  for (const key of ['CreatorMarketplace','CreatorProducts','CreatorTerms','CreatorTermsUrl']) delete legacy[key];
  configureMarketplace(files, legacy);
  Object.assign(policy, { Enabled: true, CreatorMarketplace: true, CreatorProducts: ['ayrport'],
    PlatformAccount: 'acct_demo', PublishableKey: 'pk_test_demo', Offers: {} });
  Object.assign(policy.Routes[0], { Approved: true, Evidence: 'tested' });
  configureMarketplace(files, policy);
  assert.deepEqual(files['accounts.values.json'].config.extraAppSettings.Marketplace.CreatorProducts, ['ayrport']);
  for (const change of [
    p => p.CreatorProducts = [], p => p.CreatorProducts.push('ayrport'), p => p.CreatorProducts = ['unknown'],
    p => p.CreatorTermsUrl = 'http://example.org/', p => p.CreatorTerms = '', p => p.Routes[0].Approved = false,
  ]) {
    const altered = structuredClone(policy);
    change(altered);
    assert.throws(() => configureMarketplace(files, altered), /creator/);
  }
  const { files: chaox } = candidate('chaox');
  assert.throws(() => configureMarketplace(chaox, { ...policy, CreatorProducts: ['chaox'] }), /marketplace\.items/);
  chaox['catalog.json'].ProductDescriptors.chaox.marketplace = { items: [{ type: 'model', name: 'Model' }] };
  configureMarketplace(chaox, { ...policy, CreatorProducts: ['chaox'] });
  configureMarketplace(files, { ...policy, Live: true, PublishableKey: 'pk_live_demo' });
  assert.equal(files['accounts.values.json'].config.extraAppSettings.Marketplace.Live, true);
  const pin = { Terms: policy.CreatorTerms, BasisPoints: 1000, MinimumCents: 99, MaximumCents: 19999,
    PayoutCents: 2500, HoldDays: 14, RefundDays: 14 };
  configureMarketplace(files, { ...policy, ExpectedCreatorPolicy: pin });
  assert.deepEqual(files['accounts.values.json'].config.extraAppSettings.Marketplace.ExpectedCreatorPolicy, pin);
  for (const patch of [{ Terms: 'wrong' }, { HoldDays: 5 }, { MinimumCents: 50.5 }, { BasisPoints: 6000 }])
    assert.throws(() => configureMarketplace(files, { ...policy, ExpectedCreatorPolicy: { ...pin, ...patch } }), /creator policy/);
});

test('names every app that Accounts has to ask before a checkout', () => {
  const asked = (id, change) => {
    const { files, policy } = candidate(id);
    Object.assign(policy, { Enabled: true, AcceptOrders: true, PlatformAccount: 'acct_demo', PublishableKey: 'pk_test_demo' });
    for (const route of policy.Routes) Object.assign(route, { Approved: true, Evidence: 'tested' });
    files['installation.json'].instances[id].config = { commerce: { resources: { one: 'story_one' } } };
    change(policy);
    return configureMarketplace(files, policy)['operations.json'].deliveryChecks;
  };
  assert.deepEqual(asked('ayrport', p => p.Offers.story.Enabled = true), ['ayrport']);
  assert.deepEqual(asked('ayrport', p => p.Offers.membership.Enabled = true), ['ayrport']);
  assert.deepEqual(asked('ayrport', p => Object.assign(p, { CreatorMarketplace: true, CreatorProducts: ['ayrport'] })), ['ayrport']);
  // A tip gives nothing to deliver, Chaox has no works to sell, and without orders nobody is asked.
  assert.equal(asked('ayrport', p => p.Offers.support.Enabled = true), undefined);
  assert.equal(asked('chaox', p => p.Offers.story.Enabled = true), undefined);
  assert.equal(asked('ayrport', p => { p.Offers.story.Enabled = true; p.AcceptOrders = false; }), undefined);
});
