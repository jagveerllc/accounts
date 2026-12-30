// Closed vocabulary. Releases can select existing workload layouts, never
// commands, images, paths, environment variables, templates or network rules.
import { read } from './installation-json.mjs';

const check = ok => { if (!ok) throw new Error('Invalid deployment profile'); };
const object = value => value && typeof value === 'object' && !Array.isArray(value);
const exact = (obj, names) => check(object(obj) && Object.keys(obj).every(key => names.includes(key)));
const list = (values, accepts) => Array.isArray(values) && values.length <= 128 &&
  values.every(accepts) && values.length === new Set(values).size;
const identifier = id => typeof id === 'string' && /^[a-z]([a-z0-9-]{0,30}[a-z0-9])?$/.test(id);
const key = name => typeof name === 'string' && /^[a-z][a-z0-9_-]{0,39}$/.test(name) &&
  !['prototype','constructor','usage'].includes(name) && !name.includes('__');
const feature = name => typeof name === 'string' && /^[a-z][A-Za-z0-9]{0,39}$/.test(name) &&
  !['prototype','constructor'].includes(name);
const core = ['api','web','database'];

export function validateDeployment(id, profile) {
  exact(profile, ['id','schemaVersion','topology','legacyOperatorSubjects','worker','visibility','s3','anonymous','resource',
    'requiredServices','capabilities','defaults']);
  const { topology, requiredServices, capabilities, defaults = {}, anonymous, resource } = profile;
  check(identifier(id) && profile.id === id && profile.schemaVersion === 1 &&
    ['standard','catalog','execution'].includes(topology));
  for (const field of ['worker','visibility','s3'])
    check(profile[field] === undefined || (typeof profile[field] === 'boolean' && topology === 'standard'));
  check(list(requiredServices, s => [...core,'collab','storage'].includes(s)) &&
    core.every(s => requiredServices.includes(s)) && (topology === 'standard' || !requiredServices.includes('collab')));
  check(object(capabilities) && Object.hasOwn(capabilities, 'connectors'));
  const names = Object.keys(capabilities);
  const declared = name => Object.hasOwn(capabilities, name);
  check(list(names, feature) && new Set(names.map(name => name.toLowerCase())).size === names.length);
  // .NET binds configuration keys case-insensitively.
  const guarded = ['execution','processing','delivery','publishing'];
  check(names.every(name => !guarded.includes(name.toLowerCase()) || name === name.toLowerCase()));
  const visiting = new Set(), done = new Set();
  function visit(name) {
    if (done.has(name)) return;
    check(!visiting.has(name));
    visiting.add(name);
    const rule = capabilities[name];
    exact(rule, ['requires','services']);
    check(list(rule.requires, value => feature(value) && declared(value)) &&
      list(rule.services, value => ['accounts','model','storage','collab','cloudrunner','processor'].includes(value)));
    check(!rule.services.includes('collab') || requiredServices.includes('collab'));
    check(rule.services.includes('processor') === (name === 'processing') &&
      rule.services.includes('cloudrunner') === (name === 'execution'));
    rule.requires.forEach(visit);
    visiting.delete(name);
    done.add(name);
  }
  names.forEach(visit);
  check(object(defaults) && Object.entries(defaults).every(([name, value]) =>
    declared(name) && name !== 'connectors' && typeof value === 'boolean'));
  check(anonymous === undefined || (feature(anonymous) && declared(anonymous) && anonymous !== 'connectors'));
  if (resource !== undefined) {
    check(feature(resource));
    const name = resource.toLowerCase();
    // A protected resource must never double as an anonymous or privileged switch.
    check(name !== anonymous?.toLowerCase() && !['connectors','execution','processing','publishing',
      'apikeys','mcp','push','linkpreviews'].includes(name));
    check(!names.some(key => key !== resource && key.toLowerCase() === name));
  }
  check(declared('processing') === (topology === 'catalog') && declared('execution') === (topology === 'execution'));
  check(profile.legacyOperatorSubjects === undefined ||
    (profile.legacyOperatorSubjects === true && topology === 'catalog'));
  if (topology === 'catalog') check(resource === 'delivery' && declared('delivery') &&
    declared('publishing') && defaults.processing === false);
  if (topology === 'execution') check(defaults.execution === false);
  return profile;
}

