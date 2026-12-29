#!/usr/bin/env bash
# Shared by the secrets preflight and the realm compiler. The registry carries
# identifiers only. URLs and secrets stay in separate environment variables.
declare -A instance_products=()
read_instances() {
  local pair id product
  local -a pairs
  if [[ ! $REALM_INSTANCES =~ ^[a-z0-9-]+:[a-z]+(,[a-z0-9-]+:[a-z]+)*$ ]]; then
    echo 'REALM_INSTANCES must be a nonempty list of instance:product pairs' >&2
    return 1
  fi
  IFS=, read -ra pairs <<<"$REALM_INSTANCES"
  instance_ids=()
  instance_products=()
  for pair in "${pairs[@]}"; do
    id=${pair%:*}
    product=${pair#*:}
    if [[ ! $id =~ ^[a-z]([a-z0-9-]{0,30}[a-z0-9])?$ || $id == *--* || -n ${instance_products[$id]-} ]]; then
      echo 'Invalid or duplicate instance ID' >&2
      return 1
    fi
    case $product in
      arxtic|ayrport|biostox|caxadia|chaox|xygnal) ;;
      *) echo 'Unknown instance product' >&2; return 1 ;;
    esac
    case $id in
      account|account-center|account-console|accounts|accounts-api|accounts-admin|administrator|administration|administration-api|admin-cli|admin-permissions|keycloak|broker|realm-management|security-admin-console|master|identity|realm|smtp-from|all-apps|credit|on-demand|constructor|prototype|web|api|configure-identity|configure-admin|check-clients|*-service|*-post-logout)
        echo 'Reserved instance ID' >&2
        return 1 ;;
      arxtic|ayrport|biostox|caxadia|chaox|xygnal)
        [[ $id == "$product" ]] || { echo 'Cannot reassign a product client ID' >&2; return 1; } ;;
    esac
    instance_ids+=("$id")
    instance_products[$id]=$product
  done
}

# Render one product's section for each instance of that product. Keep the
# software-specific authority (caxadia_actor), but bind every mapper, user
# attribute and client to its instance.
emit_instances() {
  local product=$1 section=$2 id prefix line original theme
  for id in "${instance_ids[@]}"; do
    [[ ${instance_products[$id]} == "$product" ]] || continue
    prefix=${id^^}
    prefix=${prefix//-/_}
    theme=instance
    [[ $id != "$product" ]] || theme=$product
    while IFS= read -r original; do
      line=${original//${product^^}_/${prefix}_}
      case $line in
        *"user.attribute: workspaces_$product"|*"name: workspaces_$product")
          line="${line%_*}_$id" ;;
        "      displayName: Workspaces ("*) line="      displayName: Workspaces ($id)" ;;
        "  - clientId: $product") line="  - clientId: \"$id\"" ;;
        "    name: ${product^}") line="    name: \"\$(env:${prefix}_DISPLAY_NAME:-$id)\"" ;;
        "    name: ${product^} service") line="    name: \"$id service\"" ;;
        "      login_theme: $product") line="      login_theme: \"\$(env:${prefix}_LOGIN_THEME:-$theme)\"" ;;
        *"included.client.audience: $product") line="${line%:*}: \"$id\"" ;;
        *"name: $product-audience") line="${line%:*}: $id-audience" ;;
        *"$product-service") line=${line//"$product-service"/"$id-service"} ;;
      esac
      printf '%s\n' "$line"
    done <<<"$section"
  done
}
