#!/usr/bin/env bash
# What Accounts' chart must do: the checks that every app has (checks.sh), then its own.
# shellcheck source=charts/accounts/ci/checks.sh
. "$(dirname "${BASH_SOURCE[0]}")/checks.sh"

echo "# Accounts' own"

live=$(rendered -f "$ci/live-values.yaml")
server=$(doc Deployment t-accounts-backend <<<"$live")

expect_has "the catalog is a file of its own" "$(doc ConfigMap t-accounts <<<"$default")" "catalog.json: |" '"chaox.ai_tokens"' "appsettings.extra.json: |"
expect_refused "...which every install needs" "missing property 'json'" --set catalog.json=null
checksum() { deployment backend "$@" | awk '/checksum\/config/ { print $2 }'; }
if [[ "$(checksum)" != "$(checksum --set catalog.json.Tiers.free.IncludedUsagePersonalUsd=2)" ]]; then
  ok "...and a change of it restarts the API"
else
  not_ok "...and a change of it restarts the API"
fi

echo "# Sign-in, billing and email"

expect_secret keycloak-client-secret Keycloak__ClientSecret --set secrets.keycloakClientSecret=
expect_refused "Keycloak needs an address" "/config/keycloak/baseUrl" --set config.keycloak.baseUrl=
expect_has "the realm's events make new accounts" "$api" "name: Keycloak__Events__Enabled" "name: Keycloak__Realm" "name: Accounts__LinkedAccounts"
expect_has "billing and email are off by default" "$(setting Billing__Provider)$(setting Email__Provider)" 'value: "none"' 'value: "log"'
expect_has "...and Free has no limits then, unless they are kept" \
  "$(setting Billing__FreeLimits)$(setting Billing__FreeLimits --set config.billing.freeLimits=true)" 'value: "false"' 'value: "true"'
stripe=(--set config.billing.provider=stripe)
expect_refused "Stripe needs a key" "needs secrets.stripeApiKey" "${stripe[@]}" --set secrets.stripeWebhookSecret=whsec_x
expect_refused "...and the webhook's secret" "needs secrets.stripeWebhookSecret" "${stripe[@]}" --set secrets.stripeApiKey=rk_test_x
expect_has "...which the pods then have to find" "$(setting Stripe__ApiKey -f "$ci/live-values.yaml")$(setting Stripe__WebhookSecret -f "$ci/live-values.yaml")" \
  "key: stripe-api-key" "key: stripe-webhook-secret" "optional: false"
expect_has "...also in a Secret of your own" "$(notes -f "$ci/live-values.yaml")" "- stripe-api-key" "- stripe-webhook-secret"
expect_refused "another billing provider is refused" "/config/billing/provider" --set config.billing.provider=paddle
expect_refused "SMTP needs a server" "/config/email/smtp/host" --set config.email.provider=smtp,config.email.from=a@example.org
expect_refused "...and a sender" "/config/email/from" --set config.email.provider=smtp,config.email.smtp.host=mail
expect_refused "...secured in a way it knows" "security" --set config.email.smtp.security=ssl
expect_has "...whose password is optional" "$(setting Email__Smtp__Password -f "$ci/live-values.yaml")" "name: accounts-secrets" "key: smtp-password" "optional: true"
expect_refused "bug reports go to an address" "/config/bugReports/email" --set config.bugReports.email=bugs
expect_has "each section is the server's of the same name" "$server" "name: App__Environment" 'value: "Staging"' "name: Operator__Subjects__0" \
  "name: Operator__Unlimited__0" \
  "name: Stripe__PortalConfigurationId" 'value: "bpc_1example"' "name: Billing__PastDueGracePeriod" 'value: "3.00:00:00"' "name: ClaimSync__BatchSize" 'value: "100"' \
  "name: Email__Smtp__Security" 'value: "tls"' "name: BugReports__Email" 'value: "bugs@example.org"' "name: Usage__RememberDeletedAccounts" "name: Connectors__AdditionalRedirects__0__RedirectUri" "name: Connectors__GeminiApps__0__Product" 'value: "chaox"' \
  "name: Connectors__GeminiApps__0__Callback" "name: Worker__Enabled"
