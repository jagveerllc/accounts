// Node 22+, no third-party dependencies. A render never contacts an external service.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { idsOf, originsOf, typeOf, envKey, resolveInstance, validateRegistry, reservedName } from './instances.mjs';
import { productFiles } from './product-deployment.mjs';
import { administrationClients, administrationFiles } from './administration-installation.mjs';
import { compose } from './installation-compose.mjs';

import { bundled, register, validateDeployment } from './deployment-profiles.mjs';
import { read } from './installation-json.mjs';
export { parseDocument } from './installation-json.mjs';

const data = name => read(new URL('../deploy/' + name, import.meta.url));
const schema = data('installation.schema.json');
const base = data('catalog.example.json');
const sorted = obj => Object.keys(obj).sort();

// Validate the schema vocabulary used in installation.schema.json. Never print
// rejected values (someone may accidentally put credentials in this file).
function check(spec, value, key) {
  const fail = () => { throw new Error('Invalid or missing installation field ' + key); };
  if (spec.$ref) spec = schema.definitions[spec.$ref.split('/').at(-1)];
  if ('const' in spec && spec.const !== value) fail();
  if (spec.enum && !spec.enum.includes(value)) fail();
  if (spec.type === 'object') {
    if (!value || typeof value !== 'object' || Array.isArray(value)) fail();
    if (Object.keys(value).length < (spec.minProperties ?? 0) || Object.keys(value).length > spec.maxProperties) fail();
    for (const name of spec.required ?? []) if (!Object.hasOwn(value, name)) fail();
    for (const [name, item] of Object.entries(value)) {
      if (spec.propertyNames) check(spec.propertyNames, name, key);
      const rule = Object.hasOwn(spec.properties ?? {}, name) ? spec.properties[name] : spec.additionalProperties;
      if (!rule || ['prototype','constructor','__proto__'].includes(name)) throw new Error('Unknown field in ' + key);
      check(rule, item, key + '.' + name);
    }
  } else if (spec.type === 'array') {
    if (!Array.isArray(value) || value.length < (spec.minItems ?? 0) ||
      (spec.uniqueItems && new Set(value.map(v => JSON.stringify(v))).size !== value.length)) fail();
    for (const item of value) check(spec.items, item, key);
  } else if (spec.type === 'integer') {
    if (!Number.isSafeInteger(value) || value < spec.minimum || value > spec.maximum) fail();
  } else if (spec.type && typeof value !== spec.type) fail();
  if (typeof value === 'string' && (value.length < spec.minLength || value.length > spec.maxLength)) fail();
  if (spec.pattern && (!new RegExp(spec.pattern, 'u').test(value) || /[\r\n]/.test(value))) fail();
}

function prepare(input, additions) {
  check(schema, input, 'installation');
  const profiles = register(additions, reservedName);
  validateRegistry(input, profiles);
  return { profiles, catalog: catalogFor(input, idsOf(input), profiles, additions) };
}

export function validate(input, additions = {}) {
  return prepare(input, additions).profiles;
}

function productProfile(id, source, descriptor) {
  if (descriptor?.id !== id || !descriptor.limits?.length) throw new Error('Missing product contract for ' + id);
  const required = [...new Set([...descriptor.limits, ...(source.RequiredLimits ?? [])])].sort();
  const tiers = {};
  for (const [profile, tier] of Object.entries(source.Tiers)) {
    for (const key of required) {
      const value = tier.Limits[key];
      const rule = descriptor.limitRules?.[key];
      if (!Object.hasOwn(tier.Limits, key) || (value === null
        ? rule?.allowUnlimited === false
        : !Number.isInteger(value) || value < (rule?.minimum ?? 0) || value > (rule?.maximum ?? 2147483647))) {
        throw new Error('Missing or invalid ' + id + '.' + profile + ' limit ' + key);
      }
    }
    tiers[profile] = tier;
  }
  return { ...source, RequiredLimits: required, Tiers: tiers };
}

