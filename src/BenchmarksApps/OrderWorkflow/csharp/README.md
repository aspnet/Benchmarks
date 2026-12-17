# Order Workflow Service (large-order-workflow-v1, draft.3)

An in-memory HTTP/JSON service that implements the `large-order-workflow-v1` contract. It provides:

- A deterministic catalog (generated from `CATALOG_SIZE`) with search.
- Carts that are evicted least-recently-used first when the cart limit is reached.
- Pricing: category, quantity and coupon discounts, plus shipping and regional tax.
- All-or-none stock reservation.
- Checkout through an external payment service.
- Order cancellation with restock.
- An incrementally maintained sales report and service counters.

All state is kept in process memory and is lost on restart.

This is the selected candidate `lcv1-csharp-a5` of the `large-order-workflow-v1`
December 2026 campaign. Only production code is mirrored here: its test project,
fixtures and validation evidence live in the internal `dotnet-performance-tools`
repository, as does the specification.

## Framework and dependencies

| Component | Version | Notes |
|---|---|---|
| .NET SDK | 10.0.404 used locally; the SDK image reports 10.0.404 | `global.json` pins `10.0.100` with `rollForward: latestFeature` |
| Target framework | `net10.0` | |
| ASP.NET Core (Kestrel) | 10.0 shared framework; 10.0.15 in the runtime image | HTTP server and hosting |
| System.Text.Json | 10.0, part of the shared framework | The only JSON serializer used, with a source-generated `JsonSerializerContext` |

The service project has **no NuGet package references**; it uses only the `Microsoft.AspNetCore.App` shared framework.

Its NuGet lock file (`packages.lock.json`, enabled through `RestorePackagesWithLockFile` in `Directory.Build.props`) is included. The container build restores with `--locked-mode`.

**Why ASP.NET Core with a single terminal handler.** Kestrel provides HTTP/1.1 keep-alive and graceful shutdown. The contract's request rules require exact behavior that framework routing and model binding do not give:

- 404 versus 405 with empty bodies.
- The check order: route, then method, then 413, then path ID, then body, then existence, then business rule.
- Strict path IDs and strict JSON integers.

So routing is a small hand-written dispatcher, `Api.HandleAsync`, registered with `app.Run`. Responses are serialized per request with System.Text.Json source-generated metadata. Response bodies are never cached.

## Layout

```
app/
  Dockerfile, .dockerignore, global.json, Directory.Build.props, OrderWorkflow.slnx
  src/OrderWorkflow/          service
    Program.cs                startup, readiness line, shutdown, Kestrel/logging setup (AppHost.Build)
    AppConfig.cs              environment variable parsing/validation
    Catalog.cs                hash-based product generation, search indexes
    Pricing.cs                pricing rules (integer cents, round-half-up)
    Inventory.cs              per-product locks, all-or-none reservation
    Carts.cs                  carts and LRU cart store
    Orders.cs                 orders and the lowest-orderId eviction store
    Reporting.cs              stats counters and the sales report
    PaymentClient.cs          payment HTTP client (2 s timeout, no retry)
    Json.cs                   DTOs, JsonSerializerContext, strict JSON input helpers
    Api.cs                    routing and all endpoint handlers
    AppState.cs               shared state singleton
```

## Prerequisites

- .NET SDK 10.0.100 or a later 10.0 feature band.
- Docker, optional, for the container image.

## Build, run

From the `app` directory:

```powershell
dotnet build OrderWorkflow.slnx -c Release
```

Run locally (PowerShell):

```powershell
$env:PAYMENT_URL = "http://127.0.0.1:9090"   # required
$env:PORT = "8080"                           # optional
dotnet run --project src/OrderWorkflow -c Release
```

Or publish and run the release build:

```bash
dotnet publish src/OrderWorkflow -c Release -o out
PAYMENT_URL=http://127.0.0.1:9090 dotnet out/OrderWorkflow.dll
```

## Configuration

