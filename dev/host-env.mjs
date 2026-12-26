// Prints the environment for running an API on the host against the development stack (dev/README.md): the
// same settings as its container (stack/compose.saas.yaml), with localhost URLs.
// - An app: Accounts' addresses and its client secret. Its worker runs in the API process.
// - arxtic also gets its collab service's URL and secrets: its collab service runs on the host too, on its
//   default ports (make host-collab, with this same environment).
// - caxadia: Chat is off. xygnal: web research and connected delivery are off, as in the stack.
// - ayrport: local storage and processing in the checkout's data/ (git-ignored), on port 5084 (its SPA's
//   proxy.conf.json); run without its launch profile (make host-api does).
//   Games are served from http://g-l<launch id>.games.ayrport.localhost:5084.
// - accounts: the control plane with its background workers (claim sync, Keycloak events, reservation expiry,
//   billing), against stripe-state, Mailpit and Keycloak's Admin API on localhost.
//
//   eval "$(node dev/host-env.mjs arxtic)"      (make host-env DEV_APP=arxtic; make host-api runs it for you)
//
// AI (Arxtic, Biostox, Chaox): the stub model unless <APP>_AI_PROVIDER (with _BASE_URL, _MODEL) is set, or
// GEMINI_API_KEY is (for the apps in REAL_AI, all three by default; model GEMINI_MODEL). A key is never printed:
// the output refers to $<APP>_AI_API_KEY or $GEMINI_API_KEY, which your shell expands.
import path from 'node:path';
import { fileURLToPath } from 'node:url';
const app = process.argv[2];
// What runs on the host decides where the account center is (env.mjs).
process.env.DEV_APP = app;
const { AI_APPS, APPS, HOST_APPS, NAMES, config } = await import('./env.mjs');
if (!HOST_APPS.includes(app)) {
  console.error(`Usage: node dev/host-env.mjs <${HOST_APPS.join('|')}>`);
  process.exit(2);
}
const APP = app.toUpperCase();
const repoDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const appDir = app === 'accounts' ? repoDir : process.env[`${APP}_DIR`] || path.join(repoDir, '..', app);

/** The AI provider settings for this app, and the variable its key comes from (never the key itself). */
function ai() {
  const real = (process.env.REAL_AI ?? AI_APPS.join(' ')).split(/[\s,]+/).includes(app);
  const gemini = !!process.env.GEMINI_API_KEY && real;
  const provider = process.env[`${APP}_AI_PROVIDER`] || (gemini ? 'gemini' : 'stub');
  if (provider === 'stub') {
    // Arxtic has its own stub model (arxtic-model in the stack).
    const stub = app === 'arxtic' ? config.arxticModel : config.model;
    return { Ai__Provider: 'openai', Ai__BaseUrl: `${stub}/v1`, Ai__Model: `e2e-${app}`, Ai__ApiKey: '' };
  }
  return {
    Ai__Provider: provider,
    Ai__BaseUrl: process.env[`${APP}_AI_BASE_URL`] || '',
    Ai__Model: process.env[`${APP}_AI_MODEL`] || (provider === 'gemini' ? process.env.GEMINI_MODEL || 'gemini-3.5-flash-lite' : ''),
    // Expanded by the shell that evaluates this output.
    Ai__ApiKey: { ref: `\${${APP}_AI_API_KEY:-\${GEMINI_API_KEY:-}}` },
  };
}

/** What every app's API shares: its container's settings with localhost URLs. */
const appEnv = (product) => ({
  ASPNETCORE_ENVIRONMENT: 'Development',
  App__PublicUrl: config.hostSpa,
  // Some appsettings.Development.json files set a connection string, which wins over Database:*; this replaces it.
  ConnectionStrings__Database:
    `Host=localhost;Port=${config.postgresPort};Database=${product};Username=${product};Password=${product};SSL Mode=Disable`,
  Database__Migrate: 'startup',
  // The service API is cluster-internal in production; here accounts-api publishes it on localhost.
  Accounts__Url: config.accounts,
  Accounts__ApiUrl: config.accountsApi,
  Accounts__Issuer: config.issuer,
  Accounts__ClientSecret: config.serviceSecrets[product],
  // Ayrport has no signing secret.
  ...(product !== 'ayrport' && { App__SigningSecret: `stack-${product}-signing-secret-development` }),
});

