# syntax=docker/dockerfile:1
#
# Keycloak for the Jagveer SaaS: an optimized build for PostgreSQL with the
# login themes and the realm configuration baked in.
#
#   docker build -f identity/Dockerfile -t accounts-keycloak identity
#
# The build context is identity/. The runtime runs `start --optimized`, so
# only runtime options (hostname, database connection, proxy headers, ...)
# are set when the container starts. HTTP listens on 8080; health and metrics
# are on the management port, 9000.
#
# The realm configuration (identity/realm/*.yaml) and the scripts that apply
# it (identity/realm/scripts) are copied to /opt/keycloak/realm-config.
# Keycloak doesn't read them: the Helm chart's realm Job runs them from this
# image, so the realm configuration always matches the image version.

# Pin Keycloak in both FROM lines (Dependabot reads FROM lines, not ARG
# defaults, and updates both together). Bump the tag and the digest together:
#   docker buildx imagetools inspect quay.io/keycloak/keycloak:<version>

# /opt/keycloak is pure Java and identical in every architecture's image, so
# the build runs on the build host's platform and multi-arch builds never run
# Java under emulation; the runtime stage below only copies files.
FROM --platform=$BUILDPLATFORM quay.io/keycloak/keycloak:26.8.4-2@sha256:d6fa62cdbf02f731d58ecc23d26dc90d3696a7bd839d6452189ad19b454bb165 AS build

# Build-time options. Changing one requires a rebuild. The file vault holds
# the Google and SMTP secrets: the realm refers to them as ${vault.<key>} and
# Keycloak reads them at runtime from /opt/keycloak/vault/jagveer_<key>.
ENV KC_DB=postgres \
    KC_HEALTH_ENABLED=true \
    KC_METRICS_ENABLED=true \
    KC_VAULT=file

COPY --chown=1000:0 themes/ /opt/keycloak/themes/

# Browsers keep a theme's files for 30 days, at an address that changes only with Keycloak's version. With a hash of
# our files in it, a new logo or colour shows at once.
RUN cd /opt/keycloak/themes && v="$(cat */login/resources/*/* | sha256sum | cut -c1-12)" \
 && sed -i "s#css/jagveer.css css/accent.css#css/jagveer.css?v=$v css/accent.css?v=$v#" jagveer/login/theme.properties ayrport/login/theme.properties administration/login/theme.properties \
 && sed -i "s#css/ayrport.css#css/ayrport.css?v=$v#" ayrport/login/theme.properties \
 && sed -i "s#css/instance.css#css/instance.css?v=$v#" instance/login/theme.properties \
 && sed -i "s#css/administration.css#css/administration.css?v=$v#" administration/login/theme.properties \
 && sed -i "s#logo.svg#logo.svg?v=$v#" jagveer/login/resources/css/jagveer.css

RUN mkdir -p /opt/keycloak/vault && /opt/keycloak/bin/kc.sh build


FROM quay.io/keycloak/keycloak:26.8.4-2@sha256:d6fa62cdbf02f731d58ecc23d26dc90d3696a7bd839d6452189ad19b454bb165

ARG VERSION=0.0.0-dev
ARG REVISION=""
LABEL org.opencontainers.image.title="accounts-keycloak" \
      org.opencontainers.image.description="Keycloak with the Jagveer login themes and realm configuration" \
      org.opencontainers.image.source="https://github.com/jagveerllc/accounts" \
      org.opencontainers.image.url="https://github.com/jagveerllc/accounts" \
      org.opencontainers.image.licenses="AGPL-3.0-only AND Apache-2.0 AND MIT" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"

COPY LICENSE NOTICE /usr/share/doc/accounts/

COPY --from=build /opt/keycloak/ /opt/keycloak/
COPY --chown=1000:0 realm/ /opt/keycloak/realm-config/

# The realm's passwordBlacklist(common-passwords.txt). Not in Keycloak's default
# folder, data/password-blacklists: the Helm chart mounts an emptyDir over data/.
COPY --chown=1000:0 password-blacklists/common-passwords.txt /opt/keycloak/password-blacklists/
COPY --chown=1000:0 password-blacklists/LICENSE.SecLists /opt/keycloak/password-blacklists/
ENV KC_SPI_PASSWORD_POLICY__PASSWORD_BLACKLIST__BLACKLISTS_PATH=/opt/keycloak/password-blacklists

# Mount the vault's files here (the Helm chart does, from a Secret).
ENV KC_VAULT_DIR=/opt/keycloak/vault

# Non-root user provided by the base image.
USER 1000
EXPOSE 8080 9000

ENTRYPOINT ["/opt/keycloak/bin/kc.sh"]
CMD ["start", "--optimized"]
