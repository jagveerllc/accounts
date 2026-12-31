#!/usr/bin/env bash
# The checks of cloudbuild/ci.yaml that lib.sh doesn't have, one per step (each step runs the image it needs):
#
#   cloudbuild/checks.sh backend          .NET build, pending-migration check and tests (with PostgreSQL and
#                                         stripe-mock from the scripts step)       dotnet SDK image
#   cloudbuild/checks.sh frontend         the SPA's lint, type check and unit tests (the image build is
#                                         the production build)                    Node image
#   cloudbuild/checks.sh compose-config   the installer's tests, every compose file and the development
#                                         stack's tooling (dev/)                   Node image, after cb_share_docker_cli
#   cloudbuild/checks.sh compose-smoke    compose.yaml up, health and /api/config, scripts/compose-smoke.mjs
#                                         in headless Chrome                       docker builder image
#   cloudbuild/checks.sh identity         compose.identity.yaml up, the realm applied, the secret check,
#                                         identity/tests/smoke.sh, the realm re-applied
#                                         docker builder image
#
# The compose checks use the images of `cb_build_images load`. Each check exits non-zero on a failure; ci.yaml runs it
# through cb_check, so the other checks and the report upload still run.
# shellcheck source=cloudbuild/lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

# compose-smoke.mjs drives the browsers of the Playwright image with the playwright-core of the same version.
PLAYWRIGHT_CORE_VERSION=$(sed -E 's/.*:v([0-9.]+)-.*/\1/' <<<"$CB_PLAYWRIGHT_IMAGE")
AXE_CORE_VERSION=4.14.1

cd /workspace

check_backend() {
  export DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
  # PostgreSQL-backed tests create and drop their own databases; Stripe gateway tests call stripe-mock.
  export ACCOUNTS_TEST_POSTGRES="Host=ci-postgres;Port=5432;Username=postgres;Password=postgres"
  export ACCOUNTS_TEST_STRIPE_MOCK=http://ci-stripe-mock:12111
  cd backend
  dotnet restore --locked-mode -p:NuGetAudit=true -p:NuGetAuditMode=all -warnaserror:NU1903,NU1904
  dotnet build --no-restore --configuration Release
  ./scripts/check-migrations.sh --configuration Release --no-build
  dotnet test --no-build --configuration Release --logger "console;verbosity=minimal" \
    --logger "trx;LogFileName=backend.trx" --results-directory /workspace/reports/backend
  cb_no_skips /workspace/reports/backend
}

check_frontend() {
  cd spa/accounts
  npm ci --no-audit --no-fund
  npm audit --omit=dev --audit-level=high
  npm run format:check
  npm run lint
  npm run typecheck
  npm test -- --watch=false
}

