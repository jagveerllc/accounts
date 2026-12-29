// Produce both deployment formats from one resolved registry. Credentials
// remain operator-managed, with separate refs, networks and roles per instance.
import { physicalName, resolveInstance, idsOf } from './instances.mjs';
import { addProduct } from './product-compose.mjs';

const namespaceSelector = name => ({ matchLabels: { 'kubernetes.io/metadata.name': name } });
const tcp = port => [{ protocol: 'TCP', port }];

const workloads = (app, lock) => {
  const parts = ['backend','frontend'];
  if (app.profile.requiredServices.includes('collab')) parts.push('collab');
  if (app.profile.topology === 'execution' && !app.storage?.bucket) parts.push('objstore');
  if (app.config.features.execution) parts.push('cloudrunner', 'runtime');
  if (app.config.features.processing) parts.push('processor');
  return Object.fromEntries(parts.map(key => [key, lock[key]]));
};

function deployment(input, app) {
  const { id, physical, productId, origin, port, services, storage, gameDomain } = app;
  const images = {};
  for (const [component, digest] of Object.entries(workloads(app, input.releases[productId])))
    images[component] = input.images.registry + '/images/' + productId + '-' + component + '@' + digest;
  const worker = images.cloudrunner || images.processor;
  return {
    productId, origin, port, services, images, release: physical, namespace: physical,
    values: id + '.values.json', database: physical.replaceAll('-', '_'),
    username: physical.replaceAll('-', '_'), secret: physical + '-runtime',
    ...(app.config.catalog && { enabledKinds: app.config.catalog.enabledKinds }),
    ...(app.config.stories && { stories: app.config.stories }),
    ...(worker && { workerNamespace: physicalName(input.installationId, id + ':jobs') }),
    ...(gameDomain && { gameDomain }),
    buckets: [storage?.bucket, storage?.releaseBucket].filter(Boolean),
  };
}

function productValues(input, app, target) {
  const { productId, origin, storage, gameDomain } = app;
  const catalog = app.profile.topology === 'catalog';
  const { source: _, ...links } = input.links;
  // Accounts applies these from its catalog: who gets in, what is for sale and who runs the instance.
  const { operator, commerce, instance: { admission, invitedSubjects, approvedSubjects, ...instance }, ...own } = app.config;
  const config = {
    ...own, instance, environment: 'Production', publicUrl: origin,
    accounts: { url: input.accountOrigin, apiUrl: 'http://accounts-api.accounts.svc.cluster.local:8080',
      issuer: input.identityOrigin + '/realms/jagveer' },
    // `links.source` is Accounts' own. An app links to its release, unless its `config` names changed code.
    links: { ...links, ...own.links },
    commerce: { resources: commerce.resources },
    // They judge appeals, so they can open what a moderator hid.
    ...(app.profile.legacyOperatorSubjects && { operator: { subjects: [...new Set([...input.operators, ...operator?.subjects ?? []])] } }),
  };
  const lock = input.releases[productId];
  const pinned = name => ({ image: { digest: lock[name] } });
  const values = {
    fullnameOverride: target.release, global: { imageRegistry: input.images.registry },
    image: { repositoryPrefix: 'images', tag: input.images.version },
    backend: pinned('backend'), frontend: pinned('frontend'), config,
    secrets: { existingSecret: target.secret },
    ...(!catalog && { postgresql: { enabled: false } }),
    externalDatabase: { host: input.databaseHost, name: target.database, username: target.username, sslMode: 'Require' },
  };
  if (target.images.collab) values.collab = pinned('collab');
  if (app.profile.topology === 'execution') {
    values.cloudrunner = { enabled: false };
    if (target.images.cloudrunner) {
      values.cloudrunner = { enabled: true, ...pinned('cloudrunner'),
        jobs: { namespace: target.workerNamespace, runtimeClassName: 'gvisor', ...pinned('runtime') } };
      values.jobNamespaces = { create: false };
      values.networkPolicy = { enabled: true, allowMetadataServer: storage?.provider === 'gcs' };
    }
    values.minio = storage?.bucket ? { enabled: false } : { enabled: true, bucketInit: pinned('objstore') };
    config.storage = {
      provider: storage?.bucket ? storage.provider : 's3', bucket: storage?.bucket ?? target.release,
      ...(storage?.provider === 's3' && { s3: { endpoint: storage.endpoint, region: storage.region ?? 'us-east-1' } }),
    };
  } else if (catalog) {
    if (storage?.bucket) config.storage = { mode: 'gcs', uploadBucket: storage.bucket, releaseBucket: storage.releaseBucket };
    if (target.images.processor) {
      config.processing = { mode: 'job', runtimeClassName: 'gvisor' };
      values.processingWorker = { enabled: true };
      values.processor = { enabled: true, image: target.images.processor,
        serviceAccount: { namespace: target.workerNamespace, name: target.release + '-processor' } };
    }
    if (gameDomain && config.features.delivery)
      values.gameContent = { enabled: true, rootDomain: gameDomain, appOrigin: origin };
  } else if (storage?.provider === 's3') {
    config.storage = { provider: 's3', s3: { bucket: storage.bucket, serviceUrl: storage.endpoint,
      region: storage.region ?? 'us-east-1', forcePathStyle: true } };
  }
  // The API (and any trusted worker) must reach Accounts without publishing
  // its service. Job pods are governed by their own isolated policies.
  const extraEgress = [{
    to: [{ namespaceSelector: namespaceSelector('accounts'),
      podSelector: { matchLabels: { 'app.kubernetes.io/component': 'backend', 'app.kubernetes.io/instance': 'accounts' } } }],
    ports: tcp(8080),
  }];
  if (catalog && storage?.provider === 'gcs')
    extraEgress.push({ to: [{ ipBlock: { cidr: '169.254.169.254/32' } }], ports: tcp(80) });
  (values.networkPolicy ??= {}).extraEgress = extraEgress;
  return values;
}

