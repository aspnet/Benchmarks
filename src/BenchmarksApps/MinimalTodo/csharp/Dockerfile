# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/nightly/sdk:11.0@sha256:03f97aefdf15b9cdf16d4d33cbc5333ff2571573ee3d8a02523f5995fa92f23f AS build
WORKDIR /source
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/MinimalTodo/MinimalTodo.csproj src/MinimalTodo/packages.lock.json src/MinimalTodo/
RUN dotnet restore src/MinimalTodo/MinimalTodo.csproj --locked-mode
COPY src/ src/
RUN dotnet publish src/MinimalTodo/MinimalTodo.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/nightly/aspnet:11.0@sha256:9726b6861f7b230d68af4241a339dc6e3bc29b3ff548a53412277d58633be7ed AS final
WORKDIR /app
# The application binds 0.0.0.0:$PORT itself; clear the image's default Kestrel port setting.
ENV PORT=8080 \
    ASPNETCORE_HTTP_PORTS=
EXPOSE 8080
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "MinimalTodo.dll"]
