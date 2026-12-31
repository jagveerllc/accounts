{{/* ------------------------------------------------------------------ */}}
{{/* Names and labels                                                   */}}
{{/* ------------------------------------------------------------------ */}}

{{- define "identity.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "identity.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{- define "identity.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "identity.selectorLabels" -}}
app.kubernetes.io/name: {{ include "identity.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "identity.labels" -}}
helm.sh/chart: {{ include "identity.chart" . }}
{{ include "identity.selectorLabels" . }}
app.kubernetes.io/version: {{ include "identity.imageTag" . | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/part-of: accounts
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end }}

{{/* Labels for one component. Usage: include "identity.componentLabels" (dict "root" $ "component" "keycloak") */}}
{{- define "identity.componentLabels" -}}
{{ include "identity.labels" .root }}
app.kubernetes.io/component: {{ .component }}
{{- end }}

{{- define "identity.componentSelectorLabels" -}}
{{ include "identity.selectorLabels" .root }}
app.kubernetes.io/component: {{ .component }}
{{- end }}

{{- define "identity.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "identity.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{- define "identity.configCli.name" -}}
{{- printf "%s-config" (include "identity.fullname" .) | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/* ------------------------------------------------------------------ */}}
{{/* Images                                                             */}}
{{/* ------------------------------------------------------------------ */}}

{{- define "identity.imageTag" -}}
{{- .Values.image.tag | default .Chart.AppVersion }}
{{- end }}

{{- define "identity.image" -}}
{{- $registry := required "global.imageRegistry is required: the registry with the accounts-keycloak image" (.Values.global.imageRegistry | trim | trimSuffix "/") }}
{{- $repository := printf "%s/%s" $registry .Values.image.repository }}
{{- if .Values.image.digest }}
{{- printf "%s:%s@%s" $repository (include "identity.imageTag" .) .Values.image.digest }}
{{- else }}
{{- printf "%s:%s" $repository (include "identity.imageTag" .) }}
{{- end }}
{{- end }}

{{- define "identity.configCli.image" -}}
{{- $image := .Values.configCli.image }}
{{- if $image.digest }}
{{- printf "%s:%s@%s" $image.repository $image.tag $image.digest }}
{{- else }}
{{- printf "%s:%s" $image.repository $image.tag }}
{{- end }}
{{- end }}

{{- define "identity.imagePullSecrets" -}}
{{- with .Values.global.imagePullSecrets }}
imagePullSecrets:
  {{- range . }}
  {{- if kindIs "string" . }}
  - name: {{ . }}
  {{- else }}
  - {{ toYaml . | nindent 4 | trim }}
  {{- end }}
  {{- end }}
{{- end }}
{{- end }}

{{/* ------------------------------------------------------------------ */}}
{{/* Configuration                                                      */}}
{{/* ------------------------------------------------------------------ */}}

{{/* Public URL of Keycloak (KC_HOSTNAME). */}}
{{- define "identity.hostname" -}}
{{- if .Values.keycloak.hostname }}
{{- .Values.keycloak.hostname | trimSuffix "/" }}
{{- else if and .Values.httpRoute.enabled .Values.httpRoute.hostnames }}
{{- printf "https://%s" (first .Values.httpRoute.hostnames) }}
{{- else if and .Values.ingress.enabled .Values.ingress.hosts }}
{{- printf "https://%s" (first .Values.ingress.hosts) }}
{{- end }}
{{- end }}

{{/* Path prefixes routed to Keycloak. */}}
{{- define "identity.routePaths" -}}
{{- $paths := .Values.routing.paths }}
{{- if .Values.routing.exposeAdminConsole }}
{{- $paths = concat $paths (list "/admin/" "/realms/master/") }}
{{- end }}
{{- $paths | uniq | toJson }}
{{- end }}

{{/* Usage: include "identity.secretKeyRef" (dict "name" $secret "key" "smtp-password" "optional" true) */}}
{{- define "identity.secretKeyRef" -}}
valueFrom:
  secretKeyRef:
    name: {{ .name }}
    key: {{ .key }}
    optional: {{ .optional }}
{{- end }}

{{/*
Environment variables for one browser client of the realm file, derived from
realm.clients.<key>. Usage:
  include "identity.realm.clientEnv" (dict "prefix" "CHAOX" "client" .Values.realm.clients.chaox)
*/}}
{{- define "identity.realm.clientEnv" -}}
{{- $urls := list }}
{{- range .client.appUrls }}
{{- $urls = append $urls (trimSuffix "/" .) }}
{{- end }}
{{- $redirects := list }}
{{- $logouts := list }}
{{- range $urls }}
{{- $redirects = append $redirects (printf "%s%s" . $.client.callbackPath) }}
{{- $logouts = append $logouts (printf "%s/" .) }}
{{- end }}
- name: {{ .prefix }}_ROOT_URL
  value: {{ first $urls | default "" | quote }}
- name: {{ .prefix }}_REDIRECT_URIS
  value: {{ $redirects | toJson | quote }}
- name: {{ .prefix }}_POST_LOGOUT_REDIRECT_URIS
  value: {{ join "##" $logouts | quote }}
{{- end }}

{{/* The app clients in the realm: realm.instances, or one of each product. */}}
{{- define "identity.realm.ids" -}}
{{- if .Values.realm.instances }}
{{- keys .Values.realm.instances | sortAlpha | join "," }}
{{- else -}}
arxtic,ayrport,biostox,caxadia,chaox,xygnal
{{- end }}
{{- end }}

{{/* The client secrets keycloak-config-cli substitutes, from realm.existingSecret. */}}
{{- define "identity.realm.secretEnv" -}}
{{- $secret := .Values.realm.existingSecret }}
{{- with .Values.realm.instances }}
{{- $instances := list }}
{{- range $id := keys . | sortAlpha }}
{{- $instances = append $instances (printf "%s:%s" $id (index $.Values.realm.instances $id).productId) }}
{{- end }}
{{- with $.Values.realm.additionalProducts }}
- name: REALM_ADDITIONAL_PRODUCTS
  value: {{ join "," . | quote }}
{{- end }}
- name: REALM_INSTANCES
  value: {{ join "," $instances | quote }}
{{- end }}
{{- range splitList "," (include "identity.realm.ids" .) }}
- name: {{ upper . | replace "-" "_" }}_SERVICE_CLIENT_SECRET
  {{- include "identity.secretKeyRef" (dict "name" $secret "key" (printf "%s-service-client-secret" .) "optional" false) | nindent 2 }}
{{- end }}
- name: ACCOUNTS_ADMIN_CLIENT_SECRET
  {{- include "identity.secretKeyRef" (dict "name" $secret "key" "accounts-admin-client-secret" "optional" false) | nindent 2 }}
{{- end }}

{{/* Keycloak's URL and the bootstrap admin's client credentials, for the realm Job. */}}
{{- define "identity.realm.adminLoginEnv" -}}
{{- $admin := .Values.keycloak.bootstrapAdmin }}
- name: KEYCLOAK_URL
  value: {{ printf "http://%s.%s.svc.%s:%v" (include "identity.fullname" .) .Release.Namespace .Values.clusterDomain .Values.keycloak.service.port | quote }}
- name: KEYCLOAK_CLIENTID
  {{- include "identity.secretKeyRef" (dict "name" $admin.existingSecret "key" $admin.clientIdKey "optional" false) | nindent 2 }}
- name: KEYCLOAK_CLIENTSECRET
  {{- include "identity.secretKeyRef" (dict "name" $admin.existingSecret "key" $admin.clientSecretKey "optional" false) | nindent 2 }}
{{- end }}

{{/*
Keycloak's vault files (realm.existingSecret keys mounted as
/opt/keycloak/vault/jagveer_<key>): the secrets the realm refers to as
${vault.<key>}. Empty when nothing needs them.
*/}}
{{- define "identity.vaultItems" -}}
{{- $items := list }}
{{- if .Values.realm.google.enabled }}
{{- $items = append $items (dict "key" "google-client-secret" "path" "jagveer_google-client-secret") }}
{{- end }}
{{- if .Values.realm.smtp.auth }}
{{- $items = append $items (dict "key" "smtp-password" "path" "jagveer_smtp-password") }}
{{- end }}
{{- if $items }}{{ toJson $items }}{{ end }}
{{- end }}

{{/* Checksums that roll Keycloak pods when their configuration changes. */}}
{{- define "identity.checksums" -}}
checksum/config: {{ list .Values.keycloak .Values.database (include "identity.hostname" .) | toJson | sha256sum }}
{{- end }}

{{/* ------------------------------------------------------------------ */}}
{{/* Validation                                                         */}}
{{/* ------------------------------------------------------------------ */}}

{{- define "identity.validate" -}}
{{- $v := .Values }}
{{- if not (include "identity.hostname" .) }}
{{- fail "keycloak.hostname is required (or enable httpRoute or ingress with a host name)" }}
{{- end }}
{{- if not (hasPrefix "http" (include "identity.hostname" .)) }}
{{- fail "keycloak.hostname must be a URL, e.g. https://login.example.com" }}
{{- end }}
{{- if ge (int $v.keycloak.shutdownDelaySeconds) (int $v.keycloak.terminationGracePeriodSeconds) }}
{{- fail "keycloak.terminationGracePeriodSeconds must be longer than keycloak.shutdownDelaySeconds (it covers the wait and the shutdown after it)" }}
{{- end }}
{{- if not $v.database.host }}
{{- fail "database.host is required" }}
{{- end }}
{{- if not $v.database.existingSecret }}
{{- fail "database.existingSecret is required (a Secret with the database password)" }}
{{- end }}
{{- if not $v.keycloak.bootstrapAdmin.existingSecret }}
{{- fail "keycloak.bootstrapAdmin.existingSecret is required (the bootstrap admin's client credentials)" }}
{{- end }}
{{- if and (include "identity.vaultItems" .) (not $v.realm.existingSecret) }}
{{- fail "realm.google.enabled or realm.smtp.auth requires realm.existingSecret (Keycloak's vault: google-client-secret, smtp-password)" }}
{{- end }}
{{- if $v.configCli.enabled }}
{{- if not $v.realm.existingSecret }}
{{- fail "configCli.enabled requires realm.existingSecret (the realm's client secrets)" }}
{{- end }}
{{- if and $v.realm.additionalProducts (not (hasKey $v.realm "instances")) }}
{{- fail "realm.additionalProducts requires realm.instances" }}
{{- end }}
{{- if hasKey $v.realm "instances" }}
{{- include "identity.validateInstances" . }}
{{- else }}
{{- range $key, $client := $v.realm.clients }}
{{- if not $client.appUrls }}
{{- fail (printf "configCli.enabled requires realm.clients.%s.appUrls (or list the instances you run in realm.instances)" $key) }}
{{- end }}
{{- end }}
{{- end }}
{{- if and $v.realm.google.enabled (not $v.realm.google.clientId) }}
{{- fail "realm.google.enabled requires realm.google.clientId" }}
{{- end }}
{{- if ne (empty $v.realm.terms.termsUrl) (empty $v.realm.terms.privacyUrl) }}
{{- fail "realm.terms needs both termsUrl and privacyUrl, or neither" }}
{{- end }}
{{- if or (not $v.realm.smtp.host) (not $v.realm.smtp.from) }}
{{- fail "configCli.enabled requires realm.smtp.host and realm.smtp.from" }}
{{- end }}
{{- end }}
{{- if and $v.ingress.enabled $v.httpRoute.enabled }}
{{- fail "Enable either ingress or httpRoute, not both" }}
{{- end }}
{{- if and $v.httpRoute.enabled (not $v.httpRoute.parentRefs) }}
{{- fail "httpRoute.enabled requires httpRoute.parentRefs" }}
{{- end }}
{{- end }}

{{/* The browser client ID equals the catalog instance key. Require canonical
     origins so that callback, logout and browser CORS checks are exact. */}}
{{- define "identity.validateInstances" -}}
{{- $v := .Values }}
{{- $clients := $v.realm.clients }}
{{- if empty $v.realm.instances }}
{{- fail "realm.instances must be nonempty" }}
{{- end }}
{{- range $key, $client := $clients }}
{{- if and (ne $key "accountCenter") $client.appUrls }}
{{- fail "Set only realm.clients.accountCenter.appUrls with realm.instances" }}
{{- end }}
{{- end }}
{{- if or (ne (len ($clients.accountCenter.appUrls | default list)) 1) (ne $clients.accountCenter.callbackPath "/auth/callback") }}
{{- fail "realm.instances requires one account center origin and the exact /auth/callback path" }}
{{- end }}
{{- $origins := list (include "identity.hostname" .) (first $clients.accountCenter.appUrls) }}
{{- $products := list "arxtic" "ayrport" "biostox" "caxadia" "chaox" "xygnal" }}
{{- $reserved := list "account" "account-center" "account-console" "accounts" "accounts-api" "accounts-admin" "administrator" "administration" "administration-api" "support" "support-api" "admin-cli" "admin-permissions" "keycloak" "broker" "realm-management" "security-admin-console" "master" "identity" "realm" "smtp-from" "all-apps" "credit" "on-demand" "constructor" "prototype" "web" "api" "configure-identity" "configure-admin" "check-clients" }}
{{- range $product := $v.realm.additionalProducts }}
{{- if or (not (regexMatch "^[a-z]([a-z0-9-]{0,30}[a-z0-9])?$" $product)) (has $product $products) (has $product $reserved) (contains "--" $product) (hasSuffix "-service" $product) (hasSuffix "-post-logout" $product) }}
{{- fail "Invalid additional instance product" }}
{{- end }}
{{- $products = append $products $product }}
{{- end }}
{{- range $id, $instance := $v.realm.instances }}
{{- if or (not (regexMatch "^[a-z]([a-z0-9-]{0,30}[a-z0-9])?$" $id)) (has $id $reserved) (contains "--" $id) (hasSuffix "-service" $id) (hasSuffix "-post-logout" $id) }}
{{- fail "Invalid or reserved instance ID in realm.instances" }}
{{- end }}
{{- if or (not (has $instance.productId $products)) (and (has $id $products) (ne $id $instance.productId)) }}
{{- fail "Invalid product binding in realm.instances" }}
{{- end }}
{{- if and (hasKey $instance "name") (not (regexMatch "^[A-Za-z0-9][A-Za-z0-9 ._&'()-]{0,63}$" $instance.name)) }}
{{- fail "Invalid instance display name in realm.instances" }}
{{- end }}
{{- $origins = append $origins $instance.origin }}
{{- end }}
{{- if ne (len $origins) (len (uniq $origins)) }}
{{- fail "Each app, account center and Keycloak must have a distinct origin" }}
{{- end }}
{{- range $origin := $origins }}
{{- if not (regexMatch "^https://([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?[.])*[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(:[1-9][0-9]{0,4})?$" $origin) }}
{{- fail "realm.instances requires canonical HTTPS origins without paths or wildcards" }}
{{- end }}
{{- $port := trimPrefix ":" (regexFind ":[0-9]+$" $origin) }}
{{- if or (eq $port "443") (gt (atoi $port) 65535) }}
{{- fail "realm.instances requires a canonical HTTPS port" }}
{{- end }}
{{- end }}
{{- end }}