function catalogFor(input, ids, profiles, additions) {
  const contract = id => profiles[id].descriptor;
  const instanceProfile = id => {
    const product = typeOf(input, id);
    const source = additions[product] ? { FreeEnabled: additions[product].freeEnabled, Tiers: additions[product].tiers } : base.Products[product];
    const profile = productProfile(product, source, contract(product));
    const { listed, config } = resolveInstance(input, id, profiles);
    const { instance, commerce, operator, features } = config;
    return {
      ...profile, ProductId: product, Name: instance.name, Listed: listed,
      CommerceState: commerce.state, ConnectorsEnabled: features.connectors,
      Admission: instance.admission, InvitedSubjects: instance.invitedSubjects ?? [],
      ApprovedSubjects: instance.approvedSubjects ?? [], OperatorSubjects: operator?.subjects ?? [],
      Meters: Object.fromEntries(Object.entries(profile.Meters ?? {}).map(([key, rate]) =>
        [id + key.slice(product.length), rate])),
    };
  };
  const catalog = {
    InstallationId: input.installationId, Tiers: base.Tiers,
    ProductDescriptors: Object.fromEntries([...new Set(ids.map(id => typeOf(input, id)))].sort()
      .map(product => [product, contract(product)])),
    Products: Object.fromEntries(ids.map(id => [id, instanceProfile(id)])),
  };
  if (input.billing === 'stripe') {
    const offers = {};
    const prefix = input.installationId + '_';
    for (const [key, item] of Object.entries(base.Billing.Items)) {
      for (const id of ids.filter(id => typeOf(input, id) === item.Product)) {
        const lookup = prefix + id + key.slice(item.Product.length);
        if (Object.hasOwn(offers, lookup)) throw new Error('Duplicate subscription lookup key');
        offers[lookup] = { ...item, Product: id };
      }
    }
    for (const key of sorted(input.bundles ?? {})) {
      const bundle = input.bundles[key];
      const team = bundle.tier === 'team';
      offers[prefix + 'bundle_' + key] = {
        Product: key, Tier: bundle.tier, Interval: bundle.interval, Name: bundle.name,
        PerSeat: team, WorkspaceKind: team ? 'team' : 'personal', Retired: !!bundle.retired,
        Profiles: Object.fromEntries([...bundle.instanceIds].sort().map(id => [id, bundle.tier])),
        UnitAmountUsd: bundle.amountCents / 100, IncludedUsageUsd: bundle.includedCents / 100,
      };
    }
    if (!Object.keys(offers).length)
      throw new Error('Stripe requires at least one billing item. Configure a priced bundle or set billing to none.');
    catalog.Billing = { Currency: base.Billing.Currency, ContactUrl: input.links.support, Items: offers };
  }
  return JSON.parse(JSON.stringify(catalog, (key, value) => key === '_note' ? undefined : value));
}

export function build(source, additions = {}) {
  const { profiles, catalog } = prepare(source, additions);
  const ids = idsOf(source);
  const input = { ...source, products: originsOf(source) };
  const map = fn => Object.fromEntries(ids.map(id => [id, fn(id, input.products[id])]));
  if (input.connectors)
    input.connectors = ids.some(id => resolveInstance(input, id, profiles).config.features.connectors);
  const globals = { imageRegistry: input.images.registry };
  const image = name => ({ tag: input.images.version, digest: input.images.digests[name] });
  const extra = [...new Set(ids.map(id => typeOf(input, id)).filter(id => !Object.hasOwn(bundled, id)))].sort();
  const issuer = input.identityOrigin + '/realms/jagveer';
  const { ADMINISTRATOR: administrators, SUPPORT: support } = administrationClients(input);
  const identity = {
    global: globals, image: image('keycloak'), fullnameOverride: 'identity',
    keycloak: { hostname: input.identityOrigin, bootstrapAdmin: { existingSecret: 'identity-bootstrap' } },
    database: { host: input.databaseHost, existingSecret: 'identity-postgres', urlProperties: '?sslmode=require' },
    realm: {
      ...(extra.length && { additionalProducts: extra }),
      displayName: input.name, existingSecret: 'identity-realm',
      google: { enabled: false },
      smtp: { host: input.smtp.host, auth: true, user: input.smtp.username,
        from: input.smtp.from, fromDisplayName: input.name, port: 587, starttls: true },
      clients: { accountCenter: { appUrls: [input.accountOrigin] } },
      ...(input.minimumAge && { terms: { termsUrl: input.links.terms, privacyUrl: input.links.privacy, minimumAge: input.minimumAge } }),
      ...(input.administration && { administration: { consoleUrl: administrators, supportUrl: support ?? '' } }),
      instances: map((id, origin) => ({
        productId: typeOf(input, id), origin, name: resolveInstance(input, id, profiles).config.instance.name,
      })),
    },
  };
  const { branding, instance, links } = input.config ?? {};
  const config = {
    appEnvironment: 'Production', publicUrl: input.accountOrigin,
    productLinks: map((_, appUrl) => ({ appUrl })),
    returnUrlOrigins: ids.map(id => input.products[id]),
    accounts: { issuer },
    instance: { ...instance, id: 'accounts', name: input.name, admission: input.admission,
      invitedSubjects: input.invited ?? [], approvedSubjects: input.approved ?? [] },
    links: { ...input.links, ...links },
    ...(branding && { branding }),
    operator: { subjects: input.operators },
    keycloak: { baseUrl: 'http://identity:8080', realm: 'jagveer', clientId: 'accounts-admin', events: { enabled: true } },
    email: { provider: 'smtp', from: input.smtp.from, fromName: input.name, ...input.mail,
      smtp: { host: input.smtp.host, port: 587, username: input.smtp.username, security: 'starttls' } },
    ...(input.bugReports && { bugReports: { email: input.bugReports } }),
    billing: { provider: input.billing }, connectors: { enabled: input.connectors },
    extraAppSettings: {},
  };
  const accounts = {
    global: globals, image: { repositoryPrefix: 'images' },
    backend: { image: image('backend') }, frontend: { image: image('frontend') },
    secrets: { existingSecret: 'accounts-runtime' },
    postgresql: { enabled: false }, externalDatabase: { host: input.databaseHost },
    config, catalog: { json: catalog },
  };
  const services = map((id, origin) => ({
    origin, issuer, clientId: id, callback: origin + '/auth/callback',
    serviceClientId: id + '-service', serviceSecretKey: id + '-service-client-secret',
    accountOrigin: input.accountOrigin, audience: 'accounts-api',
    productId: typeOf(input, id), workspaceAttribute: 'workspaces_' + id,
  }));
  const stack = compose(input, config, ids, profiles);
  if (extra.length) stack.services['check-clients'].environment.REALM_ADDITIONAL_PRODUCTS = extra.join(',');
  return administrationFiles(source, productFiles(source, {
    'installation.json': source, 'identity.values.json': identity, 'accounts.values.json': accounts,
    'catalog.json': catalog, 'services.json': services, 'appsettings.extra.json': config.extraAppSettings,
    'compose.json': stack,
  }, profiles), profiles);
}

