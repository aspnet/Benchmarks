# Medium event pipeline

A bounded, in-memory HTTP event pipeline implemented in C# and Go.
Intake validates JSON, atomically deduplicates normalized event IDs, enriches
integer values with a fixed lookup, classifies them, and batches records to an
external receiver. Admission (`202`) is not completion: `/stats` and receiver
counters must reconcile after the application settles.

This package ships one exploratory candidate per language (C#04 and Go02), a
receiver and the fixed-arrival k6 adapter, not the full generated campaign or
its evidence. These are **legacy, pre-golden-path implementations**, intended
for an exploratory Crank comparison only. The Medium golden-path adapter is
not yet supported; this import does not retroactively admit the apps or
establish first-completed-output provenance.
Sources and native test instructions are in
[`src/BenchmarksApps/MediumEventPipeline`](../../src/BenchmarksApps/MediumEventPipeline/README.md).

## Scope and provenance

The canonical `dotnet-performance-tools` archive owns generation, both
15-attempt generated cohorts (v1 and v1.1, kept separate), their
comparison, independent fixtures and all historical outcomes, including
failed attempts. This package is deliberately much smaller: it carries only
the two exploratory selections, C#04 and Go02, as the Docker `csharp` and
`go` scenarios, the separate native `csharp-native` scenario built from the
same C#04 source for daily runs, and the shared receiver and load harness.
No other generated attempt, cohort comparison or failure
record is duplicated here; consult the archive for those.

The published archive is dotnet-performance-tools commit
`4d80379c6e38bfa5bb1c1125989e15dce52aeb33` (branch `parkerbibus/medium-apps`,
draft PR 69377), under
`skills/generated-scenario-workflow/scenarios/medium-event-pipeline`. Its
entry points are:

- `campaigns/README.md`: inventory of all 30 attempts in the two separate
  cohorts. The earliest v1.1 snapshots are versions of the same 15 attempts,
  not extra generations.
- `campaigns/archive.json`: per-file hashes, origins and known gaps.
- `qualification/README.md`: outcomes for every candidate, including
  failures.
- `qualification/comparison.md`: the selected C#04/Go02 pair, the basic
  comparison and the native caveat.
- `qualification/history-v1.1.md`: historical narrative.

This slice comes from campaign `medium-stable-v1.1-20261022` in that
archive. Every imported file's source hash in `provenance.json`, and the
specification hash, were re-verified offline against the blobs at
`4d80379c`; the selected C#04/Go02 bytes are unchanged from the earlier
snapshot `1c9a43f24bad43c9027dbeca8c99986c9e809997`.

The files were originally imported from local checkpoint revision
`95d9fe0a62c1e7f9f078cdeacd5c38d318a6cdf9`. That revision includes a narrow
C#04 timer-ordering repair (`Pipeline.cs` and an added native test group in
`Tests/Program.cs`); every other imported file is byte-identical to the
earlier import revision `1afa55557bea843cab901677eabd98e17f11c473`. These
checkpoint revisions, and `2323de44` cited below, are not in the published
branch history and may not be fetchable from it; `provenance.json` records
them as lineage. The file hashes in `provenance.json` and `SOURCES.sha256`
remain the byte-level binding.

C#04 and Go02 are **not admitted or qualified representatives**. They were
chosen for this comparison because each passed one local and one Arm64
Cobalt fixed-arrival Docker smoke at both 2 CPU (3,300 events/sec) and 1 CPU
(2,200 events/sec). For C#04 those smokes, and its independent source
review, are **historical**: they ran against the pre-repair source. One
2-CPU and one 1-CPU Cobalt run of this YAML's `csharp` Docker scenario have
since passed against the repaired bytes (see Evidence limits). The repaired C#04 passed its 12
local native test groups, and a static review of it still reports S05–S07
failures (see Evidence limits); neither establishes admission or strict
timer correctness. Go02's smokes ran against the current Go02 bytes. Across
the imported campaign's cohort, Go01–Go05 passed both settings; C#01 and C#05 passed only 2 CPU;
C#02 and C#03 failed 2 CPU; no Rust candidate passed a standard Docker
smoke, so Rust is omitted. None of this is a language ranking.

