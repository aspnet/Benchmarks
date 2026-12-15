FROM golang:1.27.1@sha256:162be5298a40ed317005c8339c6de4d10d3eef336d66dc8e9259b03ab9d3a6d2 AS build
WORKDIR /src
COPY go.mod *.go ./
# Static release binary for the platform this stage runs on (no target is hardcoded).
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /out/orderworkflow .

FROM gcr.io/distroless/static-debian12:nonroot@sha256:afa5c872c891853ca7fcf1f12c3edb23f7eeef36189728842dd51042ff57f7ab
COPY --from=build /out/orderworkflow /orderworkflow
USER nonroot:nonroot
EXPOSE 8080
# Exec form: the service is PID 1 and receives SIGTERM/SIGINT directly.
ENTRYPOINT ["/orderworkflow"]
