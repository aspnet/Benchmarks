FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /source
COPY . ./
# Fail unless the context holds exactly the source-bound bytes listed in SOURCES.sha256.
RUN sha256sum --strict --quiet -c SOURCES.sha256 \
 && find . -type f ! -path ./SOURCES.sha256 | sed 's|^\./||' | LC_ALL=C sort > /tmp/actual \
 && cut -c67- SOURCES.sha256 | LC_ALL=C sort > /tmp/expected \
 && diff /tmp/expected /tmp/actual
RUN dotnet publish MediumPipeline.csproj -c Release -o /result --self-contained false -p:RestoreLockedMode=true -p:NuGetAudit=false -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21
WORKDIR /app
COPY --from=build /result/ ./
STOPSIGNAL SIGTERM
ENTRYPOINT ["dotnet", "/app/MediumPipeline.dll"]