[`provenance.json`](provenance.json) binds the imported source bytes.
Application code, manifests, locks and native test sources are unchanged;
their original line endings are preserved. Generation-era per-app READMEs
are replaced by the current shared guide. The receiver and load components
are copied unchanged. The Go native launcher and `apps.json` are not
included. As in `MinimalTodo`, each language directory holds its own
`Dockerfile` and `.dockerignore` and is the build context. The two
Dockerfiles render the archive's pinned
`prepare_docker.py` recipe (SHA-256-pinned .NET SDK 10.0.404, golang 1.27.4
and ASP.NET Core 10.0.15 runtime images). Each `.dockerignore` excludes
`Dockerfile` and `.dockerignore` from `COPY`, so they are not part of the
verified source set. Each build context carries a `SOURCES.sha256` manifest of
its exact tracked bytes; the Docker build stage fails unless the copied
files match it in both content and file set, so an image can only be built
from the source-bound bytes. Any source change must regenerate the
manifest and `provenance.json` together. Empty parent MSBuild files isolate the receiver from
repository-wide build settings. The C# fixture (`csharp/Tests/fixtures.json`)
is a projection of only the lookup and `validEvents`/`malformedEvents`
input/expected data, without campaign metadata.

## Crank scenarios and resources

[`medium-event-pipeline.benchmarks.yml`](medium-event-pipeline.benchmarks.yml)
defines three scenarios, each with `receiver`, `application` and `load`
roles:

| Scenario | Application | Use |
| --- | --- | --- |
| `csharp` | C#04 Docker image (`csharp/Dockerfile`) | C#/Go comparison |
| `go` | Go02 Docker image (`go/Dockerfile`) | C#/Go comparison |
| `csharp-native` | C#04 built and run by Crank as a project (no Docker) | Daily runs |

