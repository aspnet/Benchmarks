# Build: docker build -t lcv1-csharp-a5-img app
# The build is architecture-neutral: no RuntimeIdentifier is set, so the framework-dependent
# OrderWorkflow.dll runs on whatever platform the runtime image is pulled for (amd64 or arm64).

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /source
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
COPY global.json Directory.Build.props ./
COPY src/OrderWorkflow/OrderWorkflow.csproj src/OrderWorkflow/packages.lock.json src/OrderWorkflow/
RUN dotnet restore src/OrderWorkflow/OrderWorkflow.csproj --locked-mode
COPY src/OrderWorkflow/ src/OrderWorkflow/
RUN dotnet publish src/OrderWorkflow/OrderWorkflow.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5
WORKDIR /app
# The service binds to PORT itself; clear the image's default ASP.NET Core URL settings.
ENV ASPNETCORE_HTTP_PORTS= \
    PORT=8080
COPY --from=build /out/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "OrderWorkflow.dll"]