// A provisioning checklist, never a claim that backups or IAM already exist.
// Bind every path to the generated service, including the control plane.
function operations(input, inventory, stack, files) {
  const assets = (origin, branding) => Object.fromEntries(['logo','favicon','socialImage']
    .filter(key => branding?.[key]).map(key => [key, new URL(branding[key], origin).href]));
  const serviceFiles = {};
  for (const [name, service] of Object.entries(stack.services)) {
    const references = [
      ...(service.env_file ?? []).map(file => file.path),
      ...(service.volumes ?? []).filter(mount => mount.type === 'bind' &&
        mount.source.startsWith('./secrets/')).map(mount => mount.source),
    ];
    if (references.length) serviceFiles[name] = references.sort();
  }
  const branding = { accounts: assets(input.accountOrigin, input.config?.branding) };
  const backups = Object.fromEntries(['accounts','keycloak'].map(database =>
    [database, { database, prefix: input.installationId + '/control/' + database + '/' }]));
  const helmOnly = {};
  for (const [id, target] of Object.entries(inventory.instances)) {
    const config = files[target.values].config;
    branding[id] = assets(target.origin, config.branding);
    backups[id] = {
      database: target.database, prefix: input.installationId + '/products/' + target.release + '/',
      buckets: target.buckets,
      composeVolumes: Object.keys(stack.volumes ?? {}).filter(name => name.startsWith(target.release + '-')),
    };
    if (target.workerNamespace)
      helmOnly[id] = { namespace: target.workerNamespace, capability: target.images.processor ? 'processing' : 'execution' };
  }
  return { installationId: input.installationId, branding, backups, composeSecretFiles: serviceFiles, helmOnly };
}

export function productFiles(input, files, profiles) {
  const { version, installationId } = input;
  const inventory = { version, installationId, instances: {} };
  const stack = files['compose.json'];
  const physical = new Set();
  for (const id of idsOf(input)) {
    const app = resolveInstance(input, id, profiles);
    const target = deployment(input, app);
    for (const name of [target.namespace, target.workerNamespace].filter(Boolean)) {
      if (physical.has(name)) throw new Error('Physical name collision');
      physical.add(name);
    }
    inventory.instances[id] = target;
    const values = productValues(input, app, target);
    files[target.values] = values;
    addProduct(stack, target, values, app.profile);
  }
  files['accounts.values.json'].networkPolicy = {
    apiIngressFrom: Object.values(inventory.instances).map(target => ({
      namespaceSelector: namespaceSelector(target.namespace),
    })),
  };
  files['deployment.json'] = inventory;
  files['operations.json'] = operations(input, inventory, stack, files);
  return files;
}
