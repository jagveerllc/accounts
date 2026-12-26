#!/usr/bin/env bash
# Grants the accounts-admin service account fine-grained admin permissions
# (Keycloak's admin permissions v2) on users: `view` and `manage`. With these
# and only the query-users and view-events roles, the control plane can read
# users and write their workspaces_* attributes, but can't map roles (so it
# can't make anyone an admin), change group membership or impersonate.
#
# keycloak-config-cli can't manage the admin-permissions client, so this runs
# after it (the chart's realm Job, compose) with Keycloak's own kcadm.sh. It
# creates or updates one user policy and one permission, so re-running it
# changes nothing.
#
# Environment (the same as keycloak-config-cli's):
#   KEYCLOAK_URL, KEYCLOAK_CLIENTID, KEYCLOAK_CLIENTSECRET (a master realm admin
#   client), REALM (default jagveer).
set -euo pipefail

: "${KEYCLOAK_URL:?}" "${KEYCLOAK_CLIENTID:?}" "${KEYCLOAK_CLIENTSECRET:?}"
realm=${REALM:-jagveer}
policy_name=accounts-admin
permission_name=accounts-admin-users

config=$(mktemp)
trap 'rm -f "$config"' EXIT
kc() { /opt/keycloak/bin/kcadm.sh "$@" --config "$config"; }

# id_by_name PATH NAME [QUERY...]: the id of the item named NAME at PATH.
# (The image has bash but no awk or jq.)
id_by_name() {
  local path=$1 name=$2 id item
  shift 2
  while IFS=, read -r id item; do
    if [[ "$item" == "$name" ]]; then
      printf '%s' "$id"
      return
    fi
  done < <(kc get "$path" -r "$realm" "$@" --fields id,name --format csv --noquotes)
}

# upsert PATH TYPE NAME JSON: creates the policy or permission, or updates it. Its id is then in $id.
upsert() {
  local path=$1 type=$2 name=$3 json=$4
  id=$(id_by_name "$path" "$name" -q "name=$name")
  if [[ -z "$id" ]]; then
    kc create "$path/$type" -r "$realm" -f - <<<"$json" >/dev/null
    id=$(id_by_name "$path" "$name" -q "name=$name")
    echo "Created $name"
  else
    kc update "$path/$type/$id" -r "$realm" -f - <<<"$json"
    echo "Updated $name"
  fi
}

# kcadm.sh writes to the error stream when it works, too.
if ! answer=$(kc config credentials --server "$KEYCLOAK_URL" --realm master \
  --client "$KEYCLOAK_CLIENTID" --secret "$KEYCLOAK_CLIENTSECRET" 2>&1); then
  echo "error: can't sign in to $KEYCLOAK_URL as the client $KEYCLOAK_CLIENTID: ${answer##*$'\n'}" >&2
  exit 1
fi

admin_permissions=$(kc get clients -r "$realm" -q clientId=admin-permissions --fields id --format csv --noquotes)
if [[ -z "$admin_permissions" ]]; then
  echo "error: admin permissions aren't enabled in realm $realm (adminPermissionsEnabled)" >&2
  exit 1
fi
accounts_admin=$(kc get clients -r "$realm" -q clientId=accounts-admin --fields id --format csv --noquotes)
service_account=$(kc get "clients/$accounts_admin/service-account-user" -r "$realm" --fields id --format csv --noquotes)

base="clients/$admin_permissions/authz/resource-server"

upsert "$base/policy" user "$policy_name" "{
  \"name\": \"$policy_name\",
  \"description\": \"The accounts-admin client's service account (the control plane)\",
  \"type\": \"user\",
  \"logic\": \"POSITIVE\",
  \"users\": [\"$service_account\"]
}"

upsert "$base/permission" scope "$permission_name" "{
  \"name\": \"$permission_name\",
  \"description\": \"View all users and update them (the workspaces_* attributes); no role mapping\",
  \"resourceType\": \"Users\",
  \"scopes\": [\"view\", \"manage\"],
  \"policies\": [\"$id\"],
  \"decisionStrategy\": \"UNANIMOUS\",
  \"logic\": \"POSITIVE\"
}"

echo "accounts-admin may view and manage users in realm $realm."
