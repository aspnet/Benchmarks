# Minimal Todo API (C# / ASP.NET Core Minimal APIs)

A read-only HTTP API that serves a fixed, in-memory list of five Todos.

| Request | Result |
|---|---|
| `GET /todos` | `200`, all five Todos as compact JSON, ordered by `id` |
| `GET /todos/{id}` | `200` with the Todo for IDs `1`–`5`; otherwise `404` with an empty body (including malformed IDs such as `abc`, `0`, `01`, `-1`) |
| `GET /healthz` | `200`, `text/plain` body `ready` |
| `POST`/`PUT`/`PATCH`/`DELETE` on `/todos` or `/todos/1`–`/todos/5` | `405` with an empty body and `Allow: GET` |
| Anything else | `404` with an empty body |

The Todos are an `ImmutableArray<Todo>` of C# records created once at startup and serialized by
`System.Text.Json` (via `TypedResults.Ok`) on every request. There is no compression, output/response caching,
HTTPS redirection or per-request access logging.

## Layout

- `src/MinimalTodo` – the application (`Program.cs`, `Todo.cs`).
- `Dockerfile` – multi-stage Linux container build.

## Prerequisites

- .NET SDK 11.0.100 or later 11.0 feature band (`global.json`, rolls forward); ASP.NET Core runtime 11.0
  (the .NET 11 nightly channel). Package versions are central in `Directory.Packages.props` and locked by
  `packages.lock.json`.
- Docker (optional) for the container image.

## Build and run

```sh
dotnet build -c Release src/MinimalTodo
dotnet run -c Release --project src/MinimalTodo          # listens on 0.0.0.0:8080
PORT=5000 dotnet run -c Release --project src/MinimalTodo  # custom port
```

Or publish and run the release output: `dotnet publish src/MinimalTodo -c Release -o out && dotnet out/MinimalTodo.dll`.

The service prints the line `Application started.` once it is listening.

## Configuration

| Variable | Default | Notes |
|---|---|---|
| `PORT` | `8080` | Decimal integer `1`–`65535`. Invalid values print an error and exit with code `1`. Bind failures (e.g. port in use) are logged and exit with code `1`. |

The service always binds `0.0.0.0`. Non-default settings: `Microsoft.AspNetCore` logging is raised to `Warning`
(disables per-request logs while keeping errors); host shutdown timeout is 5 seconds (default 30) so termination
completes within the 10-second target.

## Container

```sh
docker build -t minimal-todo .
docker run --rm -p 8080:8080 minimal-todo
curl http://localhost:8080/todos
```

The image runs the published app as the non-root `app` user with an exec-form `ENTRYPOINT`, so `docker stop`
delivers SIGTERM directly to the .NET process. Both stages use the .NET 11 nightly images
(`mcr.microsoft.com/dotnet/nightly/{sdk,aspnet}:11.0`) pinned to the multi-arch digests that were measured.

## Shutdown

Ctrl+C or SIGTERM stops accepting new connections, lets in-flight requests finish (up to 5 seconds), logs
`Application stopped.` and exits with code `0`.

## Limitations

- HTTP/1.1 over plain HTTP only; no TLS. Intended for local use, not public exposure.
- `HEAD`/`OPTIONS` and trailing-slash variants are not specially handled.
- `nuget.config` points at nuget.org. Where nuget.org is unreachable, restore with `--source <mirror>`
  (the lock files pin content hashes either way).

## Tests and validation

Generated candidate source, admission review, and full test/validation
history for this cohort are owned by the separate
`dotnet-performance-tools` repository.

### Benchmarks-only edits

This copy follows the Benchmarks no-tests convention and differs from the
measured candidate only in:

- `tests/` is not included, and `MinimalTodo.slnx` drops its tests project.
- This README omits the test sections.
- `nuget.config` keeps the repository's `<disabledPackageSources><clear /></disabledPackageSources>`
  section (restore configuration only; the app's packages and lock files are unchanged).
