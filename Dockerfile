# Overseer Docker image.
#
# This image is the supported way to run Overseer. Everything runs in this one
# container: the server serves the client and the API directly on port 9000, and
# spawns one child process per installed plugin inside the same container. There
# is no systemd and no nginx here - the reverse-proxy and service-manager
# complexity that the direct-install script needed is deliberately gone.

ARG VERSION=2.0.0-dev

# Build stage for Angular client
FROM node:24-alpine AS client-build
ARG VERSION=2.0.0-dev
WORKDIR /src/client
COPY src/Overseer.Client/package*.json ./
RUN npm ci --legacy-peer-deps
COPY src/Overseer.Client/ ./
RUN npm version ${VERSION} --no-git-tag-version
RUN npm run build

# Build stage for the .NET server and the plugin host.
#
# Both are published into the same folder so the host executable sits next to the
# server assembly, which is where PluginProcessSupervisor looks for it.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS server-build
ARG VERSION=2.0.0-dev
WORKDIR /src

# Restore first so layer caching survives source-only changes.
COPY src/Overseer.PluginHost.Protocol/*.csproj ./Overseer.PluginHost.Protocol/
COPY src/Overseer.PluginHost/*.csproj ./Overseer.PluginHost/
COPY src/Overseer.Server/*.csproj ./Overseer.Server/
RUN dotnet restore Overseer.Server/Overseer.Server.csproj \
  && dotnet restore Overseer.PluginHost/Overseer.PluginHost.csproj

COPY src/ ./
RUN dotnet publish Overseer.Server/Overseer.Server.csproj -c Release -o /app/publish --no-restore /p:Version=${VERSION} \
  && dotnet publish Overseer.PluginHost/Overseer.PluginHost.csproj -c Release -o /app/publish --no-restore /p:Version=${VERSION}

# Runtime image.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# Everything the app persists lives under /data: the LiteDB database (resolved
# relative to the process's home directory) plus the plugin install and data
# directories, which would otherwise sit next to the read-only assemblies.
# The port comes from the app's own settings (default 9000), so it is not pinned here.
ENV HOME=/data \
    OVERSEER_PLUGINS_PATH=/data/Plugins \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_PRINT_TELEMETRY_MESSAGE=false

WORKDIR /app
COPY --from=server-build /app/publish ./
COPY --from=client-build /src/client/dist/overseer.client/browser ./browser

RUN test -f /app/browser/index.html && mkdir -p /data /data/Plugins

VOLUME ["/data"]
EXPOSE 9000

# The app serves the client itself, so a plain TCP probe of the root path is enough
# to know the process is up and accepting requests.
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 \
  CMD ["/bin/sh", "-c", "exec 3<>/dev/tcp/127.0.0.1/9000 && printf 'GET / HTTP/1.0\r\n\r\n' >&3 && head -1 <&3"]

ENTRYPOINT ["dotnet", "/app/Overseer.Server.dll"]
