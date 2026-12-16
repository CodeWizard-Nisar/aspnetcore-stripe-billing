# Build context is the REPOSITORY ROOT. See src/Meterly.Web/Dockerfile for why.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Meterly.Core/Meterly.Core.csproj src/Meterly.Core/
COPY src/Meterly.Billing/Meterly.Billing.csproj src/Meterly.Billing/
COPY src/Meterly.Infrastructure/Meterly.Infrastructure.csproj src/Meterly.Infrastructure/
COPY src/Meterly.Jobs/Meterly.Jobs.csproj src/Meterly.Jobs/
RUN dotnet restore src/Meterly.Jobs/Meterly.Jobs.csproj

COPY src/ src/
RUN dotnet publish src/Meterly.Jobs/Meterly.Jobs.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# The runtime image, not aspnet: the worker serves no HTTP.
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
USER $APP_UID
COPY --from=build /app/publish .

# No ENTRYPOINT shell form and no `sh -c` wrapper, so the process is PID 1 and receives
# SIGTERM directly. WHY that matters for this service: the worker's graceful shutdown
# relies on the host's stopping token firing, and a shell wrapper swallows the signal —
# the container is then SIGKILLed after the grace period, potentially mid-transaction
# while applying a webhook.
ENTRYPOINT ["dotnet", "Meterly.Jobs.dll"]
