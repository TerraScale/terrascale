FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY . .
RUN find src sdk -type d \( -name bin -o -name obj -o -name node_modules \) -prune -exec rm -rf {} +
RUN case "${TARGETARCH:-amd64}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH '${TARGETARCH}'" >&2; exit 1 ;; \
    esac \
    && dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r "$rid" --self-contained false -p:PublishSingleFile=false -o /out \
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
