# Minimal Todo API (Rust + Axum)

A standalone, read-only HTTP API that serves a fixed list of five Todos from immutable in-memory data.
Records are a `static` array of plain Rust structs, serialized with `serde`/`serde_json` (via `axum::Json`) on every request.

| Request | Response |
|---|---|
| `GET /todos` | `200`, all five Todos as compact JSON, ascending `id` |
| `GET /todos/{id}` | `200` for IDs `1`–`5`; otherwise empty `404` (including `0`, `01`, `-1`, `abc`) |
| `GET /healthz` | `200`, `text/plain; charset=utf-8` body `ready` |
| `POST`/`PUT`/`PATCH`/`DELETE` on `/todos` or `/todos/{id}` | empty `405` (data is never mutated) |
| any other path | empty `404` |

No compression, caching, conditional responses, or HTTPS redirection is enabled. HTTP/1.1 with keep-alive is served by hyper; Axum's `http2` feature is disabled.

## Stack and prerequisites

- Rust stable toolchain, edition 2024 (developed with rustc/cargo 1.99.1; minimum `rust-version` 1.85)
- [Axum](https://github.com/tokio-rs/axum) 0.8 on Tokio 1 and hyper 1; `serde` 1 for JSON
- Exact dependency versions are pinned in `Cargo.lock`
- Optional: Docker (Linux containers) for the image build

## Layout

- `src/lib.rs` – Todo record type, fixture data, router, ID and `PORT` parsing
- `src/main.rs` – configuration, bind, readiness log, signal handling, bounded graceful shutdown

## Build and run locally

```sh
cargo build --release --locked
./target/release/minimal-todo            # Windows: .\target\release\minimal-todo.exe
PORT=9000 ./target/release/minimal-todo  # PowerShell: $env:PORT=9000; .\target\release\minimal-todo.exe
curl http://localhost:8080/todos
```

The service prints `Application started.` once it has bound its listener. It is intended for local use only.

## Configuration

| Variable | Default | Notes |
|---|---|---|
| `PORT` | `8080` | Decimal `1`–`65535`; binds `0.0.0.0`. Invalid values or bind failures print an error to stderr and exit with status 1. |

No other settings; Tokio and Axum run with their default runtime configuration. Per-request access logging is not enabled; only startup, shutdown, and errors are logged.

## Container

```sh
docker build -t minimal-todo .
docker run --rm -p 8080:8080 minimal-todo
docker stop <container>   # sends SIGTERM
```

Multi-stage build: `rust:1.99-slim-trixie` compiles the release binary; the runtime image is `debian:trixie-slim` running as non-root user `10001`. The binary is the exec-form entrypoint (PID 1), so signals reach it directly.

## Shutdown

On SIGTERM or SIGINT/Ctrl+C the server stops accepting connections, lets in-flight requests finish, logs `Application stopped.`, and exits 0. If draining takes longer than 10 seconds it logs a timeout error and exits 1.

## Limitations

- `HEAD`/`OPTIONS` and trailing-slash behavior are left to Axum defaults (not part of the contract).
- Non-GET methods on unknown IDs such as `/todos/9` also return `405`, because the route pattern matches.
- No TLS or HTTP/2.

## Tests and validation

Generated candidate source, admission review, and full test/validation
history for this cohort are owned by the separate
`dotnet-performance-tools` repository.
