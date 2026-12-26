// One network per product and a separate internal link to Accounts per API.
// An instance never joins its sibling's network, even for the same product.
const flatten = (data, prefix, target) => {
  if (data == null) return;
  if (typeof data !== 'object') {
    target[prefix] = String(data);
    return;
  }
  for (const [key, value] of Object.entries(data))
    flatten(value, prefix + '__' + key[0].toUpperCase() + key.slice(1), target);
};
// Sections of the chart's config as the server's variables.
export const settings = (config, names, target) =>
  names.forEach(name => flatten(config[name], name[0].toUpperCase() + name.slice(1), target));
// The API is behind its web container, which is behind the operator's proxy. Both are on private addresses.
export const proxies = { ForwardedHeaders__ForwardLimit: '2', ForwardedHeaders__KnownNetworks__0: '172.16.0.0/12',
  ForwardedHeaders__KnownNetworks__1: '192.168.0.0/16', ForwardedHeaders__KnownNetworks__2: '10.0.0.0/8' };
const secretFile = key => [{ path: './secrets/' + key + '.env', format: 'raw' }];
const ready = name => ({ [name]: { condition: 'service_healthy' } });

export function addProduct(stack, target, values) {
  const { release: key, productId: product, images, port, origin, secret } = target;
  const { config, externalDatabase } = values;
  const { accounts, instance, branding } = config;
  const { services, networks } = stack;
  networks[key] = {};
  const service = (name, image) => (services[key + '-' + name] = {
    image, restart: 'unless-stopped', networks: [key], environment: {},
  });
  const apiName = key + '-api';
  const api = service('api', images.backend);
  api.env_file = secretFile(secret);
  const vars = api.environment;
  const database = {
    Database__Host: externalDatabase.host, Database__Port: '5432', Database__Name: target.database,
    Database__Username: target.username, Database__SslMode: externalDatabase.sslMode,
  };
  Object.assign(vars, database, proxies, { ASPNETCORE_ENVIRONMENT: config.environment, App__PublicUrl: origin,
    Database__Migrate: 'startup', ConnectionStrings__Database: '' });
  settings(config, ['accounts','instance','branding','links','navigation','features','commerce','operator','storage'], vars);
  const network = key + '-control';
  networks[network] = { internal: true };
  // Each API sees the same private service DNS name as under Helm.
  // The service is only attached to this internal link and is never published.
  services.api.networks[network] = { aliases: ['accounts-api.accounts.svc.cluster.local'] };
  api.networks.push(network);
  api.depends_on = ready('api');
  const web = service('web', images.frontend);
  web.ports = ['127.0.0.1:' + port + ':8080'];
  web.depends_on = ready(apiName);
  const issuerOrigin = new URL(accounts.issuer).origin;
  Object.assign(web.environment, {
    API_UPSTREAM: 'http://' + apiName + ':8080',
    CSP_CONNECT_SRC: issuerOrigin + ' ' + accounts.url,
    INSTANCE_ORIGIN: origin, INSTANCE_NAME: instance.name, INSTANCE_DESCRIPTION: instance.description ?? '',
    INSTANCE_FAVICON: branding?.favicon ?? '', INSTANCE_SOCIAL_IMAGE: branding?.socialImage ?? '',
  });
  if (product === 'arxtic') {
    const collab = service('collab', images.collab);
    collab.env_file = secretFile(key + '-collab');
    collab.depends_on = ready(apiName);
    collab.environment = database;
    vars.Collab__Url = 'http://' + key + '-collab:8081';
    web.environment.COLLAB_UPSTREAM = 'http://' + key + '-collab:8080';
    web.depends_on[key + '-collab'] = { condition: 'service_started' };
  }
  if (['arxtic','biostox','xygnal'].includes(product)) {
    vars.App__Role = 'api';
    services[key + '-worker'] = { ...api, depends_on: ready(apiName),
      environment: { ...vars, App__Role: 'worker', Database__Migrate: 'skip' } };
  }
  if (product === 'ayrport') {
    vars.Database__MaxPoolSize = '4';
    flatten(config.catalog, 'Catalog', vars);
    flatten(config.stories, 'Stories', vars);
    // Only serve existing objects in Compose. Never process untrusted games
    // in an API container, even when Kubernetes processor jobs are configured.
    if (values.gameContent?.enabled) {
      Object.assign(vars, { GameDelivery__Enabled: 'true', GameDelivery__RootDomain: target.gameDomain,
        GameDelivery__Scheme: 'https', GameDelivery__AppOrigin: origin });
      web.environment.GAME_DELIVERY_ROOT_DOMAIN = target.gameDomain;
    }
    if (images.processor) {
      vars.Features__Processing = 'false';
      if (config.stories?.uploads) vars.Stories__Uploads = 'false';
    }
  }
  if (product === 'chaox') {
    // The process executor shares its container with user code. Server
    // execution requires the separately scoped Kubernetes worker namespace.
    vars.Features__Execution = 'false';
    if (images.objstore) {
      const storage = service('store', 'cgr.dev/chainguard/minio:latest@sha256:c993248207127cc1e7d551822093bfc1c23b11b23fa27dea9b97544de95571b7');
      storage.env_file = secretFile(key + '-store');
      storage.command = ['server','/data'];
      storage.volumes = [key + '-store:/data'];
      (stack.volumes ??= {})[key + '-store'] = {};
      const create = service('bucket', images.objstore);
      create.restart = 'on-failure';
      create.depends_on = { [key + '-store']: { condition: 'service_started' } };
      create.env_file = secretFile(key + '-bucket');
      const endpoint = 'http://' + key + '-store:9000';
      create.environment = { STORAGE_PROVIDER: 's3', STORAGE_BUCKET: key, S3_ENDPOINT: endpoint,
        S3_REGION: 'us-east-1', S3_FORCE_PATH_STYLE: 'true' };
      create.command = ['mb','s3://' + key];
      vars.Storage__S3__Endpoint = endpoint;
      api.depends_on[key + '-bucket'] = { condition: 'service_completed_successfully' };
    }
  }
}