const deployments = read(new URL('../deploy/capabilities.json', import.meta.url));
const descriptors = read(new URL('../backend/Accounts.Application/Catalog/ProductDescriptors.json', import.meta.url));
export const bundled = Object.fromEntries(Object.entries(deployments).map(([id, profile]) => [
  id, { ...validateDeployment(id, profile), descriptor: descriptors[id] },
]));

function scopes(id, features, entries) {
  const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max &&
    value.trim() === value && !/[\p{Cc}\p{Cf}<>$`{}]/u.test(value);
  check(Array.isArray(entries) && entries.length <= 24);
  const seen = new Set();
  for (const entry of entries) {
    exact(entry, ['scope','label','detail','viewers','feature','teamFeature','warning']);
    const { scope, label, detail, viewers, warning } = entry;
    check(warning === undefined || warning === 'publish' || warning === 'share-views');
    check(typeof scope === 'string' && scope.startsWith(id + '.') && key(scope.slice(id.length + 1)) &&
      !seen.has(scope) && text(label, 180) && (detail === undefined || text(detail, 400)) &&
      (viewers === undefined || typeof viewers === 'boolean'));
    for (const gate of [entry.feature, entry.teamFeature]) check(gate === undefined || features.includes(gate));
    seen.add(scope);
  }
  check(!seen.size || seen.has(id + '.read'));
}

// What people sell in the app. The server checks the same (MarketplaceDescriptor).
function works({ sellAt, items, ...rest }) {
  const path = value => typeof value === 'string' && /^(\/[A-Za-z0-9_-]+)+$/.test(value);
  check(!Object.keys(rest).length && (sellAt === undefined || path(sellAt)));
  check(Array.isArray(items) && items.length > 0 && items.length <= 40);
  for (const item of items) {
    exact(item, ['type','name','page','taxCode']);
    const { type, name, page, taxCode } = item;
    check(typeof type === 'string' && /^[a-z][a-z0-9_-]{0,39}$/.test(type) && typeof name === 'string' &&
      name.length > 0 && name.length <= 40 && name.trim() === name && !/\p{Cc}/u.test(name));
    check(page === undefined || (typeof page === 'string' && page.split('{id}').length === 2 && path(page.replace('{id}', '0'))));
    check(taxCode === undefined || (typeof taxCode === 'string' && /^txcd_[0-9]{8}$/.test(taxCode)));
  }
  check(new Set(items.map(item => item.type)).size === items.length);
}

// An extension provides a product contract and a *separate*, operator-owned
// set of grants. Do not infer entitlements or copy offers from another app.
// Additional profiles currently support unmetered products only.
export function register(additions, reserved) {
  check(object(additions) && Object.keys(additions).length <= 256);
  const profiles = { ...bundled };
  for (const [id, entry] of Object.entries(additions)) {
    exact(entry, ['deployment','descriptor','tiers','freeEnabled']);
    check(typeof entry.freeEnabled === 'boolean' && identifier(id) && !reserved(id) && !Object.hasOwn(profiles, id));
    const { deployment, descriptor, tiers } = entry;
    validateDeployment(id, deployment);
    // A release profile cannot opt into legacy access to operator identities.
    check(deployment.legacyOperatorSubjects === undefined);
    exact(descriptor, ['schemaVersion','id','features','limits','meters','servingFeature','connectorScopes','marketplace']);
    const { features, limits, meters, servingFeature } = descriptor;
    check(descriptor.id === id && (descriptor.schemaVersion === undefined || descriptor.schemaVersion === 1) &&
      list(features, key) && list(limits, key) && limits.includes('members') &&
      list(meters, key) && !meters.length && (servingFeature === undefined || features.includes(servingFeature)));
    if (descriptor.connectorScopes !== undefined) scopes(id, features, descriptor.connectorScopes);
    if (descriptor.marketplace !== undefined) {
      check(object(descriptor.marketplace));
      works(descriptor.marketplace);
    }
    const plans = ['free','pro','team','enterprise'];
    exact(tiers, plans);
    for (const plan of plans) {
      const tier = tiers[plan];
      exact(tier, ['Features','Limits']);
      check(list(tier.Features, name => features.includes(name)));
      exact(tier.Limits, limits);
      for (const name of limits) {
        const n = tier.Limits[name];
        check(n === null || (Number.isInteger(n) && n >= 0 && n <= 2147483647));
      }
    }
    profiles[id] = { ...deployment, descriptor };
  }
  return profiles;
}
