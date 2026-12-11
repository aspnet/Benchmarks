# Minimal Todo API (Go)

A read-only HTTP API that serves a fixed list of five todos from immutable
in-memory data. It is built with Go and the standard library `net/http`
(`http.ServeMux` with Go 1.22+ path patterns). No third-party dependencies are
used, so there is no `go.sum`; `go.mod` pins the language/toolchain version.

## Endpoints

| Request | Response |
|---|---|
| `GET /todos` | `200`, compact JSON array of all todos in `id` order |
| `GET /todos/{id}` | `200` with the todo for ids `1`–`5`; otherwise `404`, empty body (malformed ids such as `abc`, `0`, `01`, `-1` also `404`) |
| `GET /healthz` | `200`, `text/plain` body `ready` |
| `POST`/`PUT`/`PATCH`/`DELETE` on `/todos` or a known `/todos/{id}` | `405`, empty body |
| Any other path | `404`, empty body |

Todos are serialized with `encoding/json` on every request (no cached bytes).
Responses are never compressed, cached or redirected.

## Prerequisites

- Go 1.27.1 (tested with the `golang:1.27.1` Docker image), or
- Docker (tested with Docker Desktop 29.10, linux/amd64).

## Build (release)

```sh
CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o minimaltodo .
```

## Run locally

```sh
PORT=8080 ./minimaltodo
curl http://localhost:8080/todos
```

Configuration:

- `PORT` – decimal port `1`–`65535`, default `8080`. The server binds `0.0.0.0`.
  An invalid value or a bind failure logs an error and exits with status 1.

The line `Application started.` is printed to stdout once the listener is bound.
Lifecycle messages and unexpected errors go to stderr; per-request access
logging is not enabled. The service is intended for local use only.

## Container

```sh
docker build -t minimaltodo .
docker run --rm -p 8080:8080 minimaltodo
```

Multi-stage build: compiled in `golang:1.27.1`, run in `alpine` as non-root user
`10001`. The binary is the entrypoint (exec form), so signals reach it directly.

## Shutdown

On `SIGINT` or `SIGTERM` the server stops accepting connections and waits up to
8 seconds for in-flight requests (`http.Server.Shutdown`). If that times out,
remaining connections are forcibly closed, the timeout is logged and the process
exits with status 1. `docker stop` (10 s grace period) therefore exits cleanly.

## Limitations

- HTTP/1.1 only, no TLS. `HEAD` is answered like `GET`; `OPTIONS` and
  trailing-slash aliases are not specifically handled (they return `405`/`404`).
- The runtime base image uses the `alpine:latest` tag; pin a digest for fully
  reproducible images.

## Tests and validation

Generated candidate source, admission review, and full test/validation
history for this cohort are owned by the separate
`dotnet-performance-tools` repository.
