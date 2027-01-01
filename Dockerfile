# Compile static web assets and framework-dependent .NET assemblies on the build host.
# UseAppHost=false and no RuntimeIdentifier keep the output portable; the final
# runtime image and its OS packages are selected separately for each target platform.

ARG DOTNET_VERSION=10.0
ARG DOTNET_RUNTIME_VERSION=10.0.16
ARG DOTNET_REGISTRY=mcr.microsoft.com/dotnet
ARG NODE_VERSION=24

FROM --platform=$BUILDPLATFORM node:${NODE_VERSION}-bookworm-slim AS web-build
WORKDIR /source/web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build -- --outDir /web-dist

FROM --platform=$BUILDPLATFORM ${DOTNET_REGISTRY}/sdk:${DOTNET_VERSION}-noble AS build
ARG BUILD_CONFIGURATION=Release
ARG NUGET_SOURCE=https://api.nuget.org/v3/index.json
WORKDIR /source

COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/StructaDoc.Adapters/StructaDoc.Adapters.csproj src/StructaDoc.Adapters/
COPY src/StructaDoc.Application/StructaDoc.Application.csproj src/StructaDoc.Application/
COPY src/StructaDoc.Contracts/StructaDoc.Contracts.csproj src/StructaDoc.Contracts/
COPY src/StructaDoc.Domain/StructaDoc.Domain.csproj src/StructaDoc.Domain/
COPY src/StructaDoc.Host/StructaDoc.Host.csproj src/StructaDoc.Host/
COPY src/StructaDoc.Migrations.MariaDb/StructaDoc.Migrations.MariaDb.csproj src/StructaDoc.Migrations.MariaDb/
COPY src/StructaDoc.Migrations.MySql/StructaDoc.Migrations.MySql.csproj src/StructaDoc.Migrations.MySql/
COPY src/StructaDoc.Migrations.PostgreSql/StructaDoc.Migrations.PostgreSql.csproj src/StructaDoc.Migrations.PostgreSql/
COPY src/StructaDoc.Migrations.Sqlite/StructaDoc.Migrations.Sqlite.csproj src/StructaDoc.Migrations.Sqlite/
RUN test -n "${NUGET_SOURCE}" \
    && dotnet restore src/StructaDoc.Host/StructaDoc.Host.csproj \
        --source "${NUGET_SOURCE}"

COPY src/ src/
COPY --from=web-build /web-dist/ src/StructaDoc.Host/wwwroot/

# What the running service answers when asked which build it is. Declared here rather than beside the
# other arguments so that changing them does not invalidate the restore layer above: both change on
# every commit, and the NuGet restore does not.
#
# Both are optional. An unset VERSION leaves the placeholder Directory.Build.props declares, which is
# what a build from a working copy should report; the release tag supplies the real one. SOURCE_REVISION
# is appended by the SDK, so a deployment names the exact commit even when no tag named the version.
ARG VERSION
ARG SOURCE_REVISION
RUN dotnet publish src/StructaDoc.Host/StructaDoc.Host.csproj \
    --configuration "${BUILD_CONFIGURATION}" \
    --no-restore \
    --output /app/publish \
    /p:UseAppHost=false \
    ${VERSION:+/p:Version="${VERSION}"} \
    ${SOURCE_REVISION:+/p:SourceRevisionId="${SOURCE_REVISION}"}

FROM ${DOTNET_REGISTRY}/aspnet:${DOTNET_RUNTIME_VERSION}-noble AS runtime

ARG APT_MIRROR
ARG APT_PORTS_MIRROR

USER root
RUN if [ -n "${APT_MIRROR}" ]; then \
        mirror="${APT_MIRROR%/}/"; \
        sed --in-place --regexp-extended \
            "s#https?://archive.ubuntu.com/ubuntu/?#${mirror}#g; s#https?://security.ubuntu.com/ubuntu/?#${mirror}#g" \
            /etc/apt/sources.list.d/ubuntu.sources; \
    fi \
    && if [ -n "${APT_PORTS_MIRROR}" ]; then \
        ports_mirror="${APT_PORTS_MIRROR%/}/"; \
        sed --in-place --regexp-extended \
            "s#https?://ports.ubuntu.com/ubuntu-ports/?#${ports_mirror}#g" \
            /etc/apt/sources.list.d/ubuntu.sources; \
    fi \
    && grep '^URIs:' /etc/apt/sources.list.d/ubuntu.sources \
    && apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install --yes --no-install-recommends \
        ca-certificates \
        curl \
        fontconfig \
        fonts-crosextra-caladea \
        fonts-crosextra-carlito \
        fonts-liberation2 \
        fonts-noto-cjk \
        fonts-noto-core \
        libheif1 libheif-plugin-libde265 libheif-plugin-aomdec \
        libjpeg-turbo-progs \
        poppler-utils \
        libreoffice-calc-nogui \
        libreoffice-core-nogui \
        libreoffice-impress-nogui \
        libreoffice-math-nogui \
        libreoffice-writer-nogui \
    && rm -rf /var/lib/apt/lists/* \
    && fc-cache --force \
    && libreoffice --headless --version \
    && ! command -v python3 \
    && ! command -v node \
    && ! command -v npm \
    && test -z "$(dotnet --list-sdks)"

WORKDIR /app
COPY --from=build /app/publish/ ./

# The image's own defaults for where /data is. Copied as a configuration file rather than set as
# environment variables on purpose: an environment variable pins a setting, and the web interface
# then reports it as unchangeable. Storage and the business database are meant to be moved from the
# browser, so they ship as defaults a stored setting can be layered over. Passing Storage__* or
# Database__* to `docker run` still pins them, which is what an operator managing configuration from
# outside the container wants.
COPY src/StructaDoc.Host/appsettings.Container.json ./

RUN install -d -o "${APP_UID}" -g "${APP_UID}" \
        /data \
        /data/keys \
        /data/storage \
        /data/temp \
        /data/temp/exports \
        /data/temp/libreoffice \
        /data/temp/provider-normalization \
        /data/temp/provider-results

# Only what a browser must never move belongs here: the control-plane database, the key ring that
# decrypts every stored secret, and whether the service may change a schema. Storage and the business
# database are deliberately absent; see the configuration file copied above.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0 \
    HOME=/tmp \
    XDG_CACHE_HOME=/tmp/.cache \
    ControlPlane__DatabasePath=/data/control.db \
    Database__ApplyMigrationsOnStartup=true \
    Authentication__DataProtectionKeysPath=/data/keys \
    LibreOffice__ExecutablePath=/usr/bin/libreoffice \
    LibreOffice__TemporaryPath=/data/temp/libreoffice \
    ParseExports__TemporaryPath=/data/temp/exports \
    ProviderResults__TemporaryPath=/data/temp/provider-results \
    ProviderResultNormalization__TemporaryPath=/data/temp/provider-normalization

VOLUME ["/data"]
EXPOSE 8080
STOPSIGNAL SIGTERM

HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --fail --silent --show-error http://127.0.0.1:8080/health/ready || exit 1

USER ${APP_UID}
ENTRYPOINT ["dotnet", "StructaDoc.Host.dll"]
