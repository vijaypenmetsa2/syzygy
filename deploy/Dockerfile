# Build from the repo root:  docker compose -f deploy/docker-compose.yml up -d --build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Syzygy.Core/ src/Syzygy.Core/
COPY src/Syzygy.Server/ src/Syzygy.Server/
RUN dotnet publish src/Syzygy.Server -c Release -o /app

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
