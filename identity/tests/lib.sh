# shellcheck shell=bash
# Helpers for the identity smoke tests and identity/scripts/user-token.sh.
# Needs bash, curl, jq and openssl. Source it; nothing runs on load.

: "${KEYCLOAK_URL:=http://localhost:8280}"
: "${REALM:=jagveer}"

oidc_url() { printf '%s/realms/%s/protocol/openid-connect' "$KEYCLOAK_URL" "$REALM"; }

# jwt_payload TOKEN: prints the decoded JSON payload of a JWT.
jwt_payload() {
  local payload
  payload=$(cut -d. -f2 <<<"$1" | tr '_-' '/+')
  while ((${#payload} % 4)); do payload+="="; done
  base64 -d <<<"$payload"
}

# client_credentials_token CLIENT_ID SECRET [REALM]: prints an access token.
client_credentials_token() {
  local realm=${3:-$REALM}
  curl -fsS "$KEYCLOAK_URL/realms/$realm/protocol/openid-connect/token" \
    --data-urlencode grant_type=client_credentials \
    --data-urlencode "client_id=$1" \
    --data-urlencode "client_secret=$2" | jq -er .access_token
}

# html_form_action HTML FORM_ID: prints the action URL of the form with that id.
html_form_action() {
  local form
  form=$(grep -o "<form[^>]*id=\"$2\"[^>]*>" <<<"$1" | head -1)
  [[ -n "$form" ]] || return 1
  sed -e 's/.* action="\([^"]*\)".*/\1/' -e 's/&amp;/\&/g' <<<"$form"
}

# A browser session: a cookie jar plus the PKCE values of one authorization
# request. pkce_start CLIENT_ID REDIRECT_URI sets AUTH_URL, CODE_VERIFIER and
# COOKIE_JAR (the caller deletes it).
pkce_start() {
  local client_id=$1 redirect_uri=$2 challenge state
  COOKIE_JAR=$(mktemp)
  CODE_VERIFIER=$(openssl rand -hex 32)
  challenge=$(printf '%s' "$CODE_VERIFIER" | openssl dgst -binary -sha256 | openssl base64 -A | tr '+/' '-_' | tr -d '=')
  state=$(openssl rand -hex 8)
  AUTH_URL="$(oidc_url)/auth?response_type=code&scope=openid&client_id=$client_id&redirect_uri=$(jq -rn --arg u "$redirect_uri" '$u|@uri')&code_challenge=$challenge&code_challenge_method=S256&state=$state"
}

# browser_get URL: GET with the session's cookies; prints the page.
browser_get() { curl -fsS -c "$COOKIE_JAR" -b "$COOKIE_JAR" "$1"; }

# browser_post URL FIELD=VALUE...: POST a form with the session's cookies.
# Prints the redirect URL if Keycloak redirected, otherwise the page.
browser_post() {
  local url=$1 out location
  shift
  local args=()
  for field in "$@"; do args+=(--data-urlencode "$field"); done
  out=$(mktemp)
  location=$(curl -sS -o "$out" -w '%{redirect_url}' -c "$COOKIE_JAR" -b "$COOKIE_JAR" "${args[@]}" "$url")
  if [[ -n "$location" ]]; then printf '%s' "$location"; else cat "$out"; fi
  rm -f "$out"
}

# browser_open URL: GET that follows redirects within Keycloak. Prints the
# page, or the URL of the first redirect that leaves Keycloak (to the app).
browser_open() {
  local url=$1 out location hops=0
  out=$(mktemp)
  while location=$(curl -sS -o "$out" -w '%{redirect_url}' -c "$COOKIE_JAR" -b "$COOKIE_JAR" "$url") &&
    [[ "$location" == "$KEYCLOAK_URL/"* && $hops -lt 10 ]]; do
    url=$location
    hops=$((hops + 1))
  done
  if [[ -n "$location" ]]; then printf '%s' "$location"; else cat "$out"; fi
  rm -f "$out"
}

# browser_follow RESULT: when RESULT (from browser_post) is a redirect within
# Keycloak, follows it and prints the page; otherwise prints RESULT.
browser_follow() {
  if [[ "$1" == "$KEYCLOAK_URL/"* ]]; then browser_open "$1"; else printf '%s' "$1"; fi
}

# exchange_code CLIENT_ID REDIRECT_URI CALLBACK_URL: exchanges the code in the
# callback URL; prints the token response JSON.
exchange_code() {
  local code
  code=$(sed -n 's/.*[?&]code=\([^&]*\).*/\1/p' <<<"$3")
  [[ -n "$code" ]] || { echo "no authorization code in: ${3:0:300}" >&2; return 1; }
  curl -fsS "$(oidc_url)/token" \
    --data-urlencode grant_type=authorization_code \
    --data-urlencode "client_id=$1" \
    --data-urlencode "redirect_uri=$2" \
    --data-urlencode "code=$code" \
    --data-urlencode "code_verifier=$CODE_VERIFIER"
}

# user_tokens CLIENT_ID REDIRECT_URI USERNAME PASSWORD: signs in through the
# login form (authorization code with PKCE, as a browser would) and prints the
# token response JSON.
user_tokens() {
  local client_id=$1 redirect_uri=$2 page action result
  pkce_start "$client_id" "$redirect_uri"
  page=$(browser_get "$AUTH_URL")
  action=$(html_form_action "$page" kc-form-login) || {
    echo "no login form for client $client_id" >&2
    rm -f "$COOKIE_JAR"
    return 1
  }
  result=$(browser_post "$action" "username=$3" "password=$4" "credentialId=")
  rm -f "$COOKIE_JAR"
  if [[ "$result" != "$redirect_uri"* ]]; then
    echo "sign-in as $3 did not return to $redirect_uri:" >&2
    grep -o 'kc-feedback-text">[^<]*' <<<"$result" | sed 's/.*>//' >&2 || true
    return 1
  fi
  exchange_code "$client_id" "$redirect_uri" "$result"
}