expect_refused "Development, which gives credit away, is refused" "/config/appEnvironment" --set config.appEnvironment=Development
expect_has "who gets in is a setting" "$(deployment backend --set 'config.instance.admission=invite,config.instance.invitedSubjects={someone}')" \
  "name: Instance__Admission" 'value: "invite"' "name: Instance__InvitedSubjects__0"

echo "# The products"

expect_has "their links have the catalog's keys" "$server" "name: App__ReturnUrlOrigins__1" "name: App__ProductLinks__chaox__AppUrl" \
  "name: App__ProductLinks__chaox__SiteUrl" "name: App__ProductLinks__arxtic__AppUrl"
expect_lacks "...without the empty ones" "$server" App__ProductLinks__arxtic__SiteUrl
expect_refused "a link is an address" "appUrl" --set config.productLinks.chaox.appUrl=app.example.org
expect_refused "a callback is Claude's or ChatGPT's" "clientName" \
  --set 'config.connectors.additionalRedirects[0].clientName=Other,config.connectors.additionalRedirects[0].redirectUri=https://example.org/cb'
expect_refused "...and an exact address" "redirectUri" \
  --set 'config.connectors.additionalRedirects[0].clientName=Claude,config.connectors.additionalRedirects[0].redirectUri=https://claude.ai/cb?x=1'
expect_refused "a listed Gemini app has the end of its callbacks, not an address" "/config/connectors/geminiApps/0/callback" \
  --set 'config.connectors.geminiApps[0].product=chaox,config.connectors.geminiApps[0].callback=https://oauth-redirect.googleusercontent.com/r/x'
expect_refused "...and not a connection that a person added" "/config/connectors/geminiApps/0/callback" \
  --set 'config.connectors.geminiApps[0].product=chaox,config.connectors.geminiApps[0].callback=user_bound_custom-mcp-1a2b3c-example_org'
service=$(doc Service t-accounts-api <<<"$live")
expect_has "they call the API inside the cluster" "$service" "app.kubernetes.io/component: backend" "port: 8080" "type: ClusterIP"
expect_has "...from their namespaces, like whoever reads the metrics" "$(doc NetworkPolicy t-accounts-service-api <<<"$live")" \
  "kubernetes.io/metadata.name: chaox" "kubernetes.io/metadata.name: monitoring" "app.kubernetes.io/component: backend"
expect_lacks "...who don't reach the web app" "$(doc NetworkPolicy t-accounts-frontend <<<"$live")" "name: chaox" "name: monitoring"
expect_has "assistants find the sign-in server" "$via_ingress" "/.well-known/oauth-authorization-server exact backend"
expect_lacks "the service API and the metrics are never routed" "$via_ingress" /v1 /metrics
expect_has "Prometheus finds the metrics" "$api" "name: Metrics__Enabled" 'prometheus.io/scrape: "true"' "prometheus.io/path: /metrics"
expect_has "the marketplace may load Stripe's pages" "$(variable frontend CSP_MARKETPLACE -f "$ci/live-values.yaml")" 'value: "on"'
expect_has "...and nobody else" "$(variable frontend CSP_MARKETPLACE)" 'value: "off"'

echo "# Several instances of a product"

instances=(-f "$ci/instances-values.yaml")
expect_has "each has a link" "$(deployment backend "${instances[@]}")" App__ProductLinks__poetry-garden__AppUrl App__ProductLinks__gallery__AppUrl
expect_refused "connections need an instance that has them" "enabled instance" "${instances[@]}" --set catalog.json.Products.poetry-garden.ConnectorsEnabled=false,catalog.json.Products.chaox.ConnectorsEnabled=false
expect_refused "every instance has an address of its own" "distinct HTTPS" "${instances[@]}" --set config.productLinks.gallery.appUrl=https://poetry.example.com

finish
