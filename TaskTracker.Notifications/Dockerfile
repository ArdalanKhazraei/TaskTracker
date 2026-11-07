# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

COPY TaskTracker.Notifications/*.csproj ./TaskTracker.Notifications/
COPY *.csproj ./

WORKDIR /src/TaskTracker.Notifications

RUN dotnet restore

WORKDIR /src
COPY . .

WORKDIR /src/TaskTracker.Notifications

RUN dotnet publish \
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

ENTRYPOINT ["dotnet", "TaskTracker.Notifications.dll"]