# The hosted stack (stack/) as the end-to-end test and local development include it, and dev/'s tooling.
# The app checkouts aren't here: config needs only the directories, so this repository stands in for each.
check_compose_config() {
  bash identity/tests/products.sh
  cmp LICENSE identity/LICENSE
  cmp NOTICE identity/NOTICE
  node --test scripts/*.test.mjs
  local script app tmp file
  export DOCKER_CONFIG="$CB_DIR/docker"
  tmp=$(mktemp -d)
  # Exercise the CLI, realm script and Docker Compose parser with no real credentials.
  for file in installation installation.ayrport; do
    node scripts/installation.mjs check "deploy/$file.example.json"
    node scripts/installation.mjs render "deploy/$file.example.json" "$tmp/$file"
    mkdir "$tmp/$file/secrets"
    node - "$tmp/$file" <<'JS'
const fs = require('node:fs');
const dir = process.argv[2];
const { composeSecretFiles } = JSON.parse(fs.readFileSync(dir + '/operations.json'));
for (const path of Object.values(composeSecretFiles).flat()) fs.closeSync(fs.openSync(dir + '/' + path, 'a'));
JS
    docker compose -f "$tmp/$file/compose.json" config -q
  done
  grep -Eq '^  - clientId: "?poetry-garden"?$' "$tmp/installation/jagveer.yaml"
  docker compose config -q
  ACCOUNTS_IMAGES=registry.example.com/images docker compose -f compose.yaml -f compose.release.yaml config -q
  docker compose -f stack/compose.saas.yaml config -q
  docker compose -f e2e/compose.saas.yaml config -q
  COMPOSE_PROFILES='*' docker compose -f dev/compose.yaml config -q
  for script in stack/*.mjs e2e/*.mjs dev/*.mjs; do node --check "$script"; done

  # dev/: the Makefile parses (GNU Make), DEV_APP leaves that app's (or the account center's) containers out,
  # APPS runs only the named apps, and host-env prints a usable environment without ever printing a key.
  local -a dirs=(REPOS_DIR="$tmp" MARKETING_DIR=.)
  for app in ARXTIC AYRPORT BIOSTOX CAXADIA CHAOX XYGNAL; do dirs+=("${app}_DIR=."); done
  make -C dev help >/dev/null
  make -s -C dev config DEV_APP=arxtic "${dirs[@]}" >"$tmp/dev-arxtic.yaml"
  expect_no '^  arxtic-backend:' "$tmp/dev-arxtic.yaml" "DEV_APP=arxtic still runs arxtic-backend"
  expect_no '^  arxtic-collab:' "$tmp/dev-arxtic.yaml" "DEV_APP=arxtic still runs arxtic-collab"
  grep -q '^  arxtic-model:' "$tmp/dev-arxtic.yaml"
  for app in ayrport biostox caxadia chaox xygnal; do
    grep -q "^  $app-backend:" "$tmp/dev-arxtic.yaml"
    grep -q "^  $app-frontend:" "$tmp/dev-arxtic.yaml"
    grep -q "^  site-$app:" "$tmp/dev-arxtic.yaml"
  done
  grep -q 'http://localhost:4200/auth/callback' "$tmp/dev-arxtic.yaml"
  make -s -C dev config DEV_APP=accounts "${dirs[@]}" >"$tmp/dev-accounts.yaml"
  expect_no '^  accounts-api:' "$tmp/dev-accounts.yaml" "DEV_APP=accounts still runs accounts-api"
  grep -q 'Accounts__ApiUrl: http://host.docker.internal:5280' "$tmp/dev-accounts.yaml"
  grep -q 'Accounts__Url: http://localhost:4200' "$tmp/dev-accounts.yaml"
  make -s -C dev config APPS=chaox "${dirs[@]}" >"$tmp/dev-chaox.yaml"
  grep -q '^  chaox-backend:' "$tmp/dev-chaox.yaml"
  expect_no '^  arxtic-backend:' "$tmp/dev-chaox.yaml" "APPS=chaox still runs arxtic-backend"
  for app in arxtic ayrport biostox caxadia chaox xygnal; do
    make -s -C dev host-env DEV_APP="$app" >"$tmp/host-env-$app.sh"
    # shellcheck disable=SC2016 # expanded by the inner bash, with only the printed environment
    env -i PATH="$PATH" bash -c 'source "$1" && test -n "$Accounts__ClientSecret" && test "$Accounts__ApiUrl" = http://localhost:17601' \
      _ "$tmp/host-env-$app.sh"
  done
  make -s -C dev host-env DEV_APP=accounts >"$tmp/host-env-accounts.sh"
  # shellcheck disable=SC2016 # expanded by the inner bash, with only the printed environment
  env -i PATH="$PATH" bash -c 'source "$1" && [[ $Accounts__Issuer == http://localhost:*/realms/jagveer ]] && test "$App__PublicUrl" = http://localhost:4200' \
    _ "$tmp/host-env-accounts.sh"
  GEMINI_API_KEY=not-a-real-key make -s -C dev host-env DEV_APP=chaox >"$tmp/host-env-gemini.sh"
  grep -q "Ai__Provider='gemini'" "$tmp/host-env-gemini.sh"
  expect_no not-a-real-key "$tmp/host-env-gemini.sh" "host-env printed the key"
  rm -rf "$tmp"
}

# expect_no <pattern> <file> <message>: fails with the message when the pattern is in the file.
expect_no() {
  if grep -q -- "$1" "$2"; then
    echo "$3"
    return 1
  fi
}

# The compose checks need the images step's images: when it failed (and so the build fails), they don't run.
images_built() {
  if cb_failed images; then
    cb_log "the images didn't build: not run"
    return 1
  fi
}

# Prints the stack's logs if the check failed, then removes the stack and its volumes.
compose_cleanup() {
  local status=$?
  if ((status != 0)); then docker compose logs --no-color || true; fi
  docker compose down --volumes >/dev/null 2>&1 || true
  return "$status"
}

