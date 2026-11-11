
# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

# Copy project files first to preserve Docker layer caching.
COPY TaskTracker.Notifications/TaskTracker.Notifications.csproj ./TaskTracker.Notifications/
COPY TaskTracker.Contracts/TaskTracker.Contracts.csproj ./TaskTracker.Contracts/

RUN dotnet restore TaskTracker.Notifications/TaskTracker.Notifications.csproj

# Copy application source.
COPY . .

RUN dotnet publish TaskTracker.Notifications/TaskTracker.Notifications.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

WORKDIR /app

# Npgsql requires GSSAPI support.
USER root
RUN apt-get update && \
    apt-get install -y --no-install-recommends libgssapi-krb5-2 && \
    rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080

EXPOSE 8080

USER $APP_UID

ENTRYPOINT ["dotnet", "TaskTracker.Notifications.dll"]