const appEnvs = {
  arxtic: () => ({
    ...appEnv('arxtic'), App__Role: 'all', ...ai(),
    Worker__PollIntervalMs: '1000',
    // The collab service on the host (make host-collab): its internal API on its default port; the same development
    // secrets as the stack's containers, which the collab service reads from this environment too.
    Collab__Url: 'http://localhost:8081',
    Collab__InternalSecret: config.arxticCollab.internalSecret,
    Collab__TokenSecret: config.arxticCollab.tokenSecret,
  }),
  biostox: () => ({ ...appEnv('biostox'), App__Role: 'all', ...ai() }),
  chaox: () => ({
    ...appEnv('chaox'), ...ai(),
    Storage__Provider: 's3',
    Storage__Bucket: 'chaox',
    Storage__S3__Endpoint: config.minio,
    Storage__S3__AccessKey: 'minioadmin',
    Storage__S3__SecretKey: 'minioadmin',
    CallbackAuth__SharedSecret: config.chaoxCallbackSecret,
    // The cloudrunner container; it calls back to this API (make up DEV_APP=chaox points it at the host).
    CloudRunner__BaseUrl: config.chaox.cloudrunner,
  }),
  caxadia: () => ({
    ...appEnv('caxadia'),
    // Caxadia has no launchSettings.json; its SPA's proxy.conf.json sends /api, /mcp and /read here.
    ASPNETCORE_URLS: `http://127.0.0.1:${config.ports.HOST_CAXADIA_API_PORT}`,
    Ai__Provider: 'none',
    Storage__Provider: 'database',
    Jobs__Enabled: 'true',
  }),
  ayrport: () => ({
    ...appEnv('ayrport'),
    ASPNETCORE_URLS: config.hostApi,
    Storage__Mode: 'local',
    Storage__Root: path.join(appDir, 'data'),
    Processing__Mode: 'local',
    GameDelivery__Enabled: 'true',
    GameDelivery__RootDomain: 'games.ayrport.localhost',
    GameDelivery__Scheme: 'http',
    GameDelivery__Port: config.ports.HOST_AYRPORT_API_PORT,
    GameDelivery__AppOrigin: config.hostSpa,
  }),
  xygnal: () => ({
    ...appEnv('xygnal'), App__Role: 'all',
    Ai__Provider: 'none',
    Delivery__Enabled: 'false',
  }),
};

/** The control plane's API with its workers: the accounts-api container's settings with localhost URLs. */
const accountsEnv = () => ({
  ASPNETCORE_ENVIRONMENT: 'Development',
  App__PublicUrl: config.accounts,
  // Development allows Stripe:ApiBase (stripe-state) and maps the credit grant endpoint.
  App__Environment: 'Development',
  // Replaces appsettings.Development.json's list (lists merge by index): the apps in their containers.
  ...Object.fromEntries(APPS.map((product, i) => [`App__ReturnUrlOrigins__${i}`, config.apps[product]])),
  // Its links to the apps in their containers and to the websites (profile sites), as in stack/compose.saas.yaml.
  ...Object.fromEntries(APPS.flatMap((product) => [
    [`App__ProductLinks__${product}__AppUrl`, config.apps[product]],
    [`App__ProductLinks__${product}__SiteUrl`, `http://localhost:${config.ports[`SITE_${product.toUpperCase()}_PORT`]}`],
  ])),
  ConnectionStrings__Database: `Host=localhost;Port=${config.postgresPort};Database=accounts;Username=accounts;Password=accounts;SSL Mode=Disable`,
  Database__Migrate: 'startup',
  Catalog__Path: path.join(repoDir, 'deploy', 'catalog.example.json'),
  Accounts__Issuer: config.issuer,
  Worker__Enabled: 'true',
  Keycloak__BaseUrl: config.keycloak,
  Keycloak__Realm: 'jagveer',
  Keycloak__ClientId: 'accounts-admin',
  Keycloak__ClientSecret: config.accountsAdminSecret,
  Email__Provider: 'smtp',
  Email__From: 'no-reply@account.localhost',
  Email__Smtp__Host: 'localhost',
  Email__Smtp__Port: config.mailpitSmtpPort,
  Email__Smtp__Username: config.accountsSmtp.username,
  Email__Smtp__Password: config.accountsSmtp.password,
  Email__Smtp__Security: 'none',
  Billing__Provider: 'stripe',
  Stripe__ApiBase: config.stripeState,
  Stripe__ApiKey: config.stripeApiKey,
  Stripe__WebhookSecret: config.webhookSecret,
});

const env = app === 'accounts' ? accountsEnv() : appEnvs[app]();

const quote = (value) => `'${String(value).replace(/'/g, `'\\''`)}'`;
const project = `${app[0].toUpperCase()}${app.slice(1)}.Api`;
console.log(`# ${NAMES[app]} on the host against the development stack (dev/README.md). In this shell:`);
const watchArgs = app === 'ayrport' ? `${project} --no-launch-profile` : project;
console.log(`#   cd ${path.join(appDir, 'backend')} && dotnet watch --project ${watchArgs}  (API on ${config.hostApi})`);
console.log(`# and in another terminal (no environment needed):`);
console.log(`#   cd ${path.join(appDir, 'spa', app)} && npm ci && npx ng serve --port ${config.ports.HOST_SPA_PORT}  (SPA on ${config.hostSpa})`);
if (app === 'arxtic') {
  console.log(`# and Arxtic's collab service in a third, with this environment (make host-collab DEV_APP=arxtic builds doc-core first):`);
  console.log(`#   cd ${path.join(appDir, 'collab')} && npm ci && npm run build && npm start  (/collab on :8080, its internal API on :8081)`);
}
for (const [key, value] of Object.entries(env)) {
  // An empty optional setting is left out, so the app's default applies.
  if (value === '' && key !== 'Ai__ApiKey') continue;
  console.log(typeof value === 'object' ? `export ${key}="${value.ref}"` : `export ${key}=${quote(value)}`);
}
