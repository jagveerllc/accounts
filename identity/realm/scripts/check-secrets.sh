#!/usr/bin/env bash
# Refuses secrets that keycloak-config-cli can't substitute safely into
# jagveer.yaml. Values are inserted as raw text before the file is parsed, so
# a quote, backslash or line break could change the YAML, and $( would start
# another substitution. Terraform generates them as letters and digits.
#
# Runs before keycloak-config-cli (the chart's realm Job, compose). Names the
# offending variable and never prints a value. Exits 1 if any is unsafe.
set -euo pipefail

if [[ -v REALM_ADDITIONAL_PRODUCTS && ! -v REALM_INSTANCES ]]; then
  echo 'Additional products require an explicit instance registry' >&2
  exit 1
fi

# Without an instance registry the realm has the six products.
ids=(arxtic ayrport biostox caxadia chaox xygnal)
if [[ -v REALM_INSTANCES ]]; then
  # shellcheck source=identity/realm/scripts/instances.sh
  source "$(dirname "$0")/instances.sh"
  read_instances
  ids=("${instance_ids[@]}")
fi
secrets=(ACCOUNTS_ADMIN_CLIENT_SECRET)
for id in "${ids[@]}"; do
  prefix=${id^^}
  secrets+=("${prefix//-/_}_SERVICE_CLIENT_SECRET")
done

unsafe=0
checked=()
for name in "${secrets[@]}"; do
  value=${!name-}
  if [[ -z $value ]]; then
    echo "error: $name is not set" >&2
    unsafe=1
    continue
  fi
  if [[ ! $value =~ ^[a-zA-Z0-9_-]+$ ]]; then
    echo "error: $name must use only letters, digits, hyphens and underscores" >&2
    unsafe=1
  fi
  for previous in "${checked[@]}"; do
    if [[ $value == "${!previous}" ]]; then
      echo "error: $name and $previous require different credentials" >&2
      unsafe=1
    fi
  done
  checked+=("$name")
done
if ((unsafe)); then exit 1; fi
echo "Secrets are safe to substitute."
