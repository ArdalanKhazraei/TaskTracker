
# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

# Copy project file first to preserve Docker layer caching.
COPY TaskTracker.AlertReceiver/TaskTracker.AlertReceiver.csproj ./TaskTracker.AlertReceiver/

RUN dotnet restore TaskTracker.AlertReceiver/TaskTracker.AlertReceiver.csproj

# Copy application source.
COPY TaskTracker.AlertReceiver/ ./TaskTracker.AlertReceiver/

RUN dotnet publish TaskTracker.AlertReceiver/TaskTracker.AlertReceiver.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

WORKDIR /app

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080

EXPOSE 8080

USER $APP_UID

ENTRYPOINT ["dotnet", "TaskTracker.AlertReceiver.dll"]
