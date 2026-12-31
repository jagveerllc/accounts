#!/usr/bin/env bash
# Smoke tests for the jagveer realm (PLAN 12.12 and 12.15) against a running
# Keycloak, by default the one from compose.identity.yaml. Needs bash, curl,
# jq and openssl.
#
#   docker compose -f compose.identity.yaml up --build --wait   # see identity/README.md
#   identity/tests/smoke.sh
#
# What it checks:
#   a. service clients' client-credentials tokens: `aud` is accounts-api, and
#      they carry no roles;
#   b. workspaces_<product> attributes written with the accounts-admin client
#      (one of them ~8 KB) come back unchanged as the `workspaces` claim of
#      that product's access token only (Caxadia's also carries
#      caxadia_actor=human); refresh tokens work once, and offline_access is
#      refused;
#   c. users can't see or change workspaces_*: account REST API, registration
#      and update-profile forms; registration sends a verification email and
#      the control plane can read the REGISTER event; nobody holds a password
#      or a session for an address before its owner has confirmed it;
#   d. re-running the realm configuration changes nothing (when
#      RERUN_CONFIG_CLI is set to a command that re-runs it);
#   e. operators sign in to Administration with a password and an authenticator
#      app each time, whatever session they have; Support's tokens name nobody;
#   f. Google's sign-in, with a second realm in Google's place, asks for the code
#      of an authenticator app when the account has one, and only then;
#   g. the page about age and terms, turned on for this and off again (with
#      RERUN_CONFIG_CLI): new accounts agree once, with a password and with
#      Google, and accounts from before aren't asked;
#   plus the common-password list, admin rights (accounts-admin can't map
#   roles; no human holds a realm-management role), the audit trail and the
#   realm settings.
#
# Environment (defaults match compose.identity.yaml):
#   KEYCLOAK_URL                  http://localhost:8280
#   APP_REDIRECT_URI              a redirect URI registered for every browser client
#   CONSOLE_REDIRECT_URI, SUPPORT_REDIRECT_URI  the same for administrator and support
#   *_SERVICE_CLIENT_SECRET, ACCOUNTS_ADMIN_CLIENT_SECRET
#   KEYCLOAK_ADMIN_CLIENT_ID/_SECRET  master realm admin, for the admin rights,
#                                 Google, settings and idempotency checks (skipped when empty)
#   MAILPIT_URL                   checks the verification email (skipped when empty)
#   RERUN_CONFIG_CLI              command that re-applies the realm (d)
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
# shellcheck source=identity/tests/lib.sh
source "$here/lib.sh"

: "${APP_REDIRECT_URI:=http://localhost:8080/auth/callback}"
: "${CONSOLE_REDIRECT_URI:=http://localhost:5290/}"
: "${SUPPORT_REDIRECT_URI:=http://localhost:5291/}"
: "${ARXTIC_SERVICE_CLIENT_SECRET:=dev-arxtic-service-secret}"
: "${BIOSTOX_SERVICE_CLIENT_SECRET:=dev-biostox-service-secret}"
: "${CAXADIA_SERVICE_CLIENT_SECRET:=dev-caxadia-service-secret}"
: "${CHAOX_SERVICE_CLIENT_SECRET:=dev-chaox-service-secret}"
: "${AYRPORT_SERVICE_CLIENT_SECRET:=dev-ayrport-service-secret}"
: "${XYGNAL_SERVICE_CLIENT_SECRET:=dev-xygnal-service-secret}"
: "${ACCOUNTS_ADMIN_CLIENT_SECRET:=dev-accounts-admin-secret}"
: "${KEYCLOAK_ADMIN_CLIENT_ID=bootstrap-admin}"
: "${KEYCLOAK_ADMIN_CLIENT_SECRET=dev-bootstrap-admin-secret}"
: "${MAILPIT_URL=http://localhost:8325}"
: "${RERUN_CONFIG_CLI:=}"

products=(arxtic ayrport biostox caxadia chaox xygnal)
failures=0
created_users=()

ok() { printf 'ok    %s\n' "$1"; }
not_ok() {
  printf 'FAIL  %s\n' "$1"
  failures=$((failures + 1))
}
# check DESCRIPTION JSON JQ-FILTER: the filter must be true for the JSON.
check() {
  if jq -e "$3" >/dev/null 2>&1 <<<"$2"; then ok "$1"; else
    not_ok "$1"
    printf '      %s\n' "$(head -c 400 <<<"$2")"
  fi
}
# check_status DESCRIPTION STATUS EXPECTED...: STATUS is one of EXPECTED.
check_status() {
  local description=$1 status=$2 expected
  shift 2
  for expected in "$@"; do
    if [[ "$status" == "$expected" ]]; then
      ok "$description"
      return
    fi
  done
  not_ok "$description (HTTP $status)"
}

admin_api() { printf '%s/admin/realms/%s' "$KEYCLOAK_URL" "$REALM"; }
uri() { jq -rn --arg v "$1" '$v|@uri'; }