The comparison applications run in containers on Linux, x64 or Arm64.
Crank starts them with `--network host`, maps the profile CPU quota and
memory limit to `--cpu-quota`/`--memory`, and passes `--stop-timeout 15`.
The receiver and load roles are native harness processes in every scenario.
.NET uses SDK 10.0.404 / `net10.0`, preserving the imported source rather
than migrating frameworks. No existing scenario is changed. The scheduled
CI entry is uild/medium-event-pipeline-scenarios.yml (see [CI](#ci)).

Readiness in every scenario uses Crank's `/healthz` probe on the application
port, as in the smoke configuration (C#04 logs only warnings).

| Profile | App CPU quota (cores) | App memory | Offered events/sec |
| --- | --- | --- | --- |
| `1cpu` | 1 | 1 GiB | 2,200 |
| `2cpu` | 2 | 1 GiB | 3,300 |

Helpers are uncapped. Both phases use exactly 1,024 preallocated/max VUs,
a 5-second request timeout, 30 seconds warmup and 60 seconds measurement.
The load adapter performs an end-to-end readiness event and sink ACK,
then separate warmup/measurement namespaces, and fails on any native dropped
iterations, capacity/HTTP/script errors or terminal accounting loss.
Native timer-boundary count differences are retained as diagnostics, not
reclassified as dropped iterations.

The adapter downloads the published, architecture-specific Crank k6 binary
with SHA-256 verification. It deliberately does **not** use the stock Crank
k6 GET wrapper: its `--duration` option overrides constant-arrival semantics.
`load.js` owns the executor/duration. Do not add a CLI duration or VU override.
The downloaded summaries have distinct basenames because Crank flattens
downloaded filenames. Linux entrypoints and JS modules must remain LF-only.

### Why a custom receiver and load harness

Unlike Minimal Todo, which imports the stock Crank Bombardier job, this
scenario keeps its own `receiver` and `load` roles. Each covers something
the stock Crank load jobs used elsewhere in this repository (Bombardier,
wrk, h2load, k6) do not provide as configured.

- **A downstream sink is part of the workload.** Each application admits
  events, enriches them and forwards batches to an HTTP sink. None of the
  stock load jobs this repository imports acts as that sink. `receiver/`
  is a small ASP.NET Core host
  that accepts `POST /batches` and validates the output schema, run ID
  and size limits, without retaining event or batch IDs. It also exposes
  `/stats` counters. It runs on the client agent, so the sink's cost isn't
  charged to the application under test.
- **Every event must be distinct.** The load posts JSON events with unique
  event IDs from `events.mjs`. A single fixed request body would repeat
  one event ID, which the applications count as a duplicate.
- **Fixed arrival rate, not closed-loop.** `load.js` uses k6's
  `constant-arrival-rate` executor at the profile rate with a fixed VU
  pool. It reports dropped iterations instead of slowing down when the
  application does.
- **End-to-end accounting, not just HTTP replies.** A `202` only means
  admitted. After both phases, `launch_load.py` waits for the
  application's queue gauges to drain. It then requires the application's
  `/stats` and the receiver's `/stats` to account for every submitted
  event, and fails the job otherwise. Load-side HTTP metrics alone can't
  show events lost after admission.

How this differs from the stock Crank k6 job (`Microsoft.Crank.Jobs.K6`,
checked at dotnet/crank `e7bd2d8`):

| | Stock Crank k6 job | This scenario's `load` job |
| --- | --- | --- |
| k6 binary | Same published `aspnetbenchmarks` k6 binaries, cached without a hash check | Same binaries, SHA-256 verified on each download |
| Script | Its bundled `scripts/default.js`: one `GET` per iteration | `load.js`: `POST` of a unique JSON event, with response checks |
| Rate and duration | `--vus`, optional `--rps`, plus a CLI `--duration` for each phase | `constant-arrival-rate` and the phase durations defined in the script |
| Phases | Two k6 runs (warmup, then measurement) | Two k6 runs, preceded by one end-to-end readiness event |
| Results | HTTP latency percentiles and RPS | Submitted/202/429/unexpected/dropped counts, plus application and receiver reconciliation |

A CLI `--duration` is a k6 shortcut option that replaces a script's
`scenarios` block, so passing it would discard the fixed-arrival executor.
The stock job could possibly be extended with a custom script and
arguments, or the harness contributed to Crank. Neither has been tried.
The current harness is kept because it is the configuration that passed
the Cobalt smokes below.

### Topology and invocation

For the established three-host topology, place **application on SERVER,
load on the DB-labelled machine (load generator), receiver on CLIENT**.
Each scenario binds `receiver` to the machine profile's `load` agent and
`load` to its `db` agent, so combining the three Cobalt machine profiles
(`--profile <pod>-server-app --profile <pod>-client-load --profile <pod>-db-db`
from `build/azure.profile.yml`) yields that placement. `receiverAddress`
defaults to the `load` profile's `secondaryAddress`; `serverAddress` comes
from the application profile. An ordinary two-role combination without a
`db` profile has no agent for `load`. Explicit `--<service>.endpoints`
bindings still apply by service name. No credentials are shipped here.

This PowerShell example uses an already running **local Linux** Crank agent
only. Replace endpoints and advertised addresses for an authorized remote
run; receiver/app advertised addresses must be reachable from the other roles.
Use a fresh application/receiver and a fresh 16-character lowercase hex
`mediumRunId` for every invocation.

```powershell
$run = [guid]::NewGuid().ToString("N").Substring(0, 16)
crank --config scenarios\medium-event-pipeline\medium-event-pipeline.benchmarks.yml `
  --scenario csharp --profile 2cpu `
  --variable mediumRunId=$run `
  --variable serverAddress=127.0.0.1 --variable receiverAddress=127.0.0.1 `
  --receiver.endpoints http://localhost:5001 `
  --application.endpoints http://localhost:5001 `
  --load.endpoints http://localhost:5001 `
  --application.selfContained false --receiver.selfContained false --load.selfContained false
```

Use `--scenario go`, `--scenario csharp-native` and `--profile 1cpu` as
needed. Docker scenarios require Docker on the application agent.
Before merge, add `--receiver.sources.app.localFolder <checkout>`,
`--application.sources.app.localFolder <checkout>` and
`--load.sources.app.localFolder <checkout>` to upload the current checkout.
Otherwise every role clones `aspnet/Benchmarks` at the `sourceRef` variable
(default `main`); pin all roles to one commit with
`--variable sourceRef=main#<full-40-hex-sha>`. `--debug <session-output.json>` resolves configuration
without submitting jobs (the controller may probe specified endpoints).
Explicit `selfContained false` overrides avoid the installed controller's
framework-dependent/portable-lock mismatch. Port overrides must keep the
typed `--application.port` / `--receiver.port` and matching `serverPort` /
`receiverPort` variables consistent.

### CI

`build/medium-event-pipeline-scenarios.yml` publishes six cases on the Azure
`cobalt-cloud-lin` pod (see `build/README.md`): `csharp-native` at `1cpu`
and `2cpu` every slot, and Docker `csharp`/`go` at both profiles on the
shared weekly slot. Each case passes `--variable mediumRunCase=<code>` and
`--variable mediumRunBuild=$(Build.BuildId)`. The YAML renders `mediumRunId`
as the 4-hex case code plus the build ID zero-padded to 12 digits; an
explicit `--variable mediumRunId` still overrides it. The machine profiles
come from the job's `arguments`
(`--profile cobalt-cloud-lin-server-app --profile cobalt-cloud-lin-client-load --profile cobalt-cloud-lin-db-db`).

This cadence is intentional: unlike Minimal Todo's daily C# Docker and
manual-only native C# scenario, Medium runs native C# daily and both Docker
apps together weekly. The receiver and load harness are runtime scenario
infrastructure; the independent contract checker and campaign/admission
tooling remain in `dotnet-performance-tools`.

These CI entries have not yet been executed. An offline `crank --debug` of
the `go`/`2cpu` combination with those three profiles resolved the
application to 10.0.4.17, the receiver to 10.0.4.18 and the load to
10.0.4.19, with `receiverAddress` 10.0.4.18 and a rendered 16-hex run ID.
The CI-equivalent Cobalt smokes were blocked because the Cobalt relay
endpoints had no connected listeners.

### Local integration checks

PR preparation rechecked the imported source manifests and fixture projection,
all six Crank scenario/profile resolutions, and the generated scheduler
snapshots. The C# application and receiver built, all 12 C# native test groups
passed, and the pinned Linux Go build passed its tests, race detector and vet.
Both source-bound Docker images passed the independent 23-input actual-app
fixture check.

Fresh Linux x64 Docker/Crank smokes on local host networking passed for both
apps, using the unchanged rates, 1,024 VUs and 30/60-second phases:

| App | Profile | Acknowledged records, including prewarm |
| --- | --- | --- |
| C#04 | `1cpu` | 198,003 |
| C#04 | `2cpu` | 297,003 |
| Go02 | `1cpu` | 198,003 |
| Go02 | `2cpu` | 297,003 |

Both phases had zero capacity rejects, unexpected responses, script errors
and native dropped iterations; application and receiver counters reconciled.
The task-owned agent was empty after every run, and its application containers
were absent afterward.

An earlier C# `2cpu` attempt through Docker Desktop's bridge/host gateway
failed warmup with one request timeout and 73 dropped iterations; its
measurement phase was clean. That failure is retained, not counted as a pass.
The subsequent host-network run changed only local routing, not app bytes,
rate or VUs; it does not conclusively establish the first failure's cause.
The native C# scenario resolved, but no resource-limited native Crank smoke
was run: the local helper had read-only cgroups and no cgroup management tools.
These are local integration checks, not new Cobalt evidence, full contract
admission or a performance comparison.

## Evidence limits

The smokes behind this comparison used Docker images built from the same
pinned recipe by the archive's preparation script, with Crank's published
k6 binary driven by the custom fixed-arrival adapter, not the stock Crank k6
wrapper. They did **not** exercise this Crank YAML. Each passing smoke is a
single short run, not a repeated measurement, and no CPU-utilization target
is claimed.

The `csharp` and `go` Docker scenarios in this YAML were later run on Arm64
Cobalt (`csharp` once; `go` twice, an inconclusive first run and one
approved repeat) from a sealed `git archive` export of Benchmarks commit
`60847e34fc51e14261bd23f800a3b788e6747362` uploaded with `localFolder` to all
three roles: profile `2cpu` (2 CPU / 1 GiB requested), 3,300 events/sec,
1,024 VUs, 30 s warmup and 60 s measurement. Later commits that change only
documentation were not themselves executed. A later layout-only commit moved
`docker/csharp.Dockerfile` and `docker/go.Dockerfile` to `csharp/Dockerfile`
and `go/Dockerfile` (Dockerfile bytes unchanged) and moved each `.dockerignore`
into its language folder with added `Dockerfile` and `.dockerignore`
exclusions. That relocated layout has not been executed on Cobalt or built
since these runs.

- C#04 run `1725754ee1b246a9` passed the full verifier: 99,000 warmup and
  198,001 measurement events, zero unstarted in either phase, and 297,002
  sink acknowledgments including prewarm.
- Go02 run `0e6020af275547b1` is inconclusive: an unknown job was running on
  the receiver host at its after-check. Its counters reconciled and its own
  submitted jobs were deleted. One user-approved repeat, run
  `5387ef167f494f3d`, passed the full verifier: 99,001 warmup and 198,001
  measurement events, zero unstarted, and 297,003 sink acknowledgments
  including prewarm.
- For both passing runs the before/after agent job lists were empty and all
  three submitted jobs read back `Deleted`.
- Neither run independently observed the effective cgroup limits, removal of
  the exact container or the application's drain exit code. Receiver and
  load source bytes are bound by the upload, not by a remote manifest.

The source receipt was originally committed at local dotnet-performance-tools
checkpoint `2323de441c00ef72bf056c8082a3a83545d63dd7` (not guaranteed
fetchable from the published PR). It is available in the published archive
commit `4d80379c6e38bfa5bb1c1125989e15dce52aeb33` (draft PR 69377) at
`skills/generated-scenario-workflow/scenarios/medium-event-pipeline/evidence/docker-option-a/benchmarks-csharp-go-cobalt-60847e34.json`.
The same sealed export (zip SHA-256 `a8ce2c0c…`) was then run with
`--profile 1cpu`: application 1 CPU / 1 GiB requested, helpers uncapped,
2,200 events/sec, 1,024 VUs, 30 s warmup and 60 s measurement, with the
Docker application on the server agent, the receiver on the client agent and
the load on the db agent.

- C#04 run `d7c672441e8247c1` passed: 66,001 warmup and 132,001 measurement
  events submitted, zero dropped, 198,003 records reconciled across the
  application and receiver, and zero rejects or sink failures. Jobs
  server/123, client/180 and db/134 read back `Deleted`
  (`verification.json` SHA-256 `c104109e…e54a`).
- Go02 run `0a92c49b950a44cf` passed with the same counts. Jobs server/124,
  client/181 and db/135 read back `Deleted` (`verification.json` SHA-256
  `69d31151…d4`).
- For both runs the before/after agent job lists were empty.
- One earlier C#04 attempt, `d60c32aeda314de6`, aborted in the read-only
  preflight on a transient Relay HTTP 500 for `/jobs/info`. Nothing was
  submitted, and a follow-up read showed all three agents empty.
- The same limitations as the 2-CPU runs apply: effective cgroup limits,
  removal of the exact container and the application's drain exit code were
  not independently observed, and receiver and load source bytes are bound
  by the upload only.

These are bounded integration smokes, not admission, capacity or ranking
evidence.

The `csharp-native` scenario was run once on Cobalt with `--profile 2cpu`
(3,300 events/sec, 1,024 VUs, 30 s warmup and 60 s measurement), from an
export of Benchmarks commit `26d231c11ab04bb0921c7612f67aaf8a9dc5ae2b`
(zip SHA-256 `76676f84…c4ae`), whose app and scenario bytes equal `60847e34`.
The native C#04 application ran on the server agent, the receiver on the
client agent and the load on the db agent.

- Run `39855024bd5e7547` completed and reconciled: 99,001 warmup and 198,001 measurement events
  submitted and accepted, zero capacity rejects, unexpected responses, script
  errors or dropped iterations. The application and receiver each reconciled
  297,003 records including prewarm, with zero sink failures or drops.
- Load-side intake latency in measurement was p50 0.28 ms, p95 0.41 ms and
  p99 1.81 ms. These are HTTP intake times, not end-to-end pipeline latency.
- Jobs server/140, client/196 and db/147 read back `Deleted`. All three agents
  were empty before submission, but at the after-check a foreign run
  (server/141, client/197, db/148) was active on all three. Its higher job IDs
  show it was submitted after these jobs, but no saved timestamp shows it
  started after this run ended. Strict isolation, and therefore
  comparability, is inconclusive.
- An earlier attempt, `ab699b0f1ce4095d`, failed before any job was submitted
  because the Crank controller could not find the Azure CLI. The retry used a
  process-local `PATH`.
- The `cpuLimitRatio` and memory limit were requested, but their enforcement
  on a native process was not independently observed. Receiver and load source
  bytes are bound by the upload only. This is not admission, capacity or
  ranking evidence, and is not comparable to the Docker runs.

The C#04 bytes here include the timer-ordering repair. The Cobalt runs above
are the only smokes against them; all earlier C#04 smoke results are
historical.

C#04's earlier independent source review (pre-repair) is historical. A
separate-agent static review of the repaired source (DPT revision
`95d9fe0a`, review manifest SHA-256
`1979c1deb8a8a27f3befcb6d2a771bc5ceeb0db5ccd9962faeac746a0894f890`) reports S01–S04 passing
within source scope, S05–S07 failing and S08 unknown, with no live cases
run. Findings include a check-to-append preemption gap and an early
first-record clock (S05), timestamp/ACK-timeout ordering gaps (S06), and
drain-clock and bounded-exit gaps (S07). It reviewed the archive packet, not
this integration, and is not an independent human review. Full 55-case
live coverage, S01–S08 admission and an independent human review remain
unproven. An independent static review of current Go02 reports
S01–S04 passing within a bounded scope, S05/S06 failing and S07/S08 unknown;
findings include 10-digit batch-counter exhaustion, unaccounted intake
outcomes if body-deadline setup/reset fails, and unproven bounded process
exit.

Short smokes and candidate-local tests do not establish sustainable
capacity, independent FIFO/concurrency certification or a language
performance ranking. The receiver deliberately retains no event IDs; counter
reconciliation alone cannot prove exact output content. The broader
drop/capacity investigation remains open in the canonical archive.
