// Pure, offline policy. The registry is the sole source of instance keys.
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';

const capabilities = JSON.parse(readFileSync(new URL('../deploy/capabilities.json', import.meta.url)));
const reserved = new Set(('account account-center account-console accounts accounts-api accounts-admin administrator administration administration-api admin-cli admin-permissions ' +
  'keycloak realm smtp-from broker realm-management security-admin-console master identity all-apps credit on-demand constructor prototype ' +
  'web api configure-identity configure-admin check-clients').split(' '));
const hex = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const resourceKind = { arxtic: 'assistant', biostox: 'assistant', chaox: 'assistant', caxadia: 'chat', xygnal: 'research' };
export const products = Object.keys(capabilities).sort();
export const idsOf = profile => Object.keys(profile.instances).sort();
export const typeOf = (profile, id) => profile.instances[id].productId;
export const originsOf = profile => Object.fromEntries(idsOf(profile).map(id => [id, profile.instances[id].origin]));
export const envKey = id => id.toUpperCase().replaceAll('-', '_');
const check = (ok, detail) => { if (!ok) throw new Error(detail); };
const failDuplicate = (set, item, field) => {
  check(!set.has(item), 'Duplicate ' + field);
  set.add(item);
};

// Names are independent of insertion order. Include the installation in the
// digest so two installations can share a cluster or a PostgreSQL host.
export function physicalName(installation, id) {
  const suffix = createHash('sha256').update(JSON.stringify([installation, id])).digest('hex').slice(0, 8);
  return id.split(':')[0].slice(0, 3).replace(/-+$/, '') + '-' + suffix;
}

