# syntax=docker/dockerfile:1

# ---------- Build ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Central package management + shared build props (required by restore)
COPY Directory.Build.props Directory.Packages.props ./

# Copy project files first for restore layer caching
COPY src/MicroFarmManager.Api/MicroFarmManager.Api.csproj src/MicroFarmManager.Api/
COPY src/MicroFarmManager.Application/MicroFarmManager.Application.csproj src/MicroFarmManager.Application/
COPY src/MicroFarmManager.Domain/MicroFarmManager.Domain.csproj src/MicroFarmManager.Domain/
COPY src/MicroFarmManager.Infrastructure/MicroFarmManager.Infrastructure.csproj src/MicroFarmManager.Infrastructure/

# ReadyToRun compiles the code here instead of on first use, so pages open faster after a restart.
RUN dotnet restore src/MicroFarmManager.Api/MicroFarmManager.Api.csproj -r linux-x64 -p:PublishReadyToRun=true

# Copy the rest of the source and publish
COPY src/ ./src/
RUN dotnet publish src/MicroFarmManager.Api/MicroFarmManager.Api.csproj -c Release -r linux-x64 --self-contained false \
    -p:PublishReadyToRun=true -o /app/publish --no-restore

# ---------- Runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID

# ECS/Fargate and the tunnel use port 8080. $PORT overrides that if present. exec makes
# dotnet PID 1 so SIGTERM on redeploy reaches it and in-flight requests drain.
CMD ["sh", "-c", "exec env ASPNETCORE_URLS=http://+:${PORT:-8080} dotnet MicroFarmManager.Api.dll"]
