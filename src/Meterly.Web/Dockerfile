# Build context is the REPOSITORY ROOT (see docker-compose.yml), not this directory,
# because Directory.Build.props, Directory.Packages.props and the other projects all live
# above it. Central package management means a project cannot restore without them.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy only the project files and restore first. WHY this dance instead of copying
# everything at once: Docker caches layers, and restore is the slow step. Copying just the
# manifests means editing a .cs file reuses the cached restore, while editing a .csproj
# correctly invalidates it.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Meterly.Core/Meterly.Core.csproj src/Meterly.Core/
COPY src/Meterly.Billing/Meterly.Billing.csproj src/Meterly.Billing/
COPY src/Meterly.Infrastructure/Meterly.Infrastructure.csproj src/Meterly.Infrastructure/
COPY src/Meterly.Web/Meterly.Web.csproj src/Meterly.Web/
RUN dotnet restore src/Meterly.Web/Meterly.Web.csproj

COPY src/ src/
RUN dotnet publish src/Meterly.Web/Meterly.Web.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# Run as a non-root user. The aspnet image ships an `app` user (uid 1654) for this.
# WHY it matters here specifically: this process holds a Stripe secret key in memory and
# in its environment. Root in a container is one escape away from root on the host.
USER $APP_UID

COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Meterly.Web.dll"]
