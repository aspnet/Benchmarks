# Order Workflow Service (`large-order-workflow-v1`, revision `draft.3`)

A standalone in-memory commerce backend: deterministic catalog, search, live
inventory, pricing, carts, orders authorized by an external payment service,
an incrementally maintained sales report and `/stats` counters.

This is the selected candidate `lcv1-go-a1` of the `large-order-workflow-v1`
December 2026 campaign. Only production code is mirrored here: its tests,
fixtures and validation evidence live in the internal `dotnet-performance-tools`
repository.

## Stack and versions

| Item | Choice |
|---|---|
| Language / toolchain | Go 1.27.1 (`go.mod`: `go 1.27`) |
| HTTP | standard library `net/http` (server and payment client, HTTP/1.1 keep-alive) |
| JSON | standard library `encoding/json` |
| Third-party modules | none (so there is no `go.sum`; `go.mod` is the complete lock) |
| Build image | `golang:1.27.1@sha256:162be5298a40ed317005c8339c6de4d10d3eef336d66dc8e9259b03ab9d3a6d2` |
| Runtime image | `gcr.io/distroless/static-debian12:nonroot@sha256:afa5c872c891853ca7fcf1f12c3edb23f7eeef36189728842dd51042ff57f7ab` |

`net/http` was requested and covers every requirement; a hand-written,
segment-exact router is used instead of `http.ServeMux` because the mux
cleans paths and redirects trailing slashes, which the contract forbids.

## Layout

| File | Purpose |
|---|---|
| `main.go` | Startup, signal handling, graceful shutdown (`run` is testable in-process) |
| `config.go` | Environment configuration and validation |
| `catalog.go` | Deterministic generator and startup indexes (per category / per name word, in id, price-asc and price-desc order) |
| `search.go` | `GET /products` query parsing and search |
| `pricing.go` | Integer-cent pricing engine |
| `store.go` | Inventory (per-product locks), LRU carts, bounded orders, sales report, stats |
| `payment.go` | Payment service client |
| `jsonbody.go` | Strict request-body field validation |
| `server.go` | Routing, request-handling rules, handlers |

## Prerequisites

Docker (Linux containers). A local Go 1.27.1 toolchain works too but is not
required; every command below runs inside the pinned build image.

## Build, run

From the directory containing `app`:

```powershell
docker build -t order-workflow app
docker run --rm -p 8080:8080 -e PAYMENT_URL=http://payment-host:9090 order-workflow
```

With a local toolchain: `go build -o orderworkflow .`,
`PAYMENT_URL=http://localhost:9090 ./orderworkflow`.

## Configuration

| Variable | Default | Valid |
|---|---|---|
| `PORT` | 8080 | 1–65535 |
| `PAYMENT_URL` | required | absolute `http://` URL, optional path, no query/fragment; one trailing `/` is removed before appending `/authorize` |
| `CATALOG_SIZE` | 100000 | 1–999999 |
| `CART_CAPACITY` | 50000 | 1–10000000 |
| `ORDER_CAPACITY` | 100000 | 1–10000000 |

Invalid values or a bind failure log an error to stderr and exit with status 1.
The service binds `0.0.0.0:PORT`, then prints `Application started.` to stdout
once; `/healthz` answers `200 ready` only after that (503 otherwise). The
payment service is not contacted at startup.

## Container

Multi-stage build: a static (`CGO_ENABLED=0`, `-trimpath`) binary is built for
the platform the build runs on (no architecture is hardcoded) and copied into
distroless `static-debian12:nonroot`, running as `nonroot`. The exec-form
`ENTRYPOINT` makes the service PID 1 so `docker stop` delivers SIGTERM to it.

## Shutdown

On SIGTERM/SIGINT the service stops accepting connections, marks itself not
ready, waits up to 9 s for in-flight requests (a checkout waiting for payment
finishes within the 2 s payment timeout), logs `shutdown complete` and exits 0.
If the 9 s budget is exceeded it force-closes connections and exits 1.

## Design notes

- **Inventory:** one mutex per product. A checkout locks its lines' products
  in ascending ID order, checks all, then reserves all or none. No lock is
  held during the payment call; commit/release take each product lock briefly.
- **Carts:** a single mutex guards an intrusive LRU list; critical sections are
  O(1) (≤20 lines copied). Pricing happens outside the lock.
- **Orders:** map plus min-heap of IDs; inserting beyond capacity evicts the
  lowest `orderId`. Orders are stored when the payment outcome is known.
- **Report / stats:** report under one short mutex; counters are atomics.
- No response caching: every response is computed and serialized per request
  with `encoding/json`; responses carry `Cache-Control: no-store` and are never
  compressed. No per-request access logging, no profiling or telemetry.
- Standard Go runtime settings are used (no GOMAXPROCS/GOGC changes).

## Decisions where the specification leaves a choice

- An environment variable that is **set but empty** is invalid (it does not
  fall back to the default). Config integers may have leading zeros; signs are rejected.
- `PAYMENT_URL` scheme must be written `http://` (lower-case) and include a host.
- Search query parsing: empty `&` separators (e.g. a trailing `&`) are ignored;
  names and values are percent-decoded (`+` is a space) before validation;
  parameter names are case-sensitive; a parameter without `=` counts as empty.
  `page` may be any valid ID-style integer up to 2^53−1.
- A well-formed `q` word that appears in no product name gives `total: 0`.
- Paths are matched on the escaped (raw) path, so `/products/%31` is not ID 1.
- `HEAD` is not supported on any route (405), as only listed methods are.
- 405 responses include an `Allow` header.
- `413` is decided from `Content-Length` when present, otherwise by reading at
  most 16 KiB + 1 byte. Bodies sent to bodiless endpoints are still size-checked.
- JSON bodies: duplicate keys resolve to the last occurrence; `-0` is the integer 0.
- A cart "use" for LRU includes item-update and checkout attempts that later
  fail (e.g. `product_not_found`, `empty_cart`), as long as the cart was found.
- Checkout validation order follows 5.2 step 1: body, cart existence, empty
  cart, then unknown coupon.
- Payment response: `orderId` (integer, equal to the request) and `approved`
  (boolean) are required; a missing `authorizationId` is treated as `null`.
  Any other shape, a non-200 status, a transport error or the 2 s timeout is a
  failure. The payment call is not cancelled if the client disconnects, so
  inventory and order state always settle.
- If concurrent checkouts finish out of order with a tiny `ORDER_CAPACITY`, the
  lowest ID is evicted even if it was just stored (per "evicts the lowest orderId").
- `/stats` gauges are read without a global snapshot (allowed by 5.5).
- A shutdown that exceeds its 9 s budget exits with status 1.

## Limitations

- All state is in memory and lost on restart, by design.
- HTTP/2 and TLS are not supported (not required).
- Cart operations share one store-wide mutex (needed for a global LRU order);
  it is never held across I/O.
- The generating agent built and smoke-tested the image on linux/amd64 only; it
  was later built and measured on linux/arm64 (Cobalt) during the campaign.
