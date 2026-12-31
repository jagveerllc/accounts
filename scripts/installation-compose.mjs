import { administrationClients } from './administration-installation.mjs';
import { envKey, physicalName, resolveInstance, typeOf } from './instances.mjs';
import { proxies, settings } from './product-compose.mjs';

// The account center and identity services. product-compose.mjs adds the apps, each on its own network.
export function compose(input, config, ids, profiles) {
  const image = component => input.images.registry + '/images/accounts-' + component + '@' + input.images.digests[component];
  // raw prevents interpolation by Compose. Never provide dev credentials.
  const env = (...files) => files.map(file => ({ path: './secrets/' + file + '.env', format: 'raw' }));
  const mount = (source, target) => ({
    type: 'bind', source: './' + source, target, read_only: true, bind: { create_host_path: false },
  });
  const completed = { condition: 'service_completed_successfully' };
  const identity = image('keycloak');
  const admin = { KEYCLOAK_URL: config.keycloak.baseUrl, KEYCLOAK_CLIENTID: 'bootstrap-admin' };
  const variables = {
    ...admin, KEYCLOAK_GRANTTYPE: 'client_credentials',
    KEYCLOAK_AVAILABILITYCHECK_ENABLED: 'true', KEYCLOAK_AVAILABILITYCHECK_TIMEOUT: '300s',
    IMPORT_FILES_LOCATIONS: '/config/jagveer.yaml', IMPORT_VARSUBSTITUTION_ENABLED: 'true',
    IMPORT_MANAGED_CLIENT: 'no-delete', IMPORT_MANAGED_CLIENTSCOPE: 'no-delete',
    IMPORT_MANAGED_CLIENTSCOPEMAPPING: 'no-delete', IMPORT_MANAGED_AUTHENTICATIONFLOW: 'no-delete',
    IMPORT_BEHAVIORS_CHECKSUMWITHCACHEKEY: 'false',
    REALM_DISPLAY_NAME: input.name, GOOGLE_ENABLED: 'false', GOOGLE_CLIENT_ID: 'disabled',
    SMTP_HOST: input.smtp.host, SMTP_PORT: '587', SMTP_FROM: input.smtp.from,
    SMTP_FROM_DISPLAY_NAME: input.name, SMTP_USER: input.smtp.username,
    SMTP_AUTH: 'true', SMTP_STARTTLS: 'true', SMTP_SSL: 'false',
    ...(input.minimumAge && { TERMS_ENABLED: 'true', TERMS_URL: input.links.terms, PRIVACY_URL: input.links.privacy,
      MINIMUM_AGE: String(input.minimumAge) }),
  };
  for (const [name, url] of Object.entries({ ...input.products, account_center: input.accountOrigin })) {
    const key = envKey(name);
    if (name !== 'account_center') {
      const label = resolveInstance(input, name, profiles).config.instance.name;
      if (name !== typeOf(input,name) || label !== name[0].toUpperCase() + name.slice(1))
        variables[key + '_LOGIN_THEME'] = 'instance';
      variables[key + '_DISPLAY_NAME'] = label;
    }
    variables[key + '_ROOT_URL'] = url;
    variables[key + '_REDIRECT_URIS'] = JSON.stringify([url + '/auth/callback']);
    variables[key + '_POST_LOGOUT_REDIRECT_URIS'] = url + '/';
  }
  for (const [key, url] of Object.entries(administrationClients(input))) {
    variables[key + '_ENABLED'] = 'true';
    variables[key + '_ROOT_URL'] = url;
    variables[key + '_REDIRECT_URIS'] = JSON.stringify([url + '/']);
    variables[key + '_POST_LOGOUT_REDIRECT_URIS'] = url + '/';
  }
  const api = {
    ...proxies, ASPNETCORE_ENVIRONMENT: 'Production', App__Environment: 'Production',
    App__PublicUrl: input.accountOrigin,
    Database__Host: input.databaseHost, Database__Port: '5432', Database__Name: 'accounts',
    Database__Username: 'accounts', Database__SslMode: 'Require', Database__Migrate: 'startup',
  };
  settings(config, ['accounts', 'instance', 'branding', 'links', 'operator', 'keycloak', 'email', 'bugReports', 'billing', 'connectors'], api);
  ids.forEach((id, i) => {
    api['App__ReturnUrlOrigins__' + i] = input.products[id];
    api['App__ProductLinks__' + id + '__AppUrl'] = input.products[id];
  });

  const { branding, instance } = input.config ?? {};
  return {
    name: 'installation-' + physicalName(input.installationId, 'apps'),
    services: {
      identity: {
        image: identity, command: ['start', '--optimized'], restart: 'unless-stopped',
        env_file: env('identity'), ports: ['127.0.0.1:8380:8080'],
        volumes: [mount('secrets/jagveer_smtp-password', '/opt/keycloak/vault/jagveer_smtp-password')],
        environment: {
          KC_DB_URL_HOST: input.databaseHost, KC_DB_URL_DATABASE: 'keycloak',
          KC_DB_URL_PROPERTIES: '?sslmode=require', KC_DB_USERNAME: 'keycloak',
          KC_HOSTNAME: input.identityOrigin, KC_HTTP_ENABLED: 'true', KC_PROXY_HEADERS: 'xforwarded',
          KC_BOOTSTRAP_ADMIN_CLIENT_ID: 'bootstrap-admin',
        },
      },
      'check-clients': {
        image: identity, entrypoint: ['/opt/keycloak/realm-config/scripts/check-secrets.sh'],
        env_file: env('clients'), environment: { REALM_INSTANCES: ids.map(id => id + ':' + typeOf(input, id)).join(',') },
      },
      'configure-identity': {
        image: 'docker.io/adorsys/keycloak-config-cli:6.5.1-26.5.5@sha256:0955d98c8a341898b7aa177477edf8a1e90569ae50bbe7598141c1270b773274',
        depends_on: { 'check-clients': completed, identity: { condition: 'service_started' } },
        environment: variables, env_file: env('bootstrap', 'clients'),
        volumes: [mount('jagveer.yaml', '/config/jagveer.yaml')],
      },
      'configure-admin': {
        image: identity, entrypoint: ['/opt/keycloak/realm-config/scripts/admin-permissions.sh'],
        depends_on: { 'configure-identity': completed }, environment: admin, env_file: env('bootstrap'),
      },
      api: {
        image: image('backend'), restart: 'unless-stopped', depends_on: { 'configure-admin': completed },
        env_file: env('accounts'), environment: api,
        volumes: ['catalog.json', 'appsettings.extra.json'].map(name => mount(name, '/app/config/' + name)),
        networks: { default: {} },
      },
      web: {
        image: image('frontend'), restart: 'unless-stopped', ports: ['127.0.0.1:8300:8080'],
        environment: { API_UPSTREAM: 'http://api:8080', CSP_CONNECT_SRC: input.identityOrigin,
          INSTANCE_NAME: input.name, INSTANCE_DESCRIPTION: instance?.description ?? '', INSTANCE_ORIGIN: input.accountOrigin,
          INSTANCE_FAVICON: branding?.favicon ?? '', INSTANCE_SOCIAL_IMAGE: branding?.socialImage ?? '' },
        depends_on: { api: { condition: 'service_healthy' } },
      },
    },
    networks: {},
  };
}
