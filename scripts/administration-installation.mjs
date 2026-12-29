// Optional deployment. Keep operator grants, case routing and secrets out of product settings.
import { idsOf, resolveInstance } from './instances.mjs';

// The realm's clients of Administration, off without it: the prefix of each one's variables and its origin.
export function administrationClients({ administration: admin }) {
  if (!admin) return {};
  return { ADMINISTRATOR: admin.operatorOrigin, ...(admin.memberSignIn && { SUPPORT: admin.supportOrigin }) };
}

export function administrationFiles(input, files, profiles) {
  const admin = input.administration;
  if (!admin) return files;
  const { operatorOrigin, supportOrigin, internalOrigin, source, fallbackEmail, reviewers, digest } = admin;
  const image = input.images.registry + '/images/administration-backend@' + digest;
  const issuer = input.identityOrigin + '/realms/jagveer';
  const operations = files['operations.json'];
  const { services, networks } = files['compose.json'];
  const secret = name => 'administration-' + name;
  const path = name => './secrets/' + secret(name) + '.json';
  // Both sites serve people on 8080. What other services call is on 8081, and only the console's is of use to them.
  const workload = (name, audience, ...ports) => {
    operations.composeSecretFiles[secret(name)] = [path(name)];
    return {
      image, read_only: true, cap_drop: ['ALL'], security_opt: ['no-new-privileges:true'], tmpfs: ['/tmp'],
      environment: { ADMINISTRATION_SURFACE: audience, ADMINISTRATION_CONFIG: '/run/secrets/registration' },
      volumes: [{ type: 'bind', source: path(name), target: '/run/secrets/registration', read_only: true,
        bind: { create_host_path: false } }],
      networks: [secret(name)],
      ...(ports.length ? {
        ports: ports.map(port => '127.0.0.1:' + port), restart: 'unless-stopped',
        depends_on: { 'administration-migrate': { condition: 'service_completed_successfully' } },
      } : { command: ['migrate'] }),
    };
  };
  for (const name of ['operator', 'migrate', 'support']) networks[secret(name)] = {};
  services['administration-migrate'] = workload('migrate', 'operator');
  services['administration-operator'] = workload('operator', 'operator', '5290:8080', '5292:8081');
  services['administration-support'] = workload('support', 'support', '5291:8080');
  const instances = idsOf(input).map(id => resolveInstance(input, id, profiles));
  const queue = app => ({ Id: app.id, Name: app.config.instance.name });
  const general = { Id: 'general', Name: 'General support' };
  const queues = [general, ...instances.map(queue)];
  const publicQueues = [general, ...instances.filter(app => input.admission === 'open' &&
    app.listed && app.config.instance.admission === 'open').map(queue)];
  const common = { Authority: issuer, SourceUrl: source, Providers: [] };
  const enabled = { Enabled: true, FallbackEmail: fallbackEmail };
  const members = admin.memberSignIn && {
    MemberClientId: 'support', MemberAudience: 'support-api',
    HistoryOnly: queues.map(q => q.Id).filter(id => !publicQueues.some(q => q.Id === id)),
  };
  const console = {
    Administration: { ...common, SupportUrl: supportOrigin },
    Support: { ...enabled, Public: false, Queues: queues.map(q => ({ ...q,
      Reviewers: reviewers, Specialists: admin.specialists, Custodians: admin.custodians })) },
  };
  files['administration-operator.template.json'] = console;
  files['administration-migrate.template.json'] = { Administration: common };
  files['administration-support.template.json'] = {
    Administration: common, Support: { ...enabled, Public: true, Queues: publicQueues, ...members },
  };
  // The chart gives both sites one file, and Support drops what is the console's.
  const { Public, ...support } = console.Support;
  files['administration.values.json'] = {
    global: { imageRegistry: input.images.registry }, image: { repositoryPrefix: 'images' },
    backend: { image: { digest } },
    config: camel({ Administration: console.Administration, Support: { ...support, ...members } }),
    secrets: { existingSecret: 'administration-secrets' },
    externalDatabase: { host: input.databaseHost },
    support: { enabled: true, hostnames: [new URL(supportOrigin).hostname] },
    httpRoute: { hostnames: [new URL(operatorOrigin).hostname] },
  };
  operations.backups.administration = {
    database: 'administration', prefix: input.installationId + '/control/administration/',
  };
  operations.administration = {
    image, operatorOrigin, supportOrigin, internalOrigin, source, issuer,
    clients: [
      { client: 'administrator', audience: 'administration-api', origin: operatorOrigin, requireMfa: true },
      ...(admin.memberSignIn ? [{ client: 'support', audience: 'support-api', origin: supportOrigin }] : []),
    ],
  };
  return files;
}

// Settings as the chart's values name them.
function camel(value) {
  if (Array.isArray(value)) return value.map(camel);
  if (value === null || typeof value !== 'object') return value;
  return Object.fromEntries(Object.entries(value).map(([key, item]) => [key[0].toLowerCase() + key.slice(1), camel(item)]));
}
