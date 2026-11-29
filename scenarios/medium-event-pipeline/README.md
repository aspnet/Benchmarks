# Medium event pipeline

A bounded, in-memory HTTP event pipeline implemented in C#, Go and Rust.
Intake validates JSON, atomically deduplicates normalized event IDs, enriches
integer values with a fixed lookup, classifies them, and batches records to an
external receiver. Admission (`202`) is not completion: `/stats` and receiver
counters must reconcile after the application settles.

This package ships one representative per language, a receiver and the
fixed-arrival k6 adapter, not the full generated campaign or its evidence.
Sources and native test instructions are in
[`src/BenchmarksApps/MediumEventPipeline`](../../src/BenchmarksApps/MediumEventPipeline/README.md).

## Selection and provenance

The canonical `dotnet-performance-tools` archive owns generation, the full
15-app cohort, independent fixtures and all historical results. This slice is
imported from clean source revision
`7ade3ae5ac9f797ed48e434da06d8cdd24476098`, under
`skills/generated-scenario-workflow/scenarios/medium-event-pipeline`,
campaign `medium-stable-v1.1-20261022`.

Candidates qualify only after clean local build, native-test, actual-app
fixture and both-resource-setting smoke gates, with at least three qualifying
candidates per language. Sort by measured CPU then candidate ID, taking the
lower median for an even count. Selection uses local WSL Linux x64, **2 CPU**
measurements, not a cross-host or Arm64 performance ranking:

| Language | Selected | 1-CPU median |
| --- | --- | --- |
| C# | csharp-05 | csharp-01 |
| Go | go-02 | go-02 |
| Rust | rust-04 | rust-03 |

The agreed 2-CPU tie-break retains the C#/Rust disagreements rather than
selecting a different app at each resource tier.
[`provenance.json`](provenance.json) binds the imported source bytes.
Application code, manifests, locks and native test sources are unchanged;
their original line endings are preserved. Generation-era per-app READMEs
are replaced by the current shared guide. The receiver and load components
are copied unchanged. Integration-only changes narrow `apps.json` to the two
native representatives and make `launch_native.py` locate sibling
`go`/`rust` directories. Empty parent MSBuild files isolate the receiver from
repository-wide build settings. The C# fixture is a projection of only
`validEvents` and `malformedEvents`, without campaign metadata.

## Crank scenarios and resources

[`medium-event-pipeline.benchmarks.yml`](medium-event-pipeline.benchmarks.yml)
defines `csharp`, `go` and `rust`. Each has `receiver`, `application` and
`load` roles. All run directly on Linux, x64 or Arm64; .NET uses SDK
10.0.404 / `net10.0`, preserving the admitted source rather than migrating
frameworks. No existing scenario or scheduled pipeline is changed.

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

### Topology and invocation

For the established three-host topology, place **application on SERVER,
load on the DB-labelled machine (load generator), receiver on CLIENT**.
Do not use the ordinary two-role machine profile unchanged: it maps `load`
to CLIENT. Supply explicit endpoint bindings, or an operator-owned profile
with all three roles. No credentials or lab-specific URLs are shipped here.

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

Use `--scenario go`/`rust` and `--profile 1cpu` as needed.
Before merge, add `--receiver.sources.app.localFolder <checkout>`,
`--application.sources.app.localFolder <checkout>` and
`--load.sources.app.localFolder <checkout>` to upload the current checkout.
Otherwise each role clones `aspnet/Benchmarks` `main`; exact commits require
the normal `--<role>.sources.app.branchOrCommit "#<full-sha>"` override on
**all three roles**. `--debug <session-output.json>` resolves configuration
without submitting jobs (the controller may probe specified endpoints).
Explicit `selfContained false` overrides avoid the installed controller's
framework-dependent/portable-lock mismatch. Port overrides must keep the
typed `--application.port` / `--receiver.port` and matching `serverPort` /
`receiverPort` variables consistent.

## Evidence limits

The canonical handoff reports all 15 native/fixture gates and 30 short
Arm64 three-host smoke points passing with zero native dropped iterations in
both phases and reconciled counters. Those are historical smoke results,
not new measurements of this integration.

The shared rates are accepted clean smoke rates, **not a demonstrated
approximately 75%-CPU target on Arm64**. The only sourced C#05 CPU figures
are local WSL Linux x64 controller-bracket averages from the canonical
`evidence/local-linux-20261129` smokes: 71.56% of a 2-CPU quota at 3,300 EPS
and 72.73% of a 1-CPU quota at 2,200 EPS, each with zero dropped iterations.
These are short local windows, not Arm64 measurements; no Arm64 C#05 CPU
percentage is claimed here.

Short smokes and candidate-local tests do not establish full historical
55-case coverage, independent FIFO/concurrency certification, sustainable
capacity or a language performance ranking. The receiver deliberately retains
no event IDs; counter reconciliation alone cannot prove exact output content.
The broader drop/capacity investigation remains open in the canonical archive.
