# Large Order Workflow v1

An in-memory commerce backend (`large-order-workflow-v1`), implemented in C#
and Go: a deterministic 100,000-product catalog, product search, live
inventory, integer-cent pricing, carts with LRU eviction, checkout through an
external payment authorizer, cancellation, a sales report and `/stats`
counters. A k6 load generator drives mixed shopper journeys against it.

Source generation, admission review, calibration, campaign measurements and
the full generated test suites, fixtures and contract checker are owned by
the internal `dotnet-performance-tools` repository (campaign `lcv1-2026-12`).
This folder is the shipped Crank runtime surface only: production code, the
load generator and the payment stub, and one scenario file.

## Applications

The apps live in `src/BenchmarksApps/OrderWorkflow/{csharp,go}`, each with
its own `Dockerfile` and README. They are the candidates selected in the
December 2026 campaign: C# `lcv1-csharp-a5` (ASP.NET Core, .NET 10) and Go
`lcv1-go-a1` (`net/http`). There is no Rust implementation this month: only
one of five generated Rust candidates passed admission, so Rust was deferred.

All base images are pinned by multi-arch index digest:

| Component | Build image | Final image |
| --- | --- | --- |
| C# app | `mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff` | `mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5` |
| Go app | `golang:1.27.1@sha256:162be5298a40ed317005c8339c6de4d10d3eef336d66dc8e9259b03ab9d3a6d2` | `gcr.io/distroless/static-debian12:nonroot@sha256:afa5c872c891853ca7fcf1f12c3edb23f7eeef36189728842dd51042ff57f7ab` |
| Payment stub (`src/BenchmarksApps/OrderWorkflow/payment-stub`) | same `golang:1.27.1` digest | same distroless digest |
| k6 load (`src/BenchmarksApps/OrderWorkflow/load`) | n/a | `grafana/k6@sha256:632ddbc81a4a9fdc9e597da91ab1d8fcf1916dd988b43b4a4559d2f8d8e73d47` (k6 v2.0.0) |

## Scenario

[large-order-workflow.benchmarks.yml](large-order-workflow.benchmarks.yml)
defines two scenarios, `csharp` and `go`. Each has three roles, and each role
clones `aspnet/Benchmarks` (the `app` source, `branchOrCommit` defaulting to
`main`) and builds a Docker image:

| Role | Job | Machine | What it runs |
| --- | --- | --- | --- |
| `db` | `order-payment-stub` | database machine | Payment authorizer on port 9090 with a fixed 5 ms delay (`STUB_MODE=rule`) |
| `application` | `order-csharp` / `order-go` | server machine | The order service on port 8080, limited to 4 CPUs (`cpuLimitRatio: 4`) and 6 GiB |
| `load` | `order-k6` | load machine | k6 journeys (`load/journeys.js`, `load/plan.js`) run by `load/run.sh` |

The order services, the payment stub and the k6 load image are all built from
[`src/BenchmarksApps/OrderWorkflow`](../../src/BenchmarksApps/OrderWorkflow)
(`csharp/`, `go/`, `payment-stub/` and `load/`); this folder holds only the
scenario YAML and this README.

The application calls the stub at `http://{{databaseServer}}:9090`, and k6
targets `http://{{serverAddress}}:8080`. The load job checks `/healthz` and the
stub's `/stats` before it starts, so it also needs `databaseServer`.

### Load model

Three journeys run as k6 constant-arrival-rate scenarios. `rate` is the J1
journey arrival rate per second; J2 runs at 3× and J3 at 0.2× that rate. The
default `rate: 175` is the measured month-1 point, about 3,890 requests/s.
Each run uses 30 s of warmup and 60 s of measurement, the default `seed: 1`
and Zipf skew `zipfS: "1.0"`.

A run is invalid if k6 drops iterations, sees an unexpected response or
script error, or measures an achieved journey rate more than 1% off target.
An invalid run still exits 0. Its verdict is in the job output's
`LARGE_RESULT` line (`"valid": true|false`), so run the load job with
`displayOutput: true` (the default here) and check it. The app's CPU and
working set come from Crank's standard application measurements.

This is a fixed moderate load, not a maximum-throughput test. A single 4-core
k6 client tops out at about J1 500, and at J1 350 the C# app had dropped
iterations.

### Running

On the Cobalt Linux ARM64 lab, through the relay:

```bash
crank --config https://raw.githubusercontent.com/aspnet/Benchmarks/main/scenarios/large-order-workflow/large-order-workflow.benchmarks.yml \
  --scenario csharp \
  --config build/azure.profile.yml --profile cobalt-cloud-lin-relay \
  --variable databaseServer=10.0.4.19 \
  --config scenarios/steadystate.profile.yml
```

Select `go` for the Go implementation. `--variable rate=...`, `warmup`,
`duration` and `seed` are overridable, as are the standard Crank source and
resource overrides (`--application.sources.app.branchOrCommit`,
`--application.cpuLimitRatio`, `--application.memoryLimitInBytes`).

### Scheduled runs

`build/large-order-workflow-scenarios.yml` runs this YAML in the Azure CI
pipeline (`build/benchmarks-ci-azure.yml`) on the `cobalt-cloud-lin` pod only,
at the month-1 point above (4 CPUs, 6 GiB, J1 175). C# runs every regular slot
and Go weekly. There, the pod's per-machine profiles place the jobs, and
`cobalt-cloud-lin-db-db` sets `databaseServer`, so no `--variable` is needed.
See `build/README.md`.

## Measured results (month 1)

Linux ARM64 Cobalt lab, Docker, 4 CPUs and 6 GiB, J1 175, two qualifying
runs per admitted candidate (10 for C#, 8 for Go). App CPU is Crank's
`benchmarks/cpu` divided by 4 host cores.

| Language | Selected | Mean app CPU (% of 4 cores) |
| --- | --- | --- |
| C# | `lcv1-csharp-a5` | 28.17 |
| Go | `lcv1-go-a1` | 15.12 |

These are the month-1 baselines that later regenerations are compared against.
C# was re-selected after the first adoption: a generated candidate (`lcv1-csharp-a2`)
had been rejected by a local test-harness fault, not by its own behavior. Once it
was re-admitted and measured, all five C# candidates qualified, and the median
of the five moved from `lcv1-csharp-a3` (27.84) to `lcv1-csharp-a5` (28.17).
They were measured with the dotnet-performance-tools campaign wiring, which
supplies the same sources from a local folder. This YAML itself was only
smoke-tested on the lab (short runs), not used for the measurements.

## No-tests convention

As with Minimal Todo, only production code is mirrored here. These
Benchmarks-only edits deliberately differ from the measured bytes:

- `csharp/`: dropped `tests/`; removed its project from `OrderWorkflow.slnx`;
  dropped the README's test rows and sections and added a provenance note.
  `OrderWorkflow.csproj` still names `OrderWorkflow.Tests` in
  `InternalsVisibleTo`, which has no effect without the test project.
- `go/`: dropped `*_test.go` and `testdata/`; dropped the README's test
  sections, added a provenance note and corrected a stale platform note.
- `payment-stub/Dockerfile`: dropped `main_test.go` and the `go test` step.
  `go vet` and the release build are unchanged.
- `load/Dockerfile`: `COPY` paths updated for the Benchmarks folder layout
  (`run_campaign.sh` is shipped as `run.sh`).

The `.dockerignore` files and the app Dockerfiles are byte-identical to the
measured candidates, so the built images contain the same files.
