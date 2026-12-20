# Stage 1: Build Angular 22 frontend
FROM node:22-bookworm-slim AS frontend-build
WORKDIR /src/web
COPY src/FactoryCentral.Web/package.json src/FactoryCentral.Web/package-lock.json* ./
RUN npm ci --no-audit --no-fund || npm install --no-audit --no-fund
COPY src/FactoryCentral.Web/ ./
RUN npm run build

# Stage 2: Build .NET 10 API
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend-build
WORKDIR /src
COPY global.json FactoryCentral.slnx ./
COPY src/FactoryCentral.Domain/ src/FactoryCentral.Domain/
COPY src/FactoryCentral.Application/ src/FactoryCentral.Application/
COPY src/FactoryCentral.Infrastructure/ src/FactoryCentral.Infrastructure/
COPY src/FactoryCentral.Api/ src/FactoryCentral.Api/
COPY --from=frontend-build /src/web/dist/factory-central/browser src/FactoryCentral.Api/wwwroot
RUN dotnet publish src/FactoryCentral.Api/FactoryCentral.Api.csproj -c Release -o /app/publish --no-self-contained

# Deployment Runner uses the Docker CLI and its Compose and Buildx plugins.
FROM docker:29-cli AS docker-cli

# Stage 3: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && \
    apt-get install -y --no-install-recommends git openssh-client sqlite3 curl python3 nodejs && \
    rm -rf /var/lib/apt/lists/*
RUN mkdir -p /data /data/keys /data/worktrees
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker-cli /usr/local/libexec/docker/cli-plugins/ /usr/local/libexec/docker/cli-plugins/
COPY --from=backend-build /app/publish ./

ENV ASPNETCORE_URLS=http://+:8080 \
    Factory__DataDir=/data \
    Factory__DbPath=/data/factory-central.db \
    Factory__KeysDir=/data/keys

EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
  CMD dotnet FactoryCentral.Api.dll healthcheck || exit 1

ENTRYPOINT ["dotnet", "FactoryCentral.Api.dll"]
