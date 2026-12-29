#!/usr/bin/env bash
# No containers, credentials or sibling repositories needed.
set -euo pipefail
cd "$(dirname "$0")/.."
out=$(mktemp -d)
trap 'rm -f "$out/jagveer.yaml"; rmdir "$out"' EXIT
products=(arxtic ayrport biostox caxadia chaox xygnal)

# Without a registry the realm is the file itself, which has every product.
all=(ACCOUNTS_ADMIN_CLIENT_SECRET=fixture)
for id in "${products[@]}"; do all+=("${id^^}_SERVICE_CLIENT_SECRET=fixture-$id"); done
env -i PATH="$PATH" "${all[@]}" realm/scripts/prepare.sh "$out" >/dev/null
cmp realm/jagveer.yaml "$out/jagveer.yaml"
for id in "${products[@]}"; do
  for bad in '' 'bad"quote' fixture; do
    if env -i PATH="$PATH" "${all[@]}" "${id^^}_SERVICE_CLIENT_SECRET=$bad" realm/scripts/prepare.sh "$out" >/dev/null 2>&1; then
      echo "Accepted a missing, unsafe or shared secret of $id" >&2
      exit 1
    fi
  done
done
echo 'The realm without a registry passed'

# One product alone has its own client, scope and service, and nothing of its siblings.
for product in "${products[@]}"; do
  env -i PATH="$PATH" REALM_INSTANCES="$product:$product" ACCOUNTS_ADMIN_CLIENT_SECRET=fixture \
    "${product^^}_SERVICE_CLIENT_SECRET=fixture-$product" realm/scripts/prepare.sh "$out" >/dev/null
  realm=$(<"$out/jagveer.yaml")
  [[ $realm == *'clientId: account-center'* && $realm == *'clientId: accounts-admin'* ]]
  for id in "${products[@]}"; do
    found=$(grep -Ec -- "(clientId: \"?|name: workspaces_|client: )$id(-service)?\"?$" <<<"$realm" || true)
    if [[ $id == "$product" ]]; then
      ((found >= 3)) || { echo "Missing client, scope or service of $id" >&2; exit 1; }
    elif ((found)) || [[ $realm == *"${id^^}_SERVICE_CLIENT_SECRET"* ]]; then
      echo "Unexpected $id in a realm for $product" >&2
      exit 1
    fi
  done
done
echo 'Each product alone passed'

# Every product can have more than one instance.
pairs=()
credentials=(ACCOUNTS_ADMIN_CLIENT_SECRET=fixture)
for product in "${products[@]}"; do
  for id in "$product" "$product-b"; do
    pairs+=("$id:$product")
    prefix=${id^^}
    credentials+=("${prefix//-/_}_SERVICE_CLIENT_SECRET=fixture${#credentials[@]}")
  done
done
ids=$(IFS=,; echo "${pairs[*]}")
env -i PATH="$PATH" REALM_INSTANCES="$ids" "${credentials[@]}" realm/scripts/prepare.sh "$out" >/dev/null
realm=$(<"$out/jagveer.yaml")
for pair in "${pairs[@]}"; do
  id=${pair%:*}
  prefix=${id^^}
  prefix=${prefix//-/_}
  for needle in "  - clientId: \"$id\"" "  - clientId: $id-service" "    - name: workspaces_$id" \
    "          user.attribute: workspaces_$id" "          included.client.audience: \"$id\"" \
    "    rootUrl: \"\$(env:${prefix}_ROOT_URL)\"" "    secret: \"\$(env:${prefix}_SERVICE_CLIENT_SECRET)\""; do
    [[ $(grep -Fxc -- "$needle" <<<"$realm") == 1 ]] || { echo "Expected exactly one $needle" >&2; exit 1; }
  done
done
[[ $(grep -c '^          claim.name: caxadia_actor$' <<<"$realm") == 2 ]]
[[ $realm != *fixture* ]]
clients=$(grep -c '^  - clientId: ' <<<"$realm")
[[ $clients == 30 ]] || { echo "Expected 30 clients, found $clients" >&2; exit 1; }
for ids in '' 'a:unknown' 'a:ayrport,a:arxtic' 'ayrport:arxtic' 'a:arxtic,' 'a--b:arxtic' 'a_b:arxtic' \
  'account-center:ayrport' 'admin-permissions:ayrport' 'a-service:chaox' 'smtp-from:xygnal' 'a-post-logout:xygnal' 'A:arxtic' 'a:*' \
  'a:arxtic,b:arxtic' 'a:arxtic,c:arxtic' 'a:arxtic,d:arxtic'; do
  if log=$(env -i PATH="$PATH" REALM_INSTANCES="$ids" ACCOUNTS_ADMIN_CLIENT_SECRET=fixture \
    A_SERVICE_CLIENT_SECRET=fixtureA B_SERVICE_CLIENT_SECRET=fixtureA D_SERVICE_CLIENT_SECRET='fixture"bad' \
    AYRPORT_SERVICE_CLIENT_SECRET=fixtureS ADMIN_PERMISSIONS_SERVICE_CLIENT_SECRET=fixtureP ACCOUNT_CENTER_SERVICE_CLIENT_SECRET=fixtureT \
    A_SERVICE_SERVICE_CLIENT_SECRET=fixtureU SMTP_FROM_SERVICE_CLIENT_SECRET=fixtureV \
    A_POST_LOGOUT_SERVICE_CLIENT_SECRET=fixtureW A__B_SERVICE_CLIENT_SECRET=fixtureX \
    realm/scripts/prepare.sh "$out" 2>&1); then
    echo "Accepted invalid instance registry: $ids" >&2
    exit 1
  fi
  [[ $log != *fixture* ]]
done
echo 'All six duplicate-instance pairs and registry denials passed'

for extras in 'ayrport' 'atelier,atelier' 'administration' 'atelier,accounts' 'atelier-service' 'atelier,' 'atelier,*'; do
  if env -i PATH="$PATH" REALM_ADDITIONAL_PRODUCTS="$extras" REALM_INSTANCES='a:ayrport' \
    ACCOUNTS_ADMIN_CLIENT_SECRET=fixture A_SERVICE_CLIENT_SECRET=fixtureA \
    realm/scripts/prepare.sh "$out" >/dev/null 2>&1; then
    echo 'Accepted invalid additional products' >&2
    exit 1
  fi
done
echo 'Additional products reject aliases, reserved IDs and unsafe substitutions'
