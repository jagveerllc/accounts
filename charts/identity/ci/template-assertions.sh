#!/usr/bin/env bash
# Behaviour checks for the identity chart: render it with `helm template` and
# assert on the manifests, or on the error for values the chart must refuse.
# Needs only helm, awk and grep. CI runs it; locally:
#
#   charts/identity/ci/template-assertions.sh
set -euo pipefail

chart="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ci="$chart/ci"
failures=0

ok() { printf 'ok    %s\n' "$1"; }
not_ok() {
  printf 'FAIL  %s\n' "$1"
  failures=$((failures + 1))
}

# Renders release "t" (full name t-identity) in namespace "ns".
render() { helm template t "$chart" --namespace ns "$@"; }

# Like render, but a failure renders nothing (and the assertions on it fail)
# instead of stopping the script.
rendered() { render "$@" 2>/dev/null || true; }

# Prints the rendered document with the given kind and metadata.name.
doc() {
  awk -v kind="$1" -v name="$2" '
    function flush() { if (k == kind && n == name) printf "%s", buf; buf = ""; k = ""; n = ""; meta = 0 }
    /^---/ { flush(); next }
    { buf = buf $0 "\n" }
    /^kind: / { k = $2 }
    /^metadata:/ { meta = 1; next }
    meta && /^  name: / && n == "" { n = $2 }
    /^[^ #]/ { meta = 0 }
    END { flush() }'
}

# expect_has DESCRIPTION TEXT NEEDLE...: every needle occurs in TEXT.
expect_has() {
  local description=$1 text=$2 needle
  shift 2
  if [[ -z "$text" ]]; then
    not_ok "$description (nothing rendered)"
    return
  fi
  for needle in "$@"; do
    if ! grep -qF -- "$needle" <<<"$text"; then
      not_ok "$description (missing: $needle)"
      return
    fi
  done
  ok "$description"
}

# expect_lacks DESCRIPTION TEXT NEEDLE...: no needle occurs in TEXT.
expect_lacks() {
  local description=$1 text=$2 needle
  shift 2
  if [[ -z "$text" ]]; then
    not_ok "$description (nothing rendered)"
    return
  fi
  for needle in "$@"; do
    if grep -qF -- "$needle" <<<"$text"; then
      not_ok "$description (unexpected: $needle)"
      return
    fi
  done
  ok "$description"
}

# expect_refused DESCRIPTION MESSAGE HELM-ARGS...: rendering fails with MESSAGE.
expect_refused() {
  local description=$1 message=$2 output
  shift 2
  if output=$(render "$@" 2>&1); then
    not_ok "$description (rendered without error)"
  elif grep -qF -- "$message" <<<"$output"; then
    ok "$description"
  else
    not_ok "$description (error did not mention: $message)"
    printf '%s\n' "$output" | tail -5 | sed 's/^/      /'
  fi
}

# env_of TEXT NAME: the lines of one environment variable in TEXT.
env_of() { grep -A5 -- "- name: $2$" <<<"$1" | awk 'NR > 1 && /- name: /{exit} {print}' || true; }

defaults=(-f "$ci/default-values.yaml")

echo "# Required values"

expect_has "registry normalizes trailing slash" "$(rendered "${defaults[@]}" --set-string global.imageRegistry=registry.example.com/team/)" \
  "registry.example.com/team/images/accounts-keycloak:"
expect_refused "registry cannot include a scheme" "imageRegistry" "${defaults[@]}" --set-string global.imageRegistry=https://registry.example.com
expect_refused "display name cannot inject another line" "displayName" "${defaults[@]}" --set-string $'realm.displayName=First\nSecond'
expect_refused "Google identifier cannot interpolate variables" "clientId" "${defaults[@]}" --set-string "realm.google.clientId=bad\${env}"
for field in host from fromDisplayName replyTo user; do
  expect_refused "unsafe SMTP $field" "$field" "${defaults[@]}" --set-string "realm.smtp.$field=unsafe: value"
done

expect_refused "an image registry is required" "global.imageRegistry is required" \
  "${defaults[@]}" --set global.imageRegistry=
expect_refused "a hostname is required" "keycloak.hostname is required" \
  "${defaults[@]}" --set keycloak.hostname=
expect_refused "the hostname must be a URL" "hostname" \
  "${defaults[@]}" --set keycloak.hostname=login.example.com
expect_refused "the database host is required" "host" "${defaults[@]}" --set database.host=
expect_refused "the database Secret is required by the templates" "database.existingSecret is required" \
  "${defaults[@]}" --set database.existingSecret= --skip-schema-validation
expect_refused "the bootstrap admin Secret is required" "keycloak.bootstrapAdmin.existingSecret is required" \
  "${defaults[@]}" --set keycloak.bootstrapAdmin.existingSecret= --skip-schema-validation
expect_refused "the realm Secret is required with the config Job" "/realm/existingSecret" \
  "${defaults[@]}" --set realm.existingSecret=
expect_refused "each client needs app URLs (schema)" "appUrls" \
  "${defaults[@]}" --set 'realm.clients.chaox.appUrls=null'
expect_refused "each client needs app URLs (templates)" "realm.clients.chaox.appUrls" \
  "${defaults[@]}" --set 'realm.clients.chaox.appUrls=null' --skip-schema-validation
expect_refused "the Caxadia client needs app URLs too" "realm.clients.caxadia.appUrls" \
  "${defaults[@]}" --set 'realm.clients.caxadia.appUrls=null' --skip-schema-validation
expect_refused "app URLs must be URLs" "appUrls" \
  "${defaults[@]}" --set 'realm.clients.chaox.appUrls={app.chaox.io}'
# keycloak-config-cli puts both into the realm's YAML as they are, and fills in `$(...)` itself.
# shellcheck disable=SC2016 # the text is for keycloak-config-cli
for url in 'https://app.example.com/path' 'https://app.example.com\" enabled: \"false' 'https://$(env:SMTP_HOST)'; do
  expect_refused "app URLs are plain origins ($url)" "appUrls" \
    "${defaults[@]}" --set-json "realm.clients.chaox.appUrls=[\"$url\"]"
done
# shellcheck disable=SC2016 # as above
for path in '/' '/auth/callback\"]' '/auth/*' '/$(env:SMTP_HOST)'; do
  expect_refused "a callback is a plain path ($path)" "callbackPath" \
    "${defaults[@]}" --set-json "realm.clients.chaox.callbackPath=\"$path\""
done
expect_refused "Google needs a client ID" "realm.google.enabled requires realm.google.clientId" \
  "${defaults[@]}" --set realm.google.clientId= --skip-schema-validation
expect_refused "the page about terms needs both addresses" "realm.terms needs both termsUrl and privacyUrl" \
  "${defaults[@]}" --set realm.terms.termsUrl=https://example.com/terms
# shellcheck disable=SC2016 # as above
for url in 'http://example.com/terms' 'https://example.com/\"onclick' 'https://example.com/$(env:SMTP_HOST)'; do
  expect_refused "the terms are at a plain HTTPS address ($url)" "termsUrl" \
    "${defaults[@]}" --set realm.terms.privacyUrl=https://example.com/privacy --set-json "realm.terms.termsUrl=\"$url\""
done
expect_refused "SMTP needs a host and sender" "realm.smtp.host and realm.smtp.from" \
  "${defaults[@]}" --set realm.smtp.host= --skip-schema-validation
expect_refused "the vault needs the realm Secret even without the config Job" "realm.existingSecret (Keycloak's vault" \
  "${defaults[@]}" --set configCli.enabled=false --set realm.existingSecret= --skip-schema-validation
expect_refused "ingress and httpRoute are exclusive" "Enable either ingress or httpRoute" \
  -f "$ci/ingress-values.yaml" --set httpRoute.enabled=true --set 'httpRoute.parentRefs[0].name=gw'
realm_free=$(rendered "${defaults[@]}" --set configCli.enabled=false --set realm.existingSecret= \
  --set realm.google.enabled=false --set realm.smtp.auth=false \
  --set 'realm.clients.chaox.appUrls=null' --show-only templates/deployment.yaml)
expect_has "without the config Job, the realm values aren't needed" "$realm_free" "kind: Deployment"

echo "# Keycloak"

deployment=$(rendered "${defaults[@]}" --show-only templates/deployment.yaml)
expect_has "runs the optimized build" "$deployment" 'args: ["start", "--optimized"]'
expect_has "a stopping pod waits while the load balancer drains it, within its grace period" "$deployment" \
  "terminationGracePeriodSeconds: 90" "minReadySeconds: 30" "preStop:" "sleep:" "seconds: 60"
expect_lacks "Kubernetes before 1.30, without the preStop sleep action, skips the wait" \
  "$(rendered "${defaults[@]}" --kube-version 1.29.0 --show-only templates/deployment.yaml)" "preStop:"
expect_refused "the grace period must outlast the wait" "keycloak.terminationGracePeriodSeconds must be longer" \
  "${defaults[@]}" --set keycloak.shutdownDelaySeconds=90
expect_has "hostname and proxy headers" "$(env_of "$deployment" KC_HOSTNAME)" '"https://login.example.com"'
expect_has "trusts X-Forwarded-* headers" "$(env_of "$deployment" KC_PROXY_HEADERS)" '"xforwarded"'
expect_has "clusters with jdbc-ping" "$(env_of "$deployment" KC_CACHE_STACK)" '"jdbc-ping"'
expect_has "database password from its Secret" "$(env_of "$deployment" KC_DB_PASSWORD)" \
  "name: keycloak-database" "key: database-password" "optional: false"
expect_has "bootstrap admin client from its Secret" "$(env_of "$deployment" KC_BOOTSTRAP_ADMIN_CLIENT_SECRET)" \
  "name: keycloak-bootstrap-admin" "key: client-secret" "optional: false"
expect_has "bootstrap admin user is optional" "$(env_of "$deployment" KC_BOOTSTRAP_ADMIN_PASSWORD)" \
  "key: password" "optional: true"
expect_has "probes use the management port" "$deployment" \
  "path: /health/started" "path: /health/ready" "path: /health/live" "port: management"
expect_has "read-only root filesystem with writable /tmp and data" "$deployment" \
  "readOnlyRootFilesystem: true" "mountPath: /tmp" "mountPath: /opt/keycloak/data"
expect_lacks "no admin hostname by default" "$deployment" "KC_HOSTNAME_ADMIN"
expect_has "Google and SMTP secrets are vault files" "$deployment" \
  "mountPath: /opt/keycloak/vault" "secretName: keycloak-realm" \
  "key: google-client-secret" "path: jagveer_google-client-secret" \
  "key: smtp-password" "path: jagveer_smtp-password"
expect_lacks "no vault without Google or SMTP auth" "$realm_free" "/opt/keycloak/vault"

deployment=$(rendered -f "$ci/httproute-values.yaml" --show-only templates/deployment.yaml)
expect_has "hostname defaults to the first HTTPRoute hostname" "$(env_of "$deployment" KC_HOSTNAME)" \
  '"https://login.example.com"'
expect_has "replicas and a native sidecar" "$deployment" "replicas: 2" "name: cloud-sql-proxy" "restartPolicy: Always"
deployment=$(rendered -f "$ci/ingress-values.yaml" --show-only templates/deployment.yaml)
expect_has "image digest pins the image" "$deployment" \
  "image: registry.example.com/images/accounts-keycloak:1.2.3@sha256:0000000000000000000000000000000000000000000000000000000000000000"
expect_has "database URL properties and port" "$deployment" '"?sslmode=require"' '"6432"'
expect_has "admin hostname" "$(env_of "$deployment" KC_HOSTNAME_ADMIN)" '"https://login-admin.example.com"'

echo "# Config Job"

job=$(rendered "${defaults[@]}" --show-only templates/config-cli-job.yaml | doc Job t-identity-config)
expect_has "runs after install and upgrade" "$job" "helm.sh/hook: post-install,post-upgrade"
expect_has "pinned keycloak-config-cli image" "$job" \
  "image: docker.io/adorsys/keycloak-config-cli:6.5.1-26.5.5@sha256:0955d98c8a341898b7aa177477edf8a1e90569ae50bbe7598141c1270b773274"
expect_has "checks the secrets, then copies the realm files from the Keycloak image" \
  "$(grep -A12 -- "- name: realm-files" <<<"$job")" \
  "image: registry.example.com/images/accounts-keycloak:0.1.0" \
  "/opt/keycloak/realm-config/scripts/prepare.sh" "/config/realm"
expect_lacks "the default realm has every product, without a registry" "$job" "REALM_INSTANCES"
for id in arxtic ayrport biostox caxadia chaox xygnal; do
  expect_has "$id gets its own service credential and callback" "$job" \
    "${id^^}_SERVICE_CLIENT_SECRET" "key: $id-service-client-secret" "${id^^}_REDIRECT_URIS"
  expect_refused "$id needs an origin unless realm.instances leaves it out" "realm.clients.$id.appUrls" \
    "${defaults[@]}" --set "realm.clients.$id.appUrls=null"
done
expect_has "the secret check sees the substituted secrets" "$(env_of "$job" CHAOX_SERVICE_CLIENT_SECRET)" \
  "key: chaox-service-client-secret"
expect_has "the Caxadia service secret has its own key" "$(env_of "$job" CAXADIA_SERVICE_CLIENT_SECRET)" \
  "name: keycloak-realm" "key: caxadia-service-client-secret" "optional: false"
expect_has "the Ayrport service secret has its own key" "$(env_of "$job" AYRPORT_SERVICE_CLIENT_SECRET)" \
  "name: keycloak-realm" "key: ayrport-service-client-secret" "optional: false"
expect_has "keycloak-config-cli runs after it, then the admin permissions" "$job" \
  "initContainers:" "- name: config-cli" "containers:" "- name: admin-permissions" \
  'command: ["/opt/keycloak/realm-config/scripts/admin-permissions.sh"]'
expect_lacks "Google and SMTP secrets never reach the Job" "$job" \
  "GOOGLE_CLIENT_SECRET" "SMTP_PASSWORD" "google-client-secret" "smtp-password"
expect_has "talks to the in-cluster Service" "$(env_of "$job" KEYCLOAK_URL)" \
  '"http://t-identity.ns.svc.cluster.local:8080"'
expect_has "never deletes Keycloak's own client scopes or mappings" "$job" \
  "name: IMPORT_MANAGED_CLIENTSCOPE" "name: IMPORT_MANAGED_CLIENTSCOPEMAPPING" "value: no-delete"
expect_has "nor a sign-in flow made by hand" "$(env_of "$job" IMPORT_MANAGED_AUTHENTICATIONFLOW)" "value: no-delete"
expect_lacks "Administration's clients stay off without their addresses" "$job" "ADMINISTRATOR_" "SUPPORT_"
console=$(rendered "${defaults[@]}" --show-only templates/config-cli-job.yaml \
  --set realm.administration.consoleUrl=https://admin.example.com)
expect_has "the console's address turns its client on" "$(env_of "$console" ADMINISTRATOR_ENABLED)" 'value: "true"'
expect_has "with its one redirect address" "$(env_of "$console" ADMINISTRATOR_REDIRECT_URIS)" \
  'value: "[\"https://admin.example.com/\"]"'
expect_lacks "and leaves Support's off" "$console" "SUPPORT_"
expect_has "Support's address turns its client on" "$(env_of "$(rendered "${defaults[@]}" --show-only templates/config-cli-job.yaml \
  --set realm.administration.supportUrl=https://support.example.com)" SUPPORT_POST_LOGOUT_REDIRECT_URIS)" \
  'value: "https://support.example.com/"'
expect_lacks "nobody is asked about age and terms without their addresses" "$job" "TERMS_" "MINIMUM_AGE"
terms=$(rendered "${defaults[@]}" --show-only templates/config-cli-job.yaml \
  --set realm.terms.termsUrl=https://example.com/terms/ --set realm.terms.privacyUrl=https://example.com/privacy/)
expect_has "with them, new accounts are" "$(env_of "$terms" TERMS_ENABLED)$(env_of "$terms" TERMS_URL)$(env_of "$terms" PRIVACY_URL)" \
  'value: "true"' 'value: "https://example.com/terms/"' 'value: "https://example.com/privacy/"'
expect_has "from 18, unless the installation says otherwise" "$(env_of "$terms" MINIMUM_AGE)" 'value: "18"'
expect_has "redirect URIs derived from app URLs" "$(env_of "$job" CHAOX_REDIRECT_URIS)" \
  'value: "[\"https://app.chaox.example.com/auth/callback\"]"'
expect_has "post-logout redirects derived from app URLs" "$(env_of "$job" CHAOX_POST_LOGOUT_REDIRECT_URIS)" \
  'value: "https://app.chaox.example.com/"'
expect_has "the Caxadia client gets its own URLs" "$(env_of "$job" CAXADIA_ROOT_URL)" \
  'value: "https://app.caxadia.example.com"'
expect_has "Caxadia's redirect URI is exact" "$(env_of "$job" CAXADIA_REDIRECT_URIS)" \
  'value: "[\"https://app.caxadia.example.com/auth/callback\"]"'
expect_has "the Ayrport client gets its own URLs" "$(env_of "$job" AYRPORT_ROOT_URL)" \
  'value: "https://app.ayrport.example.com"'
expect_has "Ayrport's redirect URI is exact" "$(env_of "$job" AYRPORT_REDIRECT_URIS)" \
  'value: "[\"https://app.ayrport.example.com/auth/callback\"]"'
expect_has "client secrets from the realm Secret" "$(env_of "$job" ACCOUNTS_ADMIN_CLIENT_SECRET)" \
  "name: keycloak-realm" "key: accounts-admin-client-secret" "optional: false"
expect_has "unchanged files are skipped by default" "$(env_of "$job" IMPORT_CACHE_ENABLED)" '"true"'

job=$(rendered -f "$ci/httproute-values.yaml" --show-only templates/config-cli-job.yaml)
expect_has "several app URLs, trailing slashes trimmed" "$(env_of "$job" ARXTIC_REDIRECT_URIS)" \
  'https://app.arxtic.example.com/auth/callback\",\"https://app.staging.arxtic.example.com/auth/callback'
expect_has "a custom callback path" "$(env_of "$job" ACCOUNT_CENTER_REDIRECT_URIS)" \
  'https://account.example.com/callback'
expect_has "Google off" "$(env_of "$job" GOOGLE_ENABLED)" 'value: "false"'
deployment=$(rendered -f "$ci/httproute-values.yaml" --show-only templates/deployment.yaml)
expect_lacks "Google off and no SMTP auth: no vault mount" "$deployment" "/opt/keycloak/vault"
expect_has "extra realm files are applied after the image's" "$job" \
  'value: "/config/realm/*.yaml,/config/extra/*"' "mountPath: /config/extra"
expect_has "extra realm files ConfigMap" "$(doc ConfigMap t-identity-config <<<"$job")" "staging-users.yaml: |"
job=$(rendered -f "$ci/ingress-values.yaml" --show-only templates/config-cli-job.yaml)
expect_has "forceImport re-applies unchanged files" "$(env_of "$job" IMPORT_CACHE_ENABLED)" '"false"'
expect_lacks "no extra location without extra files" "$job" "/config/extra"

echo "# Routing"

route=$(rendered -f "$ci/httproute-values.yaml" --show-only templates/httproute.yaml)
expect_has "HTTPRoute routes the realm and resources" "$route" "value: /realms/jagveer/" "value: /resources/"
expect_lacks "HTTPRoute doesn't route the admin console, master realm, health or metrics" "$route" \
  "/admin/" "/realms/master/" "/health" "/metrics" "port: 9000"
ingress=$(rendered -f "$ci/ingress-values.yaml" --show-only templates/ingress.yaml)
expect_has "exposeAdminConsole routes the admin console" "$ingress" "path: /admin/" "path: /realms/master/"
expect_lacks "Ingress doesn't route health or metrics" "$ingress" "/health" "/metrics"

echo "# Network policy and disruption budget"

policies=$(rendered -f "$ci/httproute-values.yaml" --show-only templates/networkpolicy.yaml)
keycloak_policy=$(doc NetworkPolicy t-identity-keycloak <<<"$policies")
expect_has "replicas reach each other on the JGroups ports" "$keycloak_policy" "port: 7800" "port: 57800"
expect_has "the config Job may reach Keycloak's HTTP port" "$keycloak_policy" "app.kubernetes.io/component: config-cli"
expect_has "metrics only from metricsFrom" "$keycloak_policy" "kubernetes.io/metadata.name: monitoring"
expect_has "external egress excludes cloud metadata" "$keycloak_policy" \
  "- 169.254.0.0/16" "- 168.63.129.16/32" "- 100.100.100.200/32" "- fe80::/10" "- fd00:ec2::254/128" "- fd20:ce::254/128"
expect_has "the config Job only reaches Keycloak" "$(doc NetworkPolicy t-identity-clients <<<"$policies")" \
  "values: [config-cli, test]" "port: 8080"
expect_has "PodDisruptionBudget" \
  "$(rendered -f "$ci/httproute-values.yaml" --show-only templates/poddisruptionbudget.yaml)" "maxUnavailable: 1"

notes=$(helm install t "$chart" --namespace ns --dry-run=client "${defaults[@]}" 2>&1 | sed -n '/^NOTES:/,$p' || true)
expect_has "NOTES lists the Secret keys" "$notes" \
  "keycloak-database: database-password" "keycloak-bootstrap-admin: client-id, client-secret" \
  "keycloak-realm: arxtic-service-client-secret" "google-client-secret" "smtp-password"

echo "# Instance registry"

registry=(-f "$ci/instances-values.yaml")
job=$(rendered "${registry[@]}" --show-only templates/config-cli-job.yaml)
expect_has "complete sorted instance registry" "$job" \
  'value: "independent-arcade:ayrport,poetry-garden:ayrport,research:arxtic,visual-arts:ayrport"' \
  "name: IMPORT_MANAGED_CLIENT" "value: no-delete" "ACCOUNT_CENTER_ROOT_URL"
expect_has "instance credentials" "$job" \
  'key: poetry-garden-service-client-secret' 'key: visual-arts-service-client-secret'
expect_lacks "no legacy product credentials" "$job" 'AYRPORT_SERVICE_CLIENT_SECRET' 'ARXTIC_SERVICE_CLIENT_SECRET'
expect_has "instance brand" "$(env_of "$job" POETRY_GARDEN_DISPLAY_NAME)" 'value: "Poetry Garden"'
migrated=$(rendered "${registry[@]}" --show-only templates/config-cli-job.yaml \
  --set "realm.instances.arxtic.origin=https://old.example.com,realm.instances.arxtic.productId=arxtic,realm.instances.arxtic.name=Arxtic")
expect_has "migrated instance keeps client ID" "$migrated" "ARXTIC_SERVICE_CLIENT_SECRET" "ARXTIC_ROOT_URL"
expect_lacks "migrated default keeps product login theme" "$migrated" "ARXTIC_LOGIN_THEME"
expect_has "exact client callback" "$(env_of "$job" VISUAL_ARTS_REDIRECT_URIS)" \
  'value: "[\"https://gallery.example.com/auth/callback\"]"'
expect_has "exact client logout" "$(env_of "$job" INDEPENDENT_ARCADE_POST_LOGOUT_REDIRECT_URIS)" \
  'value: "https://arcade.example.com/"'
registry_notes=$(helm install t "$chart" --namespace ns --dry-run=client "${registry[@]}" 2>&1 | sed -n '/^NOTES:/,$p' || true)
expect_has "NOTES lists each instance's credentials" "$registry_notes" "visual-arts-service-client-secret" "accounts-admin-client-secret"
expect_lacks "NOTES leaves out products that aren't run" "$registry_notes" "xygnal-service-client-secret"
expect_refused "disabled product URLs" "Set only" "${registry[@]}" --set 'realm.clients.ayrport.appUrls[0]=https://example.com'
expect_refused "origin collision" "distinct origin" "${registry[@]}" --set 'realm.instances.visual-arts.origin=https://poetry.example.com'
expect_refused "API origin collision" "distinct origin" "${registry[@]}" --set 'realm.instances.research.origin=https://account.example.com'
expect_refused "canonical default port" "canonical HTTPS port" "${registry[@]}" --set 'realm.instances.research.origin=https://research.example.com:443'
expect_refused "oversized port" "canonical HTTPS port" "${registry[@]}" --set 'realm.instances.research.origin=https://research.example.com:70000'
expect_refused "unsafe callback" "canonical HTTPS origins" "${registry[@]}" --skip-schema-validation \
  --set 'realm.instances.visual-arts.origin=https://gallery.example.com/*'
expect_refused "wrong product binding" "product binding" "${registry[@]}" \
  --set 'realm.instances.arxtic.origin=https://studio.example.com,realm.instances.arxtic.productId=chaox'
for id in account-center admin-permissions f-service a--b foo-post-logout realm; do
  expect_refused "reserved instance $id" "reserved instance ID" "${registry[@]}" \
    --set "realm.instances.$id.origin=https://studio.example.com,realm.instances.$id.productId=chaox"
done

if ((failures > 0)); then
  echo "$failures assertion(s) failed"
  exit 1
fi
echo "All assertions passed"