check_compose_smoke() {
  images_built || return 0
  cb_compose_override -f compose.yaml >"$CB_DIR/compose.engine.yaml"
  export COMPOSE_FILE="compose.yaml:$CB_DIR/compose.engine.yaml"
  export CONNECTORS_ENABLED=true
  trap compose_cleanup EXIT
  docker compose up --no-build --wait --wait-timeout 400
  # Published on the VM's 127.0.0.1 only: the requests run on its network.
  # shellcheck disable=SC2016 # expanded by the inner bash
  cb_host_run "$CB_DOCKER_IMAGE" 'set -euo pipefail
    [[ $(curl -s -o /dev/null -w "%{http_code}" http://localhost:8300/health/ready) == 404 ]]
    curl -fsS http://localhost:8300/api/config | tee /tmp/config.json; echo
    python3 -I -c "import json, sys; c = json.load(open(\"/tmp/config.json\"));
sys.exit(0 if c[\"signIn\"][\"clientId\"] == \"account-center\" and sorted(p[\"key\"] for p in c[\"settings\"][\"products\"]) == [\"arxtic\", \"ayrport\", \"biostox\", \"caxadia\", \"chaox\", \"xygnal\"] else \"unexpected /api/config\")"
    curl -fsS http://localhost:8300/ | grep -q "<app-root"
    curl -fsS http://localhost:8300/3rdpartylicenses.txt | grep "^License: " >/dev/null'
  # Sign-in through Keycloak, team and invitation, the workspaces claim in fresh tokens, the usage API,
  # and axe on every page in both themes.
  cb_host_run "$CB_PLAYWRIGHT_IMAGE" "set -euo pipefail
    npm install --prefix /tmp/pw --no-save --no-audit --no-fund playwright-core@${PLAYWRIGHT_CORE_VERSION} axe-core@${AXE_CORE_VERSION}
    PLAYWRIGHT_CORE=/tmp/pw/node_modules/playwright-core CHROME=\$(ls -d /ms-playwright/chromium-*/chrome-linux*/chrome | head -1) \
      node scripts/compose-smoke.mjs"
}

check_identity() {
  export COMPOSE_FILE=compose.identity.yaml
  local service exit_code value output
  images_built || return 0
  trap compose_cleanup EXIT
  cb_install jq
  docker compose up --no-build --wait --wait-timeout 300

  # identity-config-check, then identity-config-cli, then identity-admin-permissions; each runs once and exits.
  docker compose wait identity-admin-permissions >/dev/null
  for service in identity-config-check identity-config-cli identity-admin-permissions; do
    exit_code=$(docker inspect --format '{{.State.ExitCode}}' "$(docker compose ps --all --quiet "$service")")
    echo "$service exited with $exit_code"
    docker compose logs --no-color "$service" | tail -3
    test "$exit_code" = 0
  done

  echo "== The secret check refuses unsafe values without printing them"
  # shellcheck disable=SC2016 # a literal $(
  for value in 'unsafe"sentinel' "unsafe'sentinel" 'unsafe\sentinel' 'unsafe$(env:X)sentinel' $'unsafe\nsentinel'; do
    if output=$(docker compose run --rm --no-deps -e "CHAOX_SERVICE_CLIENT_SECRET=$value" identity-config-check 2>&1); then
      echo "check-secrets.sh accepted an unsafe value"
      return 1
    fi
    grep -q CHAOX_SERVICE_CLIENT_SECRET <<<"$output"
    if grep -q sentinel <<<"$output"; then
      echo "check-secrets.sh printed the secret"
      return 1
    fi
  done

  echo "== Smoke tests"
  # On the VM's network (Keycloak and Mailpit listen on its 127.0.0.1), with a curl that keeps Keycloak's
  # Secure cookies on http://localhost (7.79 or later: the Playwright image's; the docker builder's is
  # older), jq, and this step's docker CLI for RERUN_CONFIG_CLI, which re-applies every file, changed or
  # not, and the admin permissions.
  cb_host_run "$CB_PLAYWRIGHT_IMAGE" 'export COMPOSE_FILE=compose.identity.yaml
    export KEYCLOAK_URL=http://localhost:8280 MAILPIT_URL=http://localhost:8325
    export RERUN_CONFIG_CLI="docker compose run --rm -e IMPORT_CACHE_ENABLED=false identity-config-cli && docker compose run --rm identity-admin-permissions"
    identity/tests/smoke.sh'

  echo "== Re-run the realm configuration with unchanged files"
  docker compose run --rm identity-config-cli
  docker compose run --rm identity-admin-permissions

  echo "== A realm with several instances of an app"
  docker compose down --volumes
  # Its files are mounted from the VM, which has /workspace but not this container's /tmp.
  mkdir -p "$CB_DIR/tmp"
  cb_host_run "$CB_PLAYWRIGHT_IMAGE" "TMPDIR=$CB_DIR/tmp identity/tests/instances-live.sh"
}

case "${1:-}" in
  backend) check_backend ;;
  frontend) check_frontend ;;
  compose-config) check_compose_config ;;
  compose-smoke) check_compose_smoke ;;
  identity) check_identity ;;
  *)
    sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//' >&2
    exit 2
    ;;
esac
