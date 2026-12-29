{{/* What is Accounts' own in the shared templates (_common.tpl). */}}

{{- define "accounts.own.secretKeys" -}}
{{- $stripe := eq .Values.config.billing.provider "stripe" }}
- { key: keycloak-client-secret, setting: Keycloak__ClientSecret, needed: true, by: config.keycloak }
- { key: privacy-hash-secret, setting: Privacy__HashSecret, needed: false, generated: 64 }
{{- range $i := until 3 }}
- { key: privacy-previous-hash-secret-{{ $i }}, setting: Privacy__PreviousHashSecrets__{{ $i }}, needed: false }
{{- end }}
- { key: smtp-password, setting: Email__Smtp__Password, needed: false }
- { key: stripe-api-key, setting: Stripe__ApiKey, needed: {{ $stripe }}, by: config.billing.provider=stripe }
- { key: stripe-webhook-secret, setting: Stripe__WebhookSecret, needed: {{ $stripe }}, by: config.billing.provider=stripe }
{{- end }}

{{- define "accounts.own.env" -}}
{{- $c := .root.Values.config }}
- name: App__Environment
  value: {{ $c.appEnvironment | quote }}
{{- include "accounts.setting" (dict "name" "App__ReturnUrlOrigins" "value" $c.returnUrlOrigins) }}
{{- /* A product's key is its ID in the catalog, letter by letter. */}}
{{- range $product, $links := $c.productLinks }}
{{- include "accounts.setting" (dict "name" (printf "App__ProductLinks__%s" $product) "value" $links) }}
{{- end }}
{{- range $section := list "operator" "connectors" "usage" "billing" "stripe" "invitations" "email" "bugReports" "claimSync" "keycloak" "worker" "metrics" }}
{{- include "accounts.setting" (dict "name" (title $section) "value" (get $c $section)) }}
{{- end }}
{{- end }}

{{- define "accounts.own.settings" -}}
{{- end }}

{{- define "accounts.own.frontendEnv" -}}
- name: CSP_MARKETPLACE
  value: {{ dig "Marketplace" "Enabled" false .Values.config.extraAppSettings | ternary "on" "off" | quote }}
{{- end }}

{{- define "accounts.own.routes" -}}
- { path: /.well-known/oauth-authorization-server, exact: true }
{{- end }}

{{- define "accounts.own.hosts" -}}
{{- end }}

{{/* Every instance of an explicit catalog needs an address of its own. The
     server also validates external catalogs, which Helm cannot inspect. */}}
{{- define "accounts.validateInstances" -}}
{{- $c := .Values.config }}
{{- $catalog := .Values.catalog.json | default dict }}
{{- $instances := $catalog.Products | default dict }}
{{- $typed := false }}
{{- range $id, $entry := $instances }}
{{- if and (kindIs "map" $entry) (hasKey $entry "ProductId") }}{{- $typed = true }}{{- end }}
{{- end }}
{{- if $typed }}
{{- $origins := list (include "accounts.publicUrl" .) (trimSuffix "/realms/jagveer" $c.accounts.issuer) }}
{{- $connector := false }}
{{- $types := list "arxtic" "ayrport" "biostox" "caxadia" "chaox" "xygnal" }}
{{- if hasKey $catalog "ProductDescriptors" }}
{{- $types = keys $catalog.ProductDescriptors }}
{{- end }}
{{- range $id, $entry := $instances }}
{{- $type := default $id $entry.ProductId }}
{{- if or (not (has $type $types)) (and (has $id $types) (ne $id $type)) }}
{{- fail "Invalid product binding in instance catalog" }}
{{- end }}
{{- $url := dig $id "appUrl" "" $c.productLinks }}
{{- if or (not (regexMatch "^https://[a-z0-9.-]+(:[1-9][0-9]{0,4})?$" $url)) (has $url $origins) (not (has $url $c.returnUrlOrigins)) }}
{{- fail "Each instance requires a distinct HTTPS appUrl in config.returnUrlOrigins" }}
{{- end }}
{{- $origins = append $origins $url }}
{{- if and (not (has ($entry.CommerceState | default "active") (list "suspended" "retired"))) (dig "ConnectorsEnabled" true $entry) }}
{{- $connector = true }}
{{- end }}
{{- end }}
{{- if and $c.connectors.enabled (not $connector) }}
{{- fail "Connectors require an enabled instance resource" }}
{{- end }}
{{- if or (ne (len $instances) (len $c.productLinks)) (ne (len $instances) (len $c.returnUrlOrigins)) }}
{{- fail "Unexpected origin or product link outside the instance catalog" }}
{{- end }}
{{- end }}
{{- end }}
