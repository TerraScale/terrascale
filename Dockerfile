FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json NuGet.config TerraScale.slnx BannedSymbols.txt .editorconfig ./
COPY src/TerraScale.Server/TerraScale.Server.csproj src/TerraScale.Server/packages.lock.json src/TerraScale.Server/
COPY src/TerraScale.Endpoints/TerraScale.Endpoints.csproj src/TerraScale.Endpoints/packages.lock.json src/TerraScale.Endpoints/
COPY src/TerraScale.Endpoints.Generators/TerraScale.Endpoints.Generators.csproj src/TerraScale.Endpoints.Generators/packages.lock.json src/TerraScale.Endpoints.Generators/
COPY src/TerraScale.Engine/TerraScale.Engine.csproj src/TerraScale.Engine/packages.lock.json src/TerraScale.Engine/
COPY src/TerraScale.Dashboard/TerraScale.Dashboard.csproj src/TerraScale.Dashboard/packages.lock.json src/TerraScale.Dashboard/
COPY sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj sdk/dotnet/TerraScale.Sdk/packages.lock.json sdk/dotnet/TerraScale.Sdk/
COPY sdk/dotnet/TerraScale.Sdk.Generators/TerraScale.Sdk.Generators.csproj sdk/dotnet/TerraScale.Sdk.Generators/packages.lock.json sdk/dotnet/TerraScale.Sdk.Generators/
RUN case "${TARGETARCH:-amd64}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH '${TARGETARCH}'" >&2; exit 1 ;; \
    esac \
    && echo "$rid" > /tmp/rid \
    && dotnet restore src/TerraScale.Server/TerraScale.Server.csproj -r "$rid"
COPY src/ src/
COPY sdk/dotnet/ sdk/dotnet/
RUN rid="$(cat /tmp/rid)" \
    && dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r "$rid" --self-contained false --no-restore -p:PublishSingleFile=false -o /out \
    && chmod -R u=rwX,go=rX /out \
    && test -x /out/terrascale \
    && test -f /out/terrascale.dll \
    && test -f /out/libe_sqlite3.so \
    && test -f /out/libsodium.so \
    && test -d /out/wwwroot \
    && mkdir -p /data

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /out/ /app/
COPY --from=build --chown=1654:1654 /data /data
ENV ASPNETCORE_HTTP_PORTS= \
    TS_PORT=8080 \
    TS_DATA_DIR=/data
EXPOSE 8080
USER 1654:1654
ENTRYPOINT ["/app/terrascale"]