function url(value, relative = false) {
  const bad = 'Use canonical URLs without credentials or interpolation';
  check(!/[\\\s%$<>"'`]/u.test(value) && !value.includes('//', 8) && !/(?:^|\/)\.{1,2}(?:\/|$)/.test(value), bad);
  if (relative && /^\/[a-zA-Z0-9._~/-]*$/.test(value) && !value.startsWith('//')) return;
  let parsed;
  try { parsed = new URL(value); } catch { throw new Error(bad); }
  check(!parsed.username && !parsed.password && parsed.protocol === 'https:' &&
    [value, value + '/'].includes(parsed.href), bad);
  return parsed;
}

export const reservedName = id => reserved.has(id) || id.endsWith('-service') || id.endsWith('-post-logout') || id.includes('--');

function uniqueId(id, product) {
  check(!reservedName(id) &&
    (!Object.hasOwn(capabilities, id) || id === product), 'Reserved instance or bundle ID');
}

export function resolveInstance(input, id) {
  const app = input.instances[id];
  const product = app.productId;
  const config = {};
  for (const source of [input.config, app.config]) {
    for (const [section, options] of Object.entries(source ?? {}))
      config[section] = { ...config[section], ...options };
  }
  const instance = config.instance ??= {};
  instance.id = id;
  instance.name ??= id === product ? product[0].toUpperCase() + product.slice(1) : id;
  instance.admission ??= 'open';
  check(instance.visibility === undefined || product === 'caxadia', 'Visibility is specific to Caxadia');
  if (product === 'caxadia') instance.visibility ??= 'private';
  const features = config.features ??= {};
  features.connectors ??= input.connectors;
  // Restricted admission also closes anonymous reading, unless the operator turns it on.
  const browse = { arxtic: 'publicPages', ayrport: 'publicAccess' }[product];
  if (browse && instance.admission !== 'open') features[browse] ??= false;
  const commerce = config.commerce ??= {};
  commerce.resources ??= {};
  commerce.state ??= 'active';
  // Suspension is explicit. An ordinary paid shutdown must retain delivery
  // paths AND the exact-resource gate for holders of existing rights.
  if (Object.keys(commerce.resources).length) {
    const key = product === 'ayrport' ? 'delivery' : resourceKind[product];
    if (features[key] === false && commerce.state !== 'suspended') {
      check(commerce.state !== 'retired', 'Retirement requires a reconciled resource inventory');
      commerce.state = 'closed';
      features[key] = true;
    }
    if (commerce.state === 'suspended' && Object.hasOwn(capabilities[product].capabilities, key))
      features[key] = false;
  }
  if (commerce.state === 'suspended' || commerce.state === 'retired') features.connectors = false;
  if (product === 'chaox') features.execution ??= false;
  if (product === 'ayrport') {
    features.processing ??= false;
    // Processing is opt-in because it needs Kubernetes. Story ZIPs use the game sandbox.
    features.delivery ??= true;
    features.publishing ??= true;
  }
  const support = capabilities[product];
  const paidCapability = resourceKind[product];
  if (Object.hasOwn(support.capabilities, paidCapability)) features[paidCapability] ??= true;
  const services = new Set(['accounts', ...support.requiredServices]);
  if (app.storage?.bucket) services.add('storage');
  const visiting = new Set();
  function enable(key) {
    check(Object.hasOwn(support.capabilities, key), 'Unsupported capability for ' + product);
    check(!visiting.has(key), 'Cyclic capability dependency');
    check(features[key] !== false, 'Disabled dependency of an enabled capability');
    visiting.add(key);
    const rule = support.capabilities[key];
    for (const dependency of rule.requires) enable(dependency);
    for (const service of rule.services) services.add(service);
    visiting.delete(key);
    features[key] = true;
  }
  for (const [name, enabled] of Object.entries(features)) {
    check(Object.hasOwn(support.capabilities, name), 'Unsupported capability for ' + product);
    if (enabled) enable(name);
  }
  return { id, ...app, listed: app.listed ?? instance.admission === 'open',
    config, services: [...services].sort(), physical: physicalName(input.installationId, id) };
}

function checkCatalog({id, productId, storage, gameDomain, config}) {
  const {catalog, stories = {}, features} = config;
  const require = (ok, message) => check(ok, id + ': ' + message);
  if (!catalog && !config.stories) return;
  require(productId === 'ayrport', 'config.catalog and config.stories are specific to Ayrport');
  const kinds = catalog?.enabledKinds ?? ['game','story'];
  const enabled = kind => kinds.includes(kind);
  const activeStory = stories.uploads || stories.reading || stories.discovery || stories.excerpts;
  require(!activeStory || enabled('story'), 'config.stories requires story in config.catalog.enabledKinds');
  require(!enabled('story') || !catalog || stories.reading || stories.uploads,
    'Enable config.stories.reading or config.stories.uploads for story');
  require(!(stories.discovery || stories.excerpts) || stories.reading,
    'config.stories.discovery and excerpts require config.stories.reading');
  require(!stories.uploads || features.publishing, 'config.stories.uploads requires config.features.publishing');
  const web = (catalog && enabled('game')) || stories.reading || stories.uploads;
  const media = enabled('image') || enabled('track');
  const uploads = stories.uploads || (features.publishing && ((catalog && enabled('game')) || media));
  require(!web || gameDomain, 'Set gameDomain for isolated game and story launches');
  require(!(web || media) || storage?.provider === 'gcs', 'Set storage.provider to gcs and declare both private buckets');
  require(!uploads || features.processing, 'Set config.features.processing for uploads or disable publishing');
}

function validatePublicSettings({branding, links, navigation, instance = {}}) {
  for (const key of ['logo','favicon','socialImage']) if (branding?.[key]) {
    check(branding[key].startsWith('/'), 'Use same-origin branding assets');
    url(branding[key], true);
  }
  for (const link of Object.values(links ?? {})) url(link);
  for (const { url: link } of navigation?.customLinks ?? []) url(link, true);
  if (instance.supportedLocales) check(new Set(instance.supportedLocales.map(x => x.toLowerCase())).size ===
    instance.supportedLocales.length, 'Duplicate locale');
  if (instance.defaultLocale && instance.supportedLocales)
    check(instance.supportedLocales.includes(instance.defaultLocale), 'Default locale must be supported');
  if (instance.timeZone) {
    try { new Intl.DateTimeFormat('en', { timeZone: instance.timeZone }); }
    catch { throw new Error('Invalid instance time zone'); }
  }
}

export function validateRegistry(input) {
  const stripe = input.billing === 'stripe';
  const ids = idsOf(input);
  check(input.admission === 'open' || input.operators.length, 'Restricted admission requires an operator subject');
  const origins = new Set(), ports = new Set([8300,8380]), buckets = new Set(), physical = new Set();
  const wildcards = [];
  for (const origin of [input.accountOrigin,input.identityOrigin]) {
    check(url(origin).origin === origin, 'Invalid control plane origin');
    failDuplicate(origins, origin, 'origin');
  }
  if (input.administration) {
    const { operatorOrigin, supportOrigin, internalOrigin, source, reviewers } = input.administration;
    check([...input.administration.specialists, ...input.administration.custodians].every(s => reviewers.includes(s)),
      'Specialists and custodians must be named reviewers');
    const hosts = new Set([...origins].map(origin => url(origin).hostname));
    for (const origin of [operatorOrigin, supportOrigin, internalOrigin]) {
      check(url(origin).origin === origin, 'Invalid Administration origin');
      failDuplicate(origins, origin, 'origin');
      failDuplicate(hosts, url(origin).hostname, 'Administration host');
    }
    check(!ids.some(id => ['administrator', 'administration-api', 'support', 'support-api', 'general', 'administration-operator', 'administration-migrate', 'administration-support'].includes(id) ||
      hosts.has(url(input.instances[id].origin).hostname)), 'Administration client or host collision');
    check(reviewers.length <= 100 && ![operatorOrigin, internalOrigin].includes(url(source).origin),
      'Invalid Administration reviewers or source URL');
    const privateHosts = [operatorOrigin, internalOrigin].map(origin => url(origin).hostname);
    for (const config of [{ links: input.links }, input.config, ...Object.values(input.instances).map(app => app.config)]) {
      const links = [...Object.values(config?.links ?? {}), ...(config?.navigation?.customLinks ?? []).map(link => link.url)];
      for (const link of links)
        check(!privateHosts.includes(url(link, true)?.hostname), 'Private Administration link');
    }
    check(!privateHosts.includes(url(source).hostname), 'Private Administration source link');
    ports.add(5290);
    ports.add(5291);
  }
  for (const link of Object.values(input.links)) url(link);
  // Accounts reads installation-wide brand and locale even when every app overrides them.
  if (input.config) validatePublicSettings(input.config);
  check(!input.config?.stories && !input.config?.catalog, 'Set config.catalog and config.stories on each Ayrport instance');
  check(Object.keys(input.releases).every(id => Object.hasOwn(capabilities, id)), 'Unknown release product');
  check(!input.config?.commerce?.resources, 'Set protected resources separately on each instance');
  for (const id of ids) {
    const product = typeOf(input, id);
    uniqueId(id, product);
    const app = resolveInstance(input, id);
    const { config, storage, gameDomain } = app;
    const { instance, features, commerce, navigation } = config;
    check(url(app.origin).origin === app.origin, 'Invalid instance origin');
    failDuplicate(physical, app.physical, 'physical resource name');
    failDuplicate(ports, app.port, 'loopback port');
    failDuplicate(origins, app.origin, 'origin');
    check(!features.connectors || input.connectors, 'Connectors disabled at installation level');
    check(instance.admission === 'open' || config.operator?.subjects?.length || input.operators.length,
      'Restricted instance requires an operator');
    validatePublicSettings(config);
    checkCatalog(app);
    if (navigation?.customLinks) check(navigation.customLinks.length <= 32, 'Too many navigation links');
    // Only the app knows its pages: it leaves out a name it doesn't have.
    check(!navigation?.landingPage || !navigation.hidden?.includes(navigation.landingPage),
      id + ': The landing page is hidden (config.navigation)');
    const resources = new Set();
    for (const key of Object.keys(commerce.resources)) {
      check(stripe && commerce.state !== 'retired', 'Mapped resources require Stripe and retained access checks');
      check(product === 'ayrport' ? hex.test(key) && key.replace(/[-0]/g, '') : key === resourceKind[product],
        'Invalid resource mapping');
      failDuplicate(resources, key.toLowerCase(), 'normalized resource ID');
    }
    const release = input.releases[product];
    check(release && (product !== 'arxtic' || release.collab) &&
      (!features.execution || (release.cloudrunner && release.runtime)) &&
      (!features.processing || release.processor), 'Missing digest lock for a required workload');
    if (storage && storage.provider !== 'local') {
      check((storage.provider === 's3' ? ['chaox','caxadia','arxtic'] : ['ayrport','chaox']).includes(product),
        'Storage provider unsupported by product');
      check(storage.bucket && (product !== 'ayrport' || storage.releaseBucket), 'Missing storage bucket');
      check(storage.provider !== 's3' || (storage.endpoint && !url(storage.endpoint).hash), 'S3 requires an HTTPS endpoint');
      check(product === 'ayrport' || !storage.releaseBucket, 'Unexpected release bucket');
      for (const key of [storage.bucket,storage.releaseBucket].filter(Boolean)) failDuplicate(buckets, key, 'bucket');
    } else {
      check(!storage || Object.keys(storage).length === 1, 'Unexpected local storage settings');
      check(product !== 'chaox' || release.objstore, 'Lock the Chaox bucket initializer image');
    }
    if (gameDomain) {
      check(product === 'ayrport' && storage?.provider === 'gcs', 'Game delivery requires Ayrport GCS');
      wildcards.push(gameDomain);
    }
    if (features.processing) check(product === 'ayrport' && storage?.provider === 'gcs', 'Processing requires Ayrport GCS');
  }
  for (const [index, domain] of wildcards.entries()) {
    const forbidden = host => host === domain || host.endsWith('.' + domain);
    check(![...origins].some(o => forbidden(new URL(o).hostname)) &&
      !wildcards.some((d,i) => index !== i && forbidden(d)), 'Untrusted game domain overlap');
  }
  for (const [key, bundle] of Object.entries(input.bundles ?? {})) {
    uniqueId(key);
    check(!ids.includes(key), 'Bundle key conflicts with an instance');
    check(stripe && bundle.instanceIds.every(id => ids.includes(id)), 'Unknown or unbillable bundle member');
  }
}
