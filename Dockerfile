# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy the specific project file to avoid VS Code directory matching warnings
COPY TaskTracker.csproj ./
RUN dotnet restore

# Copy the rest of the source code
COPY . .

RUN dotnet publish \
    -c Release \
    -o /app/publish \
    --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# ---- FIX: Install the GSSAPI library required by Npgsql (PostgreSQL) ----
USER root
RUN apt-get update && \
    apt-get install -y --no-install-recommends libgssapi-krb5-2 && \
    rm -rf /var/lib/apt/lists/*
# -----------------------------------------------------------------------

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

# Revert to the secure non-root user built into the .NET image
USER $APP_UID

ENTRYPOINT ["dotnet", "TaskTracker.dll"]
