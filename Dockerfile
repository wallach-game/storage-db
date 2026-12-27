# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/StorageDb/StorageDb.csproj src/StorageDb/
RUN dotnet restore src/StorageDb -r linux-x64
COPY src/ src/
# The Release settings in the csproj target the single Windows exe; override them for Linux.
RUN dotnet publish src/StorageDb -c Release -r linux-x64 --self-contained false \
    -p:PublishSingleFile=false -p:EnableCompressionInSingleFile=false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# fonts-liberation provides an Arial-compatible font for the stickers; curl is for the health check
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl fontconfig fonts-liberation libfontconfig1 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /out .
RUN mkdir /data && chown "$APP_UID" /data
# Ports are set by the app itself (HttpPort / HttpsPort), not by ASPNETCORE_HTTP_PORTS
ENV DataDir=/data \
    ASPNETCORE_HTTP_PORTS=
VOLUME /data
EXPOSE 8180 8443
USER $APP_UID
HEALTHCHECK --interval=10s --timeout=3s --start-period=5s \
    CMD curl -fsS "http://localhost:${HttpPort:-8180}/api/settings" || exit 1
ENTRYPOINT ["dotnet", "storage-db.dll"]
