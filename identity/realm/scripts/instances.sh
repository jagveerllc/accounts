#!/usr/bin/env bash
# Shared by the secrets preflight and the realm compiler. The registry carries
# identifiers only. URLs and secrets stay in separate environment variables.
declare -A instance_products=()
declare -A additional_products=()
valid_id() {
  [[ $1 =~ ^[a-z]([a-z0-9-]{0,30}[a-z0-9])?$ && $1 != *--* ]] || return 1
  case $1 in
    account|account-center|account-console|accounts|accounts-api|accounts-admin|administrator|administration|administration-api|support|support-api|admin-cli|admin-permissions|keycloak|broker|realm-management|security-admin-console|master|identity|realm|smtp-from|all-apps|credit|on-demand|constructor|prototype|web|api|configure-identity|configure-admin|check-clients|*-service|*-post-logout) return 1 ;;
  esac
}
read_instances() {
  local pair id product
  local -a pairs extras
  local -A registered=([arxtic]=1 [ayrport]=1 [biostox]=1 [caxadia]=1 [chaox]=1 [xygnal]=1)
  additional_products=()
  if [[ -v REALM_ADDITIONAL_PRODUCTS ]]; then
    [[ $REALM_ADDITIONAL_PRODUCTS =~ ^[a-z0-9-]+(,[a-z0-9-]+)*$ ]] || return 1
    IFS=, read -ra extras <<<"$REALM_ADDITIONAL_PRODUCTS"
    for product in "${extras[@]}"; do
      if ! valid_id "$product" || [[ -n ${registered[$product]-} ]]; then
        echo 'Invalid or duplicate additional product' >&2
        return 1
      fi
      registered[$product]=1
      additional_products[$product]=1
    done
  fi
  if [[ ! $REALM_INSTANCES =~ ^[a-z0-9-]+:[a-z0-9-]+(,[a-z0-9-]+:[a-z0-9-]+)*$ ]]; then
    echo 'REALM_INSTANCES must be a nonempty list of instance:product pairs' >&2
    return 1
  fi
  IFS=, read -ra pairs <<<"$REALM_INSTANCES"
  instance_ids=()
  instance_products=()
  for pair in "${pairs[@]}"; do
    id=${pair%:*}
    product=${pair#*:}
    if ! valid_id "$id" || [[ -n ${instance_products[$id]-} ]]; then
      echo 'Invalid, reserved or duplicate instance ID' >&2
      return 1
    fi
    if [[ -z ${registered[$product]-} || ( -n ${registered[$id]-} && $id != "$product" ) ]]; then
      echo 'Invalid instance product binding' >&2
      return 1
    fi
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
    if [[ ${3-} == additional ]]; then
      [[ -n ${additional_products[${instance_products[$id]}]-} ]] || continue
    else
      [[ ${instance_products[$id]} == "$product" ]] || continue
    fi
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
