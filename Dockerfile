ARG PUBLISH_STAGE=build
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build
ARG TARGETARCH
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json NuGet.config TerraScale.slnx BannedSymbols.txt .editorconfig ./
COPY src/TerraScale.Server/TerraScale.Server.csproj src/TerraScale.Server/
COPY src/TerraScale.Endpoints/TerraScale.Endpoints.csproj src/TerraScale.Endpoints/
COPY src/TerraScale.Endpoints.Generators/TerraScale.Endpoints.Generators.csproj src/TerraScale.Endpoints.Generators/
COPY src/TerraScale.Hosting/TerraScale.Hosting.csproj src/TerraScale.Hosting/
COPY src/TerraScale.Engine/TerraScale.Engine.csproj src/TerraScale.Engine/
COPY src/TerraScale.Storage/TerraScale.Storage.csproj src/TerraScale.Storage/
COPY src/TerraScale.Ui/TerraScale.Ui.csproj src/TerraScale.Ui/
COPY src/TerraScale.Dashboard/TerraScale.Dashboard.csproj src/TerraScale.Dashboard/
COPY src/TerraScale.Docs/TerraScale.Docs.csproj src/TerraScale.Docs/
COPY src/TerraScale.Landing/TerraScale.Landing.csproj src/TerraScale.Landing/
COPY src/TerraScale.Functions/TerraScale.Functions.csproj src/TerraScale.Functions/
COPY src/TerraScale.Functions.Runner/TerraScale.Functions.Runner.csproj src/TerraScale.Functions.Runner/
COPY src/TerraScale.Functions.JavaScript/TerraScale.Functions.JavaScript.csproj src/TerraScale.Functions.JavaScript/
COPY src/TerraScale.Sandbox/TerraScale.Sandbox.csproj src/TerraScale.Sandbox/
COPY sdk/dotnet/TerraScale/TerraScale.csproj sdk/dotnet/TerraScale/
COPY sdk/dotnet/TerraScale.Generators/TerraScale.Generators.csproj sdk/dotnet/TerraScale.Generators/
RUN case "${TARGETARCH:-amd64}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH '${TARGETARCH}'" >&2; exit 1 ;; \
    esac \
    && echo "$rid" > /tmp/rid \
    && dotnet restore src/TerraScale.Server/TerraScale.Server.csproj -r "$rid" -p:SelfContained=true -p:PublishReadyToRunComposite=true \
    && dotnet restore src/TerraScale.Functions.Runner/TerraScale.Functions.Runner.csproj -r "$rid"
COPY scripts/prepare-image.sh /prepare-image.sh
COPY scripts/install.sh scripts/install.ps1 scripts/
COPY src/ src/
COPY sdk/dotnet/ sdk/dotnet/
COPY sdk/functions/ts/src/ sdk/functions/ts/src/
RUN test -s /usr/share/zoneinfo/America/Sao_Paulo || (apt-get update && apt-get install -y --no-install-recommends tzdata && rm -rf /var/lib/apt/lists/*)
RUN rid="$(cat /tmp/rid)" \
    && dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r "$rid" --self-contained true --no-restore -p:PublishReadyToRunComposite=true -p:PublishSingleFile=false -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -o /out \
    && dotnet publish src/TerraScale.Functions.Runner/TerraScale.Functions.Runner.csproj -c Release -r "$rid" --self-contained false --no-restore -p:PublishSingleFile=false -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -o /out/fn \
    && bash /prepare-image.sh /

FROM scratch AS native
COPY out/ /out/
COPY data/ /data/
COPY deps/ /deps/

FROM ${PUBLISH_STAGE} AS published

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled@sha256:d65614f569196c51b093c6ca79cd15c05ca048ab3b7308add972d04b225500c8 AS local
WORKDIR /app
COPY --from=published /deps/ /app/
COPY --from=published /out/ /app/
ENV TZDIR=/app/zoneinfo \
    ASPNETCORE_HTTP_PORTS= \
    DOTNET_gcServer=0 \
    DOTNET_TieredPGO=0
EXPOSE 8080
USER 1654:1654
ENTRYPOINT ["/app/TerraScale.Server", "local"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled@sha256:d65614f569196c51b093c6ca79cd15c05ca048ab3b7308add972d04b225500c8
WORKDIR /app
COPY --from=published /deps/ /app/
COPY --from=published /out/ /app/
COPY --from=published --chown=1654:1654 /data /data
ARG TS_RELEASE
ARG TS_BUILD_TIME=0
ENV TS_RELEASE=${TS_RELEASE} \
    TS_BUILD_TIME=${TS_BUILD_TIME} \
    TZDIR=/app/zoneinfo \
    ASPNETCORE_HTTP_PORTS= \
    TS_PORT=8080 \
    TS_DATA_DIR=/data
EXPOSE 8080
USER 1654:1654
ENTRYPOINT ["/app/TerraScale.Server"]