cleanup() {
  if [[ -n "${stand_in:-}" ]]; then remove_stand_in || true; fi
  [[ ${#created_users[@]} -gt 0 && -n "${admin_token:-}" ]] || return 0
  local id
  for id in "${created_users[@]}"; do
    curl -fsS -o /dev/null -X DELETE -H "Authorization: Bearer $admin_token" "$(admin_api)/users/$id" || true
  done
}
trap cleanup EXIT

# workspaces_json PRODUCT COUNT: the claim for one product (PLAN 12.6 and
# 12.15: only that product under `products`, null limits left out).
workspaces_json() {
  jq -cn --arg product "$1" --argjson count "$2" '
    [range(0; $count) as $i | {
      id: ("ws_01JBX" + ("0000000000000000000" + ($i | tostring))[-19:] + "A"),
      slug: ("team-" + ($i | tostring)),
      name: ("Team " + ($i | tostring)),
      kind: (if $i == 0 then "personal" else "team" end),
      role: (["owner", "admin", "member", "viewer"][$i % 4]),
      products: {($product): {tier: "team", limits: {members: 25}, features: (if $product == "caxadia"
        then ["agent_members", "ai", "long_form", "paid_badge", "team_publishing"]
        elif $product == "ayrport" then ["ai", "publish_games"] else ["cloud", "plugins"] end)}}
    }]'
}

# create_user EMAIL: creates a verified user with the admin token; prints its id.
create_user() {
  local body headers
  body=$(jq -cn --arg email "$1" '{username: $email, email: $email, emailVerified: true, enabled: true,
    firstName: "Smoke", lastName: "Test",
    credentials: [{type: "password", value: "smoke-test-password", temporary: false}]}')
  headers=$(curl -fsS -D - -o /dev/null -X POST -H "Authorization: Bearer $admin_token" \
    -H 'Content-Type: application/json' -d "$body" "$(admin_api)/users")
  sed -n 's/^[Ll]ocation: *//p' <<<"$headers" | tr -d '\r' | sed 's|.*/||'
}

user_json() { curl -fsS -H "Authorization: Bearer $admin_token" "$(admin_api)/users/$1"; }

# The user's workspaces_* attributes as {product: parsed JSON}.
attributes_of() {
  user_json "$1" | jq -c '.attributes // {} | with_entries(select(.key | startswith("workspaces_")))
    | with_entries(.key |= ltrimstr("workspaces_") | .value |= (.[0] | fromjson))'
}

echo "# Discovery"
discovery=$(curl -fsS "$KEYCLOAK_URL/realms/$REALM/.well-known/openid-configuration")
check "issuer is $KEYCLOAK_URL/realms/$REALM" "$discovery" ".issuer == \"$KEYCLOAK_URL/realms/$REALM\""
check "PKCE S256 is supported" "$discovery" '.code_challenge_methods_supported | index("S256")'

echo "# a. Service clients"
for product in "${products[@]}"; do
  secret_var="$(tr '[:lower:]' '[:upper:]' <<<"$product")_SERVICE_CLIENT_SECRET"
  token=$(client_credentials_token "$product-service" "${!secret_var}")
  check "$product-service: aud is accounts-api, azp, 5 minutes, no roles" "$(jwt_payload "$token")" \
    ".aud == \"accounts-api\" and .azp == \"$product-service\" and (.exp - .iat) == 300
     and (has(\"resource_access\") or has(\"realm_access\") | not)"
done
check_status "a public product client can't use client credentials" \
  "$(curl -sS -o /dev/null -w '%{http_code}' "$(oidc_url)/token" -d grant_type=client_credentials -d client_id=chaox)" 400 401
check_status "a product client can't use the password grant" \
  "$(curl -sS -o /dev/null -w '%{http_code}' "$(oidc_url)/token" -d grant_type=password -d client_id=chaox \
    -d username=nobody@example.com -d password=x)" 400 401
check_status "the realm's admin-cli can't use the password grant" \
  "$(curl -sS -o /dev/null -w '%{http_code}' "$(oidc_url)/token" -d grant_type=password -d client_id=admin-cli \
    -d username=nobody@example.com -d password=x)" 400 401

echo "# b. Per-product workspaces claims"
admin_token=$(client_credentials_token accounts-admin "$ACCOUNTS_ADMIN_CLIENT_SECRET")
check "accounts-admin only has query-users and view-events" "$(jwt_payload "$admin_token")" \
  '(.resource_access["realm-management"].roles | sort) == ["query-users", "view-events"]
   and (.resource_access | keys) == ["realm-management"]'
check_status "accounts-admin can't read clients" \
  "$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $admin_token" "$(admin_api)/clients")" 403

email="smoke-$(openssl rand -hex 4)@example.com"
user_id=$(create_user "$email")
created_users+=("$user_id")
expected=$(jq -cn --argjson a "$(workspaces_json arxtic 3)" --argjson b "$(workspaces_json biostox 2)" \
  --argjson x "$(workspaces_json caxadia 2)" --argjson c "$(workspaces_json chaox 44)" \
  --argjson s "$(workspaces_json ayrport 4)" --argjson g "$(workspaces_json xygnal 2)" \
  '{arxtic: $a, biostox: $b, caxadia: $x, chaox: $c, ayrport: $s, xygnal: $g}')
size=$(jq -c .chaox <<<"$expected" | wc -c | tr -d ' ')
check "the chaox claim is about 8 KB ($size bytes)" "$size" '. > 7500 and . < 9000'

# The control plane's write: read the user, set the attributes, write it back.
user=$(user_json "$user_id" | jq -c --argjson ws "$expected" \
  '.attributes = ((.attributes // {}) + ($ws | with_entries(.key |= "workspaces_" + . | .value |= [tojson])))')
check_status "accounts-admin can write every workspaces_<product> attribute" \
  "$(curl -sS -o /dev/null -w '%{http_code}' -X PUT -H "Authorization: Bearer $admin_token" \
    -H 'Content-Type: application/json' -d "$user" "$(admin_api)/users/$user_id")" 204
check "the attributes round-trip through the Admin API" "$(attributes_of "$user_id")" ". == $expected"
check "writing them kept the user's other fields" "$(user_json "$user_id")" \
  '.firstName == "Smoke" and .lastName == "Test" and .emailVerified == true'
check_status "a common password is refused, in any case (passwordBlacklist)" \
  "$(curl -sS -o /dev/null -w '%{http_code}' -X PUT -H "Authorization: Bearer $admin_token" \
    -H 'Content-Type: application/json' -d '{"type": "password", "value": "QwertyUiop", "temporary": false}' \
    "$(admin_api)/users/$user_id/reset-password")" 400

for product in "${products[@]}"; do
  tokens=$(user_tokens "$product" "$APP_REDIRECT_URI" "$email" smoke-test-password)
  access=$(jwt_payload "$(jq -r .access_token <<<"$tokens")")
  check "$product: the workspaces claim is workspaces_$product, with no other product" "$access" \
    ".workspaces == $(jq -c ".$product" <<<"$expected")
     and ([.workspaces[].products | keys[]] | unique) == [\"$product\"]"
  check "$product: aud is $product, 5 minutes" "$access" ".aud == \"$product\" and (.exp - .iat) == 300"
  check "$product: ID token has no workspaces claim" "$(jwt_payload "$(jq -r .id_token <<<"$tokens")")" \
    'has("workspaces") | not'
  # Caxadia refuses OIDC tokens that don't say they stand for a person; no other product gets the claim.
  if [[ "$product" == caxadia ]]; then
    check "caxadia: the access token has caxadia_actor = human, the ID token doesn't" \
      "$(jq -cn --argjson a "$access" --argjson i "$(jwt_payload "$(jq -r .id_token <<<"$tokens")")" '{a: $a, i: $i}')" \
      '.a.caxadia_actor == "human" and (.i | has("caxadia_actor") | not)'
  else
    check "$product: no caxadia_actor claim" "$access" 'has("caxadia_actor") | not'
  fi
done
userinfo=$(curl -fsS -H "Authorization: Bearer $(jq -r .access_token <<<"$tokens")" "$(oidc_url)/userinfo")
check "userinfo has no workspaces claim" "$userinfo" '(has("workspaces") | not) and .email != null'
tokens=$(user_tokens account-center "$APP_REDIRECT_URI" "$email" smoke-test-password)
check "account-center: aud is only account-center, no workspaces claim" \
  "$(jwt_payload "$(jq -r .access_token <<<"$tokens")")" '.aud == "account-center" and (has("workspaces") | not)'

echo "# Administration"
tokens=$(user_tokens support "$SUPPORT_REDIRECT_URI" "$email" smoke-test-password)
check "support: aud is only support-api, and neither a name nor an address" \
  "$(jwt_payload "$(jq -r .access_token <<<"$tokens")")" '.aud == "support-api" and .sub != null
    and ([has("email", "name", "preferred_username", "workspaces")] | any | not)'
# An operator of their own: with an authenticator app every sign-in with a password asks for its code.
operator="operator-$(openssl rand -hex 4)@example.com"
created_users+=("$(create_user "$operator")")
# totp SECRET [STEPS]: the code of an authenticator app, now or STEPS periods of 30 seconds later.
totp() {
  local counter hash offset
  counter=$(printf '%016x' "$(($(date +%s) / 30 + ${2:-0}))")
  # shellcheck disable=SC2001,SC2059 # the counter's bytes
  hash=$(printf "$(sed 's/../\\x&/g' <<<"$counter")" | openssl dgst -sha1 -mac HMAC -macopt "key:$1" | sed 's/.* //')
  offset=$((16#${hash:39:1} * 2))
  printf '%06d' "$(((16#${hash:offset:8} & 0x7fffffff) % 1000000))"
}
# Someone who is signed in to an app, in the same browser.
pkce_start chaox "$APP_REDIRECT_URI"
session=$COOKIE_JAR
browser_post "$(html_form_action "$(browser_get "$AUTH_URL")" kc-form-login)" \
  "username=$operator" "password=smoke-test-password" "credentialId=" >/dev/null
# console_password: opens the console's sign-in with that session and sends the password; prints what follows.
console_password() {
  local page action
  pkce_start administrator "$CONSOLE_REDIRECT_URI"
  rm -f "$COOKIE_JAR"
  COOKIE_JAR=$session
  page=$(browser_open "$AUTH_URL")
  action=$(html_form_action "$page" kc-form-login) || return 1
  browser_follow "$(browser_post "$action" "username=$operator" "password=smoke-test-password" "credentialId=")"
}
# The two sign-ins run in this shell, which keeps CODE_VERIFIER.
result=$(mktemp)
if console_password >"$result" && action=$(html_form_action "$(<"$result")" kc-totp-settings-form); then
  ok "administrator: an app's session doesn't count, and without an authenticator app the password leads to setting one up"
  secret=$(grep -o 'name="totpSecret" value="[^"]*"' "$result" | cut -d'"' -f4)
  browser_follow "$(browser_post "$action" "totp=$(totp "$secret")" "totpSecret=$secret" "userLabel=smoke")" >"$result"
  tokens=$(exchange_code administrator "$CONSOLE_REDIRECT_URI" "$(<"$result")")
  check "administrator: aud is only administration-api, level 2, a sign-in time, no address, roles or workspaces" \
    "$(jwt_payload "$(jq -r .access_token <<<"$tokens")")" '.aud == "administration-api" and .acr == "2"
      and (.auth_time | type) == "number" and .sub != null
      and ([has("email", "workspaces", "realm_access", "resource_access")] | any | not)'
  refreshed=$(curl -fsS "$(oidc_url)/token" -d grant_type=refresh_token -d client_id=administrator \
    --data-urlencode "refresh_token=$(jq -r .refresh_token <<<"$tokens")")
  check "administrator: a refresh keeps the level and the time of the sign-in" \
    "$(jq -cn --argjson a "$(jwt_payload "$(jq -r .access_token <<<"$tokens")")" \
      --argjson b "$(jwt_payload "$(jq -r .access_token <<<"$refreshed")")" '[$a, $b]')" \
    '.[0].auth_time == .[1].auth_time and .[1].acr == "2"'
  if console_password >"$result" && action=$(html_form_action "$(<"$result")" kc-otp-login-form); then
    ok "administrator: the next sign-in asks for the password and the code again"
    check "administrator: a wrong code doesn't get in" \
      "$(jq -Rs . <<<"$(browser_follow "$(browser_post "$action" "otp=000000")")")" 'contains("kc-otp-login-form")'
  else
    not_ok "administrator: the next sign-in asks for the password and the code again"
  fi
  # Whoever can read the operator's mail sets a new password with it, and nothing more: the authenticator app stays.
  if [[ -n "$MAILPIT_URL" ]]; then
    pkce_start administrator "$CONSOLE_REDIRECT_URI"
    link=$(grep -o 'href="[^"]*login-actions/reset-credentials[^"]*"' <<<"$(browser_get "$AUTH_URL")" | head -1 | cut -d'"' -f2)
    action=$(html_form_action "$(browser_get "$KEYCLOAK_URL${link//&amp;/&}")" kc-reset-password-form)
    browser_follow "$(browser_post "$action" "username=$operator")" >/dev/null
    sleep 2
    mail=$(curl -fsS "$MAILPIT_URL/api/v1/search?query=$(uri "to:$operator")")
    link=$(curl -fsS "$MAILPIT_URL/api/v1/message/$(jq -r '.messages[0].ID' <<<"$mail")" | jq -r .Text |
      grep -o "$KEYCLOAK_URL/realms/$REALM/login-actions/action-token[^[:space:]]*" | head -1)
    browser_open "$link" >"$result"
    if action=$(html_form_action "$(<"$result")" kc-passwd-update-form); then
      browser_follow "$(browser_post "$action" "password-new=smoke-test-password-2" "password-confirm=smoke-test-password-2")" >"$result"
      check "administrator: the new password from an email doesn't replace the authenticator app" "$(jq -Rs . <"$result")" \
        '(contains("kc-totp-settings-form") | not) and contains("kc-info-message")'
      reset_jar=$COOKIE_JAR
      pkce_start chaox "$APP_REDIRECT_URI"
      rm -f "$COOKIE_JAR"
      COOKIE_JAR=$reset_jar
      check "administrator: nor is it a sign-in: an app then asks for the password and the code" \
        "$(page=$(browser_open "$AUTH_URL") && action=$(html_form_action "$page" kc-form-login) &&
          browser_follow "$(browser_post "$action" "username=$operator" "password=smoke-test-password-2" "credentialId=")" | jq -Rs .)" \
        'contains("kc-otp-login-form")'
    else
      not_ok "administrator: the email about a forgotten password leads to a new password, and not to a new authenticator app"
    fi
    rm -f "$COOKIE_JAR"
  fi
else
  not_ok "administrator: an app's session doesn't count, and without an authenticator app the password leads to setting one up"
fi
pkce_start administrator "$CONSOLE_REDIRECT_URI"
check "administrator: the page has the console's own theme, without Google and new accounts" "$(jq -Rs . <<<"$(browser_get "$AUTH_URL")")" \
  'contains("/login/administration/css/administration.css") and contains("Sign in to Administration")'
rm -f "$COOKIE_JAR" "$session" "$result"

echo "# Refresh tokens"
tokens=$(user_tokens chaox "$APP_REDIRECT_URI" "$email" smoke-test-password)
refresh=$(jq -r .refresh_token <<<"$tokens")
refresh_status() {
  curl -sS -o /dev/null -w '%{http_code}' "$(oidc_url)/token" -d grant_type=refresh_token \
    -d client_id=chaox --data-urlencode "refresh_token=$refresh"
}
check_status "a refresh token works once" "$(refresh_status)" 200
check_status "reusing a refresh token is refused" "$(refresh_status)" 400
for client in "${products[@]}" account-center; do
  pkce_start "$client" "$APP_REDIRECT_URI"
  result=$(browser_open "${AUTH_URL/scope=openid/scope=openid%20offline_access}")
  rm -f "$COOKIE_JAR"
  if [[ "$result" == "$APP_REDIRECT_URI"*"error=invalid_scope"* ]]; then
    ok "$client: scope offline_access is refused"
  else
    not_ok "$client: scope offline_access is refused"
  fi
done

echo "# c. Users can't see or change workspaces_*"
forged_attributes='{"workspaces_arxtic":["[{\"id\":\"ws_forged\"}]"],"workspaces_biostox":["[{\"id\":\"ws_forged\"}]"],"workspaces_caxadia":["[{\"id\":\"ws_forged\"}]"],"workspaces_chaox":["[{\"id\":\"ws_forged\"}]"],"workspaces_ayrport":["[{\"id\":\"ws_forged\"}]"],"workspaces_xygnal":["[{\"id\":\"ws_forged\"}]"],"workspaces":["[{\"id\":\"ws_forged\"}]"]}'
forged_fields=('workspaces_arxtic=[{"id":"ws_forged"}]' 'workspaces_biostox=[{"id":"ws_forged"}]'
  'workspaces_caxadia=[{"id":"ws_forged"}]' 'workspaces_chaox=[{"id":"ws_forged"}]'
  'workspaces_ayrport=[{"id":"ws_forged"}]' 'workspaces_xygnal=[{"id":"ws_forged"}]'
  'workspaces=[{"id":"ws_forged"}]')

account_redirect="$KEYCLOAK_URL/realms/$REALM/account/"
tokens=$(user_tokens account-console "$account_redirect" "$email" smoke-test-password)
account_token=$(jq -r .access_token <<<"$tokens")
account=$(curl -fsS -H "Authorization: Bearer $account_token" -H 'Accept: application/json' \
  "$KEYCLOAK_URL/realms/$REALM/account/?userProfileMetadata=true")
check "account API: no workspaces_* attribute is returned or in the profile metadata" "$account" \
  '([.attributes // {} | keys[] | select(startswith("workspaces"))] | length == 0)
   and ([.userProfileMetadata.attributes[].name | select(startswith("workspaces"))] | length == 0)
   and .email != null'
forged=$(jq -c --argjson f "$forged_attributes" '.attributes = ((.attributes // {}) + $f) | del(.userProfileMetadata)' <<<"$account")
status=$(curl -sS -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $account_token" \
  -H 'Content-Type: application/json' -H 'Accept: application/json' -d "$forged" "$KEYCLOAK_URL/realms/$REALM/account/")
check "account API: an update with workspaces_* leaves them unchanged (HTTP $status)" "$(attributes_of "$user_id")" \
  ". == $expected"

# An account can't be moved onto an address that its owner hasn't confirmed: Google's sign-in would later join it.
moved=$(jq -c '.email = "smoke-moved@example.com" | .username = .email | del(.userProfileMetadata)' <<<"$account")
curl -sS -o /dev/null -X POST -H "Authorization: Bearer $account_token" \
  -H 'Content-Type: application/json' -H 'Accept: application/json' -d "$moved" "$KEYCLOAK_URL/realms/$REALM/account/"
check "account API: nobody can change the address of their account" "$(user_json "$user_id")" \
  ".email == \"$email\" and .username == \"$email\" and .emailVerified == true"

# The update-profile form, as shown when the update-profile action is pending.
user=$(user_json "$user_id" | jq -c '.requiredActions = ["UPDATE_PROFILE"]')
curl -fsS -o /dev/null -X PUT -H "Authorization: Bearer $admin_token" -H 'Content-Type: application/json' \
  -d "$user" "$(admin_api)/users/$user_id"
pkce_start chaox "$APP_REDIRECT_URI"
page=$(browser_get "$AUTH_URL")
page=$(browser_follow "$(browser_post "$(html_form_action "$page" kc-form-login)" \
  "username=$email" "password=smoke-test-password" "credentialId=")")
if action=$(html_form_action "$page" kc-update-profile-form); then
  result=$(browser_post "$action" "firstName=Smoke" "lastName=Forged" "${forged_fields[@]}")
  check "update-profile form: a submission with workspaces_* is refused" \
    "$(jq -c --argjson ws "$(attributes_of "$user_id")" '{ws: $ws, lastName}' <<<"$(user_json "$user_id")")" \
    ".ws == $expected and .lastName == \"Test\""
  if action=$(html_form_action "$result" kc-update-profile-form); then
    result=$(browser_post "$action" "firstName=Smoke" "lastName=Updated")
  fi
  check "update-profile form: a normal submission completes" "$(jq -Rs . <<<"${result:0:300}")" \
    "startswith(\"$APP_REDIRECT_URI\")"
  check "update-profile form: workspaces_* unchanged, other fields saved" \
    "$(jq -c --argjson ws "$(attributes_of "$user_id")" '{ws: $ws, lastName}' <<<"$(user_json "$user_id")")" \
    ".ws == $expected and .lastName == \"Updated\""
else
  not_ok "update-profile form: not shown"
fi
rm -f "$COOKIE_JAR"

pkce_start ayrport "$APP_REDIRECT_URI"
check "Ayrport loads versioned styles" "$(jq -Rs . <<<"$(browser_get "$AUTH_URL")")" \
  'contains("/login/ayrport/css/ayrport.css?v=") and contains("css/jagveer.css?v=") and contains("css/accent.css?v=")'
rm -f "$COOKIE_JAR"

pkce_start caxadia "$APP_REDIRECT_URI"
check "caxadia's sign-in page uses the caxadia theme (baked into the image)" "$(jq -Rs . <<<"$(browser_get "$AUTH_URL")")" \
  'contains("/login/caxadia/css/accent.css") and contains("Sign in to Caxadia")'
rm -f "$COOKIE_JAR"

# Registration, with forged workspaces fields. With email verification on,
# Keycloak asks for the password after the email is verified.
registered="smoke-reg-$(openssl rand -hex 4)@example.com"
pkce_start chaox "$APP_REDIRECT_URI"
page=$(browser_get "${AUTH_URL/\/auth\?//registrations?}")
check "registration page uses the chaox theme" "$(jq -Rs . <<<"$page")" \
  'contains("/login/chaox/css/accent.css") and contains("Chaox")'
if action=$(html_form_action "$page" kc-register-form); then
  result=$(browser_follow "$(browser_post "$action" "email=$registered" "firstName=Smoke" "lastName=Registered" \
    "${forged_fields[@]}")")
  check "registration asks to verify the email" "$(jq -Rs . <<<"$result")" 'contains("template: login-verify-email.ftl")'
  new_user=$(curl -fsS -H "Authorization: Bearer $admin_token" "$(admin_api)/users?exact=true&email=$(uri "$registered")")
  new_id=$(jq -r '.[0].id // empty' <<<"$new_user")
  [[ -n "$new_id" ]] && created_users+=("$new_id")
  check "registration: account created without workspaces_*, email unverified" "$new_user" \
    'length == 1 and ([.[0].attributes // {} | keys[] | select(startswith("workspaces"))] | length == 0)
     and .[0].emailVerified == false and .[0].username == .[0].email'
  check "registration: accounts-admin can read the REGISTER event" \
    "$(curl -fsS -H "Authorization: Bearer $admin_token" "$(admin_api)/events?type=REGISTER&user=$new_id")" \
    "length >= 1 and .[0].type == \"REGISTER\" and .[0].userId == \"$new_id\""
  if [[ -n "$MAILPIT_URL" ]]; then
    sleep 2
    mail=$(curl -fsS "$MAILPIT_URL/api/v1/search?query=$(uri "to:$registered")")
    check "registration: verification email sent (SMTP password from the vault)" "$mail" \
      '.messages_count >= 1 and (.messages[0].Subject | test("(?i)verif"))'
    text=$(curl -fsS "$MAILPIT_URL/api/v1/message/$(jq -r '.messages[0].ID' <<<"$mail")" | jq -r .Text)
    link=$(grep -o "$KEYCLOAK_URL/realms/$REALM/login-actions/action-token[^[:space:]]*" <<<"$text" | head -1)
    page=$(browser_open "$link")
    if action=$(html_form_action "$page" kc-passwd-update-form); then
      result=$(browser_follow "$(browser_post "$action" "password-new=smoke-test-password" \
        "password-confirm=smoke-test-password")")
      access=$(exchange_code chaox "$APP_REDIRECT_URI" "$result" | jq -r '.access_token // empty' || true)
      if [[ -n "$access" ]]; then
        ok "registration: verify email, set password, signed in to the app"
        check "registration: the new account's token has no workspaces claim" "$(jwt_payload "$access")" \
          '(has("workspaces") | not) and .email_verified == true'
      else
        not_ok "registration: verify email, set password, signed in to the app"
      fi
    else
      not_ok "registration: the verification link leads to setting a password"
    fi
  fi
else
  not_ok "registration form: not shown"
fi
rm -f "$COOKIE_JAR"

# Somebody registers another person's address and waits. When its owner confirms it, with this link or by linking Google,
# nothing of the first person may be left: no password from the form, and no browser that goes on where it stopped.
taken="smoke-taken-$(openssl rand -hex 4)@example.com"
pkce_start chaox "$APP_REDIRECT_URI"
waiting_jar=$COOKIE_JAR
if action=$(html_form_action "$(browser_get "${AUTH_URL/\/auth\?//registrations?}")" kc-register-form); then
  waiting=$(browser_post "$action" "email=$taken" "firstName=Not" "lastName=Theirs" \
    "password=smoke-test-password" "password-confirm=smoke-test-password")
  browser_open "$waiting" >/dev/null
  taken_id=$(curl -fsS -H "Authorization: Bearer $admin_token" "$(admin_api)/users?exact=true&email=$(uri "$taken")" |
    jq -r '.[0].id // empty')
  [[ -n "$taken_id" ]] && created_users+=("$taken_id")
  if [[ -n "$KEYCLOAK_ADMIN_CLIENT_ID" ]]; then
    master_token=$(client_credentials_token "$KEYCLOAK_ADMIN_CLIENT_ID" "$KEYCLOAK_ADMIN_CLIENT_SECRET" master)
    check "registration: a password sent with the form isn't kept" \
      "$(curl -fsS -H "Authorization: Bearer $master_token" "$(admin_api)/users/$taken_id/credentials")" 'length == 0'
  fi
  if [[ -n "$MAILPIT_URL" ]]; then
    sleep 2
    mail=$(curl -fsS "$MAILPIT_URL/api/v1/search?query=$(uri "to:$taken")" | jq -r '.messages[0].ID')
    link=$(curl -fsS "$MAILPIT_URL/api/v1/message/$mail" | jq -r .Text |
      grep -o "$KEYCLOAK_URL/realms/$REALM/login-actions/action-token[^[:space:]]*" | head -1)
    COOKIE_JAR=$(mktemp)
    page=$(browser_open "$link")
    confirm=$(grep -o 'href="[^"]*login-actions/action-token[^"]*"' <<<"$page" | head -1 | sed -e 's/^href="//' -e 's/"$//' -e 's/&amp;/\&/g')
    page=$(browser_open "$confirm")
    rm -f "$COOKIE_JAR"
    check "registration: the owner confirms the address in another browser and is asked for a password" \
      "$(jq -Rs . <<<"$page")" 'contains("kc-passwd-update-form")'
    COOKIE_JAR=$waiting_jar
    check "registration: the browser that registered doesn't go on after that" "$(jq -Rs . <<<"$(browser_open "$waiting")")" \
      "(contains(\"kc-passwd-update-form\") | not) and (startswith(\"$APP_REDIRECT_URI\") | not)"
  fi
else
  not_ok "registration of another person's address: no form"
fi
rm -f "$waiting_jar"

echo "# Audit trail"
check "the Admin API write is an admin event accounts-admin can read" \
  "$(curl -fsS -H "Authorization: Bearer $admin_token" \
    "$(admin_api)/admin-events?resourcePath=$(uri "users/$user_id")&operationTypes=UPDATE")" \
  'length >= 1 and .[0].resourceType == "USER"'
check "LOGIN events are stored" \
  "$(curl -fsS -H "Authorization: Bearer $admin_token" "$(admin_api)/events?type=LOGIN&user=$user_id")" \
  'length >= 1'

if [[ -n "$KEYCLOAK_ADMIN_CLIENT_ID" ]]; then
  # Master realm tokens live a minute, so each section signs in again.
  master_login() {
    master_token=$(client_credentials_token "$KEYCLOAK_ADMIN_CLIENT_ID" "$KEYCLOAK_ADMIN_CLIENT_SECRET" master)
  }
  mget() { curl -fsS -H "Authorization: Bearer $master_token" "$(admin_api)$1"; }
  master_login

  echo "# Admin rights"
  realm_management=$(mget "/clients?clientId=realm-management" | jq -r '.[0].id')
  role=$(mget "/clients/$realm_management/roles/manage-users" | jq -c '[{id, name}]')
  check_status "accounts-admin can't map a realm-management role to a user" \
    "$(curl -sS -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $admin_token" \
      -H 'Content-Type: application/json' -d "$role" \
      "$(admin_api)/users/$user_id/role-mappings/clients/$realm_management")" 403
  role=$(mget "/roles/offline_access" | jq -c '[{id, name}]')
  check_status "accounts-admin can't map a realm role to a user" \
    "$(curl -sS -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $admin_token" \
      -H 'Content-Type: application/json' -d "$role" "$(admin_api)/users/$user_id/role-mappings/realm")" 403
  check_status "accounts-admin can't impersonate" \
    "$(curl -sS -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $admin_token" \
      "$(admin_api)/users/$user_id/impersonation")" 403
  # Every account (Admin API listings leave out service accounts), with its
  # effective realm-management roles, direct or through groups and composites.
  holders=$(for id in $(mget "/users?max=1000&briefRepresentation=true" | jq -r '.[].id'); do
    mget "/users/$id/role-mappings/clients/$realm_management/composite" | jq -c --arg id "$id" '{id: $id, roles: [.[].name]}'
  done | jq -s '[.[] | select(.roles | length > 0)]')
  check "no account holds a realm-management role" "$holders" 'length == 0'

  echo "# Google's sign-in"
  # Google itself can't be asked from a test. A second realm takes its place, with the flow that the realm gives Google.
  # mchange METHOD PATH [JSON]: a change below /admin/realms.
  mchange() {
    curl -fsS -o /dev/null -X "$1" -H "Authorization: Bearer $master_token" -H 'Content-Type: application/json' \
      ${3:+-d "$3"} "$KEYCLOAK_URL/admin/realms$2"
  }
  remove_stand_in() {
    master_login
    curl -sS -o /dev/null -X DELETE -H "Authorization: Bearer $master_token" "$(admin_api)/identity-provider/instances/$stand_in"
    curl -sS -o /dev/null -X DELETE -H "Authorization: Bearer $master_token" "$KEYCLOAK_URL/admin/realms/$stand_in"
  }
  # add_stand_in: the second realm with two people, and the way in through it.
  add_stand_in() {
    master_login
    stand_in=stand-in-$(openssl rand -hex 4)
    plain="$stand_in-plain@example.com"
    with_app="$stand_in-app@example.com"
    mchange POST "" "$(jq -n --arg realm "$stand_in" --arg plain "$plain" --arg app "$with_app" \
      --arg callback "$KEYCLOAK_URL/realms/$REALM/broker/$stand_in/endpoint*" '
      def person: {username: ., email: ., emailVerified: true, enabled: true, firstName: "Smoke", lastName: "Test",
        credentials: [{type: "password", value: "smoke-test-password", temporary: false}]};
      {realm: $realm, enabled: true, sslRequired: "none", users: [$plain, $app | person],
        clients: [{clientId: "jagveer", secret: "smoke-stand-in-secret", standardFlowEnabled: true, redirectUris: [$callback]}]}')"
    # Keycloak calls itself for the tokens, on its own port in the container.
    mchange POST "/$REALM/identity-provider/instances" "$(mget /identity-provider/instances | jq --arg alias "$stand_in" \
      --arg front "$KEYCLOAK_URL/realms/$stand_in/protocol/openid-connect" \
      --arg back "http://localhost:8080/realms/$stand_in/protocol/openid-connect" '
      .[] | select(.alias == "google")
        | {alias: $alias, providerId: "oidc", enabled: true, trustEmail, firstBrokerLoginFlowAlias, postBrokerLoginFlowAlias,
          config: {clientId: "jagveer", clientSecret: "smoke-stand-in-secret", clientAuthMethod: "client_secret_post",
            authorizationUrl: ($front + "/auth"), tokenUrl: ($back + "/token"), userInfoUrl: ($back + "/userinfo"),
            jwksUrl: ($back + "/certs"), useJwksUrl: "true", validateSignature: "true",
            defaultScope: "openid profile email", syncMode: "IMPORT"}}')"
  }
  add_stand_in
  secret=$(openssl rand -hex 10)
  # One of the two has an account with an authenticator app already.
  mchange POST "/$REALM/users" "$(jq -n --arg email "$with_app" --arg secret "$secret" '
    {username: $email, email: $email, emailVerified: true, enabled: true, firstName: "Smoke", lastName: "Test",
      credentials: [{type: "otp", userLabel: "smoke", secretData: ({value: $secret} | tojson),
        credentialData: ({subType: "totp", digits: 6, counter: 0, period: 30, algorithm: "HmacSHA1"} | tojson)}]}')"
  app_id=$(mget "/users?exact=true&email=$(uri "$with_app")" | jq -r '.[0].id')
  created_users+=("$app_id")
  mchange POST "/$REALM/users/$app_id/federated-identity/$stand_in" "$(jq -n --arg email "$with_app" \
    --arg id "$(REALM=$stand_in mget "/users?exact=true&email=$(uri "$with_app")" | jq -r '.[0].id')" \
    '{userId: $id, userName: $email}')"
  # stand_in_sign_in EMAIL: signs in to Chaox through the second realm in a new browser; prints what follows.
  stand_in_sign_in() {
    local link page
    pkce_start chaox "$APP_REDIRECT_URI"
    link=$(grep -o "href=\"[^\"]*broker/$stand_in/login[^\"]*\"" <<<"$(browser_get "$AUTH_URL")" | head -1 | cut -d'"' -f2 |
      sed 's/&amp;/\&/g')
    page=$(browser_open "$KEYCLOAK_URL$link")
    browser_follow "$(browser_post "$(html_form_action "$page" kc-form-login)" "username=$1" "password=smoke-test-password" \
      "credentialId=")"
  }
  result=$(mktemp)
  for time in first second; do
    stand_in_sign_in "$plain" >"$result"
    rm -f "$COOKIE_JAR"
    check "Google: without an authenticator app, signed in the $time time" "$(jq -Rs . <"$result")" \
      "startswith(\"$APP_REDIRECT_URI\") and contains(\"code=\")"
  done
  plain_id=$(mget "/users?exact=true&email=$(uri "$plain")" | jq -r '.[0].id // empty')
  [[ -n "$plain_id" ]] && created_users+=("$plain_id")
  stand_in_sign_in "$with_app" >"$result"
  if action=$(html_form_action "$(<"$result")" kc-otp-login-form); then
    ok "Google: an account with an authenticator app is asked for its code"
    browser_follow "$(browser_post "$action" "otp=000000")" >"$result"
    if action=$(html_form_action "$(<"$result")" kc-otp-login-form); then
      ok "Google: a wrong code doesn't get in"
      check "Google: the right code does" \
        "$(jq -Rs . <<<"$(browser_follow "$(browser_post "$action" "otp=$(totp "$secret")")")")" \
        "startswith(\"$APP_REDIRECT_URI\") and contains(\"code=\")"
    else
      not_ok "Google: a wrong code doesn't get in"
    fi
  else
    not_ok "Google: an account with an authenticator app is asked for its code"
  fi
  rm -f "$COOKIE_JAR" "$result"
  remove_stand_in
  stand_in=

  echo "# Realm settings"
  master_login
  # shellcheck disable=SC2016 # literal vault references
  check "realm: 5-minute access tokens, rotating refresh tokens, email verification, brute-force protection" \
    "$(mget "")" '.accessTokenLifespan == 300 and .revokeRefreshToken and .refreshTokenMaxReuse == 0
      and .verifyEmail and .bruteForceProtected and .registrationAllowed and .registrationEmailAsUsername
      and .loginTheme == "jagveer" and (.smtpServer.host | length > 0)
      and .smtpServer.password == "${vault.smtp-password}"'
  check "events: REGISTER and LOGIN kept 3 days, admin events kept 30 days" "$(mget "")" \
    '.eventsEnabled and (.enabledEventTypes | index("REGISTER") and index("LOGIN")) and .eventsExpiration == 259200
      and .adminEventsEnabled and .attributes.adminEventsExpiration == "2592000"'
  # shellcheck disable=SC2016 # literal vault reference
  check "Google identity provider, secret from the vault" "$(mget /identity-provider/instances)" \
    'map(select(.alias == "google" and .providerId == "google" and .trustEmail
      and .config.clientSecret == "${vault.google-client-secret}")) | length == 1'
  # shellcheck disable=SC2016 # jq variables
  check "user profile: every workspaces_<product> attribute is admin-only" "$(mget /users/profile)" \
    '[.attributes[] | select(.name | startswith("workspaces"))] as $a
      | ($a | map(.name) | sort) == ["workspaces_arxtic", "workspaces_ayrport", "workspaces_biostox", "workspaces_caxadia", "workspaces_chaox", "workspaces_xygnal"]
      and ($a | all(.permissions == {view: ["admin"], edit: ["admin"]}))'
  clients=$(mget "/clients?max=200")
  for product in "${products[@]}"; do
    check "client $product: public, PKCE S256, $product theme, scopes, mapper for workspaces_$product" "$clients" \
      ".[] | select(.clientId == \"$product\") | .publicClient and .standardFlowEnabled
        and (.directAccessGrantsEnabled | not) and .attributes[\"pkce.code.challenge.method\"] == \"S256\"
        and .attributes.login_theme == \"$product\" and .optionalClientScopes == []
        and (.defaultClientScopes | sort) == [\"acr\", \"basic\", \"email\", \"profile\", \"web-origins\"]
        and (.protocolMappers[] | select(.name == \"workspaces\") | .config[\"user.attribute\"] == \"workspaces_$product\"
          and .config[\"claim.name\"] == \"workspaces\" and .config[\"id.token.claim\"] == \"false\")"
  done
  check "client caxadia: caxadia_actor = human in access tokens only, from a hardcoded mapper" "$clients" \
    '.[] | select(.clientId == "caxadia") | .fullScopeAllowed == false
      and (.protocolMappers[] | select(.name == "caxadia-actor") | .protocolMapper == "oidc-hardcoded-claim-mapper"
        and .config["claim.name"] == "caxadia_actor" and .config["claim.value"] == "human"
        and .config["access.token.claim"] == "true" and .config["id.token.claim"] == "false"
        and .config["userinfo.token.claim"] == "false")'
  check "client caxadia-service: confidential, client credentials only" "$clients" \
    '.[] | select(.clientId == "caxadia-service") | (.publicClient | not) and .serviceAccountsEnabled
      and (.standardFlowEnabled | not) and (.directAccessGrantsEnabled | not) and .fullScopeAllowed == false'
  check "client account-center: public, PKCE S256, /account home, jagveer theme, own audience only" "$clients" \
    '.[] | select(.clientId == "account-center") | .publicClient and .baseUrl == "/account" and .attributes["pkce.code.challenge.method"] == "S256"
      and .attributes.login_theme == "jagveer" and .optionalClientScopes == []
      and ([.protocolMappers[].name] == ["account-center-audience"])'
  admin_permissions=$(jq -r '.[] | select(.clientId == "admin-permissions") | .id' <<<"$clients")
  check "admin permission: accounts-admin may view and manage users, nothing else" \
    "$(mget "/clients/$admin_permissions/authz/resource-server/permission?name=accounts-admin-users")" \
    'length == 1 and .[0].resourceType == "Users"'
  check "admin permission scopes" \
    "$(mget "/clients/$admin_permissions/authz/resource-server/permission/$(mget "/clients/$admin_permissions/authz/resource-server/permission?name=accounts-admin-users" | jq -r '.[0].id')/scopes")" \
    '([.[].name] | sort) == ["manage", "view"]'

  if [[ -n "$RERUN_CONFIG_CLI" ]]; then
    echo "# d. Re-applying the realm configuration"
    snapshot() {
      local id base="/clients/$admin_permissions/authz/resource-server"
      master_login
      {
        mget "" | jq -S 'del(.attributes["de.adorsys.keycloak.config.import-checksum-default"])'
        # Keycloak creates its admin-permissions client with the service_account
        # scope assigned, but the client's representation only lists it once
        # the client is saved again, so that list is left out.
        mget "/clients?max=200" |
          jq -S 'sort_by(.clientId) | map(if .clientId == "admin-permissions" then del(.defaultClientScopes) else . end)'
        for id in $(mget "/clients?max=200" | jq -r '.[] | select(.publicClient | not) | select(.bearerOnly | not) | .id'); do
          mget "/clients/$id/client-secret"
        done
        mget /client-scopes | jq -S 'sort_by(.name)'
        mget /users/profile | jq -S .
        mget /identity-provider/instances | jq -S .
        mget /roles | jq -S 'sort_by(.name)'
        mget /authentication/required-actions | jq -S .
        for id in $(mget "/clients?max=200" | jq -r '.[] | select(.serviceAccountsEnabled) | .id'); do
          mget "/users/$(mget "/clients/$id/service-account-user" | jq -r .id)/role-mappings" | jq -S .
        done
        mget "$base/policy?max=100" | jq -S 'sort_by(.name)'
        mget "$base/permission?max=100" | jq -S 'sort_by(.name)'
      } | jq -cS 'walk(if type == "array" and all(.[]; type == "string") then sort else . end)'
    }
    before=$(snapshot)
    if (eval "$RERUN_CONFIG_CLI") >/dev/null 2>&1; then ok "the realm configuration ran again"; else
      not_ok "the realm configuration ran again"
    fi
    after=$(snapshot)
    if [[ "$before" == "$after" ]]; then ok "the realm is unchanged"; else
      not_ok "the realm is unchanged"
      diff <(jq . <<<"$before") <(jq . <<<"$after") | head -40 | sed 's/^/      /'
    fi
    check "the user's workspaces_* attributes are untouched" "$(attributes_of "$user_id")" ". == $expected"

    echo "# g. Age and terms"
    # As an installation turns it on: the file is the same, only the variables change.
    if TERMS_ENABLED=true eval "${RERUN_CONFIG_CLI//IMPORT_CACHE_ENABLED=false/IMPORT_CACHE_ENABLED=true}" >/dev/null 2>&1; then
      ok "the page about terms was turned on"
    else
      not_ok "the page about terms was turned on"
    fi
    # sign_in EMAIL: signs in to Chaox with the password in a new browser; prints what follows.
    sign_in() {
      pkce_start chaox "$APP_REDIRECT_URI"
      browser_follow "$(browser_post "$(html_form_action "$(browser_get "$AUTH_URL")" kc-form-login)" \
        "username=$1" "password=smoke-test-password" "credentialId=")"
    }
    # terms_action PAGE: the address that the page about terms sends its answer to.
    terms_action() {
      grep -q 'template: terms.ftl' <<<"$1" || return 1
      grep -o '<form[^>]*action="[^"]*"' <<<"$1" | head -1 | sed -e 's/.*action="//' -e 's/"$//' -e 's/&amp;/\&/g'
    }
    result=$(mktemp)
    sign_in "$email" >"$result"
    check "terms: an account from before isn't asked" "$(jq -Rs . <"$result")" \
      "startswith(\"$APP_REDIRECT_URI\") and contains(\"code=\")"
    rm -f "$COOKIE_JAR"
    newcomer="smoke-new-$(openssl rand -hex 4)@example.com"
    newcomer_id=$(create_user "$newcomer")
    created_users+=("$newcomer_id")
    sign_in "$newcomer" >"$result"
    check "terms: a new account is asked, with the age and both links" "$(jq -Rs . <"$result")" \
      'contains("I am at least 18") and contains("href=\"https://example.org/terms\"") and contains("href=\"https://example.org/privacy\"")'
    if action=$(terms_action "$(<"$result")"); then
      check "terms: declining leads back to the app without a sign-in" \
        "$(jq -Rs . <<<"$(browser_follow "$(browser_post "$action" "cancel=Decline")")")" \
        "startswith(\"$APP_REDIRECT_URI\") and contains(\"error=access_denied\") and (contains(\"code=\") | not)"
    fi
    rm -f "$COOKIE_JAR"
    sign_in "$newcomer" >"$result"
    if action=$(terms_action "$(<"$result")"); then
      ok "terms: the next sign-in asks again"
      check "terms: agreeing signs in" "$(jq -Rs . <<<"$(browser_follow "$(browser_post "$action" "accept=Accept")")")" \
        "startswith(\"$APP_REDIRECT_URI\") and contains(\"code=\")"
    else
      not_ok "terms: the next sign-in asks again"
    fi
    rm -f "$COOKIE_JAR"
    # The control plane writes the workspaces afterwards: the time of the agreement stays.
    admin_token=$(client_credentials_token accounts-admin "$ACCOUNTS_ADMIN_CLIENT_SECRET")
    curl -fsS -o /dev/null -X PUT -H "Authorization: Bearer $admin_token" -H 'Content-Type: application/json' \
      -d "$(user_json "$newcomer_id" | jq -c 'del(.requiredActions) | .attributes.workspaces_chaox = ["[]"]')" "$(admin_api)/users/$newcomer_id"
    check "terms: the account keeps the time of the agreement" "$(user_json "$newcomer_id")" \
      '.requiredActions == [] and (.attributes.terms_and_conditions[0] | tonumber) > 1700000000 and .attributes.workspaces_chaox == ["[]"]'
    sign_in "$newcomer" >"$result"
    check "terms: whoever agreed isn't asked again" "$(jq -Rs . <"$result")" \
      "startswith(\"$APP_REDIRECT_URI\") and contains(\"code=\")"
    rm -f "$COOKIE_JAR"
    add_stand_in
    stand_in_sign_in "$plain" >"$result"
    plain_id=$(mget "/users?exact=true&email=$(uri "$plain")" | jq -r '.[0].id // empty')
    [[ -n "$plain_id" ]] && created_users+=("$plain_id")
    if action=$(terms_action "$(<"$result")"); then
      check "terms: with Google a new account is asked too, and agreeing signs in" \
        "$(jq -Rs . <<<"$(browser_follow "$(browser_post "$action" "accept=Accept")")")" \
        "startswith(\"$APP_REDIRECT_URI\") and contains(\"code=\")"
    else
      not_ok "terms: with Google a new account is asked too"
    fi
    rm -f "$COOKIE_JAR" "$result"
    remove_stand_in
    stand_in=
    if (eval "$RERUN_CONFIG_CLI") >/dev/null 2>&1 && [[ "$(snapshot)" == "$before" ]]; then
      ok "terms: turned off again, the realm is as before"
    else
      not_ok "terms: turned off again, the realm is as before"
    fi
  fi
fi

if ((failures > 0)); then
  echo "$failures check(s) failed"
  exit 1
fi
echo "All checks passed"
