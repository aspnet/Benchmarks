# Medium event pipeline representatives

The [scenario guide](../../../scenarios/medium-event-pipeline/README.md)
describes the workload, the exploratory C#/Go scope, provenance, resource
tiers and Crank usage. Only C#04 and Go02 are included, with their original
native tests. There is no embedded producer, sink, database or durable state
in the apps.

## Local build and tests

From this directory, using .NET 10 SDK/runtime and Go 1.27.4:

```powershell
dotnet restore csharp\MediumPipeline.csproj --locked-mode
dotnet build csharp\MediumPipeline.csproj -c Release --no-restore
dotnet restore csharp\Tests\Tests.csproj --locked-mode
dotnet build csharp\Tests\Tests.csproj -c Release --no-restore
dotnet csharp\Tests\bin\Release\net10.0\Tests.dll csharp\Tests\fixtures.json
dotnet build receiver\MediumReceiver.csproj -c Release
Push-Location go
go build -o app-run .
go test ./...
go vet ./...
Pop-Location
python -B -m unittest discover -s . -p test_launcher.py
```

The C# test fixture contains only the canonical lookup and valid/malformed
event examples; campaign workflow metadata and evidence are not included.
Native tests exercise their own correctness controls; they are not
independent certification. Linux-only Go signal tests require Linux. The
pinned fallback toolchain used by the Crank launcher is Go 1.27.4; an
existing `go` on PATH takes precedence, so record tool versions when
comparing results.

## Local run

Start a fresh receiver first, then **one** application in another terminal.
Use the same run identifier and sink URL in both processes:

```powershell
dotnet receiver\bin\Release\net10.0\MediumReceiver.dll --urls http://127.0.0.1:5018 --run-id 0123456789abcdef
dotnet csharp\bin\Release\net10.0\MediumPipeline.dll --urls http://127.0.0.1:5017 --SinkUrl http://127.0.0.1:5018 --RunIdentifier 0123456789abcdef --Profile production
```

For Go instead, from `go`, run
`go run . --listen 127.0.0.1:5017 --sink http://127.0.0.1:5018 --run-id 0123456789abcdef --profile production`.
Each app exposes `POST /events`, `GET /healthz` and `GET /stats`; the receiver
exposes `POST /batches`, `GET /healthz` and `GET /stats`.
Send SIGTERM on Linux for graceful drain. Keep the receiver running until the
app exits. Receiver validation checks output schema/consistency, not full
input/output equivalence or global event-ID uniqueness.

`launch_native.py` is the Linux Crank entrypoint for Go. It uses `apps.json`
for Go02's arguments, builds inside `go` and replaces itself with the native
process. When needed it downloads a size-bounded, SHA-256-verified official
Go toolchain into the job directory, not a global installation. It requires
Python 3.12+.
