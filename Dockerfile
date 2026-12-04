FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r linux-arm64 --self-contained true -p:PublishSingleFile=true -o /out

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /out/terrascale /app/terrascale
ENV TS_PORT=8080
ENV TS_DATA_DIR=/data
EXPOSE 8080
ENTRYPOINT ["/app/terrascale"]
