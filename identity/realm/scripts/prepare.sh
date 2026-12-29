#!/usr/bin/env bash
# Compose a single complete realm. A second partial realm import can replace
# the client list. Leave secret substitution to Keycloak Config CLI as usual.
set -euo pipefail
[[ $1 == /* ]] || { echo 'An absolute realm output directory is required' >&2; exit 1; }
cd "$(dirname "$0")/.."
./scripts/check-secrets.sh
# Without an instance registry the realm has the six products, as the file is.
if [[ ! -v REALM_INSTANCES ]]; then
  cp ./*.yaml "$1/"
  exit 0
fi
# shellcheck source=identity/realm/scripts/instances.sh
source ./scripts/instances.sh
read_instances
block=
section=
blocks=0
additional=0
while IFS= read -r line || [[ -n "$line" ]]; do
  case "$line" in
    '  # additional-products attribute'|'  # additional-products browser'|'  # additional-products service')
      [[ -z $block ]] || exit 1
      template=./scripts/${line##* }.template
      [[ -s $template ]] || exit 1
      emit_instances instance "$(<"$template")" additional
      additional=$((additional + 1))
      ;;
    '  # begin-product '*)
      [[ -z $block ]] || { echo 'Nested product section' >&2; exit 1; }
      block=${line##* }
      blocks=$((blocks + 1))
      section=
      ;;
    '  # end-product '*)
      [[ -n $block && $block == "${line##* }" ]] || { echo 'Mismatched product section' >&2; exit 1; }
      emit_instances "$block" "${section%$'\n'}"
      block=
      ;;
    *)
      if [[ -n $block ]]; then
        section+="$line"$'\n'
      elif [[ $line == '      login_theme: jagveer' || $line == '      login_theme: administration' ]]; then
        printf '%s\n' '      login_theme: instance'
      elif [[ $line == 'loginTheme: jagveer' ]]; then
        printf '%s\n' 'loginTheme: instance'
      else
        printf '%s\n' "$line"
      fi
      ;;
  esac
done <jagveer.yaml >"$1/jagveer.yaml"
[[ -z $block && $blocks == 18 && $additional == 3 ]] || { echo 'Incomplete realm client sections' >&2; exit 1; }