| Variable | Default | Valid |
|---|---|---|
| `PORT` | 8080 | 1–65535 |
| `PAYMENT_URL` | required | absolute `http://` URL, no query or fragment. One trailing `/` is removed before appending `/authorize`. |
| `CATALOG_SIZE` | 100000 | 1–999999 |
| `CART_CAPACITY` | 50000 | 1–10000000 |
| `ORDER_CAPACITY` | 100000 | 1–10000000 |

An invalid or missing value logs `fail: Invalid configuration: ...` to stderr and exits with code 1. So does a bind failure, for example an occupied port, which logs `Failed to start ...`.

The service binds to `0.0.0.0:PORT`. It prints the line `Application started.` exactly once on stdout, after the catalog, indexes and listener are ready. `/healthz` returns `503` with an empty body until then. The payment service is not contacted at startup.

Logging uses the console logger, one line per entry. It logs startup, shutdown and unexpected errors. ASP.NET Core's own request and hosting logs are filtered to Warning, so there is no per-request access logging.

## Container

```bash
docker build -t lcv1-csharp-a5-img app
docker run --rm -p 8080:8080 -e PAYMENT_URL=http://host.docker.internal:9090 lcv1-csharp-a5-img
```

- The build is multi-stage. It uses `mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f…2eff` for the build and `mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446d…72c5` for the runtime, both pinned by digest.
- The output is framework-dependent and architecture-neutral; no RID or platform is set anywhere. The same Dockerfile builds for linux/amd64 and linux/arm64.
- The container runs as the image's non-root `app` user (`USER $APP_UID`).
- The exec-form `ENTRYPOINT ["dotnet","OrderWorkflow.dll"]` makes the service PID 1, so `docker stop` delivers SIGTERM to it directly.
- `ASPNETCORE_HTTP_PORTS` is cleared because the service binds to `PORT` itself. `PORT` defaults to 8080.

## Shutdown

On SIGTERM or SIGINT (Ctrl+C), the .NET host stops accepting new connections and lets in-flight requests finish. This includes a checkout waiting on payment, which itself times out after 2 s. Shutdown is bounded by `HostOptions.ShutdownTimeout = 7 s`, so the process targets exiting within 10 s. It logs `Shutdown complete` and exits with code 0.

## Decisions where the specification leaves a choice

- **HTTP methods:**
  - `HEAD` is treated like any other unsupported method and returns `405`.
  - A `405` includes an `Allow` header.
  - Query strings are ignored on every endpoint except `GET /products`.
- **JSON bodies:** a JSON object with duplicate property names is `400 invalid_request`. Numbers must be integers written without a fraction or exponent; `1.0` and `1e2` are rejected. Unknown extra properties are ignored.
- **Search query parsing:**
  - Values are percent-decoded and `+` decodes to a space.
  - An empty pair (`a&&b`), a pair without `=`, a repeated parameter or an unknown parameter is `invalid_query`.
  - A `q` word that is not in the vocabulary is valid and matches nothing (`total` 0).
  - `page` may be as large as 2^53−1; pages past the end return an empty `items` list.
- **Payment responses:**
  - Any HTTP status other than 200, invalid JSON, a missing or mismatched `orderId`, or a non-boolean `approved` counts as a payment failure (`502`).
  - An approval must carry a non-empty string `authorizationId`.
  - A decline may have `authorizationId` `null` or absent.
  - The client ignores system proxies, uses HTTP/1.1, and allows a 2 s total per call with no retry.
- **Order retention:** an order enters the retention store when its outcome is known, which is after the payment call. With a very small `ORDER_CAPACITY`, a lower-id order that finishes late can therefore be evicted as soon as it is stored. The `201` / `402` / `502` response is unaffected.
- **Environment values:**
  - An empty but set variable is invalid.
  - Integers are decimal digits only; leading zeros are accepted (`PORT=08080` means 8080).
  - Surrounding whitespace is not trimmed.
- **Runtime settings:** standard runtime settings are used (default GC mode and thread pool), and no runtime knobs are changed.

## Limitations

- State is in memory only, so a restart loses all carts, orders and report data.
- The ordering of the `Application started.` line relative to the asynchronous `Listening on ...` log line in combined output is not guaranteed. The readiness line itself is written synchronously after the listener is bound.
