# Order Workflow Service (C# / ASP.NET Core, .NET 10)

Implementation of the `large-order-workflow-v1` contract (draft.3, `../specification.md`):
deterministic catalog generation, product search, carts with LRU eviction, all-or-none
stock reservation, checkout with an external payment authorizer, cancellation, a sales
report and service statistics. All state is in memory.

This is the selected candidate `lcv1-csharp-a3` of the `large-order-workflow-v1`
December 2026 campaign. Only production code is mirrored here: its test project,
fixtures and validation evidence live in the internal `dotnet-performance-tools`
repository, as does the specification referenced below as `../specification.md`.

## Stack and dependencies

| Component | Version | Notes |
|---|---|---|
| .NET SDK | 10.0.404 (`global.json`, `rollForward: latestPatch`) | Target framework `net10.0` |
| ASP.NET Core (Kestrel) | 10.0 shared framework (`Microsoft.AspNetCore.App`) | `WebApplication.CreateSlimBuilder`, one hand-written terminal request handler (no MVC, no minimal-API endpoint routing) |
| System.Text.Json | 10.0 (in the shared framework) | Source-generated `JsonSerializerContext` for all output; `JsonDocument` for input validation |

The service project has **no NuGet package references**. Its NuGet lock file
(`packages.lock.json`) is included.

## Layout

```
app/
  Dockerfile, .dockerignore, global.json, Directory.Build.props, OrderWorkflow.slnx
  src/OrderWorkflow/          the service
    Program.cs                entry point, exit codes
    ServiceHost.cs            Kestrel/host/logging/lifecycle
    AppConfig.cs              environment variables
    Api.cs                    routing, validation order, endpoint handlers, checkout
    Catalog.cs Search.cs Pricing.cs Inventory.cs Carts.cs Orders.cs
    StatsAndReport.cs PaymentClient.cs Json.cs Ids.cs
```

## Build, run

From `app/`:

```
dotnet restore OrderWorkflow.slnx
dotnet build OrderWorkflow.slnx -c Release
```

Run locally (PowerShell):

```
$env:PAYMENT_URL = "http://127.0.0.1:9090"; $env:PORT = "8080"
dotnet run --project src/OrderWorkflow -c Release
```

Container (from the directory containing `app/`):

```
docker build -t lcv1-csharp-a3-img app
docker run --rm -p 8080:8080 -e PAYMENT_URL=http://payment:9090 lcv1-csharp-a3-img
```

The Dockerfile uses exactly the two pinned base images (SDK for the build stage,
ASP.NET runtime for the final stage), publishes a framework-dependent, portable
(architecture-neutral) build without `-r`/RID, runs as the image's non-root `$APP_UID`,
and uses an exec-form `ENTRYPOINT` so the process receives `SIGTERM` directly. The image
build needs no network access (the service has no package dependencies). The base
image's `ASPNETCORE_HTTP_PORTS=8080` is cleared because the service binds `PORT` itself.

## Configuration

| Variable | Default | Valid |
|---|---|---|
| `PORT` | 8080 | 1–65535 |
| `PAYMENT_URL` | required | absolute `http://` URL, no query/fragment, optional path; one trailing `/` is removed before appending `/authorize` |
| `CATALOG_SIZE` | 100000 | 1–999999 |
| `CART_CAPACITY` | 50000 | 1–10000000 |
| `ORDER_CAPACITY` | 100000 | 1–10000000 |

An invalid or missing value logs a message naming the variable and exits with code 1
before listening. Failing to bind the port also exits with code 1.

## Lifecycle

* The catalog and search indexes are generated before Kestrel starts. `GET /healthz`
  returns `503` with an empty body until the host's `ApplicationStarted` callback has run,
  then `200 text/plain` `ready`.
* Exactly one line `Application started.` is printed to stdout when the service is ready
  (ASP.NET Core's own console-lifetime banner is suppressed).
* `SIGTERM`/`SIGINT`: stop accepting connections, drain in-flight requests (including a
  checkout waiting on payment, which has a 2 s timeout), then exit 0. Host shutdown
  timeout is 8 s.
* Logs are single-line, timestamped, on the console; `Microsoft.AspNetCore` is at
  `Warning`.

## Decisions where the specification leaves a choice open

* **Query strings (`GET /products`)**: keys and values are percent-decoded and `+`
  decodes to a space. Empty `&` segments (e.g. `a=1&&b=2`, trailing `&`) are ignored.
  `page` accepts any valid integer up to 2^53−1 (pages past the end return an empty
  `items` list).
* **Product ID above `CATALOG_SIZE` in `PUT /carts/{cartId}/items/{productId}`**: a
  syntactically invalid product ID is a path-ID failure (`404 product_not_found` before
  body validation, after the cart ID's syntax check). A well-formed ID above
  `CATALOG_SIZE` is treated as an *existence* failure: body (`400`) first, then
  `cart_not_found`, then `product_not_found`. `GET /products/{id}` has no body, so both
  cases simply return `404 product_not_found`.
* **405 responses** include an `Allow` header (body is empty as required). Method names
  are matched case-sensitively, so `get` is `405`.
* **Payment response**: a declined response (`approved:false`) with a missing
  `authorizationId` is accepted as `null`. Any non-200 status, invalid JSON, mismatched
  `orderId`, transport error or the 2 s timeout is a payment failure. The payment
  `HttpClient` uses HTTP/1.1, pooled keep-alive connections, no proxy
  (`UseProxy=false`), no redirects and no decompression.
* **Order retention**: an order is added to the store once its payment outcome is known
  (confirmed, declined or payment-failed orders all receive their ID at checkout start).
  When `ORDER_CAPACITY` is exceeded, the retained order with the lowest ID is evicted.
* **Environment integers** accept leading zeros (`PORT=08080` is 8080); signs,
  whitespace and non-digits are rejected.
* **Concurrency**: stock is reserved all-or-none under per-product locks taken in
  ascending product-ID order. Carts use a per-cart lock and a global LRU structure.
  The sales report is updated under a single lock.
* **Request bodies** are read (up to 16 KiB + 1 byte) for every routed request, so an
  oversize body gets `413` even on endpoints that otherwise ignore bodies. Chunked
  bodies are measured as they are read.
* `InvariantGlobalization` is enabled. Server GC is the ASP.NET Core default.

## Known limitations

* State is in memory and lost on restart (as the contract specifies).
