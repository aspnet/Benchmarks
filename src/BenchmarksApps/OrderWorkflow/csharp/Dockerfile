# Build: docker build app    (architecture-neutral: framework-dependent, portable IL output)

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /source
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

COPY global.json Directory.Build.props ./
COPY src/OrderWorkflow/OrderWorkflow.csproj src/OrderWorkflow/packages.lock.json src/OrderWorkflow/
RUN dotnet restore src/OrderWorkflow/OrderWorkflow.csproj --locked-mode

COPY src/ src/
RUN dotnet publish src/OrderWorkflow/OrderWorkflow.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5 AS runtime
WORKDIR /app
# The base image sets ASPNETCORE_HTTP_PORTS=8080; the service binds PORT itself, so clear it.
ENV ASPNETCORE_HTTP_PORTS=
COPY --from=build /app/publish ./
USER $APP_UID
EXPOSE 8080
STOPSIGNAL SIGTERM
ENTRYPOINT ["dotnet", "OrderWorkflow.dll"]
