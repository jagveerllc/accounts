#!/usr/bin/env bash
# The hosted stack's end-to-end test (e2e/README.md) for cloudbuild/e2e.yaml, in the docker builder image:
#
#   cloudbuild/e2e.sh checkout   clone the app repositories at their refs into $CB_DIR/repos/<app>, with read
#                                tokens from the build project's GitHub connection (CONNECTION)
#   cloudbuild/e2e.sh run        build and start the stack (e2e/compose.saas.yaml), run e2e/run.mjs in headless
#                                Chrome; the stack's logs on a failure, then remove it. Screenshots go to
#                                reports/e2e-screenshots.
#
# Environment (e2e.yaml's options.env passes them from its substitutions): ARXTIC_REF, BIOSTOX_REF, CAXADIA_REF,
# CHAOX_REF, AYRPORT_REF and XYGNAL_REF: a branch, tag or full commit SHA (main when unset).
# shellcheck source=cloudbuild/lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

# run.mjs drives the browsers of the Playwright image with the playwright-core of the same version.
PLAYWRIGHT_CORE_VERSION=$(sed -E 's/.*:v([0-9.]+)-.*/\1/' <<<"$CB_PLAYWRIGHT_IMAGE")

cd /workspace
REPOS="$CB_DIR/repos"
APPS=(arxtic ayrport biostox caxadia chaox xygnal)

checkout() {
  local app ref token
  [[ -n "${CONNECTION:-}" ]] || { cb_log "CONNECTION is not set (the build project's GitHub connection)"; return 1; }
  token=$(cb_token)
  mkdir -p "$REPOS"
  for app in "${APPS[@]}"; do
    ref="${app^^}_REF"
    ref="${!ref:-main}"
    cb_log "${app}: ${ref}"
    # A read token for that repository only (Cloud Build gives it to the build's service account), passed to
    # git in a header, never in the URL or on disk.
    TOKEN="$token" APP="$app" python3 -I - <<'PY' >"$CB_DIR/clone.env"
import base64, json, os, shlex, urllib.request

def call(url, method="GET", body=None):
    headers = {"Authorization": "Bearer " + os.environ["TOKEN"], "Content-Type": "application/json"}
    request = urllib.request.Request(url, data=body, method=method, headers=headers)
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)

repo = "https://cloudbuild.googleapis.com/v2/{}/repositories/{}".format(os.environ["CONNECTION"], os.environ["APP"])
remote = call(repo)["remoteUri"]
token = call(repo + ":accessReadToken", "POST", b"{}")["token"]
basic = base64.b64encode(("x-access-token:" + token).encode()).decode()
print("REMOTE=" + shlex.quote(remote))
print("AUTH_HEADER=" + shlex.quote("Authorization: Basic " + basic))
PY
    # shellcheck source=/dev/null
    . "$CB_DIR/clone.env"
    rm -f "$CB_DIR/clone.env"
    rm -rf "${REPOS:?}/${app}"
    git init -q "$REPOS/$app"
    git -C "$REPOS/$app" -c "http.extraHeader=${AUTH_HEADER}" fetch -q --depth 1 "$REMOTE" "$ref"
    git -C "$REPOS/$app" checkout -q FETCH_HEAD
    cb_log "${app}: $(git -C "$REPOS/$app" rev-parse --short HEAD)"
    unset AUTH_HEADER
  done
}

# Prints the stack's logs if the run failed, then removes the stack and its volumes.
cleanup() {
  local status=$?
  if ((status != 0)); then docker compose logs --no-color || true; fi
  docker compose down --volumes >/dev/null 2>&1 || true
  return "$status"
}

run() {
  local app directories="" dirs=(.)
  for app in "${APPS[@]}"; do
    export "${app^^}_DIR=$REPOS/$app"
    directories+=" ${app^^}_DIR='$REPOS/$app'"
    dirs+=("$REPOS/$app")
  done
  cb_compose_override -f e2e/compose.saas.yaml >"$CB_DIR/compose.engine.yaml"
  export COMPOSE_FILE="e2e/compose.saas.yaml:$CB_DIR/compose.engine.yaml"
  trap cleanup EXIT

  # The shared packages every checkout locks; the frontend builds get the npm login as a build secret.
  python3 -I cloudbuild/packages.py "${dirs[@]}"
  export NPMRC="$HOME/.npmrc"

  docker compose config -q
  docker compose up --build --wait --wait-timeout 1800

  # The scenarios reach the stack on the VM's 127.0.0.1, and pause and inspect its containers with docker.
  mkdir -p reports/e2e-screenshots
  cb_host_run "$CB_PLAYWRIGHT_IMAGE" "set -euo pipefail
    export$directories
    npm install --prefix /tmp/pw --no-save --no-audit --no-fund playwright-core@${PLAYWRIGHT_CORE_VERSION}
    E2E_ONLY='${E2E_ONLY:-}' E2E_OUT=/workspace/reports/e2e-screenshots PLAYWRIGHT_CORE=/tmp/pw/node_modules/playwright-core CHROME=\$(ls -d /ms-playwright/chromium-*/chrome-linux*/chrome | head -1) \
      node e2e/run.mjs"
}

case "${1:-}" in
  checkout) checkout ;;
  run) run ;;
  *)
    sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//' >&2
    exit 2
    ;;
esac
