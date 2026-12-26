// The development stack's ports and URLs for dev/seed.mjs and dev/host-env.mjs: dev/dev.env, with the
// environment winning (as for compose and the Makefile).
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

const file = fileURLToPath(new URL('dev.env', import.meta.url));
const defaults = Object.fromEntries(
  fs.readFileSync(file, 'utf8').split('\n')
    .map((line) => line.match(/^\s*([A-Z0-9_]+)=(.*)$/))
    .filter(Boolean)
    .map(([, key, value]) => [key, value.trim()]),
);
const env = (key) => process.env[key] || defaults[key];
const local = (key) => `http://localhost:${env(key)}`;

export const APPS = ['arxtic', 'biostox', 'chaox', 'caxadia', 'ayrport', 'xygnal'];
/** Apps wired to the local stub model or Gemini. This stack leaves Caxadia Chat and Xygnal's research off. */
export const AI_APPS = ['arxtic', 'biostox', 'chaox'];
/** What DEV_APP can run on the host: an app, or the account center and its API. */
export const HOST_APPS = [...APPS, 'accounts'];
export const NAMES = {
  arxtic: 'Arxtic', biostox: 'Biostox', chaox: 'Chaox', caxadia: 'Caxadia', ayrport: 'Ayrport', xygnal: 'Xygnal',
  accounts: 'Account center',
};

const devApp = process.env.DEV_APP || '';
const accountsOnHost = devApp === 'accounts';

export const config = {
  ports: Object.fromEntries(Object.keys(defaults).map((key) => [key, env(key)])),
  // The account center and its API: the containers, or the host with DEV_APP=accounts.
  accounts: accountsOnHost ? local('HOST_SPA_PORT') : local('ACCOUNTS_PORT'),
  accountsApi: accountsOnHost ? local('HOST_ACCOUNTS_API_PORT') : local('ACCOUNTS_API_PORT'),
  keycloak: local('KEYCLOAK_PORT'),
  issuer: `${local('KEYCLOAK_PORT')}/realms/jagveer`,
  mailpit: local('MAILPIT_PORT'),
  model: local('MODEL_PORT'),
  arxticModel: local('ARXTIC_MODEL_PORT'),
  stripeState: local('STRIPE_PORT'),
  minio: local('MINIO_PORT'),
  apps: Object.fromEntries(APPS.map((app) => [app, local(`${app.toUpperCase()}_PORT`)])),
  sites: {
    'jagveer.com': local('SITE_JAGVEER_PORT'),
    'chaox.io': local('SITE_CHAOX_PORT'),
    'arxtic.ai': local('SITE_ARXTIC_PORT'),
    'biostox.ai': local('SITE_BIOSTOX_PORT'),
    'caxadia.com': local('SITE_CAXADIA_PORT'),
    'ayrport.com': local('SITE_AYRPORT_PORT'),
    'xygnal.ai': local('SITE_XYGNAL_PORT'),
  },
  hostApi: accountsOnHost
    ? local('HOST_ACCOUNTS_API_PORT')
    : devApp === 'caxadia' ? local('HOST_CAXADIA_API_PORT')
    : devApp === 'ayrport' ? local('HOST_AYRPORT_API_PORT')
    : local('HOST_API_PORT'),
  hostSpa: local('HOST_SPA_PORT'),
  mailpitSmtpPort: env('MAILPIT_SMTP_PORT'),
  postgresPort: env('POSTGRES_PORT'),
  chaox: { cloudrunner: local('CHAOX_CLOUDRUNNER_PORT') },
  // The stack's development secrets (stack/compose.saas.yaml).
  webhookSecret: process.env.STRIPE_WEBHOOK_SECRET || 'whsec_saas_stack',
  bootstrapAdmin: { clientId: 'bootstrap-admin', secret: 'stackBootstrapAdminSecret' },
  serviceSecrets: {
    arxtic: 'stackArxticServiceSecret', biostox: 'stackBiostoxServiceSecret', chaox: 'stackChaoxServiceSecret',
    caxadia: 'stackCaxadiaServiceSecret', ayrport: 'stackAyrportServiceSecret', xygnal: 'stackXygnalServiceSecret',
  },
  arxticCollab: {
    internalSecret: 'stack-arxtic-collab-internal-secret-development',
    tokenSecret: 'stack-arxtic-collab-token-secret-development',
  },
  chaoxCallbackSecret: 'stack-chaox-callback-secret',
  accountsAdminSecret: 'stackAccountsAdminSecret',
  accountsSmtp: { username: 'accounts', password: 'stack-accounts-smtp-password' },
  stripeApiKey: 'sk_test_stack',
  devApp,
};

/** Where an app's web UI is: on the host (ng serve) when it is DEV_APP, else its container. */
export const appUrl = (app) => (app === config.devApp ? config.hostSpa : config.apps[app]);
