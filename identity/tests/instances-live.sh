#!/usr/bin/env bash
# One realm for several instances of an app: who is told what, whose secret works where, and what a change of one leaves
# alone. A stack of its own on 127.0.0.1:18284, removed at the end. Needs Docker Compose 2.24 or later, curl, jq, openssl and
# the image: docker compose -f compose.identity.yaml build identity-keycloak
set -euo pipefail
cd "$(dirname "$0")/../.."
export GOOGLE_ENABLED=false GOOGLE_CLIENT_ID=dev-google-client-id IDENTITY_VAULT_DIR=./identity/dev/vault
export KEYCLOAK_PORT=${KEYCLOAK_PORT:-18284}
export KEYCLOAK_URL="http://localhost:$KEYCLOAK_PORT" REALM=jagveer
# shellcheck source=identity/tests/lib.sh
source identity/tests/lib.sh
out=$(mktemp -d)
export REALM_TEST_DIR=$out
stack=(docker compose -p "realm-instances-$$" -f compose.identity.yaml -f "$out/overlay.yaml")
cleanup() {
  if (($? != 0)); then "${stack[@]}" logs --no-color --tail 50 >&2 || true; fi
  "${stack[@]}" down --volumes >/dev/null 2>&1 || true
  rm -f "$out"/{jagveer.yaml,fixtures.yaml,overlay.yaml}
  rmdir "$out"
}
trap cleanup EXIT

# Two clients with the same product identity, but independent grants. Include
# another Ayrport instance and an Arxtic client for a second kind of app.
export REALM_INSTANCES=independent-arcade:ayrport,poetry-garden:ayrport,research:arxtic,visual-arts:ayrport
export ACCOUNTS_ADMIN_CLIENT_SECRET=fixtureAdmin
export POETRY_GARDEN_SERVICE_CLIENT_SECRET=fixturePoetry
export INDEPENDENT_ARCADE_SERVICE_CLIENT_SECRET=fixtureArcade
export RESEARCH_SERVICE_CLIENT_SECRET=fixtureResearch
export VISUAL_ARTS_SERVICE_CLIENT_SECRET=fixtureArts
identity/realm/scripts/prepare.sh "$out"
cat > "$out/fixtures.yaml" <<'YAML'
realm: jagveer
users:
  - username: reader@example.com
    email: reader@example.com
    emailVerified: true
    enabled: true
    firstName: Reader
    lastName: Fixture
    credentials:
      - type: password
        value: dev-password-reader
        temporary: false
    attributes:
      workspaces_poetry-garden:
        - '[{"id":"ws_shared","role":"owner","products":{"poetry-garden":{"tier":"pro"}}}]'
      workspaces_visual-arts:
        - '[{"id":"ws_shared","role":"viewer","products":{"visual-arts":{"tier":"free"}}}]'
YAML
# The importer runs as uid 65534. Both files contain synthetic data only.
chmod 644 "$out/jagveer.yaml" "$out/fixtures.yaml"
cat > "$out/overlay.yaml" <<'YAML'
x-check: &check
  REALM_INSTANCES: ${REALM_INSTANCES}
  ACCOUNTS_ADMIN_CLIENT_SECRET: ${ACCOUNTS_ADMIN_CLIENT_SECRET}
  POETRY_GARDEN_SERVICE_CLIENT_SECRET: ${POETRY_GARDEN_SERVICE_CLIENT_SECRET}
  INDEPENDENT_ARCADE_SERVICE_CLIENT_SECRET: ${INDEPENDENT_ARCADE_SERVICE_CLIENT_SECRET}
  RESEARCH_SERVICE_CLIENT_SECRET: ${RESEARCH_SERVICE_CLIENT_SECRET}
  VISUAL_ARTS_SERVICE_CLIENT_SECRET: ${VISUAL_ARTS_SERVICE_CLIENT_SECRET}

services:
  identity-config-check:
    environment: *check
  identity-config-cli:
    volumes: !override
      - ${REALM_TEST_DIR}/jagveer.yaml:/config/realm/jagveer.yaml:ro
      - ${REALM_TEST_DIR}/fixtures.yaml:/config/dev/fixtures.yaml:ro
    environment:
      <<: *check
      IMPORT_MANAGED_CLIENT: no-delete
      REALM_DISPLAY_NAME: Studio
      POETRY_GARDEN_DISPLAY_NAME: Poetry Garden
      INDEPENDENT_ARCADE_DISPLAY_NAME: Independent Arcade
      VISUAL_ARTS_DISPLAY_NAME: Visual Arts
