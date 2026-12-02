FROM docker.io/library/golang:1.27.4-bookworm@sha256:ce59b41415e2524ae99926fe1f37ce48ba8c194dcbd2a56a65436cdcefa2bd34 AS build
WORKDIR /source
COPY . ./
ENV GOTOOLCHAIN=local
RUN mkdir -p /result && go build -mod=readonly -o /result/medium .

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21
WORKDIR /app
COPY --from=build /result/ ./
STOPSIGNAL SIGTERM
ENTRYPOINT ["/app/medium"]