// Assemble an offline registry without merging, editing or inferring product capabilities.
// Accounts and stripe-bootstrap validate the complete contract with the deployed catalog.
export function collectDescriptors(releases) {
  if (!releases.length) throw new Error('Supply at least one deploy/product.json');
  const registry = new Map();
  for (const release of releases) {
    const id = release?.id;
    if (typeof id !== 'string' || !/^[a-z]([a-z0-9-]{0,30}[a-z0-9])?$/u.test(id) || reservedName(id) ||
        !['features', 'limits', 'meters'].every(field => Array.isArray(release[field])) ||
        (release.schemaVersion !== undefined && release.schemaVersion !== 1))
      throw new Error('Invalid product descriptor');
    if (registry.has(id)) throw new Error('Duplicate product descriptor');
    registry.set(id, release);
  }
  return Object.fromEntries([...registry.keys()].sort().map(id => [id, registry.get(id)]));
}

export function collectDeployments(releases) {
  if (!releases.length) throw new Error('Supply at least one deploy/deployment.json');
  const registry = new Map();
  for (const profile of releases) {
    const id = profile?.id;
    validateDeployment(id, profile);
    if (reservedName(id) || registry.has(id)) throw new Error('Reserved or duplicate deployment profile');
    registry.set(id, profile);
  }
  return Object.fromEntries([...registry.keys()].sort().map(id => [id, registry.get(id)]));
}

async function main(argv) {
  if (argv[0] === 'deployments') {
    console.log(JSON.stringify(collectDeployments(argv.slice(1).map(read)), null, 2));
    return;
  }
  if (argv[0] === 'descriptors') {
    console.log(JSON.stringify(collectDescriptors(argv.slice(1).map(read)), null, 2));
    return;
  }
  const additions = argv[0] === '--profiles' ? read(argv[1]) : {};
  if (argv[0] === '--profiles') argv = argv.slice(2);
  const custom = argv.at(-2) === '--marketplace';
  const [command, file, dest, ...args] = custom ? argv.slice(0, -2) : argv;
  if (args.length || !file || !['render', 'check'].includes(command) || (command === 'render') !== !!dest)
    throw new Error('Use check FILE or render FILE NEW_DIRECTORY');
  const input = read(file);
  const files = build(input, additions);
  if (custom) {
    const { configureMarketplace } = await import('./marketplace.mjs');
    configureMarketplace(files, read(argv.at(-1)));
  }
  for (const [id, workload] of Object.entries(files['operations.json'].helmOnly)) {
    console.warn(id + ': ' + workload.capability + ' requires Kubernetes. Generated Compose disables this workload.');
  }
  for (const id of files['operations.json'].deliveryChecks ?? [])
    console.warn(id + ': Accounts needs Marketplace__DeliveryChecks__' + id + '__Url and __Secret in its environment before it starts.');
  if (command === 'check') return console.log('Valid installation for ' + idsOf(input).join(', '));
  // Require a fresh destination. Do not overlay a previous release or secret files.
  mkdirSync(dest, { mode: 0o700 });
  const folder = resolve(dest);
  const secrets = Object.fromEntries(idsOf(input).map((id, i) => [envKey(id) + '_SERVICE_CLIENT_SECRET', 'placeholder' + i]));
  // prepare.sh emits unresolved substitutions. Never copy real secrets into the output.
  execFileSync('bash', [fileURLToPath(new URL('../identity/realm/scripts/prepare.sh', import.meta.url)), folder], {
    env: { PATH: process.env.PATH, ...files['compose.json'].services['check-clients'].environment,
      ACCOUNTS_ADMIN_CLIENT_SECRET: 'placeholder', ...secrets },
  });
  for (const [name, value] of Object.entries(files))
    writeFileSync(join(folder, name), JSON.stringify(value, null, 2) + '\n', { flag: 'wx', mode: 0o644 });
  console.log('Rendered installation into ' + folder);
}

if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) {
  try { await main(process.argv.slice(2)); }
  catch (error) { console.error(error instanceof SyntaxError ? 'Invalid JSON' : error.message); process.exitCode = 1; }
}
