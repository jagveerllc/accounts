# syntax=docker/dockerfile:1
#
# accounts-backend: the control plane API (ASP.NET Core), with its background
# workers (claim sync, reservation expiry) in the same process.
#
#   docker build -f docker/backend.Dockerfile -t accounts-backend .
#
# Build from the repository root. The container listens on 8080.


# Use the same locked portable framework-dependent build for every runtime image.
# The target runtime selects the appropriate native assets.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src

# Restore in its own layer, so it is reused until a project file changes.
COPY backend/*.props backend/*.targets backend/global.jso[n] ./
COPY backend/NuGet.Config ./
COPY backend/vendor/ vendor/
COPY backend/Accounts.Domain/*.csproj backend/Accounts.Domain/packages.lock.json Accounts.Domain/
COPY backend/Accounts.Application/*.csproj backend/Accounts.Application/packages.lock.json Accounts.Application/
COPY backend/Accounts.Infrastructure/*.csproj backend/Accounts.Infrastructure/packages.lock.json Accounts.Infrastructure/
COPY backend/Accounts.Api/*.csproj backend/Accounts.Api/packages.lock.json Accounts.Api/
RUN dotnet restore Accounts.Api/Accounts.Api.csproj --locked-mode

COPY backend/ ./
# Declared here, not earlier: every RUN after an ARG depends on its value, so
# a new version would otherwise invalidate the cached restore.
ARG VERSION=0.0.0-dev
RUN dotnet publish Accounts.Api/Accounts.Api.csproj \
      --configuration Release \
      --self-contained false \
      --no-restore \
      --output /app \
      -p:UseAppHost=false \
      -p:Version="$VERSION" \
      -p:InformationalVersion="$VERSION" \
      -p:IncludeSourceRevisionInInformationalVersion=false


FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime

ARG VERSION=0.0.0-dev
ARG REVISION=""
LABEL org.opencontainers.image.title="accounts-backend" \
      org.opencontainers.image.description="Jagveer control plane API" \
      org.opencontainers.image.source="https://github.com/jagveerllc/accounts" \
      org.opencontainers.image.url="https://github.com/jagveerllc/accounts" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"

COPY LICENSE NOTICE /usr/share/doc/accounts/

WORKDIR /app
COPY --from=build --link /app ./

# ASPNETCORE_HTTP_PORTS=8080 comes from the base image. Optional settings are
# read from /app/config/appsettings.extra.json (the Helm chart mounts it).

# Non-root user provided by the base image (uid 1654).
USER $APP_UID
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --start-interval=2s --retries=3 \
  CMD ["dotnet", "Accounts.Api.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "Accounts.Api.dll"]
