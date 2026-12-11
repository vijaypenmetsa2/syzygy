# Built by .github/workflows/server-image.yml and pushed to ghcr.io. Local build from the repo root:
#   docker build -f deploy/Dockerfile -t ghcr.io/vijaypenmetsa2/syzygy:latest .
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY src/Syzygy.Core/ src/Syzygy.Core/
COPY src/Syzygy.Server/ src/Syzygy.Server/
RUN dotnet publish src/Syzygy.Server -c Release -a $TARGETARCH --self-contained false -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV SYZYGY_DATA=/data
# The aspnet image ships a non-root "app" user; it must own the data folder.
RUN mkdir -p /data && chown app:app /data
VOLUME /data
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "Syzygy.Server.dll"]