YAML
for id in poetry-garden independent-arcade research visual-arts; do
  prefix=${id^^}
  prefix=${prefix//-/_}
  origin="https://$id.example.com"
  cat >> "$out/overlay.yaml" <<YAML
      ${prefix}_ROOT_URL: $origin
      ${prefix}_REDIRECT_URIS: '["$origin/auth/callback"]'
      ${prefix}_POST_LOGOUT_REDIRECT_URIS: $origin/
YAML
done
"${stack[@]}" up --no-build -d identity-config-cli
if ! "${stack[@]}" wait identity-config-cli; then
  echo 'Realm import failed' >&2
  exit 1
fi

tokens() { user_tokens "$1" "https://$1.example.com/auth/callback" reader@example.com dev-password-reader; }
first=$(tokens poetry-garden)
second=$(tokens visual-arts)
a=$(jwt_payload "$(jq -r .access_token <<<"$first")")
b=$(jwt_payload "$(jq -r .access_token <<<"$second")")
jq -e '.azp == "poetry-garden" and .aud == .azp and (has("resource_access") | not) and
  .workspaces == [{"id":"ws_shared","role":"owner","products":{"poetry-garden":{"tier":"pro"}}}]' <<<"$a" >/dev/null
jq -e '.azp == "visual-arts" and .aud == .azp and (has("resource_access") | not) and
  .workspaces == [{"id":"ws_shared","role":"viewer","products":{"visual-arts":{"tier":"free"}}}]' <<<"$b" >/dev/null
[[ $(jq -er .sub <<<"$a") == "$(jq -er .sub <<<"$b")" ]]
echo 'One identity received separate workspace claims and audiences, and no roles.'

pkce_start poetry-garden https://poetry-garden.example.com/auth/callback
page=$(browser_get "$AUTH_URL")
rm -f "$COOKIE_JAR"
[[ $page == *"Continue to Poetry Garden"* && $page != *"Visual Arts"* ]]
pkce_start poetry-garden https://visual-arts.example.com/auth/callback
status=$(curl -sS -o /dev/null -w '%{http_code}' "$AUTH_URL")
rm -f "$COOKIE_JAR"
[[ $status == 400 ]]
status=$(curl -sS -o /dev/null -w '%{http_code}' "$(oidc_url)/token" -d grant_type=refresh_token \
  -d client_id=visual-arts --data-urlencode "refresh_token=$(jq -er .refresh_token <<<"$first")")
[[ $status == 400 ]]
echo 'Only the correct destination was shown. Cross-instance callback and refresh requests failed.'

if client_credentials_token visual-arts-service "$POETRY_GARDEN_SERVICE_CLIENT_SECRET" >/dev/null 2>&1; then
  echo "A sibling credential was accepted" >&2
  exit 1
fi
for id in poetry-garden independent-arcade research visual-arts; do
  prefix=${id^^}
  secret="${prefix//-/_}_SERVICE_CLIENT_SECRET"
  token=$(client_credentials_token "$id-service" "${!secret}")
  body=$(jwt_payload "$token")
  jq -e --arg azp "$id-service" '.azp == $azp and .aud == "accounts-api" and (has("resource_access") | not)' <<<"$body" >/dev/null
done
echo 'Service credentials are distinct and carry no roles.'

# Exercise a service rotation and a browser origin move in this disposable realm.
admin=$(client_credentials_token bootstrap-admin dev-bootstrap-admin-secret master)
clients="$KEYCLOAK_URL/admin/realms/jagveer/clients"
get_client() {
  curl -fsS -H "Authorization: Bearer $admin" "$clients?clientId=$1" | jq -er 'if length == 1 then .[0].id else error("invalid fixture") end'
}
id=$(get_client research-service)
client_credentials_token research-service "$RESEARCH_SERVICE_CLIENT_SECRET" >/dev/null
fresh=$(curl -fsS -X POST -H "Authorization: Bearer $admin" "$clients/$id/client-secret" | jq -er .value)
if client_credentials_token research-service "$RESEARCH_SERVICE_CLIENT_SECRET" >/dev/null 2>&1; then
 echo 'Old research credential accepted' >&2
 exit 1
fi
client_credentials_token research-service "$fresh" >/dev/null
client_credentials_token poetry-garden-service "$POETRY_GARDEN_SERVICE_CLIENT_SECRET" >/dev/null
echo 'PASS Credential rotation affected only Research. Prior credential refused, new and sibling credentials accepted.'
id=$(get_client independent-arcade)
client=$(curl -fsS -H "Authorization: Bearer $admin" "$clients/$id")
new=$(jq '.rootUrl="https://moved.example.org"|.redirectUris=["https://moved.example.org/auth/callback"]|.attributes["post.logout.redirect.uris"]="https://moved.example.org/"' <<<"$client")
curl -fsS -X PUT -H "Authorization: Bearer $admin" -H "Content-Type: application/json" --data-binary @- "$clients/$id" <<<"$new" >/dev/null
pkce_start independent-arcade https://independent-arcade.example.com/auth/callback
status=$(curl -sS -o /dev/null -w '%{http_code}' "$AUTH_URL")
rm -f "$COOKIE_JAR"
[[ $status == 400 ]]
pkce_start independent-arcade https://moved.example.org/auth/callback
page=$(browser_get "$AUTH_URL")
rm -f "$COOKIE_JAR"
[[ $page == *'Continue to Independent Arcade'* ]]
echo 'PASS Controlled synthetic Arcade move denied former redirect and admitted only the new destination.'
