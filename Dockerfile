FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /source

COPY Directory.Build.props global.json TetonNotifications.sln ./
COPY src/TetonNotifications.Domain/TetonNotifications.Domain.csproj src/TetonNotifications.Domain/
COPY src/TetonNotifications.Application/TetonNotifications.Application.csproj src/TetonNotifications.Application/
COPY src/TetonNotifications.Infrastructure/TetonNotifications.Infrastructure.csproj src/TetonNotifications.Infrastructure/
COPY src/TetonNotifications.Api/TetonNotifications.Api.csproj src/TetonNotifications.Api/
RUN dotnet restore src/TetonNotifications.Api/TetonNotifications.Api.csproj

COPY src/ src/
RUN dotnet publish src/TetonNotifications.Api/TetonNotifications.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /app \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_URLS=http://0.0.0.0:9090 \
    DOTNET_EnableDiagnostics=0
EXPOSE 9090
USER app
ENTRYPOINT ["dotnet", "TetonNotifications.Api.dll"]
