# Medium event pipeline representatives

The [scenario guide](../../../scenarios/medium-event-pipeline/README.md)
describes the workload, selection, provenance, resource tiers and Crank usage.
Only C#05, Go02 and Rust04 are included, with their original native tests.
There is no embedded producer, sink, database or durable state in the apps.

## Local build and tests

From this directory, using .NET 10 SDK/runtime, Go 1.27.4 and Rust 1.99.1
(the admitted toolchains):

```powershell
dotnet restore csharp\EventPipeline.csproj --locked-mode
dotnet build csharp\EventPipeline.csproj -c Release --no-restore
dotnet run --project csharp\tests\EventPipeline.Tests.csproj -c Release -- csharp\tests\fixtures.json
dotnet build receiver\MediumReceiver.csproj -c Release
Push-Location go
go build -o app-run .
go test ./...
go vet ./...
Pop-Location
cargo build --locked --release --manifest-path rust\Cargo.toml
cargo test --locked --release --manifest-path rust\Cargo.toml
python -B -m unittest discover -s . -p test_launcher.py
```

The C# test fixture contains only the canonical valid/malformed event examples;
campaign workflow metadata and evidence are not included. Native tests exercise
their own correctness controls; they are not independent certification.
Linux-only Go signal tests require Linux. The pinned fallback toolchain used by
the Crank launcher is Go 1.27.4 or Rust 1.99.1; an existing tool on PATH takes
precedence, so record tool versions when comparing results.

## Local run

Start a fresh receiver first, then **one** application in another terminal.
Use the same run identifier and sink URL in both processes:

```powershell
dotnet receiver\bin\Release\net10.0\MediumReceiver.dll --urls http://127.0.0.1:5018 --run-id 0123456789abcdef
dotnet csharp\bin\Release\net10.0\EventPipeline.dll --urls http://127.0.0.1:5017 --sink http://127.0.0.1:5018 --run-id 0123456789abcdef --profile production
```

For Go instead, from `go`, run
`go run . --listen 127.0.0.1:5017 --sink http://127.0.0.1:5018 --run-id 0123456789abcdef --profile production`.
For Rust, set `LISTEN_ADDR=127.0.0.1:5017`,
`SINK_URL=http://127.0.0.1:5018`, `RUN_IDENTIFIER=0123456789abcdef` and
`PROFILE=production` in the process environment, then run
`cargo run --locked --release --manifest-path rust\Cargo.toml`.
Each app exposes `POST /events`, `GET /healthz` and `GET /stats`; the receiver
exposes `POST /batches`, `GET /healthz` and `GET /stats`.
Send SIGTERM on Linux for graceful drain. Keep the receiver running until the
app exits. Receiver validation checks output schema/consistency, not full
input/output equivalence or global event-ID uniqueness.

`launch_native.py` is the Linux Crank entrypoint for Go/Rust. It uses
`apps.json` for the two representatives' arguments/environment, builds inside
the selected language directory and replaces itself with the native process.
When needed it downloads a size-bounded, SHA-256-verified official toolchain
into the job directory, not a global installation. It requires Python 3.12+
and ordinary Linux compiler/linker prerequisites for Rust.
