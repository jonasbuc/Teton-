FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /source

COPY Directory.Build.props global.json TetonNotifications.sln ./
COPY src/TetonNotifications.Domain/TetonNotifications.Domain.csproj src/TetonNotifications.Domain/
COPY src/TetonNotifications.Application/TetonNotifications.Application.csproj src/TetonNotifications.Application/
COPY src/TetonNotifications.Infrastructure/TetonNotifications.Infrastructure.csproj src/TetonNotifications.Infrastructure/
COPY src/TetonNotifications.Api/TetonNotifications.Api.csproj src/TetonNotifications.Api/
COPY src/TetonNotifications.CallbackIngress/TetonNotifications.CallbackIngress.csproj src/TetonNotifications.CallbackIngress/
RUN dotnet restore src/TetonNotifications.Api/TetonNotifications.Api.csproj
RUN dotnet restore src/TetonNotifications.CallbackIngress/TetonNotifications.CallbackIngress.csproj

COPY src/ src/
FROM build AS api-publish
RUN dotnet publish src/TetonNotifications.Api/TetonNotifications.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /app \
    /p:UseAppHost=false

FROM build AS callback-publish
RUN dotnet publish src/TetonNotifications.CallbackIngress/TetonNotifications.CallbackIngress.csproj \
    --configuration Release \
    --no-restore \
    --output /callback-app \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime-base
WORKDIR /app
ENV DOTNET_EnableDiagnostics=0
USER app

FROM runtime-base AS callback-ingress
COPY --from=callback-publish /callback-app ./
ENV ASPNETCORE_URLS=http://0.0.0.0:9091
EXPOSE 9091
ENTRYPOINT ["dotnet", "TetonNotifications.CallbackIngress.dll"]

FROM runtime-base AS notification-api
COPY --from=api-publish /app ./
ENV ASPNETCORE_URLS=http://0.0.0.0:9090
EXPOSE 9090
ENTRYPOINT ["dotnet", "TetonNotifications.Api.dll"]
