#!/usr/bin/env bash
# Prints an access token for a user, signing in through Keycloak's login form
# the way a browser does (authorization code with PKCE). For development and
# scripted tests against compose.identity.yaml; it needs no extra client.
#
#   identity/scripts/user-token.sh alice@example.com dev-password-alice chaox
#   identity/scripts/user-token.sh --json alice@example.com dev-password-alice arxtic
#
# Arguments: USERNAME PASSWORD [CLIENT_ID (default chaox)] [REDIRECT_URI]
# --json prints the whole token response (access, ID and refresh tokens).
# KEYCLOAK_URL defaults to http://localhost:8280.
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
# shellcheck source=identity/tests/lib.sh
source "$here/../tests/lib.sh"

json=false
if [[ "${1:-}" == "--json" ]]; then
  json=true
  shift
fi
if [[ $# -lt 2 ]]; then
  sed -n '2,11p' "$0" | sed 's/^# \{0,1\}//'
  exit 2
fi

tokens=$(user_tokens "${3:-chaox}" "${4:-http://localhost:8080/auth/callback}" "$1" "$2")
if $json; then jq . <<<"$tokens"; else jq -r .access_token <<<"$tokens"; fi
